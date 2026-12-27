import Foundation
import Security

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
    /// Of those, hosts one extension may have running or starting, so none can keep the others from their apps.
    static let extensionSessionLimit = 8
    /// Bytes from one host that Saker hasn't handled yet before the helper stops reading from it. The host then waits.
    static let pendingFromHostLimit = 4 << 20

    /// Why another host can't start for `extensionID`, given the extension of each one running or starting; nil if it can.
    static func refusal(forExtension extensionID: String, running: [String]) -> String? {
        if running.count >= sessionLimit { return "Too many hosts are running." }
        return running.count { $0 == extensionID } >= extensionSessionLimit ? "This extension has too many hosts running." : nil
    }

    /// One answer (Firefox's) for a host that is missing, badly registered, or doesn't allow the extension, so an
    /// extension can't find out which apps are installed.
    static func unavailable(_ host: String) -> String { "No such native application \(host)" }

    /// A host name as Chromium and Firefox allow it: lowercase letters, digits and underscores, in dot-separated parts.
    static func isValidHostName(_ name: String) -> Bool {
        guard !name.isEmpty, name.count <= 256 else { return false }
        return name.split(separator: ".", omittingEmptySubsequences: false).allSatisfy { part in
            !part.isEmpty && part.allSatisfy { $0.isASCII && ($0.isLowercase || $0.isNumber || $0 == "_") }
        }
    }

    /// Bytes waiting for one host to read before the helper stops that host. A single message up to `toHostLimit` is
    /// still accepted when nothing waits.
    static let pendingToHostLimit = 16 << 20

    /// A host program must be Developer ID signed and notarised, or from the Mac App Store. Apple's own programs (shells,
    /// interpreters) and free development certificates don't satisfy it.
    static let hostRequirement = "anchor apple generic and ((certificate 1[field.1.2.840.113635.100.6.2.6] exists"
        + " and certificate leaf[field.1.2.840.113635.100.6.1.13] exists and notarized)"
        + " or certificate leaf[field.1.2.840.113635.100.6.1.9] exists)"

    /// Checks a host program on disk: intact, `hostRequirement`, a team, and not an Apple platform binary. Returns the
    /// reason it is refused, or nil.
    static func refusal(forHost executable: URL) -> String? {
        var code: SecStaticCode?
        var requirement: SecRequirement?
        var information: CFDictionary?
        guard SecStaticCodeCreateWithPath(executable as CFURL, [], &code) == errSecSuccess, let code,
              SecRequirementCreateWithString(hostRequirement as CFString, [], &requirement) == errSecSuccess, let requirement,
              SecStaticCodeCheckValidity(code, SecCSFlags(rawValue: kSecCSCheckAllArchitectures | kSecCSStrictValidate), requirement) == errSecSuccess,
              SecCodeCopySigningInformation(code, SecCSFlags(rawValue: kSecCSSigningInformation), &information) == errSecSuccess,
              let info = information as? [String: Any]
        else { return "The host program is not signed by an identified developer and notarised." }
        guard let team = info[kSecCodeInfoTeamIdentifier as String] as? String, !team.isEmpty,
              info[kSecCodeInfoPlatformIdentifier as String] == nil
        else { return "The host program is not a developer's own program." }
        return nil
    }

    /// Checks the started host process itself, closing the gap between checking the file and starting it.
    static func runningHostSatisfiesRequirement(_ pid: pid_t) -> Bool {
        var code: SecCode?
        var requirement: SecRequirement?
        guard SecCodeCopyGuestWithAttributes(nil, [kSecGuestAttributePid: pid] as CFDictionary, [], &code) == errSecSuccess, let code,
              SecRequirementCreateWithString(hostRequirement as CFString, [], &requirement) == errSecSuccess, let requirement
        else { return false }
        return SecCodeCheckValidity(code, [], requirement) == errSecSuccess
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
    /// Replies once Saker has handled the message, so a host can't send faster than that for long.
    func receive(_ message: Data, session: String, reply: @escaping @Sendable () -> Void)
    func closed(session: String, reason: String?)
}
