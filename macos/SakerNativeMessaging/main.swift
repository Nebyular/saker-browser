import Foundation
import Security
import os

let serviceLog = Logger(subsystem: "io.github.nebyular.saker.NativeMessaging", category: "hosts")

// Saker's native-messaging helper. It runs outside the App Sandbox (approved by the user on 2026-12-01) because
// password managers' hosts, such as 1Password's, cannot answer from inside Saker's sandbox. To keep that small:
// - only Saker itself can connect (checked by code signature);
// - it starts only hosts registered for Firefox, for an extension that registration lists, and only when the host
//   program is Developer ID signed and notarised or from the App Store (never Apple's own shells or interpreters);
// - one host can't hold up another: writes are queued per host, and a host that stops reading is stopped; what a host
//   sends is read only as fast as Saker handles it; and one extension can't use up every session;
// - it does nothing else: it starts the host with Firefox's arguments and passes framed JSON both ways.

/// A native messaging host registration (Firefox's format), read from the standard folders.
struct HostRegistration {
    let manifest: URL
    let executable: URL

    static var folders: [URL] {
        [FileManager.default.homeDirectoryForCurrentUser.appendingPathComponent("Library/Application Support/Mozilla/NativeMessagingHosts"),
         URL(fileURLWithPath: "/Library/Application Support/Mozilla/NativeMessagingHosts")]
    }

    static func find(host: String, extensionID: String) throws -> HostRegistration {
        guard NativeMessaging.isValidHostName(host) else { throw Failure("“\(host)” is not a valid host name.") }
        guard !extensionID.isEmpty, extensionID.count <= 256 else { throw Failure("The extension has no Firefox identifier.") }
        for folder in folders {
            let manifest = folder.appendingPathComponent(host + ".json")
            guard let data = try? Data(contentsOf: manifest), data.count <= 1 << 20 else { continue }
            guard let json = try? JSONSerialization.jsonObject(with: data) as? [String: Any],
                  json["name"] as? String == host, json["type"] as? String == "stdio",
                  let path = json["path"] as? String, path.hasPrefix("/"),
                  let allowed = json["allowed_extensions"] as? [String] else {
                throw Failure(NativeMessaging.unavailable(host), log: "its registration is not valid")
            }
            guard allowed.contains(extensionID) else { throw Failure(NativeMessaging.unavailable(host), log: "it does not allow this extension") }
            // The real program, so the file checked is the file started.
            let executable = URL(fileURLWithPath: path).standardizedFileURL.resolvingSymlinksInPath()
            if let refusal = NativeMessaging.refusal(forHost: executable) { throw Failure(refusal) }
            return HostRegistration(manifest: manifest, executable: executable)
        }
        throw Failure(NativeMessaging.unavailable(host), log: "it is not installed")
    }
}

struct Failure: Error {
    /// What the extension is told, and what the log says.
    let message: String, log: String
    init(_ message: String, log: String? = nil) {
        self.message = message
        self.log = log ?? message
    }
}

/// A host's process. It starts stopped, so it can be checked before it runs, and answers to macOS's privacy settings for
/// itself: it does not get the camera, microphone or folders the user allowed Saker.
/// `signal` and `onExit` are used on `queue` only.
final class HostProcess: @unchecked Sendable {
    let pid: pid_t
    var onExit: ((Int32) -> Void)?
    private var exited = false
    private let source: any DispatchSourceProcess

    init(_ executable: URL, arguments: [String], input: FileHandle, output: FileHandle, queue: DispatchQueue) throws {
        var attributes: posix_spawnattr_t?
        var files: posix_spawn_file_actions_t?
        posix_spawnattr_init(&attributes)
        posix_spawn_file_actions_init(&files)
        defer { posix_spawnattr_destroy(&attributes); posix_spawn_file_actions_destroy(&files) }
        // Its own group, no descriptors but the three below, and the usual signal handling.
        var every = sigset_t(), none = sigset_t()
        sigfillset(&every)
        sigemptyset(&none)
        posix_spawnattr_setsigdefault(&attributes, &every)
        posix_spawnattr_setsigmask(&attributes, &none)
        posix_spawnattr_setpgroup(&attributes, 0)
        posix_spawnattr_setflags(&attributes, Int16(POSIX_SPAWN_START_SUSPENDED | POSIX_SPAWN_CLOEXEC_DEFAULT | POSIX_SPAWN_SETPGROUP
                                                    | POSIX_SPAWN_SETSIGDEF | POSIX_SPAWN_SETSIGMASK))
        // The system's own call for this has no public header; Chromium and LLVM use it the same way.
        typealias Disclaim = @convention(c) (UnsafeMutablePointer<posix_spawnattr_t?>, Int32) -> Int32
        guard let symbol = dlsym(UnsafeMutableRawPointer(bitPattern: -2), "responsibility_spawnattrs_setdisclaim"),
              unsafeBitCast(symbol, to: Disclaim.self)(&attributes, 1) == 0 else {
            throw Failure("The host could not be separated from Saker's privacy permissions.")
        }
        posix_spawn_file_actions_adddup2(&files, input.fileDescriptor, 0)
        posix_spawn_file_actions_adddup2(&files, output.fileDescriptor, 1)
        posix_spawn_file_actions_addopen(&files, 2, "/dev/null", O_WRONLY, 0)
        posix_spawn_file_actions_addchdir_np(&files, executable.deletingLastPathComponent().path)
        var argv = ([executable.path] + arguments).map { strdup($0) } + [nil]
        defer { argv.forEach { free($0) } }
        var child: pid_t = 0
        let status = posix_spawn(&child, executable.path, &files, &attributes, &argv, environ)
        guard status == 0 else { throw Failure("The host could not start (\(status)).") }
        // The host's ends; the helper keeps the others.
        try? input.close()
        try? output.close()
        pid = child
        source = DispatchSource.makeProcessSource(identifier: child, eventMask: .exit, queue: queue)
        source.setEventHandler { [self] in
            var status: Int32 = 0
            guard !exited, waitpid(pid, &status, 0) == pid else { return }
            exited = true
            source.cancel()
            onExit?(status & 0x7f == 0 ? (status >> 8) & 0xff : status & 0x7f)
            onExit = nil
        }
        source.activate()
    }

    /// Nothing once the host has ended: its number may be another process's by then.
    func signal(_ signal: Int32) {
        if !exited { kill(pid, signal) }
    }
}

/// One running host. Everything here runs on the connection's queue; writes never block it, so a host that stops
/// reading can't stall the others.
final class HostSession: @unchecked Sendable {
    private let process: HostProcess
    private let input = Pipe()
    private let output = Pipe()
    private var buffer = Data()
    private let writer: DispatchIO
    private let reader: any DispatchSourceRead
    private let onMessage: @Sendable (Data, @escaping @Sendable () -> Void) -> Void
    /// Bytes passed to Saker that it hasn't handled yet, and whether reading waits for it.
    private var undelivered = 0
    private var paused = false
    /// Bytes handed to `writer` that the host hasn't read yet.
    private var pending = 0
    private var stopped = false
    private let onClose: @Sendable (String?) -> Void
    private let queue: DispatchQueue

    init(_ registration: HostRegistration, extensionID: String, queue: DispatchQueue,
         onMessage: @escaping @Sendable (Data, @escaping @Sendable () -> Void) -> Void, onClose: @escaping @Sendable (String?) -> Void) throws {
        self.onClose = onClose
        self.onMessage = onMessage
        self.queue = queue
        // Firefox's convention: the registration's path, then the extension's identifier.
        process = try HostProcess(registration.executable, arguments: [registration.manifest.path, extensionID],
                                  input: input.fileHandleForReading, output: output.fileHandleForWriting, queue: queue)
        let writing = input.fileHandleForWriting
        writer = DispatchIO(type: .stream, fileDescriptor: writing.fileDescriptor, queue: queue) { _ in try? writing.close() }
        // Read on the shared queue a block at a time, so a host that never stops sending takes turns with the others.
        let reading = output.fileHandleForReading
        _ = fcntl(reading.fileDescriptor, F_SETFL, fcntl(reading.fileDescriptor, F_GETFL) | O_NONBLOCK)
        reader = DispatchSource.makeReadSource(fileDescriptor: reading.fileDescriptor, queue: queue)
        reader.setCancelHandler { try? reading.close() }
        reader.setEventHandler { [weak self] in self?.read() }
        process.onExit = { [weak self] status in
            // What the host wrote just before it ended still counts: at most what the pipe holds.
            self?.read(upTo: 1 << 20)
            onClose(status == 0 ? nil : "The host stopped (status \(status)).")
        }
        reader.activate()
        // The program that started must be the one that was checked, before it runs at all.
        guard NativeMessaging.runningHostSatisfiesRequirement(process.pid) else {
            reader.cancel()
            process.onExit = nil
            stopped = true
            writer.close(flags: .stop)
            process.signal(SIGKILL)
            throw Failure("The host program changed after it was checked.")
        }
        process.signal(SIGCONT)
    }

    private func read(upTo limit: Int = 1) {
        var total = 0
        while !stopped, !reader.isCancelled, total < limit {
            var block = [UInt8](repeating: 0, count: 1 << 16)
            let count = Darwin.read(output.fileHandleForReading.fileDescriptor, &block, block.count)
            if count < 0, errno == EAGAIN || errno == EINTR { return }
            guard count > 0 else { endReading(); return }
            total += count
            buffer.append(contentsOf: block[..<count])
            do {
                for message in try NativeMessaging.takeMessages(from: &buffer, limit: NativeMessaging.fromHostLimit) { deliver(message) }
            } catch {
                fail("The host sent a message larger than 1 MB.")
            }
        }
    }

    /// Passes a message on. While Saker has too much still to handle, the host is not read, so it waits.
    private func deliver(_ message: Data) {
        undelivered += message.count
        if undelivered > NativeMessaging.pendingFromHostLimit, !paused, !reader.isCancelled {
            paused = true
            reader.suspend()
        }
        onMessage(message) { [weak self, queue] in
            queue.async { [weak self] in
                guard let self else { return }
                self.undelivered -= message.count
                if self.undelivered <= NativeMessaging.pendingFromHostLimit / 2 { self.resumeReading() }
            }
        }
    }

    private func resumeReading() {
        guard paused else { return }
        paused = false
        reader.resume()
    }

    private func endReading() {
        reader.cancel()
        resumeReading()  // A suspended source never finishes cancelling.
    }

    /// Queues one message for the host.
    func send(_ message: Data) throws {
        guard !stopped else { throw Failure("The host is not running.") }
        guard message.count <= NativeMessaging.toHostLimit else { throw Failure("The message is too large.") }
        let frame = NativeMessaging.frame(message)
        guard pending == 0 || pending + frame.count <= NativeMessaging.pendingToHostLimit else {
            fail("The host stopped reading its messages.")
            throw Failure("The host stopped reading its messages.")
        }
        pending += frame.count
        let data = frame.withUnsafeBytes { DispatchData(bytes: $0) }
        writer.write(offset: 0, data: data, queue: queue) { [weak self] done, _, error in
            guard let self, done else { return }
            self.pending -= frame.count
            if error != 0, error != ECANCELED { self.fail("The host stopped taking messages.") }
        }
    }

    /// Stops the host and tells Saker why.
    private func fail(_ reason: String) {
        stop()
        onClose(reason)
    }

    func stop() {
        guard !stopped else { return }
        stopped = true
        endReading()
        writer.close(flags: .stop)
        process.signal(SIGTERM)
        // A host that ignores SIGTERM is killed.
        queue.asyncAfter(deadline: .now() + 3) { [process] in process.signal(SIGKILL) }
    }
}

/// One connection from Saker, with the hosts it started.
final class ServiceConnection: NSObject, NativeMessagingService, @unchecked Sendable {
    private let connection: NSXPCConnection
    private let queue = DispatchQueue(label: "io.github.nebyular.saker.NativeMessaging.sessions")
    private var sessions: [String: HostSession] = [:]
    /// The extension of each session, running or starting.
    private var owners: [String: String] = [:]
    /// Reading registrations and checking signatures takes a while, so it doesn't hold up messages.
    private let checks = DispatchQueue(label: "io.github.nebyular.saker.NativeMessaging.checks")

    init(_ connection: NSXPCConnection) {
        self.connection = connection
        super.init()
    }

    private var client: NativeMessagingClient? { connection.remoteObjectProxy as? NativeMessagingClient }

    func open(host: String, extensionID: String, reply: @escaping @Sendable (String?, String?) -> Void) {
        queue.async { [self] in
            if let refusal = NativeMessaging.refusal(forExtension: extensionID, running: Array(owners.values)) {
                serviceLog.error("Host \(host, privacy: .public) refused: \(refusal, privacy: .public)")
                reply(nil, refusal)
                return
            }
            let sessionID = UUID().uuidString
            owners[sessionID] = extensionID
            checks.async { [self] in
                let found = Result { try HostRegistration.find(host: host, extensionID: extensionID) }
                queue.async { [self] in start(sessionID, found, host: host, extensionID: extensionID, reply: reply) }
            }
        }
    }

    private func start(_ sessionID: String, _ found: Result<HostRegistration, any Error>, host: String, extensionID: String,
                       reply: @escaping @Sendable (String?, String?) -> Void) {
        // Saker went away meanwhile.
        guard owners[sessionID] != nil else { reply(nil, "The host is not running."); return }
        do {
            sessions[sessionID] = try HostSession(found.get(), extensionID: extensionID, queue: queue, onMessage: { [weak self] message, handled in
                Self.logStatus(message, host: host)
                self?.client?.receive(message, session: sessionID, reply: handled)
            }, onClose: { [weak self] reason in
                guard let self, let session = self.sessions.removeValue(forKey: sessionID) else { return }
                self.owners[sessionID] = nil
                session.stop()
                serviceLog.notice("Host \(host, privacy: .public) closed: \(reason ?? "normally", privacy: .public)")
                self.client?.closed(session: sessionID, reason: reason)
            })
            serviceLog.notice("Started host \(host, privacy: .public) for \(extensionID, privacy: .public)")
            reply(sessionID, nil)
        } catch {
            owners[sessionID] = nil
            let failure = error as? Failure ?? Failure("The host could not be started: \(error.localizedDescription)")
            serviceLog.error("Host \(host, privacy: .public) refused: \(failure.log, privacy: .public)")
            reply(nil, failure.message)
        }
    }

    /// Logs 1Password-style status notices (for example a browser verification failure), never other content.
    private static func logStatus(_ message: Data, host: String) {
        serviceLog.debug("From host \(host, privacy: .public): \(messageType(message), privacy: .public), \(message.count) bytes")
        guard message.count < 4096, let json = try? JSONSerialization.jsonObject(with: message) as? [String: Any],
              json["type"] as? String == "NotificationModern",
              let inner = (json["content"] as? [String: Any])?["content"] as? [String: Any],
              let type = inner["type"] as? String else { return }
        let detail = inner["content"] as? String ?? ""
        serviceLog.notice("Host \(host, privacy: .public) status: \(type, privacy: .public) \(String(detail.prefix(80)), privacy: .public)")
    }

    /// The message's type names only (for example "NmRequestAccounts"), for diagnosing a stalled connection.
    static func messageType(_ message: Data) -> String {
        guard message.count < 1 << 20, let json = try? JSONSerialization.jsonObject(with: message) as? [String: Any] else { return "?" }
        let outer = json["type"] as? String
        let inner = ((json["invocation"] ?? json["content"] ?? json["response"]) as? [String: Any])?["type"] as? String
        return [outer, inner].compactMap { $0 }.joined(separator: "/")
    }

    func send(_ message: Data, session: String, reply: @escaping @Sendable (String?) -> Void) {
        queue.async { [self] in
            serviceLog.debug("To host: \(Self.messageType(message), privacy: .public), \(message.count) bytes")
            guard let host = sessions[session] else { reply("The host is not running."); return }
            do { try host.send(message); reply(nil) } catch { reply("The message could not be sent.") }
        }
    }

    func close(session: String) {
        queue.async { [self] in
            owners[session] = nil
            sessions.removeValue(forKey: session)?.stop()
        }
    }

    func stopAll() {
        queue.async { [self] in
            sessions.values.forEach { $0.stop() }
            sessions.removeAll()
            owners.removeAll()
        }
    }
}

final class ServiceDelegate: NSObject, NSXPCListenerDelegate {
    /// Saker itself: the same team. Nil, so nobody can connect, when the helper can't read its own signature. A build
    /// without a team goes by the identifier, which anyone can claim, so only a Debug build may.
    static let clientRequirement: String? = {
        var code: SecCode?
        var information: CFDictionary?
        guard SecCodeCopySelf([], &code) == errSecSuccess, let code,
              SecCodeCopySigningInformation(unsafeBitCast(code, to: SecStaticCode.self), SecCSFlags(rawValue: kSecCSSigningInformation), &information) == errSecSuccess,
              let information = information as? [String: Any] else { return nil }
        if let team = information[kSecCodeInfoTeamIdentifier as String] as? String {
            return "anchor apple generic and certificate leaf[subject.OU] = \"\(team)\" and identifier \"io.github.nebyular.saker\""
        }
        #if DEBUG
        return "identifier \"io.github.nebyular.saker\""
        #else
        return nil
        #endif
    }()

    func listener(_ listener: NSXPCListener, shouldAcceptNewConnection connection: NSXPCConnection) -> Bool {
        guard let requirement = Self.clientRequirement else {
            serviceLog.error("Connection refused: the helper has no usable signature of its own.")
            return false
        }
        connection.setCodeSigningRequirement(requirement)
        let service = ServiceConnection(connection)
        connection.exportedInterface = NSXPCInterface(with: NativeMessagingService.self)
        connection.exportedObject = service
        connection.remoteObjectInterface = NSXPCInterface(with: NativeMessagingClient.self)
        connection.invalidationHandler = { service.stopAll() }
        connection.interruptionHandler = { service.stopAll() }
        connection.resume()
        return true
    }
}

// A host that exits while Saker writes to it must not end the helper.
signal(SIGPIPE, SIG_IGN)
let delegate = ServiceDelegate()
let listener = NSXPCListener.service()
listener.delegate = delegate
listener.resume()
