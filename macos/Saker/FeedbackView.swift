import AppKit
import SwiftUI
import UniformTypeIdentifiers

/// Help › Send Feedback…: a report for Saker's developers. Saker sends nothing itself: the report opens as a
/// pre-filled GitHub issue in a tab, where the user reads it and submits it, or is saved as files to attach anywhere.
/// Only what the user writes, Saker's version, the macOS version and the Mac's architecture go in, and a picture of
/// the page only if they ask for one; no addresses or browsing data.
struct FeedbackView: View {
    enum Kind: String, CaseIterable, Identifiable {
        case bug = "Bug report", feature = "Feature request"
        var id: String { rawValue }
    }

    @State private var kind = Kind.bug
    @State private var title = ""
    @State private var details = ""
    @State private var picture: NSImage?
    /// The private window the picture is of; the picture goes when it closes.
    @State private var privateSource: ObjectIdentifier?
    @State private var message = ""
    @Environment(\.dismiss) private var dismiss

    static var systemInfo: String {
        let os = ProcessInfo.processInfo.operatingSystemVersion
        var machine = utsname()
        uname(&machine)
        let architecture = withUnsafeBytes(of: machine.machine) { String(decoding: $0.prefix { $0 != 0 }, as: UTF8.self) }
        var size = 0
        sysctlbyname("kern.osversion", nil, &size, nil, 0)
        var osBuild = [CChar](repeating: 0, count: max(size, 1))
        sysctlbyname("kern.osversion", &osBuild, &size, nil, 0)
        let osBuildText = String(decoding: osBuild.prefix { $0 != 0 }.map { UInt8(bitPattern: $0) }, as: UTF8.self)
        // "Saker 0.1.0 (WebKit 625.2.8), build 1, WebKit 22625.2.8.11.9, macOS 27.2.1 (26B131), arm64"
        return "Saker \(SakerVersion.display), build \(SakerVersion.build), WebKit \(SakerVersion.webKitBuild), "
            + "macOS \(os.majorVersion).\(os.minorVersion).\(os.patchVersion)\(osBuildText.isEmpty ? "" : " (\(osBuildText))"), \(architecture)"
    }

    private var ready: Bool {
        !title.trimmingCharacters(in: .whitespaces).isEmpty && !details.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            Picker("Type", selection: $kind) {
                ForEach(Kind.allCases) { Text($0.rawValue).tag($0) }
            }
            .pickerStyle(.segmented)
            TextField("Title", text: $title, prompt: Text("A short summary"))
            Text("Description").font(.subheadline)
            TextEditor(text: $details)
                .font(.body)
                .frame(minHeight: 120)
                .border(Color.secondary.opacity(0.3))
                .accessibilityLabel("Description")
            HStack {
                Button(picture == nil ? "Add Picture of Current Page" : "Take Picture Again", action: takePicture)
                if picture != nil { Button("Remove Picture") { removePicture() } }
            }
            if let picture {
                Image(nsImage: picture).resizable().scaledToFit().frame(maxHeight: 140)
                    .accessibilityLabel("Picture of the current page")
                Text("Check the picture for anything private before sharing it.").font(.caption).foregroundStyle(.secondary)
            }
            Text("Included: what you write, \(Self.systemInfo)\(picture == nil ? "" : ", and the picture"). No page addresses or browsing data. Saker sends nothing itself: Open as GitHub Issue shows the report on GitHub for you to submit, and Save Report saves it as files.")
                .font(.caption).foregroundStyle(.secondary)
                .fixedSize(horizontal: false, vertical: true)
            if !message.isEmpty { Text(message).font(.caption) }
            HStack {
                Spacer()
                Button("Cancel") { dismiss() }.keyboardShortcut(.cancelAction)
                Button("Save Report…", action: save).disabled(!ready)
                Button("Open as GitHub Issue", action: openIssue).keyboardShortcut(.defaultAction).disabled(!ready)
            }
        }
        .padding(20)
        .frame(width: 520)
        // macOS keeps this window's contents after it closes.
        .onAppear(perform: reset)
        .onDisappear(perform: reset)
        .onReceive(NotificationCenter.default.publisher(for: NSWindow.willCloseNotification)) { _ in
            // The browser window's own handling of this may come after.
            Task { @MainActor in
                if let privateSource, !BrowserWindowModel.orderedOpenWindows().contains(where: { ObjectIdentifier($0) == privateSource }) { removePicture() }
            }
        }
    }

    private func removePicture() {
        picture = nil
        privateSource = nil
    }

    private func reset() {
        kind = .bug
        title = ""
        details = ""
        message = ""
        removePicture()
    }

    private var report: String {
        """
        **Type:** \(kind.rawValue)

        \(details.trimmingCharacters(in: .whitespacesAndNewlines))

        ---
        \(Self.systemInfo)
        """
    }

    private func takePicture() {
        guard let window = BrowserWindowModel.lastActive, let webView = window.selectedTab?.webView else {
            message = "Open a page in a Saker window first."
            return
        }
        webView.takeSnapshot(with: nil) { image, _ in
            MainActor.assumeIsolated {
                picture = image
                privateSource = window.isPrivate ? ObjectIdentifier(window) : nil
                message = image == nil ? "The picture could not be taken." : ""
            }
        }
    }

    /// GitHub's new-issue page with the report filled in; the user submits it there. Saker posts nothing.
    private func openIssue() {
        var body = String(report.prefix(6000))
        if picture != nil { body += "\n\n(A picture was taken; attach it from Save Report…)" }
        var parts = URLComponents(string: "https://github.com/\(UpdateProtocol.repository)/issues/new")!
        parts.queryItems = [URLQueryItem(name: "title", value: "[macOS] " + title.trimmingCharacters(in: .whitespaces)),
                            URLQueryItem(name: "body", value: body)]
        guard let url = parts.url else { return }
        BrowserWindowModel.handleOpen([url])
        dismiss()
    }

    /// Saves the report as Markdown, with the picture beside it as PNG.
    private func save() {
        let panel = NSSavePanel()
        panel.nameFieldStringValue = "Saker feedback.md"
        panel.allowedContentTypes = [UTType(filenameExtension: "md") ?? .plainText]
        guard panel.runModal() == .OK, let file = panel.url else { return }
        do {
            try ("# " + title.trimmingCharacters(in: .whitespaces) + "\n\n" + report + "\n").write(to: file, atomically: true, encoding: .utf8)
            if let picture, let tiff = picture.tiffRepresentation, let png = NSBitmapImageRep(data: tiff)?.representation(using: .png, properties: [:]) {
                try png.write(to: file.deletingPathExtension().appendingPathExtension("png"))
            }
            message = "Saved “\(file.lastPathComponent)”\(picture == nil ? "" : " and its picture")."
        } catch {
            message = "The report could not be saved: \(error.localizedDescription)"
        }
    }
}
