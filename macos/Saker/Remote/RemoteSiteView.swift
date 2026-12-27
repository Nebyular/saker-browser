import SwiftUI
import UniformTypeIdentifiers

/// An FTP, FTPS or SFTP server's folder in a tab, drawn by Saker itself: read-only, and nothing in it is shown as a web page.
struct RemoteSiteView: View {
    let page: RemotePage
    let tab: BrowserTab

    var body: some View {
        VStack(spacing: 0) {
            HStack(spacing: 4) {
                Image(systemName: "externaldrive.connected.to.line.below").foregroundStyle(.secondary)
                ForEach(Array(page.address.trail.enumerated()), id: \.offset) { index, step in
                    if index > 0 { Image(systemName: "chevron.compact.right").foregroundStyle(.tertiary) }
                    Button(step.name) { tab.openRemote(step.address) }
                        .buttonStyle(.link)
                        .lineLimit(1)
                }
                Spacer()
                if page.address.scheme == .ftp {
                    Label("Not encrypted", systemImage: "lock.open")
                        .font(.callout)
                        .foregroundStyle(.orange)
                        .help("FTP sends everything, passwords included, without encryption. Use an ftps:// or sftp:// address if the server has one.")
                }
            }
            .padding(.horizontal, 14)
            .padding(.vertical, 8)
            Divider()
            content.frame(maxWidth: .infinity, maxHeight: .infinity)
        }
        .background(.background)
    }

    @ViewBuilder private var content: some View {
        switch page.phase {
        case .loading:
            ProgressView("Connecting to \(page.address.host)…")
        case .folder(let entries):
            RemoteFolderView(entries: entries, page: page, tab: tab)
        case .file(let entry):
            RemoteNotice(symbol: "doc", title: entry.name, message: details(entry)) {
                if let parent = page.address.parent { Button("Show Folder") { tab.openRemote(parent) } }
                Button("Download") { tab.download(entry, at: page.address) }.keyboardShortcut(.defaultAction)
            }
        case .signIn(let refused):
            RemoteSignIn(page: page, refused: refused)
        case .confirmHost(let key):
            RemoteNotice(symbol: "key", title: "Is this the right server?",
                         message: "This is the first time Saker connects to \(page.address.hostAndPort). Compare its \(key.typeName) fingerprint with the one from whoever runs the server:") {
                Button("Cancel") { tab.goHome() }
                Button("It Matches, Continue") { page.confirm(key) }
            } detail: {
                Text(key.fingerprint).font(.body.monospaced()).textSelection(.enabled)
            }
        case .changedHost:
            RemoteNotice(symbol: "exclamationmark.shield", title: "This server's identity has changed",
                         message: "The key of \(page.address.hostAndPort) isn't the one you confirmed before. Someone may be intercepting the connection, or the server was set up again. Saker did not sign in. Ask whoever runs the server before going on.") {
                Button("Forget the Old Key…") { page.forgetChangedHost() }
                Button("Go Back") { tab.canGoBack ? tab.goBack() : tab.goHome() }.keyboardShortcut(.defaultAction)
            }
        case .unencrypted:
            RemoteNotice(symbol: "lock.open", title: "This connection is not encrypted",
                         message: "You chose HTTPS-only mode, and FTP has no encryption: others on the network can read files and passwords. If the server has an ftps:// or sftp:// address, use that.") {
                Button("Continue Without Encryption") { page.allowUnencrypted() }
                Button("Go Back") { tab.canGoBack ? tab.goBack() : tab.goHome() }.keyboardShortcut(.defaultAction)
            }
        case .proxyInTheWay:
            RemoteNotice(symbol: "network", title: "Connect without your proxy?",
                         message: "This Mac uses a proxy, and Saker can't use it for this kind of server. If Saker connects directly, \(page.address.host) sees this Mac's own internet address.") {
                Button("Connect Directly") { page.connectDirectly() }
                Button("Go Back") { tab.canGoBack ? tab.goBack() : tab.goHome() }.keyboardShortcut(.defaultAction)
            }
        case .failed(let message):
            RemoteNotice(symbol: "externaldrive.badge.xmark", title: "This server can't be opened", message: message) {
                Button("Try Again") { page.load() }.keyboardShortcut(.defaultAction)
            }
        }
    }

    private func details(_ entry: RemoteEntry) -> String {
        [entry.size.map { ByteCountFormatter.string(fromByteCount: $0, countStyle: .file) },
         entry.modified?.formatted(date: .abbreviated, time: .shortened)].compactMap { $0 }.joined(separator: " · ")
    }
}

private struct RemoteNotice<Actions: View, Detail: View>: View {
    let symbol: String
    let title: String
    let message: String
    @ViewBuilder let actions: Actions
    @ViewBuilder let detail: Detail

    init(symbol: String, title: String, message: String, @ViewBuilder actions: () -> Actions, @ViewBuilder detail: () -> Detail = { EmptyView() }) {
        self.symbol = symbol
        self.title = title
        self.message = message
        self.actions = actions()
        self.detail = detail()
    }

    var body: some View {
        VStack(spacing: 14) {
            Image(systemName: symbol).font(.largeTitle).foregroundStyle(.secondary)
            Text(title).font(.title2.weight(.semibold)).multilineTextAlignment(.center)
            Text(message).foregroundStyle(.secondary).multilineTextAlignment(.center).fixedSize(horizontal: false, vertical: true)
            detail
            HStack { actions }
        }
        .frame(maxWidth: 480)
        .padding(30)
    }
}

private struct RemoteSignIn: View {
    let page: RemotePage
    let refused: Bool
    @State private var user = ""
    @State private var password = ""
    @State private var key: (name: String, data: Data)?
    @State private var choosingKey = false
    @State private var problem: String?

    var body: some View {
        RemoteNotice(symbol: "person.badge.key", title: "Sign in to \(page.address.host)",
                     message: refused ? "The server refused that user name or password. Try again."
                     : page.address.scheme == .ftp ? "FTP is not encrypted: others on the network can read this password." : "The connection is encrypted. Saker doesn't save the password.") {
            if page.address.scheme == .sftp {
                Button(key == nil ? "Use a Key File…" : "Use a Password") { if key == nil { choosingKey = true } else { key = nil } }
            }
            Button("Sign In") {
                page.signIn(RemoteCredentials(user: user, password: password, privateKey: key?.data))
            }
            .keyboardShortcut(.defaultAction)
            .disabled(!RemoteAddress.isValidUser(user) || (password.isEmpty && key == nil))
        } detail: {
            Form {
                TextField("User name", text: $user)
                if let key { LabeledContent("Key file", value: key.name) }
                SecureField(key == nil ? "Password" : "Key passphrase (if any)", text: $password)
                if let problem { Text(problem).foregroundStyle(.red) }
            }
            .frame(width: 340)
        }
        .onAppear { if user.isEmpty { user = page.session.suggestedUser } }
        .fileImporter(isPresented: $choosingKey, allowedContentTypes: [.data, .item]) { result in
            guard case .success(let file) = result else { return }
            let access = file.startAccessingSecurityScopedResource()
            defer { if access { file.stopAccessingSecurityScopedResource() } }
            guard let data = try? Data(contentsOf: file), data.count < 65_536, String(decoding: data.prefix(200), as: UTF8.self).contains("PRIVATE KEY") else {
                problem = "That isn't a private key file."
                return
            }
            problem = nil
            key = (file.lastPathComponent, data)
        }
    }
}

struct RemoteFolderView: View {
    let entries: [RemoteEntry]
    let page: RemotePage
    let tab: BrowserTab
    @State private var query = ""
    @State private var selection = Set<RemoteEntry.ID>()
    @State private var order = [KeyPathComparator(\RemoteEntry.name, comparator: .localizedStandard)]

    /// The entries to list, worked out away from the main thread: a server can send very many.
    @State private var shown: [RemoteEntry] = []
    @State private var isSorting = true

    private struct Request: Equatable {
        let entries: [RemoteEntry], query: String, order: [KeyPathComparator<RemoteEntry>]
    }

    @concurrent nonisolated static func arrange(_ entries: [RemoteEntry], query: String, order: [KeyPathComparator<RemoteEntry>]) async -> [RemoteEntry] {
        let matching = entries.filter { query.isEmpty || $0.name.localizedCaseInsensitiveContains(query) }.sorted(using: order)
        // Folders first, as on Windows and most servers' own pages.
        return matching.filter { $0.kind == .folder } + matching.filter { $0.kind != .folder }
    }

    var body: some View {
        VStack(spacing: 0) {
            Table(shown, selection: $selection, sortOrder: $order) {
                TableColumn("Name", value: \.name, comparator: .localizedStandard) { entry in
                    HStack(spacing: 6) {
                        Image(nsImage: icon(entry)).resizable().frame(width: 16, height: 16)
                        Text(entry.name).lineLimit(1).truncationMode(.middle)
                    }
                    .help(entry.name)
                }
                TableColumn("Size", value: \.sortSize) { entry in
                    Text(entry.size.map { ByteCountFormatter.string(fromByteCount: $0, countStyle: .file) } ?? "—").foregroundStyle(.secondary).monospacedDigit()
                }
                .width(min: 70, ideal: 90, max: 140)
                TableColumn("Changed", value: \.sortDate) { entry in
                    Text(entry.modified?.formatted(date: .abbreviated, time: .shortened) ?? "—").foregroundStyle(.secondary)
                }
                .width(min: 130, ideal: 160, max: 220)
            }
            .contextMenu(forSelectionType: RemoteEntry.ID.self) { ids in
                let chosen = entries.filter { ids.contains($0.id) }
                if chosen.count == 1, chosen[0].kind != .file { Button("Open") { open(chosen) } }
                if chosen.contains(where: { $0.kind == .file }) { Button("Download") { download(chosen) } }
                if chosen.count == 1 {
                    Button("Copy Address") {
                        NSPasteboard.general.clearContents()
                        NSPasteboard.general.setString(page.address.child(chosen[0]).url.absoluteString, forType: .string)
                    }
                }
            } primaryAction: { ids in open(entries.filter { ids.contains($0.id) }) }
            .overlay {
                if shown.isEmpty, isSorting { ProgressView() } else if shown.isEmpty { Text(entries.isEmpty ? "This folder is empty." : "No matching names.").foregroundStyle(.secondary) }
            }
            Divider()
            HStack {
                TextField("Search this folder", text: $query).textFieldStyle(.roundedBorder).frame(width: 220)
                Text(shown.count == entries.count ? "\(entries.count) item\(entries.count == 1 ? "" : "s")" : "\(shown.count) of \(entries.count) items")
                    .font(.callout).foregroundStyle(.secondary)
                Spacer()
                Button("Download") { download(entries.filter { selection.contains($0.id) }) }
                    .disabled(selection.isEmpty || !entries.contains { selection.contains($0.id) && $0.kind == .file })
            }
            .padding(10)
        }
        .task(id: Request(entries: entries, query: query, order: order)) {
            isSorting = true
            let arranged = await Self.arrange(entries, query: query, order: order)
            guard !Task.isCancelled else { return }
            shown = arranged
            isSorting = false
        }
    }

    /// Double-click: a folder opens, a file downloads.
    private func open(_ chosen: [RemoteEntry]) {
        if chosen.count == 1, chosen[0].kind != .file { tab.openRemote(page.address.child(chosen[0])) } else { download(chosen) }
    }

    private func download(_ chosen: [RemoteEntry]) {
        for entry in chosen where entry.kind == .file { tab.download(entry, at: page.address.child(entry)) }
    }

    private func icon(_ entry: RemoteEntry) -> NSImage {
        switch entry.kind {
        case .folder: NSWorkspace.shared.icon(for: .folder)
        case .link: NSWorkspace.shared.icon(for: .symbolicLink)
        case .file: NSWorkspace.shared.icon(for: UTType(filenameExtension: (entry.name as NSString).pathExtension) ?? .data)
        }
    }
}

extension RemoteEntry {
    var sortSize: Int64 { size ?? -1 }
    var sortDate: Date { modified ?? .distantPast }
}
