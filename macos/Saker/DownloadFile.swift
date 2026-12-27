import Foundation

/// Which file on disk is meant, whatever its name is now: another download, website or app can take a name once the first
/// file has been moved or deleted.
struct FileIdentity: Codable, Equatable, Sendable {
    var number: UInt64
    /// When the file was made, in nanoseconds since 1970; 0 if the disk doesn't say. Apps that save by replacing the file
    /// keep this, and so does moving to a new Mac.
    var created: Int64

    init(_ info: stat) {
        number = info.st_ino
        created = Int64(info.st_birthtimespec.tv_sec) * 1_000_000_000 + Int64(info.st_birthtimespec.tv_nsec)
    }

    /// Nil unless there is an ordinary file (never a link) at `url`.
    init?(of url: URL) {
        var info = stat()
        guard lstat(url.path, &info) == 0, info.st_mode & S_IFMT == S_IFREG else { return nil }
        self.init(info)
    }

    func matches(_ other: FileIdentity) -> Bool { number == other.number || (created != 0 && created == other.created) }

    /// Whether macOS's quarantine mark names Saker as the app that made the file.
    static func isMadeBySaker(_ url: URL) -> Bool {
        let mark = (try? url.resourceValues(forKeys: [.quarantinePropertiesKey]))?.quarantineProperties
        return mark?[kLSQuarantineAgentNameKey as String] as? String == "Saker"
    }

    /// What is at a path now. `hidden`: the sandbox doesn't let Saker look (a folder chosen before a restart).
    enum Presence { case same, other, gone, hidden }

    static func presence(of identity: FileIdentity?, at url: URL) -> Presence {
        var info = stat()
        guard lstat(url.path, &info) == 0 else { return errno == ENOENT || errno == ENOTDIR ? .gone : .hidden }
        guard let identity, info.st_mode & S_IFMT == S_IFREG else { return .other }
        return identity.matches(FileIdentity(info)) ? .same : .other
    }
}

/// A file a download made: written to only while it is still the same file.
struct DownloadFile: Equatable, Sendable {
    let url: URL
    let identity: FileIdentity

    static let changed = RemoteError.failed("The unfinished file was moved or replaced. Try again to start from the beginning.")
    private static let unsaved = RemoteError.failed("The file could not be saved.")

    init(url: URL, identity: FileIdentity) {
        self.url = url
        self.identity = identity
    }

    /// The file at `url` now.
    init?(existing url: URL) {
        guard let identity = FileIdentity(of: url) else { return nil }
        self.init(url: url, identity: identity)
    }

    /// Makes an empty file, which keeps the name. Fails if there is anything at `url` already.
    static func create(at url: URL) throws -> DownloadFile {
        let file = Darwin.open(url.path, O_WRONLY | O_CREAT | O_EXCL | O_NOFOLLOW | O_CLOEXEC, 0o644)
        guard file >= 0 else { throw errno == EEXIST ? CocoaError(.fileWriteFileExists) : unsaved }
        defer { Darwin.close(file) }
        var info = stat()
        guard fstat(file, &info) == 0 else { throw unsaved }
        return DownloadFile(url: url, identity: FileIdentity(info))
    }

    /// The same under a free name in `folder`.
    static func create(in folder: URL, for suggested: String, taken: Set<String> = []) throws -> DownloadFile {
        for _ in 0..<100 {
            do { return try create(at: DownloadNaming.uniqueDestination(in: folder, for: suggested, taken: taken)) } catch let error as CocoaError where error.code == .fileWriteFileExists {
                // Another file took the name in between.
            }
        }
        throw unsaved
    }

    var isHere: Bool { FileIdentity.presence(of: identity, at: url) == .same }
    var size: Int64? { isHere ? DownloadResume.size(of: url) : nil }

    /// Opens the file to write from `offset`, dropping anything after it.
    func open(from offset: Int64) throws -> FileHandle {
        let file = Darwin.open(url.path, O_RDWR | O_NOFOLLOW | O_CLOEXEC)
        guard file >= 0 else { throw errno == ENOENT ? Self.changed : Self.unsaved }
        let handle = FileHandle(fileDescriptor: file, closeOnDealloc: true)
        var info = stat()
        guard fstat(file, &info) == 0, info.st_mode & S_IFMT == S_IFREG, identity.matches(FileIdentity(info)) else { throw Self.changed }
        guard info.st_size >= offset else { throw CocoaError(.fileReadCorruptFile) }
        do {
            try handle.truncate(atOffset: UInt64(offset))
            try handle.seek(toOffset: UInt64(offset))
        } catch { throw Self.unsaved }
        return handle
    }
}

/// Saker's temporary files that hold a website's content. Each running Saker has a folder of its own, removed when it quits
/// or, after a crash, by the next one to start.
enum PrivateTemporaryFiles {
    private static let prefix = "saker-private-"
    private static let root = FileManager.default.temporaryDirectory

    /// A new path in this Saker's folder.
    static func path(_ name: String) -> URL {
        let folder = root.appendingPathComponent("\(prefix)\(getpid())", isDirectory: true)
        try? FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true, attributes: [.posixPermissions: 0o700])
        return folder.appendingPathComponent(name)
    }

    static func removeOwn() { try? FileManager.default.removeItem(at: root.appendingPathComponent("\(prefix)\(getpid())", isDirectory: true)) }

    /// Removes what Sakers that no longer run left behind, and what versions up to 0.1.2 left beside these folders.
    static func removeLeftovers(in root: URL = root) {
        for item in (try? FileManager.default.contentsOfDirectory(at: root, includingPropertiesForKeys: [.contentModificationDateKey])) ?? [] {
            let name = item.lastPathComponent
            if name.hasPrefix(prefix) {
                guard let process = Int32(name.dropFirst(prefix.count)), process != getpid(), kill(process, 0) != 0, errno == ESRCH else { continue }
            } else {
                let isOld = name.hasPrefix("pdf-") && item.pathExtension == "pdf" || UUID(uuidString: String(name.prefix(36))) != nil && item.pathExtension == "part"
                // Another Saker of an earlier version may still be using a new one.
                guard isOld, let changed = (try? item.resourceValues(forKeys: [.contentModificationDateKey]))?.contentModificationDate,
                      changed.timeIntervalSinceNow < -86_400 else { continue }
            }
            try? FileManager.default.removeItem(at: item)
        }
    }
}
