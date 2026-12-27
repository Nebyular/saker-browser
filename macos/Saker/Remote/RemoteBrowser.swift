import AppKit
import Observation

/// A tab's connection to one FTP, FTPS or SFTP server. Sign-in details stay in memory, for this tab only.
@MainActor
final class RemoteSession {
    let server: RemoteAddress
    var credentials: RemoteCredentials?
    /// The user agreed to connect without encryption in HTTPS-only mode.
    var allowsUnencrypted = false
    /// The user agreed to connect directly although this Mac uses a proxy.
    var allowsDirect = false
    private let trust: SSHTrust
    private var sftp: SFTPClient?

    init(server: RemoteAddress, isPrivate: Bool) {
        self.server = server
        trust = isPrivate ? SSHTrust(file: nil) : .shared
    }

    /// The user to suggest when signing in.
    var suggestedUser: String { credentials?.user ?? server.user ?? "" }

    func trustHost(_ key: SSHHostKey) { trust.trust(key, for: server) }
    func forgetHost() { trust.forget(server) }

    enum Contents { case folder([RemoteEntry], RemoteAddress), file(RemoteEntry, RemoteAddress) }

    /// Reads what is at an address: a folder's listing, or a file's details.
    func open(_ address: RemoteAddress) async throws -> Contents {
        let proxy = try RemoteProxy.route(to: server, allowsDirect: allowsDirect)
        if server.scheme != .sftp {
            // A user name in the address means a sign-in; without one, FTP servers are tried anonymously.
            if server.user != nil, credentials == nil { throw RemoteError.signInNeeded(refused: false) }
            let client = FTPClient(address: server, credentials: credentials, proxy: proxy)
            if !address.isFolderPath, let info = try await client.info(address.path),
               let entry = RemoteEntry(rawName: Self.lastName(address), kind: .file, size: info.size, modified: info.modified) { return .file(entry, address) }
            let folder = address.isFolderPath ? address : address.with(path: address.path + "/")
            return .folder(try await client.list(folder.path), folder)
        }
        let client = try await connection()
        do {
            guard !address.path.isEmpty else {
                let home = RemoteAddress.encodePath(try await client.home())
                let folder = address.with(path: home.hasSuffix("/") ? home : home + "/")
                return .folder(try await client.list(RemoteAddress.bytes(of: folder.path)), folder)
            }
            let info = try await client.info(RemoteAddress.bytes(of: address.path))
            if info.kind != .folder, let entry = RemoteEntry(rawName: Self.lastName(address), kind: .file, size: info.size, modified: info.modified) {
                return .file(entry, address)
            }
            let folder = address.isFolderPath ? address : address.with(path: address.path + "/")
            return .folder(try await client.list(RemoteAddress.bytes(of: folder.path)), folder)
        } catch {
            if !client.isOpen { sftp = nil }
            throw error
        }
    }

    private static func lastName(_ address: RemoteAddress) -> [UInt8] {
        address.path.split(separator: "/").last.map { RemoteAddress.bytes(of: String($0)) } ?? []
    }

    private func connection() async throws -> SFTPClient {
        if let sftp, sftp.isOpen { return sftp }
        let client = try await connect()
        sftp = client
        return client
    }

    private func connect() async throws -> SFTPClient {
        // The server's identity is confirmed before a password is typed, let alone sent.
        guard let known = trust.line(for: server) else { throw RemoteError.unknownHost(try await SFTPClient.hostKey(of: server)) }
        guard let credentials else { throw RemoteError.signInNeeded(refused: false) }
        return try await SFTPClient.connect(to: server, credentials: credentials, knownHost: known)
    }

    /// Adds a file to Downloads, on a connection of its own so browsing goes on meanwhile.
    func download(_ entry: RemoteEntry, at address: RemoteAddress, window: BrowserWindowModel?) {
        let credentials = credentials, server = server, allowsDirect = allowsDirect, expected = (size: entry.size, modified: entry.modified)
        let known = trust.line(for: server)
        DownloadManager.shared.startRemote(address.url, filename: entry.name, size: entry.size, window: window) { destination, offset, progress in
            let proxy = try RemoteProxy.route(to: server, allowsDirect: allowsDirect)
            if server.scheme != .sftp {
                try await FTPClient(address: server, credentials: credentials, proxy: proxy)
                    .download(address.path, to: destination, offset: offset, expected: expected, progress: progress)
                return
            }
            guard let credentials, let known else { throw RemoteError.signInNeeded(refused: false) }
            let client = try await SFTPClient.connect(to: server, credentials: credentials, knownHost: known)
            defer { client.close() }
            let path = RemoteAddress.bytes(of: address.path), now = try await client.info(path)
            // Go on only if the file is still the one it began with.
            let same = offset > 0 && now.size == expected.size && now.modified == expected.modified && (now.size ?? 0) >= offset
            if same, now.size == offset { return }
            let handle = try destination.open(from: same ? offset : 0)
            defer { try? handle.close() }
            try await client.download(path, to: handle, offset: same ? offset : 0, size: now.size, progress: progress)
        }
    }

    func close() {
        sftp?.close()
        sftp = nil
    }
}

/// One folder (or file) of a server on screen in a tab. Each is a step in the tab's Back and Forward list.
@MainActor @Observable
final class RemotePage {
    enum Phase: Equatable {
        case loading
        case folder([RemoteEntry])
        case file(RemoteEntry)
        case signIn(refused: Bool)
        case confirmHost(SSHHostKey)
        case changedHost
        /// HTTPS-only mode, and plain FTP has no encryption.
        case unencrypted
        /// This Mac uses a proxy that Saker can't use for this server.
        case proxyInTheWay
        case failed(String)
    }

    private(set) var address: RemoteAddress
    private(set) var phase = Phase.loading
    @ObservationIgnored let session: RemoteSession
    @ObservationIgnored private var task: Task<Void, Never>?
    /// The address became known in full (the server's starting folder).
    @ObservationIgnored var addressChanged: (() -> Void)?

    init(address: RemoteAddress, session: RemoteSession) {
        self.address = address
        self.session = session
    }

    /// The server answered and passed its identity check, so the padlock may say so.
    var isConnected: Bool {
        switch phase {
        case .folder, .file: true
        default: false
        }
    }

    var title: String { address.path.isEmpty || address.path == "/" ? address.host : address.name }

    func load() {
        task?.cancel()
        if address.scheme == .ftp, ProfileStore.shared.settings.httpsOnly, !session.allowsUnencrypted {
            phase = .unencrypted
            return
        }
        phase = .loading
        task = Task {
            do {
                let contents = try await session.open(address)
                try Task.checkCancellation()
                switch contents {
                case .folder(let entries, let actual):
                    address = actual
                    phase = .folder(entries)
                case .file(let entry, let actual):
                    address = actual
                    phase = .file(entry)
                }
                addressChanged?()
            } catch {
                guard !Task.isCancelled else { return }
                switch error as? RemoteError {
                case .signInNeeded(let refused): phase = .signIn(refused: refused)
                case .unknownHost(let key): phase = .confirmHost(key)
                case .changedHost: phase = .changedHost
                case .proxyInTheWay: phase = .proxyInTheWay
                default: phase = .failed(error.localizedDescription)
                }
            }
        }
    }

    func stop() {
        guard phase == .loading else { return }
        task?.cancel()
        phase = .failed("Stopped.")
    }

    func signIn(_ credentials: RemoteCredentials) {
        session.close()
        session.credentials = credentials
        load()
    }

    func confirm(_ key: SSHHostKey) {
        session.trustHost(key)
        load()
    }

    func forgetChangedHost() {
        session.forgetHost()
        load()
    }

    func connectDirectly() {
        session.allowsDirect = true
        load()
    }

    func allowUnencrypted() {
        session.allowsUnencrypted = true
        load()
    }
}
