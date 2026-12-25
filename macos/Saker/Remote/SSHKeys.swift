import CryptoKit
import Foundation

/// The key an SFTP server identifies itself with.
struct SSHHostKey: Equatable, Sendable {
    let type: String
    /// The key itself, base64.
    let key: String

    /// As ssh and most hosting providers show it: "SHA256:…".
    var fingerprint: String {
        let digest = SHA256.hash(data: Data(base64Encoded: key) ?? Data())
        return "SHA256:" + Data(digest).base64EncodedString().trimmingCharacters(in: CharacterSet(charactersIn: "="))
    }

    var typeName: String {
        switch type {
        case "ssh-ed25519": "ED25519"
        case "ssh-rsa": "RSA"
        default: type.hasPrefix("ecdsa") ? "ECDSA" : type
        }
    }

    /// A line of `ssh-keyscan` or known_hosts: `host type key`.
    init?(line: some StringProtocol) {
        let parts = line.split(separator: " ")
        guard parts.count >= 3, !line.hasPrefix("#"), let data = Data(base64Encoded: String(parts[2])), data.count > 16,
              ["ssh-ed25519", "ecdsa-sha2-nistp256", "ecdsa-sha2-nistp384", "ecdsa-sha2-nistp521", "ssh-rsa"].contains(String(parts[1])) else { return nil }
        type = String(parts[1])
        key = String(parts[2])
    }

    /// The strongest key a scan found. Only this one is shown and trusted: trusting the others from the same scan would
    /// let someone in between pass on the real key to be checked and use another.
    static func best(inScan output: String) -> SSHHostKey? {
        let keys = output.split(whereSeparator: \.isNewline).compactMap { SSHHostKey(line: $0) }
        return keys.first { $0.type == "ssh-ed25519" } ?? keys.first { $0.type.hasPrefix("ecdsa") } ?? keys.first
    }
}

/// SFTP servers the user has confirmed: the profile's `known_hosts` file, in ssh's own format. A private window keeps its
/// own in memory.
@MainActor
final class SSHTrust {
    static let shared = SSHTrust(file: SyncManager.isTesting ? nil : ProfileStore.shared.directory.appendingPathComponent("known_hosts"))

    private var lines: [String]
    private let file: URL?

    init(file: URL?) {
        self.file = file
        lines = file.flatMap { try? String(contentsOf: $0, encoding: .utf8) }?.split(whereSeparator: \.isNewline).map(String.init) ?? []
    }

    /// The name ssh looks a server up by.
    nonisolated static func name(of address: RemoteAddress) -> String {
        let port = address.port ?? 22
        return port == 22 ? address.host : "[\(address.host)]:\(port)"
    }

    /// The saved line for a server, to give to ssh.
    func line(for address: RemoteAddress) -> String? {
        let name = Self.name(of: address) + " "
        return lines.first { $0.hasPrefix(name) }
    }

    func trust(_ key: SSHHostKey, for address: RemoteAddress) {
        forget(address)
        lines.append("\(Self.name(of: address)) \(key.type) \(key.key)")
        save()
    }

    func forget(_ address: RemoteAddress) {
        let name = Self.name(of: address) + " "
        lines.removeAll { $0.hasPrefix(name) }
        save()
    }

    private func save() {
        guard let file else { return }
        try? Data((lines.joined(separator: "\n") + "\n").utf8).write(to: file, options: .atomic)
    }
}
