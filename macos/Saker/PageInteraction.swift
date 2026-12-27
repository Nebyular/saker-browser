import AppKit
import WebKit

/// Website dialogs (alert, confirm, prompt), HTTP sign-in prompts and the file picker for uploads.
/// Each is a sheet on the tab's window, shown once the user is on that tab (see `presentSheet`).
extension BrowserTab {
    private func dialogTitle(for frame: WKFrameInfo) -> String { Self.siteName(frame, in: self) + " says" }

    /// The site behind a frame, for Saker's own messages. A sandboxed page has none of its own: the tab's site is named.
    static func siteName(_ frame: WKFrameInfo, in tab: BrowserTab) -> String {
        let origin = frame.securityOrigin
        if !origin.host.isEmpty {
            let usual = origin.port == 0 || origin.port == (origin.protocol == "http" ? 80 : 443)
            return origin.host + (usual ? "" : ":\(origin.port)")
        }
        return (tab.url?.host() ?? tab.openerHost).map { "A page on \($0)" } ?? "This page"
    }

    // MARK: Page dialogs

    func webView(_ webView: WKWebView, runJavaScriptAlertPanelWithMessage message: String,
                 initiatedByFrame frame: WKFrameInfo) async {
        let alert = NSAlert()
        alert.messageText = dialogTitle(for: frame)
        alert.informativeText = message
        alert.addButton(withTitle: "OK")
        _ = await presentPageDialog(alert)
    }

    func webView(_ webView: WKWebView, runJavaScriptConfirmPanelWithMessage message: String,
                 initiatedByFrame frame: WKFrameInfo) async -> Bool {
        let alert = NSAlert()
        alert.messageText = dialogTitle(for: frame)
        alert.informativeText = message
        alert.addButton(withTitle: "OK")
        alert.addButton(withTitle: "Cancel")
        return await presentPageDialog(alert) == .alertFirstButtonReturn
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
        return await presentPageDialog(alert) == .alertFirstButtonReturn ? field.stringValue : nil
    }

    // MARK: File uploads

    func webView(_ webView: WKWebView, runOpenPanelWith parameters: WKOpenPanelParameters,
                 initiatedByFrame frame: WKFrameInfo) async -> [URL]? {
        guard await waitUntilOnScreen(), let host = window?.window else { return nil }
        let panel = NSOpenPanel()
        panel.canChooseFiles = true
        panel.canChooseDirectories = parameters.allowsDirectories
        panel.allowsMultipleSelection = parameters.allowsMultipleSelection
        panel.prompt = "Choose"
        return await panel.beginSheetModal(for: host) == .OK ? panel.urls : nil
    }

    // MARK: Website sign-in (HTTP Basic and Digest)

    func webView(_ webView: WKWebView, respondTo challenge: URLAuthenticationChallenge) async
        -> (URLSession.AuthChallengeDisposition, URLCredential?) {
        let space = challenge.protectionSpace
        // A certificate the user chose to trust for this site (see `CertificateExceptions`), while the tab shows or
        // opens that site: never for what another site loads from it. Others keep the system's checks.
        if space.authenticationMethod == NSURLAuthenticationMethodServerTrust, let trust = space.serverTrust, isPageHost(space.host),
           CertificateExceptions.allows(trust, host: space.host, in: webView.configuration.websiteDataStore) {
            return (.useCredential, URLCredential(trust: trust))
        }
        guard space.authenticationMethod == NSURLAuthenticationMethodHTTPBasic
                || space.authenticationMethod == NSURLAuthenticationMethodHTTPDigest else {
            // Server trust, client certificates and everything else keep the system's handling.
            return (.performDefaultHandling, nil)
        }
        // Given before for this server, in this profile or private window, until the user clears cookies or quits.
        let store = webView.configuration.websiteDataStore
        if challenge.previousFailureCount == 0, let known = HTTPSignIns.credential(for: space, in: store) { return (.useCredential, known) }
        // After a Cancel, the page doesn't get to ask again until the user does something.
        if signInRefused, !userActed, userPendingURL == nil { return (.rejectProtectionSpace, nil) }
        let alert = NSAlert()
        let server = Self.serverName(space)
        alert.messageText = "Sign in to \(server)?"
        var details: [String] = []
        // The page on screen belongs to another site. If this server is what the tab is opening, that page is covered
        // and the bar shows the server; if the page only loads something from it, the prompt says so.
        let shown = url?.host()?.lowercased()
        if shown != space.host.lowercased() {
            if pendingMainURL?.host()?.lowercased() == space.host.lowercased() { coverPage(showing: pendingMainURL) }
            else if let shown { details.append("This is not \(shown), the website you are on. Something on its page asks for this.") }
        }
        if let realm = Self.realmText(space.realm) { details.append("The server says: “\(realm)”") }
        if space.protocol != "https" { details.append("This connection is not encrypted: others on the network may see or change what you send.") }
        if challenge.previousFailureCount > 0 { details.append("The server didn't accept that user name or password. Try again or cancel.") }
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
            signInRefused = true
            // Without credentials the server's own response (usually its 401 page) is shown.
            return (.rejectProtectionSpace, nil)
        }
        // Not kept by WebKit, which has no way to forget it.
        let credential = URLCredential(user: user.stringValue, password: password.stringValue, persistence: .none)
        signInRefused = false
        HTTPSignIns.remember(credential, for: space, in: store)
        return (.useCredential, credential)
    }
}

extension BrowserTab {
    /// The asking server as the sign-in prompt names it: its host, and its port when that isn't the usual one.
    nonisolated static func serverName(_ space: URLProtectionSpace) -> String {
        let usual = space.port == 0 || space.port == (space.protocol == "http" ? 80 : 443)
        return (space.protocol == "http" ? "http://" : "") + space.host + (usual ? "" : ":\(space.port)")
    }

    /// The realm is the server's own text: one short line.
    nonisolated static func realmText(_ realm: String?) -> String? {
        let line = (realm ?? "").split(whereSeparator: { $0.isWhitespace || $0.isNewline }).joined(separator: " ")
        return line.isEmpty ? nil : line.count > 80 ? line.prefix(80) + "…" : line
    }

    /// Whether `host` is the site this tab shows or is opening.
    func isPageHost(_ host: String) -> Bool {
        let host = host.lowercased()
        return url?.host()?.lowercased() == host || pendingMainURL?.host()?.lowercased() == host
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
        let isPrivate = isPrivate
        // Closed while it asked.
        guard window != nil else { return .deny }
        // Remembered only for real sites: every local file would share one answer, and a page whose certificate isn't
        // trusted may not be the site the user allowed.
        let mayRemember = !origin.host.isEmpty && ["http", "https"].contains(origin.protocol) && !hasUntrustedCertificate
        func remembered(_ kind: SitePermissionKind) -> Bool? {
            guard mayRemember else { return nil }
            return isPrivate ? (window?.privatePermissions[site + " " + kind.rawValue] ?? ProfileStore.shared.defaultPermission(kind))
                : ProfileStore.shared.permission(kind, for: site)
        }
        let answers = kinds.map(remembered)
        if answers.allSatisfy({ $0 == true }) { return .grant }
        if answers.contains(where: { $0 == false }) { return .deny }

        let device = kinds.map(\.name).joined(separator: " and ")
        let alert = NSAlert()
        alert.messageText = "Allow \(device) access?"
        let name = origin.host.isEmpty && url?.isFileURL == true ? "The file “\(url?.lastPathComponent ?? "")”" : Self.siteName(frame, in: self)
        alert.informativeText = "\(name) wants to use your \(device)."
            + (hasUntrustedCertificate ? " This Mac doesn't trust the page's certificate, so it may not be that site." : "")
        alert.addButton(withTitle: "Allow once")
        alert.addButton(withTitle: "Block")
        alert.addButton(withTitle: "Not now")
        // As on Windows, Return means Not now: allowing takes a deliberate click.
        alert.buttons[0].keyEquivalent = ""
        alert.buttons[2].keyEquivalent = "\r"
        alert.showsSuppressionButton = mayRemember
        alert.suppressionButton?.title = "Remember for this site"
        alert.suppressionButton?.state = .off
        alert.holdBack(alert.buttons[0])
        let response = await presentSheet(alert)
        let decision: Bool? = switch response {
        case .alertFirstButtonReturn: true
        case .alertSecondButtonReturn: false
        default: nil
        }
        if mayRemember, let decision, alert.suppressionButton?.state == .on {
            for kind in kinds {
                if isPrivate { window?.privatePermissions[site + " " + kind.rawValue] = decision }
                else { ProfileStore.shared.remember(kind, for: site, allowed: decision) }
            }
        }
        return decision == true ? .grant : .deny
    }
}
