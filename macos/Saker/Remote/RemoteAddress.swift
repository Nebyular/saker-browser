import Foundation

/// An address on an FTP, FTPS or SFTP server. Passwords are never part of it.
struct RemoteAddress: Hashable, Sendable {
    enum Scheme: String, CaseIterable, Sendable { case ftp, ftps, sftp }

    let scheme: Scheme
    /// A host name (punycode) or an IP address without brackets.
    let host: String
    let port: Int?
    let user: String?
    /// Percent-encoded, so names that are not UTF-8 survive. Empty is the folder the server starts in; a trailing slash
    /// marks a folder.
    var path: String

    init(scheme: Scheme, host: String, port: Int? = nil, user: String? = nil, path: String = "") {
        self.scheme = scheme
        self.host = host
        self.port = port
        self.user = user
        self.path = path
    }

    init?(_ url: URL) {
        guard let scheme = url.scheme.flatMap({ Scheme(rawValue: $0.lowercased()) }), url.password == nil,
              url.absoluteString.utf8.count <= 8192,
              var host = url.host(percentEncoded: true)?.lowercased(), !host.isEmpty else { return nil }
        if host.hasPrefix("["), host.hasSuffix("]") { host = String(host.dropFirst().dropLast()) }
        guard Self.isValidHost(host) else { return nil }
        if let port = url.port, !(1...65535).contains(port) { return nil }
        let user = url.user(percentEncoded: false).flatMap { $0.isEmpty ? nil : $0 }
        if let user, !Self.isValidUser(user) { return nil }
        let path = url.path(percentEncoded: true)
        // A line break or null byte in a path could add a command of its own.
        guard Self.bytes(of: path).allSatisfy({ $0 >= 0x20 && $0 != 0x7F }) else { return nil }
        self.init(scheme: scheme, host: host, port: url.port, user: user, path: path)
    }

    /// Host names and addresses only: nothing that ssh could take for an option or a pattern.
    static func isValidHost(_ host: String) -> Bool {
        guard host.utf8.count <= 253, let first = host.utf8.first, first != UInt8(ascii: "-") else { return false }
        if host.contains(":") { return host.utf8.allSatisfy { ($0 as UInt8).isHexDigit || $0 == UInt8(ascii: ":") || $0 == UInt8(ascii: ".") } }
        return host.utf8.allSatisfy { $0.isLetterOrDigit || $0 == UInt8(ascii: "-") || $0 == UInt8(ascii: ".") || $0 == UInt8(ascii: "_") }
    }

    static func isValidUser(_ user: String) -> Bool {
        !user.isEmpty && user.utf8.count <= 128 && !user.hasPrefix("-") && user.utf8.allSatisfy { $0 >= 0x20 && $0 != 0x7F }
    }

    var hostAndPort: String { (host.contains(":") ? "[\(host)]" : host) + (port.map { ":\($0)" } ?? "") }

    var url: URL {
        let sign = user.flatMap { $0.addingPercentEncoding(withAllowedCharacters: .alphanumerics) }.map { $0 + "@" } ?? ""
        // Whatever the path is, it never runs on from the host's name.
        let slash = path.isEmpty || path.hasPrefix("/") ? "" : "/"
        return URL(string: "\(scheme.rawValue)://\(sign)\(hostAndPort)\(slash)\(path)") ?? URL(string: "about:blank")!
    }

    /// Tabs share one sign-in for a server.
    var server: RemoteAddress { RemoteAddress(scheme: scheme, host: host, port: port, user: user) }

    // MARK: Paths

    var isFolderPath: Bool { path.isEmpty || path.hasSuffix("/") }

    /// The names in the path, percent-encoded.
    private var parts: [Substring] { path.split(separator: "/") }

    var name: String { parts.last.map { Self.displayName(Self.bytes(of: String($0))) } ?? host }

    /// The folders down to this address, for the path bar: name and address.
    var trail: [(name: String, address: RemoteAddress)] {
        var result = [(host, with(path: "/"))]
        for index in parts.indices {
            let isLast = index == parts.count - 1
            result.append((Self.displayName(Self.bytes(of: String(parts[index]))),
                           with(path: "/" + parts[...index].joined(separator: "/") + (isLast && !isFolderPath ? "" : "/"))))
        }
        return result
    }

    var parent: RemoteAddress? {
        parts.isEmpty ? nil : with(path: "/" + parts.dropLast().map { $0 + "/" }.joined())
    }

    func child(_ entry: RemoteEntry) -> RemoteAddress {
        with(path: (path.hasSuffix("/") ? path : path + "/") + Self.encode(entry.rawName) + (entry.kind == .folder ? "/" : ""))
    }

    func with(path: String) -> RemoteAddress {
        var copy = self
        copy.path = path
        return copy
    }

    // MARK: Names

    static func bytes(of encoded: String) -> [UInt8] {
        var result: [UInt8] = []
        var bytes = Array(encoded.utf8)[...]
        while let byte = bytes.popFirst() {
            if byte == UInt8(ascii: "%"), bytes.count >= 2,
               let value = UInt8(String(decoding: bytes.prefix(2), as: UTF8.self), radix: 16) {
                result.append(value)
                bytes = bytes.dropFirst(2)
            } else { result.append(byte) }
        }
        return result
    }

    static func encode(_ bytes: [UInt8]) -> String {
        bytes.map { $0.isLetterOrDigit || "-._~".utf8.contains($0) ? String(UnicodeScalar($0)) : String(format: "%%%02X", $0) }.joined()
    }

    /// Encodes a whole path, keeping its slashes.
    static func encodePath(_ bytes: [UInt8]) -> String {
        bytes.split(separator: UInt8(ascii: "/"), omittingEmptySubsequences: false).map { encode(Array($0)) }.joined(separator: "/")
    }

    /// A name to show: without control characters, line breaks (which can push the end out of view) or marks that reverse text, which can disguise a file's type.
    static func displayName(_ bytes: [UInt8]) -> String {
        let text = String(validating: bytes, as: UTF8.self) ?? String(bytes: bytes, encoding: .isoLatin1) ?? "?"
        return String(String.UnicodeScalarView(text.unicodeScalars.filter {
            !CharacterSet.controlCharacters.contains($0) && !CharacterSet.newlines.contains($0) && !(0x202A...0x202E).contains($0.value) && !(0x2066...0x2069).contains($0.value)
                && ![0x200E, 0x200F, 0x061C].contains($0.value)
        }))
    }
}

extension UInt8 {
    var isDigit: Bool { (0x30...0x39).contains(self) }
    var isLetterOrDigit: Bool { isDigit || (0x41...0x5A).contains(self) || (0x61...0x7A).contains(self) }
    var isHexDigit: Bool { isDigit || (0x41...0x46).contains(self) || (0x61...0x66).contains(self) }
}

/// A file or folder in a listing.
struct RemoteEntry: Identifiable, Equatable, Sendable {
    enum Kind: Sendable { case folder, file, link }
    let rawName: [UInt8]
    /// Worked out once: a listing can have very many.
    let name: String
    let kind: Kind
    var size: Int64?
    var modified: Date?

    var id: [UInt8] { rawName }

    /// Nil for names that are not one plain name: "." and "..", or anything with a slash or control character.
    init?(rawName: [UInt8], kind: Kind, size: Int64? = nil, modified: Date? = nil) {
        guard !rawName.isEmpty, rawName.count <= 1024, rawName != [0x2E], rawName != [0x2E, 0x2E],
              rawName.allSatisfy({ $0 >= 0x20 && $0 != 0x7F && $0 != UInt8(ascii: "/") }) else { return nil }
        self.rawName = rawName
        name = RemoteAddress.displayName(rawName)
        self.kind = kind
        self.size = kind == .file ? size : nil
        self.modified = modified
    }
}

struct RemoteCredentials: Equatable, Sendable {
    var user: String
    var password = ""
    /// The contents of a private key file (SFTP); `password` is then its passphrase.
    var privateKey: Data?
}

enum RemoteError: LocalizedError, Equatable {
    /// The server wants a user name and password; true when the ones given were refused.
    case signInNeeded(refused: Bool)
    case unknownHost(SSHHostKey)
    case changedHost
    /// This Mac uses a proxy that Saker can't use for the server.
    case proxyInTheWay
    case notFound
    case failed(String)

    var errorDescription: String? {
        switch self {
        case .signInNeeded(let refused): refused ? "The server refused the user name or password." : "The server asks you to sign in."
        case .unknownHost: "The server's identity has not been confirmed."
        case .changedHost: "The server's identity has changed."
        case .proxyInTheWay: "This Mac uses a proxy that Saker can't use for this server."
        case .notFound: "There is no such file or folder on the server, or you can't open it."
        case .failed(let message): message
        }
    }
}
