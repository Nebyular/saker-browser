import Foundation
import Security
import os

let serviceLog = Logger(subsystem: "io.github.nebyular.saker.NativeMessaging", category: "hosts")

// Saker's native-messaging helper. It runs outside the App Sandbox (approved by the user on 2026-12-01) because
// password managers' hosts, such as 1Password's, cannot answer from inside Saker's sandbox. To keep that small:
// - only Saker itself can connect (checked by code signature);
// - it starts only hosts registered for Firefox, for an extension that registration lists, and only when the host
//   program is signed by Apple, Developer ID or the App Store;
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
            let executable = URL(fileURLWithPath: path).standardizedFileURL
            try checkSignature(executable)
            return HostRegistration(manifest: manifest, executable: executable)
        }
        throw Failure("No native messaging host “\(host)” is installed.")
    }

    /// The host must be signed through Apple (Apple, Developer ID or the App Store) and intact.
    static func checkSignature(_ executable: URL) throws {
        var code: SecStaticCode?
        var requirement: SecRequirement?
        guard SecStaticCodeCreateWithPath(executable as CFURL, [], &code) == errSecSuccess, let code,
              SecRequirementCreateWithString("anchor apple generic" as CFString, [], &requirement) == errSecSuccess, let requirement,
              SecStaticCodeCheckValidity(code, SecCSFlags(rawValue: kSecCSCheckAllArchitectures | kSecCSStrictValidate), requirement) == errSecSuccess
        else { throw Failure("The host program is not signed by a known developer.") }
    }
}

struct Failure: Error { let message: String; init(_ message: String) { self.message = message } }

/// One running host.
final class HostSession: @unchecked Sendable {
    let process = Process()
    private let input = Pipe()
    private let output = Pipe()
    private var buffer = Data()
    private let queue: DispatchQueue

    init(_ registration: HostRegistration, extensionID: String, queue: DispatchQueue,
         onMessage: @escaping @Sendable (Data) -> Void, onClose: @escaping @Sendable (String?) -> Void) throws {
        self.queue = queue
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
                    self.stop()
                    onClose("The host sent a message larger than 1 MB.")
                }
            }
        }
        process.terminationHandler = { process in
            queue.async { onClose(process.terminationStatus == 0 ? nil : "The host stopped (status \(process.terminationStatus)).") }
        }
        try process.run()
    }

    func send(_ message: Data) throws {
        guard message.count <= NativeMessaging.toHostLimit else { throw Failure("The message is too large.") }
        try input.fileHandleForWriting.write(contentsOf: NativeMessaging.frame(message))
    }

    func stop() {
        try? input.fileHandleForWriting.close()
        if process.isRunning { process.terminate() }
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
                    guard let self, self.sessions.removeValue(forKey: sessionID) != nil else { return }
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

let delegate = ServiceDelegate()
let listener = NSXPCListener.service()
listener.delegate = delegate
listener.resume()
