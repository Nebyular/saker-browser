import Foundation
import Synchronization

/// Reads FTP and FTPS servers through the system's libcurl. Each request signs in afresh, which every server accepts.
final class FTPClient: Sendable {
    let address: RemoteAddress
    let credentials: RemoteCredentials?
    /// Tests only: a certificate authority besides the system's.
    let caFile: String?
    /// How an ftps:// server without a port was reached: port 990 first, then TLS on the ordinary port. Never unencrypted.
    private let found = Mutex<SakerFTPSecurity?>(nil)

    static let listingLimit = 16 << 20

    init(address: RemoteAddress, credentials: RemoteCredentials?, caFile: String? = nil) {
        self.address = address
        self.credentials = credentials
        self.caFile = caFile
    }

    /// Passed through libcurl to its callbacks.
    private final class Transfer: Sendable {
        let write: @Sendable (UnsafeRawBufferPointer) -> Bool
        let progress: @Sendable (Int64, Int64) -> Void
        let stopped = Atomic(false)
        init(write: @escaping @Sendable (UnsafeRawBufferPointer) -> Bool, progress: @escaping @Sendable (Int64, Int64) -> Void) {
            self.write = write
            self.progress = progress
        }
    }

    // MARK: Requests

    /// The size and date of a file, or nil if `path` is not one.
    func info(_ path: String) async throws -> (size: Int64, modified: Date?)? {
        do {
            let result = try await perform(path, infoOnly: true)
            guard result.size >= 0 else { return nil }
            return (result.size, result.modified > 0 ? Date(timeIntervalSince1970: TimeInterval(result.modified)) : nil)
        } catch RemoteError.notFound { return nil }
    }

    func list(_ path: String) async throws -> [RemoteEntry] {
        let folder = path.hasSuffix("/") ? path : path + "/"
        do {
            // The modern listing has one exact format; older servers only have LIST.
            return FTPListing.parseMLSD(try await read(folder, command: "MLSD"))
        } catch let error as RemoteError {
            switch error {
            case .notFound, .failed: return FTPListing.parseLIST(try await read(folder, command: nil), now: Date())
            default: throw error
            }
        }
    }

    private func read(_ path: String, command: String?) async throws -> Data {
        let data = Mutex(Data())
        try await perform(path, command: command) { bytes in
            data.withLock { data in
                guard data.count + bytes.count <= Self.listingLimit else { return false }
                data.append(contentsOf: bytes)
                return true
            }
        }
        return data.withLock { $0 }
    }

    /// Downloads to `file`, going on from `offset` if the file on the server is still the one it began with.
    func download(_ path: String, to file: URL, offset: Int64, expected: (size: Int64?, modified: Date?),
                  progress: @escaping @Sendable (Int64, Int64) -> Void) async throws {
        var start: Int64 = 0
        if offset > 0, let now = try await info(path), now.size >= offset, expected.size == nil || expected.size == now.size,
           expected.modified == nil || now.modified == nil || abs(expected.modified!.timeIntervalSince(now.modified!)) < 1 {
            if now.size == offset { return }
            start = offset
        }
        let handle = try RemoteFile.open(file, from: start)
        defer { try? handle.close() }
        let writeFailed = Atomic(false)
        let start_ = start
        do {
            try await perform(path, resumeFrom: start, write: { bytes in
                do { try handle.write(contentsOf: Data(bytes)); return true } catch { writeFailed.store(true, ordering: .relaxed); return false }
            }, progress: { received, total in progress(start_ + received, total > 0 ? start_ + total : -1) })
        } catch {
            throw writeFailed.load(ordering: .relaxed) ? RemoteError.failed("The file could not be saved. Check the free space on this Mac.") : error
        }
    }

    @discardableResult
    private func perform(_ path: String, command: String? = nil, infoOnly: Bool = false, resumeFrom: Int64 = 0,
                         write: @escaping @Sendable (UnsafeRawBufferPointer) -> Bool = { _ in true },
                         progress: @escaping @Sendable (Int64, Int64) -> Void = { _, _ in }) async throws -> SakerFTPResult {
        let transfer = Transfer(write: write, progress: progress)
        func once(_ security: SakerFTPSecurity, timeout: Int) async -> SakerFTPResult {
            // ftps:// tells libcurl to use TLS from the start; TLS on the ordinary port begins as ftp://.
            let scheme = security == SakerFTPImplicitTLS ? "ftps" : "ftp"
            let port = address.port ?? (security == SakerFTPImplicitTLS ? 990 : 21)
            let host = address.host.contains(":") ? "[\(address.host)]" : address.host
            let url = "\(scheme)://\(host):\(port)\(path.hasPrefix("/") ? path : "/" + path)"
            return await withTaskCancellationHandler {
                await withCheckedContinuation { continuation in
                    DispatchQueue.global(qos: .userInitiated).async { [credentials, caFile] in
                        continuation.resume(returning: Self.run(url: url, credentials: credentials, security: security, command: command, infoOnly: infoOnly,
                                                                resumeFrom: resumeFrom, caFile: caFile, timeout: timeout, transfer: transfer))
                    }
                }
            } onCancel: { transfer.stopped.store(true, ordering: .relaxed) }
        }

        let result: SakerFTPResult
        switch address.scheme {
        case .ftp:
            result = await once(SakerFTPPlain, timeout: 20)
        case .ftps where address.port == 990:
            result = await once(SakerFTPImplicitTLS, timeout: 20)
        case .ftps where address.port != nil:
            result = await once(SakerFTPExplicitTLS, timeout: 20)
        default:
            if let known = found.withLock({ $0 }) {
                result = await once(known, timeout: 20)
            } else {
                let first = await once(SakerFTPImplicitTLS, timeout: 6)
                // 7: refused, 28: no answer. Any other result came from a server on port 990.
                if first.code == 7 || first.code == 28 {
                    result = await once(SakerFTPExplicitTLS, timeout: 20)
                    if result.code == 0 { found.withLock { $0 = SakerFTPExplicitTLS } }
                } else {
                    result = first
                    if result.code == 0 { found.withLock { $0 = SakerFTPImplicitTLS } }
                }
            }
        }
        try Task.checkCancellation()
        guard result.code != 0 else { return result }
        throw error(for: result)
    }

    private static func run(url: String, credentials: RemoteCredentials?, security: SakerFTPSecurity, command: String?, infoOnly: Bool,
                            resumeFrom: Int64, caFile: String?, timeout: Int, transfer: Transfer) -> SakerFTPResult {
        // libcurl copies its strings, but they must last until the request has started.
        func copy(_ text: String?) -> UnsafeMutablePointer<CChar>? { text.map { strdup($0) } }
        let url = copy(url), user = copy(credentials?.user), password = copy(credentials?.password), command = copy(command), caFile = copy(caFile)
        defer {
            if let password { memset_s(password, strlen(password), 0, strlen(password)) }
            [url, user, password, command, caFile].forEach { free($0) }
        }
        var request = SakerFTPRequest()
        request.url = UnsafePointer(url)
        request.user = UnsafePointer(user)
        request.password = UnsafePointer(password)
        request.security = security
        request.command = UnsafePointer(command)
        request.infoOnly = infoOnly ? 1 : 0
        request.resumeFrom = resumeFrom
        request.caFile = UnsafePointer(caFile)
        request.connectTimeout = timeout
        request.context = Unmanaged.passUnretained(transfer).toOpaque()
        request.write = { bytes, length, context in
            let transfer = Unmanaged<Transfer>.fromOpaque(context!).takeUnretainedValue()
            return transfer.write(UnsafeRawBufferPointer(start: bytes, count: length)) ? length : 0
        }
        request.progress = { received, expected, context in
            let transfer = Unmanaged<Transfer>.fromOpaque(context!).takeUnretainedValue()
            if transfer.stopped.load(ordering: .relaxed) { return 1 }
            if received > 0 { transfer.progress(received, expected) }
            return 0
        }
        return withExtendedLifetime(transfer) { SakerFTPPerform(&request) }
    }

    /// Plain words for libcurl's result codes.
    private func error(for result: SakerFTPResult) -> RemoteError {
        let detail = withUnsafeBytes(of: result.message) { String(decoding: $0.prefix { $0 != 0 }, as: UTF8.self) }
        switch result.code {
        case 67: return .signInNeeded(refused: credentials != nil)
        // 530: the server wants a sign-in before it answers.
        case _ where result.response == 530: return .signInNeeded(refused: credentials != nil)
        case 9, 19, 78: return .notFound
        case 21 where result.response == 550: return .notFound
        case 6: return .failed("The server \(address.host) could not be found.")
        case 7: return .failed("\(address.host) didn't accept the connection.")
        case 28: return .failed("\(address.host) took too long to answer.")
        case 60: return .failed("This Mac doesn't trust the certificate of \(address.host), so Saker didn't sign in.")
        case 35, 64: return .failed("\(address.host) doesn't offer a secure connection Saker can use.")
        default: return .failed("The server's answer could not be used: \(detail)")
        }
    }
}

/// Files being downloaded to.
enum RemoteFile {
    static func open(_ file: URL, from offset: Int64) throws -> FileHandle {
        if !FileManager.default.fileExists(atPath: file.path) { _ = FileManager.default.createFile(atPath: file.path, contents: nil) }
        do {
            let handle = try FileHandle(forWritingTo: file)
            try handle.truncate(atOffset: UInt64(offset))
            return handle
        } catch { throw RemoteError.failed("The file could not be saved.") }
    }
}

/// FTP's folder listings.
enum FTPListing {
    static let entryLimit = 100_000

    private static func lines(_ data: Data) -> [[UInt8]] {
        data.split(whereSeparator: { $0 == 0x0A || $0 == 0x0D }).prefix(entryLimit).map(Array.init)
    }

    /// RFC 3659: `type=file;size=6;modify=20261225021900; name`.
    static func parseMLSD(_ data: Data) -> [RemoteEntry] {
        lines(data).compactMap { line in
            guard let space = line.firstIndex(of: 0x20) else { return nil }
            var facts: [String: String] = [:]
            for fact in String(decoding: line[..<space], as: UTF8.self).split(separator: ";") {
                let pair = fact.split(separator: "=", maxSplits: 1)
                if pair.count == 2 { facts[pair[0].lowercased()] = String(pair[1]) }
            }
            let type = facts["type"]?.lowercased() ?? "file"
            let kind: RemoteEntry.Kind
            if type == "dir" { kind = .folder } else if type == "file" { kind = .file } else if type.hasPrefix("os.unix=s") { kind = .link } else { return nil }
            return RemoteEntry(rawName: Array(line[(space + 1)...]), kind: kind, size: facts["size"].flatMap(Int64.init), modified: facts["modify"].flatMap(date))
        }
    }

    private static func date(_ text: String) -> Date? {
        let digits = text.prefix { $0.isASCII && $0.isNumber }
        guard digits.count == 14 else { return nil }
        let n = Array(digits)
        func number(_ range: Range<Int>) -> Int { Int(String(n[range])) ?? 0 }
        return utc.date(from: DateComponents(year: number(0..<4), month: number(4..<6), day: number(6..<8),
                                             hour: number(8..<10), minute: number(10..<12), second: number(12..<14)))
    }

    private static let utc: Calendar = {
        var calendar = Calendar(identifier: .gregorian)
        calendar.timeZone = TimeZone(identifier: "UTC")!
        return calendar
    }()

    /// The usual LIST formats: `ls -l`, and the one of Windows servers.
    static func parseLIST(_ data: Data, now: Date) -> [RemoteEntry] {
        lines(data).compactMap { unix($0, now: now) ?? dos($0) }
    }

    /// The first `count` words, and what follows the space after them, unchanged.
    private static func words(_ line: [UInt8], _ count: Int) -> (words: [String], rest: [UInt8])? {
        var words: [String] = [], index = 0
        while words.count < count {
            while index < line.count, line[index] == 0x20 || line[index] == 0x09 { index += 1 }
            let start = index
            while index < line.count, line[index] != 0x20, line[index] != 0x09 { index += 1 }
            guard index > start else { return nil }
            words.append(String(decoding: line[start..<index], as: UTF8.self))
        }
        guard index + 1 < line.count else { return nil }
        return (words, Array(line[(index + 1)...]))
    }

    private static let months = ["jan", "feb", "mar", "apr", "may", "jun", "jul", "aug", "sep", "oct", "nov", "dec"]

    private static func unix(_ line: [UInt8], now: Date) -> RemoteEntry? {
        guard let first = line.first, [UInt8(ascii: "-"), UInt8(ascii: "d"), UInt8(ascii: "l")].contains(first) else { return nil }
        // permissions links owner group size month day time-or-year name; some servers leave out the group.
        for count in [8, 7] {
            guard let (words, rest) = words(line, count), let month = months.firstIndex(of: words[count - 3].lowercased()),
                  let day = Int(words[count - 2]), let size = Int64(words[count - 4]) else { continue }
            var date = DateComponents(month: month + 1, day: day)
            let last = words[count - 1]
            let clock = last.split(separator: ":").compactMap { Int($0) }
            if clock.count == 2 {
                date.hour = clock[0]
                date.minute = clock[1]
                date.year = utc.component(.year, from: now)
                // Without a year the date is within the last twelve months.
                if let guess = utc.date(from: date), guess > now.addingTimeInterval(86_400) { date.year! -= 1 }
            } else { date.year = Int(last) }
            var name = rest
            let kind: RemoteEntry.Kind = first == UInt8(ascii: "d") ? .folder : first == UInt8(ascii: "l") ? .link : .file
            if kind == .link, let arrow = name.firstRange(of: Array(" -> ".utf8)) { name = Array(name[..<arrow.lowerBound]) }
            return RemoteEntry(rawName: name, kind: kind, size: size, modified: utc.date(from: date))
        }
        return nil
    }

    /// `12-25-26  01:19PM  <DIR>  name`.
    private static func dos(_ line: [UInt8]) -> RemoteEntry? {
        guard let (words, rest) = words(line, 3) else { return nil }
        let day = words[0].split(separator: "-").compactMap { Int($0) }
        guard day.count == 3, words[1].contains(":") else { return nil }
        let isFolder = words[2].uppercased() == "<DIR>"
        guard isFolder || Int64(words[2]) != nil else { return nil }
        let time = words[1].uppercased(), clock = time.prefix(5).split(separator: ":").compactMap { Int($0) }
        var date = DateComponents(year: day[2] < 100 ? 2000 + day[2] : day[2], month: day[0], day: day[1])
        if clock.count == 2 {
            date.hour = time.hasSuffix("PM") ? clock[0] % 12 + 12 : time.hasSuffix("AM") ? clock[0] % 12 : clock[0]
            date.minute = clock[1]
        }
        return RemoteEntry(rawName: Array(rest.drop { $0 == 0x20 }), kind: isFolder ? .folder : .file, size: Int64(words[2]), modified: utc.date(from: date))
    }
}
