import AppKit
import SwiftUI

/// A page that could not be shown, drawn by Saker over the tab (as Safari and Chrome do), never as web content, so
/// no website can imitate or script it.
struct ErrorPageView: View {
    let tab: BrowserTab
    let failure: BrowserTab.PageFailure
    @State private var showsDetails = false

    private var symbol: String {
        switch failure.kind {
        case .offline: "wifi.slash"
        case .certificate, .secureConnection: "exclamationmark.lock.fill"
        case .insecureFallback: "lock.open.fill"
        case .rendererEnded: "exclamationmark.triangle.fill"
        default: "exclamationmark.magnifyingglass"
        }
    }

    private var isWarning: Bool { [.certificate, .secureConnection, .insecureFallback].contains(failure.kind) }

    var body: some View {
        ScrollView {
            VStack(alignment: .leading, spacing: 14) {
                Image(systemName: symbol)
                    .font(.system(size: 44))
                    .foregroundStyle(isWarning ? .red : .secondary)
                    .accessibilityHidden(true)
                Text(failure.title).font(.largeTitle.weight(.semibold))
                Text(failure.message).font(.title3).foregroundStyle(.secondary)
                    .fixedSize(horizontal: false, vertical: true)
                if let address = failure.url?.absoluteString {
                    Text(BrowserTab.withoutUserInfo(URL(string: address) ?? URL(fileURLWithPath: "/")))
                        .font(.callout.monospaced()).foregroundStyle(.tertiary).lineLimit(2).textSelection(.enabled)
                }
                HStack(spacing: 10) {
                    primaryButton
                    if !failure.detail.isEmpty {
                        Button(showsDetails ? "Hide Details" : "Show Details") { showsDetails.toggle() }
                    }
                }
                .padding(.top, 6)
                if showsDetails { details }
            }
            .frame(maxWidth: 560, alignment: .leading)
            .padding(48)
            .frame(maxWidth: .infinity)
        }
        .background(.background)
        .accessibilityElement(children: .contain)
    }

    @ViewBuilder
    private var primaryButton: some View {
        switch failure.kind {
        case .certificate:
            if tab.url != nil, tab.url != failure.url {
                Button("Go Back") { tab.goBackFromFailure() }.keyboardShortcut(.defaultAction)
            } else {
                Button("Close Tab") { tab.window?.requestClose(tab) }.keyboardShortcut(.defaultAction)
            }
        case .unsupported:
            EmptyView()
        case _ where failure.continuesInsecurely:
            // Return tries the secure address again; the insecure page takes a deliberate click.
            Button("Try Again") { tab.reload() }.keyboardShortcut(.defaultAction)
            Button(failure.action) { tab.continueInsecurely() }
                .help("Open this site over HTTP until Saker quits")
        default:
            Button(failure.action) { tab.reload() }
                .keyboardShortcut(.defaultAction)
                .help(failure.action)
        }
    }

    private var details: some View {
        VStack(alignment: .leading, spacing: 10) {
            Text(failure.detail).font(.callout.monospaced()).foregroundStyle(.secondary).textSelection(.enabled)
                .fixedSize(horizontal: false, vertical: true)
            if failure.certificate != nil {
                Text("Someone may be trying to read or change what you send to this site. Continue only if you know why the certificate isn't trusted, such as a device on your own network.")
                    .font(.callout).fixedSize(horizontal: false, vertical: true)
                Button("Visit This Website…", action: confirmVisit)
            }
        }
        .padding(12)
        .frame(maxWidth: .infinity, alignment: .leading)
        .background(.quaternary.opacity(0.5), in: RoundedRectangle(cornerRadius: 8))
    }

    private func confirmVisit() {
        let host = failure.certificate?.host ?? "this site"
        let alert = NSAlert()
        alert.alertStyle = .critical
        alert.messageText = "Visit \(host) without a trusted connection?"
        alert.informativeText = "Saker will accept this certificate for \(host) until you quit Saker. Passwords, payment details and anything else you send could be read or changed by others."
        alert.addButton(withTitle: "Cancel")
        alert.addButton(withTitle: "Visit Website")
        Task {
            let response: NSApplication.ModalResponse
            if let host = tab.webView.window { response = await alert.beginSheetModal(for: host) } else { response = alert.runModal() }
            if response == .alertSecondButtonReturn { tab.trustCertificateAndContinue(from: failure) }
        }
    }
}
