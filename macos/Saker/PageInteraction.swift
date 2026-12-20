import AppKit
import WebKit

/// Website dialogs (alert, confirm, prompt), HTTP sign-in prompts and the file picker for uploads.
/// Each is a sheet on the tab's window; the tab is selected first so the user sees which page is asking.
extension BrowserTab {
    func presentSheet(_ alert: NSAlert) async -> NSApplication.ModalResponse {
        window?.select(self)
        guard let host = window?.window else { return alert.runModal() }
        return await alert.beginSheetModal(for: host)
    }

    private func dialogTitle(for frame: WKFrameInfo) -> String {
        let host = frame.securityOrigin.host
        return host.isEmpty ? "This page says" : "\(host) says"
    }

    // MARK: Page dialogs

    func webView(_ webView: WKWebView, runJavaScriptAlertPanelWithMessage message: String,
                 initiatedByFrame frame: WKFrameInfo) async {
        let alert = NSAlert()
        alert.messageText = dialogTitle(for: frame)
        alert.informativeText = message
        alert.addButton(withTitle: "OK")
        _ = await presentSheet(alert)
    }

    func webView(_ webView: WKWebView, runJavaScriptConfirmPanelWithMessage message: String,
                 initiatedByFrame frame: WKFrameInfo) async -> Bool {
        let alert = NSAlert()
        alert.messageText = dialogTitle(for: frame)
        alert.informativeText = message
        alert.addButton(withTitle: "OK")
        alert.addButton(withTitle: "Cancel")
        return await presentSheet(alert) == .alertFirstButtonReturn
    }

    func webView(_ webView: WKWebView, runJavaScriptTextInputPanelWithPrompt prompt: String, defaultText: String?,
                 initiatedByFrame frame: WKFrameInfo) async -> String? {
        let alert = NSAlert()
        alert.messageText = dialogTitle(for: frame)
        alert.informativeText = prompt
        let field = NSTextField(string: defaultText ?? "")
        field.frame = NSRect(x: 0, y: 0, width: 300, height: 24)
        alert.accessoryView = field
        alert.addButton(withTitle: "OK")
        alert.addButton(withTitle: "Cancel")
        alert.window.initialFirstResponder = field
        return await presentSheet(alert) == .alertFirstButtonReturn ? field.stringValue : nil
    }

    // MARK: File uploads

    func webView(_ webView: WKWebView, runOpenPanelWith parameters: WKOpenPanelParameters,
                 initiatedByFrame frame: WKFrameInfo) async -> [URL]? {
        window?.select(self)
        let panel = NSOpenPanel()
        panel.canChooseFiles = true
        panel.canChooseDirectories = parameters.allowsDirectories
        panel.allowsMultipleSelection = parameters.allowsMultipleSelection
        panel.prompt = "Choose"
        if let host = window?.window {
            return await panel.beginSheetModal(for: host) == .OK ? panel.urls : nil
        }
        return panel.runModal() == .OK ? panel.urls : nil
    }

    // MARK: Website sign-in (HTTP Basic and Digest)

    func webView(_ webView: WKWebView, respondTo challenge: URLAuthenticationChallenge) async
        -> (URLSession.AuthChallengeDisposition, URLCredential?) {
        let space = challenge.protectionSpace
        // A certificate the user chose to trust for this site (see `CertificateExceptions`); others keep the system's
        // checks.
        if space.authenticationMethod == NSURLAuthenticationMethodServerTrust, let trust = space.serverTrust,
           CertificateExceptions.allows(trust, host: space.host, in: webView.configuration.websiteDataStore) {
            return (.useCredential, URLCredential(trust: trust))
        }
        guard space.authenticationMethod == NSURLAuthenticationMethodHTTPBasic
                || space.authenticationMethod == NSURLAuthenticationMethodHTTPDigest else {
            // Server trust, client certificates and everything else keep the system's handling.
            return (.performDefaultHandling, nil)
        }
        let alert = NSAlert()
        alert.messageText = "Sign in to this server"
        var details = ["Server: \(space.host)"]
        if let realm = space.realm, !realm.isEmpty { details.append("“\(realm)”") }
        if !space.receivesCredentialSecurely { details.append("This connection may send your credentials without encryption.") }
        if challenge.previousFailureCount > 0 { details.append("The server rejected the previous credentials. Try again or cancel.") }
        alert.informativeText = details.joined(separator: "\n")

        let user = NSTextField(string: challenge.proposedCredential?.user ?? "")
        user.placeholderString = "Username"
        user.setAccessibilityLabel("Username")
        let password = NSSecureTextField(string: "")
        password.placeholderString = "Password"
        password.setAccessibilityLabel("Password")
        let stack = NSStackView(views: [user, password])
        stack.orientation = .vertical
        stack.spacing = 8
        stack.frame = NSRect(x: 0, y: 0, width: 300, height: 56)
        for field in [user, password] { field.widthAnchor.constraint(equalToConstant: 300).isActive = true }
        alert.accessoryView = stack
        alert.addButton(withTitle: "Sign In")
        alert.addButton(withTitle: "Cancel")
        alert.window.initialFirstResponder = user.stringValue.isEmpty ? user : password

        guard await presentSheet(alert) == .alertFirstButtonReturn else {
            // Without credentials the server's own response (usually its 401 page) is shown.
            return (.rejectProtectionSpace, nil)
        }
        return (.useCredential, URLCredential(user: user.stringValue, password: password.stringValue, persistence: .forSession))
    }
}

// MARK: Camera and microphone

extension BrowserTab {
    /// Asks before a site uses the camera or microphone, as Windows does: Allow once, Block, or Not now, with
    /// "Remember for this site". Remembered answers are kept per site (only for the window, in a private window).
    func webView(_ webView: WKWebView, decideMediaCapturePermissionsFor origin: WKSecurityOrigin,
                 initiatedBy frame: WKFrameInfo, type: WKMediaCaptureType) async -> WKPermissionDecision {
        let site = SitePermission.origin(scheme: origin.protocol, host: origin.host, port: origin.port)
        let kinds: [SitePermissionKind] = switch type {
        case .camera: [.camera]
        case .microphone: [.microphone]
        default: [.camera, .microphone]
        }
        let isPrivate = window?.isPrivate == true
        func remembered(_ kind: SitePermissionKind) -> Bool? {
            isPrivate ? (window?.privatePermissions[site + " " + kind.rawValue] ?? ProfileStore.shared.defaultPermission(kind))
                : ProfileStore.shared.permission(kind, for: site)
        }
        let answers = kinds.map(remembered)
        if answers.allSatisfy({ $0 == true }) { return .grant }
        if answers.contains(where: { $0 == false }) { return .deny }

        let device = kinds.map(\.name).joined(separator: " and ")
        let alert = NSAlert()
        alert.messageText = "Allow \(device) access?"
        alert.informativeText = "\(origin.host) wants to use your \(device)."
        alert.addButton(withTitle: "Allow once")
        alert.addButton(withTitle: "Block")
        alert.addButton(withTitle: "Not now")
        // As on Windows, Return means Not now: allowing takes a deliberate click.
        alert.buttons[0].keyEquivalent = ""
        alert.buttons[2].keyEquivalent = "\r"
        alert.showsSuppressionButton = true
        alert.suppressionButton?.title = "Remember for this site"
        alert.suppressionButton?.state = .off
        window?.select(self)
        let response: NSApplication.ModalResponse
        if let host = window?.window { response = await alert.beginSheetModal(for: host) } else { response = alert.runModal() }
        let decision: Bool? = switch response {
        case .alertFirstButtonReturn: true
        case .alertSecondButtonReturn: false
        default: nil
        }
        if let decision, alert.suppressionButton?.state == .on {
            for kind in kinds {
                if isPrivate { window?.privatePermissions[site + " " + kind.rawValue] = decision }
                else { ProfileStore.shared.remember(kind, for: site, allowed: decision) }
            }
        }
        return decision == true ? .grant : .deny
    }
}
