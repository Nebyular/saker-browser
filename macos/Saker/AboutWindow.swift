import AppKit
import SwiftUI

/// The About window, from the Saker menu and the browser menu.
@MainActor
enum AboutSaker {
    private static var window: NSWindow?

    static func show() {
        if window == nil {
            let made = NSWindow(contentViewController: NSHostingController(rootView: AboutView()))
            made.title = "About Saker"
            made.styleMask = [.titled, .closable]
            made.isReleasedWhenClosed = false
            made.center()
            window = made
        }
        window?.makeKeyAndOrderFront(nil)
    }
}

private struct AboutView: View {
    @State private var showsLicences = false

    var body: some View {
        VStack(spacing: 10) {
            // The detailed falcon artwork rather than the app icon.
            Image(nsImage: NSImage(named: "saker-about") ?? NSApp.applicationIconImage)
                .resizable().scaledToFit().frame(width: 128, height: 128)
                .accessibilityHidden(true)
            Text("Saker").font(.title.weight(.semibold))
            Text("Version \(SakerVersion.name)" + (SakerVersion.detail.isEmpty ? "" : " (\(SakerVersion.detail))"))
                .font(.callout).foregroundStyle(.secondary).textSelection(.enabled)
            Text("Licensed under the GNU General Public License, version 3.").font(.callout)
                .fixedSize(horizontal: false, vertical: true)
            Button("Licences…") { showsLicences = true }
        }
        .multilineTextAlignment(.center)
        .padding(24)
        .frame(width: 380)
        .sheet(isPresented: $showsLicences) { LicencesView() }
    }
}

/// Software Saker for macOS uses, with each project's licence.
struct SoftwareLicence: Identifiable {
    var name: String, purpose: String, licence: String, link: String
    var id: String { name }

    static let all = [
        SoftwareLicence(name: "Saker", purpose: "This browser", licence: "GNU General Public License, version 3",
                        link: "https://github.com/Nebyular/saker-browser"),
        SoftwareLicence(name: "WebKit", purpose: "Web engine, part of macOS", licence: "LGPL 2.1 and BSD 2-Clause", link: "https://webkit.org"),
        SoftwareLicence(name: "Argon2", purpose: "Passphrase protection in Saker Sync, included in Saker", licence: "CC0 1.0 or Apache 2.0",
                        link: "https://github.com/P-H-C/phc-winner-argon2"),
        SoftwareLicence(name: "curl", purpose: "FTP connections, part of macOS", licence: "curl licence", link: "https://curl.se"),
        SoftwareLicence(name: "OpenSSH", purpose: "SFTP connections, part of macOS", licence: "BSD-style licences", link: "https://www.openssh.com"),
    ]
}

private struct LicencesView: View {
    @Environment(\.dismiss) private var dismiss

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            Text("Licences").font(.title2.weight(.semibold))
            Text("Saker uses the software below. Each project keeps its own licence.").foregroundStyle(.secondary)
            List(SoftwareLicence.all) { item in
                VStack(alignment: .leading, spacing: 2) {
                    Text(item.name).font(.headline)
                    Text(item.purpose).font(.callout).foregroundStyle(.secondary)
                    Text(item.licence).font(.callout)
                    if let url = URL(string: item.link) { Link(item.link, destination: url).font(.callout) }
                }
                .padding(.vertical, 3)
                .accessibilityElement(children: .combine)
            }
            .frame(height: 300)
            HStack {
                Spacer()
                Button("Done") { dismiss() }.keyboardShortcut(.defaultAction)
            }
        }
        .padding(20)
        .frame(width: 460)
        // In Saker itself, not in the default browser.
        .environment(\.openURL, OpenURLAction { url in
            BrowserWindowModel.handleOpen([url])
            return .handled
        })
    }
}
