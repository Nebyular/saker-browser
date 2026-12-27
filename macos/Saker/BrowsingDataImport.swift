import Compression
import Foundation

/// Reads browsing data exported by other browsers, with Windows' rules: Safari's "Export Browsing Data" ZIP (its
/// bookmarks HTML, with the Reading List kept apart, and its history JSON), a history JSON on its own (Safari schema
/// version 1, or Chrome's "Browser History" export), or a bookmarks HTML file. Nothing is written here; ProfileStore
/// merges the result.
enum BrowsingDataImport {
    struct Visit: Equatable, Sendable {
        var url: String
        var title: String
        var visited: Date
    }

    struct Payload: Equatable, Sendable {
        var bookmarks: BookmarkHTML.ImportResult?
        var visits: [Visit] = []
        /// History records that were not usable (not web pages, missing dates, or never visited).
        var skippedVisits = 0
        var sources: [String] = []
    }

    enum ImportError: Error, Equatable {
        case unsupportedFile, unsupportedHistory, tooLarge, damagedArchive, nothingToImport
    }

    static let historyLimit = 200_000
    /// Visits dated later than this from now are left out: they would push real ones out of history.
    static let clockTolerance: TimeInterval = 300
    static let textLimit = 20 * 1024 * 1024
    static let archiveLimit = 64 * 1024 * 1024

    /// Reads a file the user chose.
    static func read(_ file: URL) throws -> Payload {
        let size = (try? file.resourceValues(forKeys: [.fileSizeKey]).fileSize) ?? 0
        switch file.pathExtension.lowercased() {
        case "zip":
            guard size <= archiveLimit else { throw ImportError.tooLarge }
            return try readArchive(try Data(contentsOf: file))
        case "json":
            guard size <= textLimit else { throw ImportError.tooLarge }
            var payload = Payload()
            let (visits, skipped, source) = try parseHistory(try Data(contentsOf: file))
            payload.visits = visits
            payload.skippedVisits = skipped
            payload.sources = [source]
            return payload
        case "html", "htm":
            guard size <= textLimit else { throw ImportError.tooLarge }
            return Payload(bookmarks: try BookmarkHTML.parse(String(decoding: try Data(contentsOf: file), as: UTF8.self)),
                           sources: ["Bookmarks file"])
        default:
            throw ImportError.unsupportedFile
        }
    }

    /// Safari's export ZIP: every bookmarks HTML and history JSON inside it. Other files (passwords, cards,
    /// extension lists) are left unread.
    static func readArchive(_ data: Data) throws -> Payload {
        var payload = Payload()
        var folders = Set<String>()
        // One copy for all entries, not one for each.
        let bytes = [UInt8](data)
        for entry in try ZipReader.entries(in: bytes) {
            let name = entry.name.lowercased()
            if name.hasSuffix(".html") || name.hasSuffix(".htm") {
                let result = try BookmarkHTML.parse(String(decoding: try ZipReader.contents(of: entry, in: bytes), as: UTF8.self))
                if var existing = payload.bookmarks {
                    existing.entries += result.entries
                    existing.readingList += result.readingList
                    existing.skipped += result.skipped
                    payload.bookmarks = existing
                    // The limits are for the whole export, not for each file in it.
                    guard existing.entries.count + existing.readingList.count <= BookmarkHTML.bookmarkLimit else { throw BookmarkHTML.ImportError.tooManyBookmarks }
                    folders.formUnion(result.entries.map(\.folder))
                    guard folders.count <= BookmarkHTML.folderLimit else { throw BookmarkHTML.ImportError.tooManyFolders }
                } else {
                    payload.bookmarks = result
                    folders = Set(result.entries.map(\.folder))
                }
            } else if name.hasSuffix(".json") {
                // Only history JSON is read; anything else in the export is left alone.
                let contents = try ZipReader.contents(of: entry, in: bytes)
                guard let (visits, skipped, _) = try? parseHistory(contents) else { continue }
                payload.visits += visits
                payload.skippedVisits += skipped
                guard payload.visits.count + payload.skippedVisits <= historyLimit else { throw ImportError.tooLarge }
            }
        }
        guard payload.bookmarks != nil || !payload.visits.isEmpty || payload.skippedVisits > 0 else {
            throw ImportError.nothingToImport
        }
        payload.sources = ["Safari export"]
        return payload
    }

    /// Safari history JSON (schema version 1) or Chrome's "Browser History" export.
    static func parseHistory(_ data: Data) throws -> (visits: [Visit], skipped: Int, source: String) {
        guard data.count <= textLimit,
              let root = try? JSONSerialization.jsonObject(with: data) as? [String: Any] else { throw ImportError.unsupportedHistory }
        let items: [Any]
        let safari: Bool
        if let metadata = root["metadata"] as? [String: Any] {
            guard metadata["data_type"] as? String == "history", (metadata["schema_version"] as? NSNumber)?.intValue == 1,
                  metadata["browser_name"] is String, let list = root["history"] as? [Any] else {
                throw ImportError.unsupportedHistory
            }
            items = list
            safari = true
        } else if let list = root["Browser History"] as? [Any] {
            items = list
            safari = false
        } else {
            throw ImportError.unsupportedHistory
        }
        guard items.count <= historyLimit else { throw ImportError.tooLarge }
        var visits: [Visit] = []
        var skipped = 0
        let latest = Date().addingTimeInterval(clockTolerance)
        for case let item as [String: Any] in items {
            if safari, ((item["visits_count"] ?? item["visit_count"]) as? NSNumber)?.int64Value ?? 0 < 1 { skipped += 1; continue }
            guard let text = item["url"] as? String, let url = URL(string: text), let address = BrowsingDataRules.storable(url),
                  let microseconds = (item["time_usec"] as? NSNumber)?.int64Value, microseconds > 0 else { skipped += 1; continue }
            let visited = Date(timeIntervalSince1970: Double(microseconds) / 1_000_000)
            guard visited <= latest else { skipped += 1; continue }
            visits.append(Visit(url: address, title: BrowsingDataRules.title((item["title"] as? String) ?? ""),
                                visited: visited))
        }
        skipped += items.count - items.filter { $0 is [String: Any] }.count
        return (visits, skipped, safari ? "Safari history" : "Chrome history")
    }
}

/// Just enough ZIP reading for browser exports: stored and deflated entries, with limits on entry count, sizes and
/// expansion, and no encrypted, spanned or ZIP64 archives.
enum ZipReader {
    struct Entry: Equatable, Sendable {
        var name: String
        var method: UInt16
        var compressedSize: Int
        var size: Int
        var localHeader: Int
    }

    struct Limits: Sendable {
        var entries: Int
        var entrySize: Int
        var totalSize: Int
        /// Browsing data exports.
        static let exports = Limits(entries: 1024, entrySize: 20 * 1024 * 1024, totalSize: 128 * 1024 * 1024)
        /// Extension packages (1Password's Firefox package has about 1,000 files and 44 MB).
        static let extensions = Limits(entries: 8192, entrySize: 64 * 1024 * 1024, totalSize: 256 * 1024 * 1024)
    }

    static let entryLimit = Limits.exports.entries
    static let entrySizeLimit = Limits.exports.entrySize
    static let totalSizeLimit = Limits.exports.totalSize

    static func entries(in data: Data, limits: Limits = .exports) throws -> [Entry] {
        try entries(in: [UInt8](data), limits: limits)
    }

    static func entries(in bytes: [UInt8], limits: Limits = .exports) throws -> [Entry] {
        func u16(_ at: Int) throws -> Int {
            guard at >= 0, at + 2 <= bytes.count else { throw BrowsingDataImport.ImportError.damagedArchive }
            return Int(bytes[at]) | Int(bytes[at + 1]) << 8
        }
        func u32(_ at: Int) throws -> Int {
            let low = try u16(at), high = try u16(at + 2)
            return low | high << 16
        }

        // The end-of-central-directory record is within the last 64 KiB plus its own 22 bytes.
        var end = -1
        var position = bytes.count - 22
        while position >= max(0, bytes.count - 22 - 65_535) {
            if try u32(position) == 0x0605_4B50 { end = position; break }
            position -= 1
        }
        guard end >= 0 else { throw BrowsingDataImport.ImportError.damagedArchive }
        let count = try u16(end + 10)
        var cursor = try u32(end + 16)
        guard count <= limits.entries, try u16(end + 4) == 0, cursor < bytes.count else { throw BrowsingDataImport.ImportError.damagedArchive }

        var result: [Entry] = []
        var total = 0
        for _ in 0..<count {
            guard try u32(cursor) == 0x0201_4B50 else { throw BrowsingDataImport.ImportError.damagedArchive }
            let flags = try u16(cursor + 8)
            let method = UInt16(try u16(cursor + 10))
            let compressed = try u32(cursor + 20)
            let size = try u32(cursor + 24)
            let nameLength = try u16(cursor + 28)
            let extraLength = try u16(cursor + 30)
            let commentLength = try u16(cursor + 32)
            let local = try u32(cursor + 42)
            guard cursor + 46 + nameLength <= bytes.count else { throw BrowsingDataImport.ImportError.damagedArchive }
            let name = String(decoding: bytes[(cursor + 46)..<(cursor + 46 + nameLength)], as: UTF8.self)
            cursor += 46 + nameLength + extraLength + commentLength
            // Encrypted entries and ZIP64 sizes are refused.
            guard flags & 1 == 0, compressed != 0xFFFF_FFFF, size != 0xFFFF_FFFF, local < bytes.count else {
                throw BrowsingDataImport.ImportError.damagedArchive
            }
            // Folders, and paths that try to leave the archive, are skipped: nothing is written to disk anyway.
            if name.hasSuffix("/") || name.contains("..") || name.hasPrefix("/") { continue }
            guard size <= limits.entrySize else { throw BrowsingDataImport.ImportError.tooLarge }
            total += size
            guard total <= limits.totalSize else { throw BrowsingDataImport.ImportError.tooLarge }
            result.append(Entry(name: name, method: method, compressedSize: compressed, size: size, localHeader: local))
        }
        return result
    }

    static func contents(of entry: Entry, in data: Data) throws -> Data {
        try contents(of: entry, in: [UInt8](data))
    }

    /// Reads an entry from an archive already in memory, so large archives are not copied once per entry.
    static func contents(of entry: Entry, in bytes: [UInt8]) throws -> Data {
        let header = entry.localHeader
        guard header + 30 <= bytes.count,
              Int(bytes[header]) | Int(bytes[header + 1]) << 8 | Int(bytes[header + 2]) << 16 | Int(bytes[header + 3]) << 24 == 0x0403_4B50
        else { throw BrowsingDataImport.ImportError.damagedArchive }
        let nameLength = Int(bytes[header + 26]) | Int(bytes[header + 27]) << 8
        let extraLength = Int(bytes[header + 28]) | Int(bytes[header + 29]) << 8
        let start = header + 30 + nameLength + extraLength
        guard start + entry.compressedSize <= bytes.count else { throw BrowsingDataImport.ImportError.damagedArchive }
        let compressed = Array(bytes[start..<(start + entry.compressedSize)])
        switch entry.method {
        case 0:
            guard entry.compressedSize == entry.size else { throw BrowsingDataImport.ImportError.damagedArchive }
            return Data(compressed)
        case 8:
            if entry.size == 0 { return Data() }
            // COMPRESSION_ZLIB is raw DEFLATE, as ZIP stores it. One spare byte shows whether the entry expands
            // beyond the size its directory gives.
            var output = [UInt8](repeating: 0, count: entry.size + 1)
            let written = compression_decode_buffer(&output, output.count, compressed, compressed.count, nil, COMPRESSION_ZLIB)
            guard written == entry.size else { throw BrowsingDataImport.ImportError.damagedArchive }
            return Data(output[0..<written])
        default:
            throw BrowsingDataImport.ImportError.damagedArchive
        }
    }
}
