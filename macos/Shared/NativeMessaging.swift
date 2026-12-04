import Foundation

// Shared by Saker and its native-messaging helper (`SakerNativeMessaging.xpc`, inside Saker.app). The helper is the
// only part of Saker outside the App Sandbox: it starts password managers' native messaging hosts, which cannot run
// inside Saker's sandbox, and relays messages between them and their browser extensions.

enum NativeMessaging {
    static let serviceName = "io.github.nebyular.saker.NativeMessaging"
    /// Chromium's limit for a message from the host; Saker refuses larger ones.
    static let fromHostLimit = 1 << 20
    /// Saker's limit for a message to the host.
    static let toHostLimit = 64 << 20
    /// Hosts one Saker may have running at once.
    static let sessionLimit = 16

    /// A host name as Chromium and Firefox allow it: lowercase letters, digits and underscores, in dot-separated parts.
    static func isValidHostName(_ name: String) -> Bool {
        guard !name.isEmpty, name.count <= 256 else { return false }
        return name.split(separator: ".", omittingEmptySubsequences: false).allSatisfy { part in
            !part.isEmpty && part.allSatisfy { $0.isASCII && ($0.isLowercase || $0.isNumber || $0 == "_") }
        }
    }

    /// The native messaging frame: a 32-bit length in the machine's byte order (little-endian on every Mac Saker runs
    /// on), then that many bytes of UTF-8 JSON.
    static func frame(_ message: Data) -> Data {
        var length = UInt32(message.count).littleEndian
        return Data(bytes: &length, count: 4) + message
    }

    enum FrameError: Error, Equatable { case tooLarge(Int) }

    /// Takes every complete message off the front of `buffer`, leaving a partial one in place.
    static func takeMessages(from buffer: inout Data, limit: Int) throws -> [Data] {
        var messages: [Data] = []
        while buffer.count >= 4 {
            let start = buffer.startIndex
            let length = Int(UInt32(buffer[start]) | UInt32(buffer[start + 1]) << 8 | UInt32(buffer[start + 2]) << 16 | UInt32(buffer[start + 3]) << 24)
            guard length <= limit else { throw FrameError.tooLarge(length) }
            guard buffer.count >= 4 + length else { break }
            messages.append(buffer.subdata(in: (start + 4)..<(start + 4 + length)))
            buffer.removeSubrange(start..<(start + 4 + length))
        }
        return messages
    }
}

/// What Saker asks of the helper.
@objc protocol NativeMessagingService {
    /// Starts the host registered as `host` for the Firefox extension `extensionID`. Replies with a session identifier,
    /// or nil and the reason.
    func open(host: String, extensionID: String, reply: @escaping @Sendable (String?, String?) -> Void)
    /// Sends one JSON message to the host. Replies with nil, or the reason it could not be sent.
    func send(_ message: Data, session: String, reply: @escaping @Sendable (String?) -> Void)
    /// Stops the host.
    func close(session: String)
}

/// What the helper tells Saker.
@objc protocol NativeMessagingClient {
    func receive(_ message: Data, session: String)
    func closed(session: String, reason: String?)
}
