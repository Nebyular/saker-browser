import Foundation
import Synchronization

/// An SFTP connection: macOS's own `ssh` runs as a child inside Saker's sandbox and carries the encrypted connection,
/// and Saker speaks the SFTP protocol (version 3) with the server through it. ssh reads no settings, keys or agents of
/// the user's, accepts only the host key the user confirmed, and can forward or run nothing.
final class SFTPClient: @unchecked Sendable {
    // Used only on `queue`, apart from `process`, which `close` may end from anywhere.
    private let queue = DispatchQueue(label: "Saker.SFTP", qos: .userInitiated)
    private let process = Process()
    private let input: Int32
    private let output: Int32
    private var nextID: UInt32 = 1
    private let problems: Problems
    private let files: [URL]
    private let closed = Mutex(false)

    private static let ssh = URL(fileURLWithPath: "/usr/bin/ssh")
    private static let keyscan = URL(fileURLWithPath: "/usr/bin/ssh-keyscan")
    static let packetLimit = 1 << 20
    static let entryLimit = 100_000

    /// What ssh writes about a failure.
    private final class Problems: Sendable {
        private let text = Mutex("")
        private let ended = DispatchSemaphore(value: 0)
        func read(from handle: FileHandle) {
            DispatchQueue.global().async {
                while case let data = handle.availableData, !data.isEmpty {
                    self.text.withLock { if $0.utf8.count < 16_384 { $0 += String(decoding: data, as: UTF8.self) } }
                }
                self.ended.signal()
            }
        }
        func wait() -> String {
            if ended.wait(timeout: .now() + 2) == .success { ended.signal() }
            return text.withLock { $0 }
        }
    }

    // MARK: Connecting

    /// Asks a server for its host keys, without signing in.
    static func hostKey(of address: RemoteAddress) async throws -> SSHHostKey {
        let output = await withCheckedContinuation { continuation in
            DispatchQueue.global(qos: .userInitiated).async {
                let process = Process(), pipe = Pipe()
                process.executableURL = keyscan
                process.arguments = ["-T", "10", "-p", String(address.port ?? 22), "-t", "ed25519,ecdsa,rsa", address.host]
                process.environment = [:]
                process.standardOutput = pipe
                process.standardError = FileHandle.nullDevice
                process.standardInput = FileHandle.nullDevice
                guard (try? process.run()) != nil else { continuation.resume(returning: ""); return }
                let data = pipe.fileHandleForReading.readDataToEndOfFile()
                process.waitUntilExit()
                continuation.resume(returning: String(decoding: data.prefix(65_536), as: UTF8.self))
            }
        }
        guard let key = SSHHostKey.best(inScan: output) else { throw RemoteError.failed("\(address.host) didn't answer as an SFTP server.") }
        return key
    }

    /// Signs in. `knownHost` is the server's confirmed known_hosts line.
    static func connect(to address: RemoteAddress, credentials: RemoteCredentials, knownHost: String) async throws -> SFTPClient {
        let client = try SFTPClient(address: address, credentials: credentials, knownHost: knownHost)
        // ssh limits only the connection itself; signing in must end too.
        let timeout = Task {
            try await Task.sleep(for: .seconds(45))
            client.close()
        }
        defer {
            timeout.cancel()
            client.removeFiles()
        }
        do {
            try await client.run { try client.start() }
        } catch {
            client.close()
            throw error is CancellationError ? error : client.explain(address)
        }
        return client
    }

    private init(address: RemoteAddress, credentials: RemoteCredentials, knownHost: String) throws {
        guard let askpass = Bundle.main.url(forResource: "saker-askpass", withExtension: "sh") else {
            throw RemoteError.failed("Part of Saker is missing. Install Saker again.")
        }
        // Everything ssh needs goes in one private folder, deleted as soon as it has signed in.
        let folder = FileManager.default.temporaryDirectory.appendingPathComponent("sftp-\(UUID().uuidString)", isDirectory: true)
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true, attributes: [.posixPermissions: 0o700])
        files = [folder]
        let known = folder.appendingPathComponent("known_hosts"), pipe = folder.appendingPathComponent("answer"), key = folder.appendingPathComponent("key")
        func quoted(_ url: URL) -> String { "\"\(url.path.replacingOccurrences(of: "%", with: "%%"))\"" }
        try Data((knownHost + "\n").utf8).write(to: known)

        var options = ["UserKnownHostsFile=\(quoted(known))", "GlobalKnownHostsFile=/dev/null", "StrictHostKeyChecking=yes", "UpdateHostKeys=no",
                       "CheckHostIP=no", "VerifyHostKeyDNS=no", "NumberOfPasswordPrompts=1", "ConnectTimeout=15", "IdentityAgent=none",
                       "IdentitiesOnly=yes", "ControlMaster=no", "ControlPath=none", "ClearAllForwardings=yes", "PermitLocalCommand=no",
                       "ProxyCommand=none", "EscapeChar=none", "ServerAliveInterval=20", "ServerAliveCountMax=3", "LogLevel=ERROR"]
        if let privateKey = credentials.privateKey {
            guard FileManager.default.createFile(atPath: key.path, contents: privateKey, attributes: [.posixPermissions: 0o600]) else {
                throw RemoteError.failed("The key could not be read.")
            }
            options += ["IdentityFile=\(quoted(key))", "PreferredAuthentications=publickey"]
        } else {
            options += ["IdentityFile=none", "PubkeyAuthentication=no", "PreferredAuthentications=password,keyboard-interactive"]
        }
        // The password waits in a pipe only this user can open. It is there once for each kind of sign-in ssh may try.
        guard mkfifo(pipe.path, 0o600) == 0, case let answer = Darwin.open(pipe.path, O_RDWR | O_NONBLOCK), answer >= 0 else {
            throw RemoteError.failed("Saker could not start the connection.")
        }
        let line = Array((credentials.password + "\n").utf8)
        for _ in 0..<2 { _ = line.withUnsafeBytes { Darwin.write(answer, $0.baseAddress, $0.count) } }

        let toServer = Pipe(), fromServer = Pipe(), errors = Pipe()
        process.executableURL = Self.ssh
        process.arguments = ["-F", "none", "-T", "-x", "-a", "-p", String(address.port ?? 22), "-l", credentials.user]
            + options.flatMap { ["-o", $0] } + ["-s", "--", address.host, "sftp"]
        process.environment = ["PATH": "/usr/bin:/bin", "HOME": NSHomeDirectory(), "SSH_ASKPASS": askpass.path,
                               "SSH_ASKPASS_REQUIRE": "force", "SAKER_ASKPASS_PIPE": pipe.path]
        process.standardInput = toServer
        process.standardOutput = fromServer
        process.standardError = errors
        problems = Problems()
        // Own copies, so they last as long as this object whatever the pipes do.
        input = dup(toServer.fileHandleForWriting.fileDescriptor)
        output = dup(fromServer.fileHandleForReading.fileDescriptor)
        _ = fcntl(input, F_SETFD, FD_CLOEXEC)
        _ = fcntl(output, F_SETFD, FD_CLOEXEC)
        // Writing after ssh has ended is an error to handle, not a signal that ends Saker.
        _ = fcntl(input, F_SETNOSIGPIPE, 1)
        answerPipe = answer
        do { try process.run() } catch {
            removeFiles()
            throw RemoteError.failed("Saker could not start the connection.")
        }
        problems.read(from: errors.fileHandleForReading)
        try? toServer.fileHandleForWriting.close()
        try? fromServer.fileHandleForReading.close()
    }

    private var answerPipe: Int32 = -1

    /// Deletes the pipe, the key and the known host once ssh has read them.
    private func removeFiles() {
        if answerPipe >= 0 { Darwin.close(answerPipe); answerPipe = -1 }
        files.forEach { try? FileManager.default.removeItem(at: $0) }
    }

    /// Ends ssh; anything waiting for the server then fails.
    func close() {
        let first = closed.withLock { closed in defer { closed = true }; return !closed }
        if first, process.isRunning { process.terminate() }
    }

    deinit {
        if process.isRunning { process.terminate() }
        Darwin.close(input)
        Darwin.close(output)
    }

    var isOpen: Bool { !closed.withLock { $0 } && process.isRunning }

    /// Why ssh ended, from what it wrote.
    private func explain(_ address: RemoteAddress) -> RemoteError {
        Self.explain(problems.wait(), host: address.host)
    }

    static func explain(_ text: String, host: String) -> RemoteError {
        if text.contains("REMOTE HOST IDENTIFICATION HAS CHANGED") || text.contains("Host key verification failed")
            || text.contains("host key is known for") { return .changedHost }
        if text.contains("Permission denied") || text.contains("Too many authentication failures") { return .signInNeeded(refused: true) }
        if text.contains("Could not resolve hostname") { return .failed("The server \(host) could not be found.") }
        if text.contains("Connection refused") { return .failed("\(host) didn't accept the connection.") }
        if text.contains("timed out") { return .failed("\(host) took too long to answer.") }
        if text.contains("invalid format") || text.contains("error in libcrypto") || text.contains("incorrect passphrase") {
            return .failed("The key could not be used. Check the file and its passphrase.")
        }
        if text.contains("subsystem request failed") { return .failed("\(host) doesn't offer SFTP.") }
        return .failed("\(host) closed the connection.")
    }

    // MARK: Requests

    /// Runs `body` on the connection's queue; cancelling the task closes the connection.
    private func run<Value: Sendable>(_ body: @escaping @Sendable () throws -> Value) async throws -> Value {
        try await withTaskCancellationHandler {
            try await withCheckedThrowingContinuation { continuation in
                queue.async { continuation.resume(with: Result { try body() }) }
            }
        } onCancel: { self.close() }
    }

    /// The folder the server starts in.
    func home() async throws -> [UInt8] {
        try await run { [self] in
            let id = try send(16) { $0.string([0x2E]) }
            var answer = try reply(to: id, type: 104)
            guard try answer.int() >= 1 else { throw Self.damaged }
            return try Self.startFolder(try answer.string())
        }
    }

    /// Only a whole path will do: the address bar shows it right after the server's name.
    static func startFolder(_ path: [UInt8]) throws -> [UInt8] {
        guard path.first == UInt8(ascii: "/") else { throw damaged }
        return path
    }

    func info(_ path: [UInt8]) async throws -> SFTPAttributes {
        try await run { [self] in
            let id = try send(17) { $0.string(path) }
            var answer = try reply(to: id, type: 105)
            return try SFTPAttributes(&answer)
        }
    }

    func list(_ path: [UInt8]) async throws -> [RemoteEntry] {
        try await run { [self] in
            let handle = try open(11) { $0.string(path) }
            defer { closeHandle(handle) }
            var listing = SFTPListing()
            while !listing.isFull {
                let id = try send(12) { $0.string(handle) }
                guard var answer = try reply(to: id, type: 104, endAllowed: true) else { break }
                guard try listing.add(&answer) else { break }
            }
            return listing.entries
        }
    }

    /// Downloads to `file` from `offset`, asking for many pieces at once so distance to the server matters less.
    func download(_ path: [UInt8], to file: FileHandle, offset: Int64, size: Int64?, progress: @escaping @Sendable (Int64, Int64) -> Void) async throws {
        try await run { [self] in
            let handle = try open(3) { $0.string(path); $0.int(1); $0.int(0) }
            defer { closeHandle(handle) }
            let piece: UInt32 = 32_768
            var waiting: [UInt32: (offset: UInt64, length: UInt32)] = [:]
            var next = UInt64(offset), received = offset, ended = false
            func ask(_ offset: UInt64, _ length: UInt32) throws {
                let id = try send(5) { $0.string(handle); $0.long(offset); $0.int(length) }
                waiting[id] = (offset, length)
            }
            while true {
                // Past the size the server gave, one piece at a time finds the end (the file may be growing).
                while !ended, waiting.count < (size.map { next < UInt64(max(0, $0)) } == true ? 64 : 1) {
                    try ask(next, piece)
                    next += UInt64(piece)
                }
                if waiting.isEmpty { break }
                var answer = try receive()
                guard let request = waiting.removeValue(forKey: answer.id) else { throw Self.damaged }
                switch answer.type {
                case 103:
                    let data = try answer.string()
                    guard !data.isEmpty, data.count <= Int(request.length) else { throw Self.damaged }
                    var written = 0
                    while written < data.count {
                        let count = data.withUnsafeBytes { pwrite(file.fileDescriptor, $0.baseAddress! + written, data.count - written, off_t(request.offset) + off_t(written)) }
                        guard count > 0 else { throw RemoteError.failed("The file could not be saved. Check the free space on this Mac.") }
                        written += count
                    }
                    received += Int64(data.count)
                    progress(received, max(size ?? -1, size == nil ? -1 : received))
                    // A short answer: ask for the rest of that piece.
                    if data.count < Int(request.length) { try ask(request.offset + UInt64(data.count), request.length - UInt32(data.count)) }
                case 101:
                    let code = try answer.int()
                    guard code == 1 else { throw Self.error(code) }
                    ended = true
                default: throw Self.damaged
                }
            }
        }
    }

    // MARK: Packets

    private static let damaged = RemoteError.failed("The server's answer could not be used.")

    private static func error(_ code: UInt32) -> RemoteError {
        switch code {
        case 2, 3: .notFound
        default: .failed("The server reported a problem (\(code)).")
        }
    }

    private func start() throws {
        var hello = SFTPWriter()
        hello.int(3)
        try write(1, hello.bytes)
        let answer = try packet()
        guard answer.first == 2, answer.count >= 5 else { throw Self.damaged }
    }

    private func open(_ type: UInt8, _ fill: (inout SFTPWriter) -> Void) throws -> [UInt8] {
        let id = try send(type, fill)
        var answer = try reply(to: id, type: 102)
        return try answer.string()
    }

    private func closeHandle(_ handle: [UInt8]) {
        guard isOpen, let id = try? send(4, { $0.string(handle) }) else { return }
        // Answers to earlier requests may still arrive first.
        for _ in 0..<128 { guard let answer = try? receive(), answer.id != id else { return } }
    }

    private func send(_ type: UInt8, _ fill: (inout SFTPWriter) -> Void) throws -> UInt32 {
        let id = nextID
        nextID &+= 1
        var writer = SFTPWriter()
        writer.int(id)
        fill(&writer)
        try write(type, writer.bytes)
        return id
    }

    private func write(_ type: UInt8, _ body: [UInt8]) throws {
        var header = SFTPWriter()
        header.int(UInt32(body.count + 1))
        let bytes = header.bytes + [type] + body
        var sent = 0
        while sent < bytes.count {
            let count = bytes.withUnsafeBytes { Darwin.write(input, $0.baseAddress! + sent, bytes.count - sent) }
            if count < 0, errno == EINTR { continue }
            guard count > 0 else { throw RemoteError.failed("The connection to the server ended.") }
            sent += count
        }
    }

    private func read(_ count: Int) throws -> [UInt8] {
        var bytes = [UInt8](repeating: 0, count: count), filled = 0
        while filled < count {
            let got = bytes.withUnsafeMutableBytes { Darwin.read(output, $0.baseAddress! + filled, count - filled) }
            if got < 0, errno == EINTR { continue }
            guard got > 0 else { throw RemoteError.failed("The connection to the server ended.") }
            filled += got
        }
        return bytes
    }

    private func packet() throws -> [UInt8] {
        var length = SFTPReader(bytes: try read(4))
        let count = Int(try length.int())
        guard count >= 1, count <= Self.packetLimit else { throw Self.damaged }
        return try read(count)
    }

    private struct Answer {
        let type: UInt8, id: UInt32
        var body: SFTPReader
        mutating func int() throws -> UInt32 { try body.int() }
        mutating func string() throws -> [UInt8] { try body.string() }
    }

    private func receive() throws -> Answer {
        var reader = SFTPReader(bytes: try packet())
        let type = try reader.byte(), id = try reader.int()
        return Answer(type: type, id: id, body: reader)
    }

    private func reply(to id: UInt32, type: UInt8) throws -> SFTPReader {
        guard let answer = try reply(to: id, type: type, endAllowed: false) else { throw Self.damaged }
        return answer
    }

    /// The answer to one request; nil when a listing has ended and `endAllowed`.
    private func reply(to id: UInt32, type: UInt8, endAllowed: Bool) throws -> SFTPReader? {
        var answer = try receive()
        guard answer.id == id else { throw Self.damaged }
        if answer.type == 101 {
            let code = try answer.int()
            if endAllowed, code == 1 { return nil }
            throw Self.error(code)
        }
        guard answer.type == type else { throw Self.damaged }
        return answer.body
    }
}

/// A folder's listing as it arrives. Every name counts towards the limits, also those that are left out, or a server could
/// send unusable ones for ever.
struct SFTPListing {
    static let byteLimit = 32 << 20
    private(set) var entries: [RemoteEntry] = []
    private(set) var received = 0
    private(set) var bytes = 0
    var isFull: Bool { received >= SFTPClient.entryLimit || bytes >= Self.byteLimit }

    /// Reads one answer; false when it has no names.
    mutating func add(_ answer: inout SFTPReader) throws -> Bool {
        let count = try answer.int()
        bytes += answer.bytes.count
        for _ in 0..<count where !isFull {
            received += 1
            let name = try answer.string()
            _ = try answer.string()
            let attributes = try SFTPAttributes(&answer)
            if let entry = RemoteEntry(rawName: name, kind: attributes.kind, size: attributes.size, modified: attributes.modified) { entries.append(entry) }
        }
        return count > 0
    }
}

struct SFTPWriter {
    private(set) var bytes: [UInt8] = []
    mutating func int(_ value: UInt32) { withUnsafeBytes(of: value.bigEndian) { bytes.append(contentsOf: $0) } }
    mutating func long(_ value: UInt64) { withUnsafeBytes(of: value.bigEndian) { bytes.append(contentsOf: $0) } }
    mutating func string(_ value: [UInt8]) { int(UInt32(value.count)); bytes.append(contentsOf: value) }
}

/// Reads a packet's fields, never past its end.
struct SFTPReader {
    let bytes: [UInt8]
    private var index = 0
    init(bytes: [UInt8]) { self.bytes = bytes }

    private mutating func take(_ count: Int) throws -> ArraySlice<UInt8> {
        guard count >= 0, count <= bytes.count - index else { throw RemoteError.failed("The server's answer could not be used.") }
        defer { index += count }
        return bytes[index..<(index + count)]
    }

    mutating func byte() throws -> UInt8 { try take(1).first! }
    mutating func int() throws -> UInt32 { try take(4).reduce(0) { $0 << 8 | UInt32($1) } }
    mutating func long() throws -> UInt64 { try take(8).reduce(0) { $0 << 8 | UInt64($1) } }
    mutating func string() throws -> [UInt8] { Array(try take(Int(try int()))) }
}

struct SFTPAttributes: Sendable, Equatable {
    var size: Int64?
    var modified: Date?
    var kind = RemoteEntry.Kind.file

    init(_ reader: inout SFTPReader) throws {
        let flags = try reader.int()
        if flags & 1 != 0 { size = Int64(clamping: try reader.long()) }
        if flags & 2 != 0 { _ = try reader.long() }
        if flags & 4 != 0 {
            switch try reader.int() & 0o170000 {
            case 0o040000: kind = .folder
            case 0o120000: kind = .link
            default: kind = .file
            }
        }
        if flags & 8 != 0 {
            _ = try reader.int()
            modified = Date(timeIntervalSince1970: TimeInterval(try reader.int()))
        }
        if flags & 0x8000_0000 != 0 {
            for _ in 0..<(try reader.int()) { _ = try reader.string(); _ = try reader.string() }
        }
    }
}
