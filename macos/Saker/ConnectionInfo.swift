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
        guard let url = tab.url, let scheme = url.scheme?.lowercased() else { return nil }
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
                .help(state.title)
                .popover(isPresented: Binding(get: { model.showsConnectionInfo }, set: { model.showsConnectionInfo = $0 }), arrowEdge: .bottom) {
                    VStack(alignment: .leading, spacing: 8) {
                        Label(state.title, systemImage: state.symbol).font(.headline)
                        Text(state.detail).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
                        if tab.webView.serverTrust != nil {
                            Button("Show Certificate") {
                                showing = false
                                showCertificate()
                            }
                        }
                    }
                    .padding(14)
                    .frame(width: 300, alignment: .leading)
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
        panel.allowedContentTypes = [.html, .svg, .plainText, .pdf, .image, .webArchive]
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
