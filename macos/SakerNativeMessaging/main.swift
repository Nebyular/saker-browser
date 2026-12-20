import Foundation
import Security
import os

let serviceLog = Logger(subsystem: "io.github.nebyular.saker.NativeMessaging", category: "hosts")

// Saker's native-messaging helper. It runs outside the App Sandbox (approved by the user on 2026-12-01) because
// password managers' hosts, such as 1Password's, cannot answer from inside Saker's sandbox. To keep that small:
// - only Saker itself can connect (checked by code signature);
// - it starts only hosts registered for Firefox, for an extension that registration lists, and only when the host
//   program is Developer ID signed and notarised or from the App Store (never Apple's own shells or interpreters);
// - one host can't hold up another: writes are queued per host, and a host that stops reading is stopped.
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
                throw Failure("The registration for “\(host)” is not valid.")
            }
            guard allowed.contains(extensionID) else { throw Failure("“\(host)” does not allow this extension.") }
            // The real program, so the file checked is the file started.
            let executable = URL(fileURLWithPath: path).standardizedFileURL.resolvingSymlinksInPath()
            if let refusal = NativeMessaging.refusal(forHost: executable) { throw Failure(refusal) }
            return HostRegistration(manifest: manifest, executable: executable)
        }
        throw Failure("No native messaging host “\(host)” is installed.")
    }
}

struct Failure: Error { let message: String; init(_ message: String) { self.message = message } }

/// One running host. Everything here runs on the connection's queue; writes never block it, so a host that stops
/// reading can't stall the others.
final class HostSession: @unchecked Sendable {
    let process = Process()
    private let input = Pipe()
    private let output = Pipe()
    private var buffer = Data()
    private let writer: DispatchIO
    /// Bytes handed to `writer` that the host hasn't read yet.
    private var pending = 0
    private var stopped = false
    private let onClose: @Sendable (String?) -> Void
    private let queue: DispatchQueue

    init(_ registration: HostRegistration, extensionID: String, queue: DispatchQueue,
         onMessage: @escaping @Sendable (Data) -> Void, onClose: @escaping @Sendable (String?) -> Void) throws {
        self.onClose = onClose
        self.queue = queue
        let writing = input.fileHandleForWriting
        writer = DispatchIO(type: .stream, fileDescriptor: writing.fileDescriptor, queue: queue) { _ in try? writing.close() }
        process.executableURL = registration.executable
        // Firefox's convention: the registration's path, then the extension's identifier.
        process.arguments = [registration.manifest.path, extensionID]
        process.currentDirectoryURL = registration.executable.deletingLastPathComponent()
        process.standardInput = input
        process.standardOutput = output
        process.standardError = FileHandle.nullDevice
        output.fileHandleForReading.readabilityHandler = { [weak self] handle in
            let data = handle.availableData
            guard let self else { return }
            queue.async {
                if data.isEmpty { handle.readabilityHandler = nil; return }
                self.buffer.append(data)
                do {
                    for message in try NativeMessaging.takeMessages(from: &self.buffer, limit: NativeMessaging.fromHostLimit) { onMessage(message) }
                } catch {
                    handle.readabilityHandler = nil
                    self.fail("The host sent a message larger than 1 MB.")
                }
            }
        }
        process.terminationHandler = { process in
            queue.async { onClose(process.terminationStatus == 0 ? nil : "The host stopped (status \(process.terminationStatus)).") }
        }
        do {
            try process.run()
        } catch {
            writer.close(flags: .stop)
            throw error
        }
        // The program that started must be the one that was checked.
        guard NativeMessaging.runningHostSatisfiesRequirement(process.processIdentifier) else {
            output.fileHandleForReading.readabilityHandler = nil
            stop()
            throw Failure("The host program changed after it was checked.")
        }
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
        writer.close(flags: .stop)
        guard process.isRunning else { return }
        process.terminate()
        // A host that ignores SIGTERM is killed.
        let pid = process.processIdentifier
        DispatchQueue.global().asyncAfter(deadline: .now() + 3) { [process] in
            if process.isRunning { kill(pid, SIGKILL) }
        }
    }
}

/// One connection from Saker, with the hosts it started.
final class ServiceConnection: NSObject, NativeMessagingService, @unchecked Sendable {
    private let connection: NSXPCConnection
    private let queue = DispatchQueue(label: "io.github.nebyular.saker.NativeMessaging.sessions")
    private var sessions: [String: HostSession] = [:]

    init(_ connection: NSXPCConnection) {
        self.connection = connection
        super.init()
    }

    private var client: NativeMessagingClient? { connection.remoteObjectProxy as? NativeMessagingClient }

    func open(host: String, extensionID: String, reply: @escaping @Sendable (String?, String?) -> Void) {
        queue.async { [self] in
            guard sessions.count < NativeMessaging.sessionLimit else { reply(nil, "Too many hosts are running."); return }
            do {
                let registration = try HostRegistration.find(host: host, extensionID: extensionID)
                let sessionID = UUID().uuidString
                let session = try HostSession(registration, extensionID: extensionID, queue: queue, onMessage: { [weak self] message in
                    Self.logStatus(message, host: host)
                    self?.client?.receive(message, session: sessionID)
                }, onClose: { [weak self] reason in
                    guard let self, let session = self.sessions.removeValue(forKey: sessionID) else { return }
                    session.stop()
                    serviceLog.notice("Host \(host, privacy: .public) closed: \(reason ?? "normally", privacy: .public)")
                    self.client?.closed(session: sessionID, reason: reason)
                })
                sessions[sessionID] = session
                serviceLog.notice("Started host \(host, privacy: .public) for \(extensionID, privacy: .public)")
                reply(sessionID, nil)
            } catch let failure as Failure {
                serviceLog.error("Host \(host, privacy: .public) refused: \(failure.message, privacy: .public)")
                reply(nil, failure.message)
            } catch {
                reply(nil, "The host could not be started: \(error.localizedDescription)")
            }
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
        queue.async { [self] in sessions.removeValue(forKey: session)?.stop() }
    }

    func stopAll() {
        queue.async { [self] in
            sessions.values.forEach { $0.stop() }
            sessions.removeAll()
        }
    }
}

final class ServiceDelegate: NSObject, NSXPCListenerDelegate {
    /// Saker itself: the same team when signed for distribution, otherwise the same identifier (development builds).
    static let clientRequirement: String = {
        var code: SecCode?
        var information: CFDictionary?
        if SecCodeCopySelf([], &code) == errSecSuccess, let code,
           SecCodeCopySigningInformation(unsafeBitCast(code, to: SecStaticCode.self), SecCSFlags(rawValue: kSecCSSigningInformation), &information) == errSecSuccess,
           let team = (information as? [String: Any])?[kSecCodeInfoTeamIdentifier as String] as? String {
            return "anchor apple generic and certificate leaf[subject.OU] = \"\(team)\" and identifier \"io.github.nebyular.saker\""
        }
        return "identifier \"io.github.nebyular.saker\""
    }()

    func listener(_ listener: NSXPCListener, shouldAcceptNewConnection connection: NSXPCConnection) -> Bool {
        connection.setCodeSigningRequirement(Self.clientRequirement)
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
