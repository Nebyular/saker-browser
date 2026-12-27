import AppKit
import SecurityInterface
import SwiftUI
import UniformTypeIdentifiers
import WebKit

/// The padlock before the address: whether the connection is secure, and the site's certificate.
struct ConnectionButton: View {
    let tab: BrowserTab
    let model: BrowserWindowModel
    private var showing: Bool {
        get { model.showsConnectionInfo }
        nonmutating set { model.showsConnectionInfo = newValue }
    }

    private var state: (symbol: String, title: String, detail: String)? {
        if tab.failure == nil, let remote = tab.remote {
            let host = remote.address.host
            switch remote.address.scheme {
            case .ftp: return ("lock.open", "Connection is not encrypted", "FTP sends files and passwords to \(host) without encryption.")
            case .ftps: return !remote.isConnected ? nil : ("lock.fill", "Connection is encrypted", "\(host) proved its identity with a certificate this Mac trusts.")
            case .sftp: return !remote.isConnected ? nil : ("lock.fill", "Connection is encrypted", "\(host) is checked against the key you confirmed.")
            }
        }
        // While the page on screen is covered, the bar names another site: this one's padlock says nothing about it.
        guard tab.failure == nil, !tab.isCovered, let url = tab.url, let scheme = url.scheme?.lowercased() else { return nil }
        if tab.hasUntrustedCertificate {
            return ("lock.slash.fill", "Not secure: certificate error",
                    "This Mac doesn't trust the certificate of \(url.host() ?? "this site"); you chose to visit it anyway. Others may be able to read or change what you send.")
        }
        switch scheme {
        case "https" where tab.isSecure:
            return ("lock.fill", "Connection is secure", "Information you send to \(url.host() ?? "this site") is private.")
        case "https":
            return ("lock.trianglebadge.exclamationmark", "Parts of this page are not secure",
                    "This page loaded some content without encryption.")
        case "http":
            return ("lock.open", "Connection is not secure", "Don't enter passwords or payment details on this site.")
        case "file":
            return ("doc", "File on this Mac", url.path)
        default:
            return nil
        }
    }

    var body: some View {
        if let state {
            Button(state.title, systemImage: state.symbol) { showing.toggle() }
                .labelStyle(.iconOnly)
                .foregroundStyle(tab.hasUntrustedCertificate ? Color.red : Color.primary)
                .help(state.title)
                .popover(isPresented: Binding(get: { model.showsConnectionInfo }, set: { model.showsConnectionInfo = $0 }), arrowEdge: .bottom) {
                    VStack(alignment: .leading, spacing: 8) {
                        Label(state.title, systemImage: state.symbol).font(.headline)
                        Text(state.detail).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
                        if let trust = tab.webView.serverTrust, let url = tab.url, url.scheme == "https" {
                            ConnectionDetailsView(trust: trust, url: url)
                        }
                        HStack {
                            if tab.webView.serverTrust != nil {
                                Button("Show Certificate") {
                                    showing = false
                                    showCertificate()
                                }
                            }
                            if tab.hasUntrustedCertificate {
                                Button("Stop Trusting") {
                                    showing = false
                                    tab.stopTrustingCertificate()
                                }
                            }
                        }
                    }
                    .padding(14)
                    .frame(width: 380, alignment: .leading)
                }
        }
    }

    private func showCertificate() {
        guard let trust = tab.webView.serverTrust, let window = tab.webView.window else { return }
        SFCertificatePanel.shared().beginSheet(for: window, modalDelegate: nil, didEnd: nil, contextInfo: nil,
                                               trust: trust, showGroup: false)
    }
}

extension BrowserWindowModel {
    /// File › Open File…: web pages, text, images and PDFs from this Mac.
    func openFileWithPanel() {
        let panel = NSOpenPanel()
        panel.allowedContentTypes = [.html, .svg, .plainText, .pdf, .image]
        panel.allowsMultipleSelection = false
        panel.prompt = "Open"
        let handle: (NSApplication.ModalResponse) -> Void = { [weak self] response in
            guard response == .OK, let file = panel.url, let self else { return }
            self.openFile(file)
        }
        if let host = window { panel.beginSheetModal(for: host, completionHandler: handle) } else { handle(panel.runModal()) }
    }

    /// Opens a local file in the selected tab if it is blank, otherwise in a new tab.
    func openFile(_ file: URL) {
        let tab: BrowserTab
        if let current = selectedTab, current.showsStartPage { tab = current } else {
            tab = makeTab()
            newTabFromFile(tab)
        }
        tab.openFile(file)
    }
}

/// The padlock's Connection Details: the site's certificate, and the encryption when the user asks for it.
private struct ConnectionDetailsView: View {
    let trust: SecTrust
    let url: URL
    @State private var encryption: EncryptionSummary?
    @State private var checking = false
    @State private var problem: String?

    var body: some View {
        let certificate = CertificateSummary(trust: trust)
        Divider()
        Grid(alignment: .leadingFirstTextBaseline, horizontalSpacing: 10, verticalSpacing: 4) {
            row("Encryption", encryption.map { "\($0.protocolVersion)" } ?? "Not checked")
            if let encryption { row("Cipher suite", encryption.cipherSuite) }
            if let certificate {
                row("Issued to", certificate.subject)
                row("Issued by", certificate.issuer)
                if let until = certificate.validUntil {
                    row("Valid", (certificate.validFrom.map { $0.formatted(date: .abbreviated, time: .omitted) + " to " } ?? "until ")
                        + until.formatted(date: .abbreviated, time: .omitted))
                }
                row("Public key", certificate.key)
                row("Certificates", "\(certificate.chainLength) in the chain")
            }
        }
        .font(.callout)
        .textSelection(.enabled)
        if let problem { Text(problem).font(.caption).foregroundStyle(.red) }
        if encryption == nil {
            Button(checking ? "Checking…" : "Check Encryption", action: check)
                .disabled(checking)
                .help("Opens one new connection to \(url.host() ?? "this site") without cookies to read its TLS version and cipher suite")
        }
    }

    private func row(_ name: String, _ value: String) -> some View {
        GridRow {
            Text(name).foregroundStyle(.secondary).gridColumnAlignment(.trailing)
            Text(value).fixedSize(horizontal: false, vertical: true).frame(maxWidth: .infinity, alignment: .leading)
        }
    }

    private func check() {
        checking = true
        problem = nil
        let leaf = (SecTrustCopyCertificateChain(trust) as? [SecCertificate])?.first.map { SecCertificateCopyData($0) as Data }
        let target = url
        Task {
            do { encryption = try await EncryptionSummary.check(target, acceptedLeaf: leaf) }
            catch { problem = "Couldn't check: \(error.localizedDescription)" }
            checking = false
        }
    }
}
