import Foundation

/// What Saker needs to ask a server for the rest of a file. Saker does this itself, with ordinary HTTP byte ranges: the
/// system's own resume data asks for the wrong place when a download is resumed a second time, which leaves a file with
/// a piece missing (seen on macOS 27.2 and 27.3).
struct DownloadResume: Codable, Equatable {
    /// Where the file was in the end, after any redirects.
    var url: URL
    /// The server's mark for this version of the file: an ETag, or else its date.
    var etag: String?
    var lastModified: String?
    var total: Int64

    /// Nil unless the server says it can send parts of the file, how long the file is, and how to tell that it is the same.
    init?(_ response: URLResponse, method: String?) {
        guard let http = response as? HTTPURLResponse, http.statusCode == 200, method == nil || method == "GET", let url = http.url,
              ["http", "https"].contains(url.scheme?.lowercased() ?? ""), http.expectedContentLength > 0, Self.isPlain(http),
              http.value(forHTTPHeaderField: "Accept-Ranges")?.lowercased().contains("bytes") == true else { return nil }
        etag = http.value(forHTTPHeaderField: "ETag").flatMap { $0.hasPrefix("W/") ? nil : $0 }
        lastModified = http.value(forHTTPHeaderField: "Last-Modified")
        guard etag != nil || lastModified != nil else { return nil }
        self.url = url
        total = http.expectedContentLength
    }

    /// Compressed answers are counted in compressed bytes, which say nothing about the file.
    private static func isPlain(_ http: HTTPURLResponse) -> Bool {
        ["", "identity"].contains(http.value(forHTTPHeaderField: "Content-Encoding")?.lowercased() ?? "")
    }

    func request(from offset: Int64) -> URLRequest {
        var request = URLRequest(url: url, cachePolicy: .reloadIgnoringLocalCacheData)
        request.setValue("bytes=\(offset)-", forHTTPHeaderField: "Range")
        request.setValue(etag ?? lastModified, forHTTPHeaderField: "If-Range")
        request.setValue("identity", forHTTPHeaderField: "Accept-Encoding")
        return request
    }

    enum Answer: Equatable { case rest, wholeFile, refused }

    /// Whether an answer is exactly the missing part of the same file.
    func answer(_ response: URLResponse, from offset: Int64) -> Answer {
        guard let http = response as? HTTPURLResponse else { return .refused }
        if http.statusCode == 200 { return .wholeFile }
        guard http.statusCode == 206, Self.isPlain(http),
              http.value(forHTTPHeaderField: "Content-Range")?.trimmingCharacters(in: .whitespaces).lowercased() == "bytes \(offset)-\(total - 1)/\(total)",
              etag == nil || http.value(forHTTPHeaderField: "ETag") == etag,
              etag != nil || http.value(forHTTPHeaderField: "Last-Modified") == lastModified else { return .refused }
        return .rest
    }

    // MARK: Files

    static func size(of file: URL) -> Int64? {
        ((try? FileManager.default.attributesOfItem(atPath: file.path)[.size]) as? NSNumber)?.int64Value
    }

    /// Puts a part, which begins at `offset`, in its place in the file and deletes it. If this is interrupted, doing it again
    /// gives the same file.
    @concurrent static func join(_ part: URL, at offset: Int64, into file: URL) async throws {
        guard size(of: part) != nil else { return }
        guard let has = size(of: file), has >= offset else { throw CocoaError(.fileReadCorruptFile) }
        let from = try FileHandle(forReadingFrom: part), to = try FileHandle(forUpdating: file)
        defer { try? from.close(); try? to.close() }
        try to.truncate(atOffset: UInt64(offset))
        try to.seek(toOffset: UInt64(offset))
        while let data = try from.read(upToCount: 4 << 20), !data.isEmpty { try to.write(contentsOf: data) }
        try to.synchronize()
        try FileManager.default.removeItem(at: part)
    }
}
