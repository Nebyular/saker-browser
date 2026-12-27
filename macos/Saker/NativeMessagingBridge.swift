import Foundation
import WebKit

/// Connects extensions' native messaging (`runtime.connectNative`, `runtime.sendNativeMessage`) to their desktop apps'
/// hosts through Saker's native-messaging helper, as Windows' native extension bridge does. Only extensions installed
/// from a Firefox package use it: their Firefox identifier is what host registrations allow.
@MainActor
final class NativeMessagingBridge: NSObject {
    static let shared = NativeMessagingBridge()

    private var connection: NSXPCConnection?
    private var ports: [String: WKWebExtension.MessagePort] = [:]
    private var oneShots: [String: CheckedContinuation<Data?, Error>] = [:]
    /// The extension (its Saker identifier) each session belongs to, and the ports whose host is still starting.
    private var owners: [String: String] = [:]
    private var starting: [(owner: String, relay: PortRelay, port: WKWebExtension.MessagePort)] = []

    struct BridgeError: LocalizedError {
        let message: String
        var errorDescription: String? { message }
    }

    private func service() -> NativeMessagingService? {
        if connection == nil {
            let connection = NSXPCConnection(serviceName: NativeMessaging.serviceName)
            connection.remoteObjectInterface = NSXPCInterface(with: NativeMessagingService.self)
            connection.exportedInterface = NSXPCInterface(with: NativeMessagingClient.self)
            connection.exportedObject = ClientRelay()
            connection.invalidationHandler = { Task { @MainActor in NativeMessagingBridge.shared.serviceEnded() } }
            connection.interruptionHandler = { Task { @MainActor in NativeMessagingBridge.shared.serviceEnded() } }
            connection.resume()
            self.connection = connection
        }
        return connection?.remoteObjectProxyWithErrorHandler { error in
            browserLog.error("Native messaging helper: \(error.localizedDescription, privacy: .public)")
        } as? NativeMessagingService
    }

    private func serviceEnded() {
        connection = nil
        let ended = ports
        ports = [:]
        owners = [:]
        ended.values.forEach { $0.disconnect(throwing: BridgeError(message: "Saker’s native messaging helper stopped.")) }
        let waiting = oneShots
        oneShots = [:]
        waiting.values.forEach { $0.resume(throwing: BridgeError(message: "Saker’s native messaging helper stopped.")) }
    }

    /// The extension was turned off or removed: its hosts stop, whatever WebKit does with its ports.
    func disconnect(_ owner: String) {
        let pending = starting.filter { $0.owner == owner }
        starting.removeAll { $0.owner == owner }
        for entry in pending {
            entry.relay.disconnected = true
            entry.port.disconnect()
        }
        for session in owners.filter({ $0.value == owner }).keys {
            owners[session] = nil
            service()?.close(session: session)
            ports.removeValue(forKey: session)?.disconnect()
            oneShots.removeValue(forKey: session)?.resume(throwing: BridgeError(message: "The extension was turned off."))
        }
    }

    private func open(host: String, extensionID: String) async throws -> String {
        guard let service = service() else { throw BridgeError(message: "Saker’s native messaging helper is not available.") }
        return try await withCheckedThrowingContinuation { continuation in
            service.open(host: host, extensionID: extensionID) { session, reason in
                if let session { continuation.resume(returning: session) } else {
                    continuation.resume(throwing: BridgeError(message: reason ?? "The host could not be started."))
                }
            }
        }
    }

    private func send(_ message: Any?, session: String) throws {
        guard let service = service() else { throw BridgeError(message: "Saker’s native messaging helper is not available.") }
        let data = try JSONSerialization.data(withJSONObject: message ?? NSNull(), options: [.fragmentsAllowed])
        service.send(data, session: session) { reason in
            if let reason { browserLog.error("Native message not sent: \(reason, privacy: .public)") }
        }
    }

    /// `runtime.connectNative`: a lasting connection, relayed until either side closes it.
    /// Called synchronously from WebKit's delegate call. The connection is confirmed at once and the port's handlers are
    /// in place before control returns: WebKit does not deliver the extension's messages to a port whose connection is
    /// still pending. Messages wait while the host starts; if it cannot start, the port is disconnected with the reason.
    func connect(_ port: WKWebExtension.MessagePort, extensionID: String, owner: String, completion: @escaping (Error?) -> Void) {
        guard let host = port.applicationIdentifier else {
            completion(BridgeError(message: "No native messaging host was named."))
            return
        }
        let relay = PortRelay()
        port.messageHandler = { [weak self, relay] message, _ in
            MainActor.assumeIsolated {
                guard let session = relay.session else { relay.pending.append(message); return }
                do { try self?.send(message, session: session) } catch {
                    browserLog.error("Native message not sent: \(error.localizedDescription, privacy: .public)")
                }
            }
        }
        port.disconnectHandler = { [weak self, relay] _ in
            MainActor.assumeIsolated {
                relay.disconnected = true
                guard let self, let session = relay.session, self.ports.removeValue(forKey: session) != nil else { return }
                self.owners[session] = nil
                self.service()?.close(session: session)
            }
        }
        completion(nil)
        starting.append((owner, relay, port))
        Task { @MainActor in
            defer { starting.removeAll { $0.relay === relay } }
            do {
                let session = try await open(host: host, extensionID: extensionID)
                if relay.disconnected {
                    service()?.close(session: session)
                    return
                }
                ports[session] = port
                owners[session] = owner
                relay.session = session
                for message in relay.pending { try send(message, session: session) }
                relay.pending = []
            } catch {
                relay.pending = []
                if !relay.disconnected { port.disconnect(throwing: error) }
            }
        }
    }

    /// `runtime.sendNativeMessage`: starts the host, sends one message and returns its first reply.
    func sendOnce(_ message: Any, host: String?, extensionID: String, owner: String) async throws -> Any? {
        guard let host else { throw BridgeError(message: "No native messaging host was named.") }
        let session = try await open(host: host, extensionID: extensionID)
        owners[session] = owner
        defer {
            owners[session] = nil
            service()?.close(session: session)
        }
        let reply: Data? = try await withCheckedThrowingContinuation { continuation in
            oneShots[session] = continuation
            do { try send(message, session: session) } catch {
                oneShots.removeValue(forKey: session)?.resume(throwing: error)
                return
            }
            Task { @MainActor in
                try? await Task.sleep(for: .seconds(30))
                self.oneShots.removeValue(forKey: session)?.resume(throwing: BridgeError(message: "The host did not reply."))
            }
        }
        guard let reply else { return nil }
        return try JSONSerialization.jsonObject(with: reply, options: [.fragmentsAllowed])
    }

    fileprivate func received(_ message: Data, session: String) {
        if let continuation = oneShots.removeValue(forKey: session) {
            continuation.resume(returning: message)
        } else if let port = ports[session], let value = try? JSONSerialization.jsonObject(with: message, options: [.fragmentsAllowed]) {
            port.sendMessage(value, completionHandler: nil)
        }
    }

    fileprivate func closed(session: String, reason: String?) {
        owners[session] = nil
        oneShots.removeValue(forKey: session)?.resume(throwing: BridgeError(message: reason ?? "The host closed without replying."))
        if let port = ports.removeValue(forKey: session) {
            if let reason { port.disconnect(throwing: BridgeError(message: reason)) } else { port.disconnect() }
        }
    }
}

/// A port's state while its host starts.
@MainActor private final class PortRelay {
    var session: String?
    var pending: [Any?] = []
    var disconnected = false
}

/// Receives the helper's calls on its own queue and passes them to the bridge on the main actor.
private final class ClientRelay: NSObject, NativeMessagingClient {
    func receive(_ message: Data, session: String, reply: @escaping @Sendable () -> Void) {
        Task { @MainActor in
            NativeMessagingBridge.shared.received(message, session: session)
            reply()
        }
    }

    func closed(session: String, reason: String?) {
        Task { @MainActor in NativeMessagingBridge.shared.closed(session: session, reason: reason) }
    }
}
