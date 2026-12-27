import CFNetwork
import Foundation
import Testing
@testable import Saker

struct RemoteSafetyTests {
    private func names(_ names: [String]) -> SFTPReader {
        var writer = SFTPWriter()
        writer.int(UInt32(names.count))
        for name in names { writer.string(Array(name.utf8)); writer.string([]); writer.int(0) }
        return SFTPReader(bytes: writer.bytes)
    }

    @Test func everyNameCountsTowardsTheLimit() throws {
        var listing = SFTPListing()
        // "." and names with a slash are left out of the list, but not of the count.
        var mixed = names([".", "a/b", "good"])
        #expect(try listing.add(&mixed))
        #expect(listing.entries.map(\.name) == ["good"] && listing.received == 3)
        let useless = Array(repeating: ".", count: 10_000)
        var rounds = 0
        while !listing.isFull, rounds < 100 {
            var answer = names(useless)
            #expect(try listing.add(&answer))
            rounds += 1
        }
        #expect(rounds == 10 && listing.received == SFTPClient.entryLimit && listing.entries.count == 1)
        var end = names([])
        var fresh = SFTPListing()
        #expect(try !fresh.add(&end))
    }

    @Test func longNamesAreLimitedTogether() throws {
        var listing = SFTPListing(), rounds = 0
        let long = [String(repeating: "/", count: 200_000)]
        while !listing.isFull, rounds < 1000 { var answer = names(long); _ = try listing.add(&answer); rounds += 1 }
        #expect(rounds < 200)
    }

    @Test func aPathNeverJoinsTheHost() throws {
        #expect(throws: RemoteError.self) { try SFTPClient.startFolder(Array(".evil.example/".utf8)) }
        #expect(throws: RemoteError.self) { try SFTPClient.startFolder([]) }
        #expect(try SFTPClient.startFolder(Array("/home/a".utf8)) == Array("/home/a".utf8))
        var address = RemoteAddress(scheme: .sftp, host: "files.example")
        address.path = ".evil.example/"
        #expect(address.url.host() == "files.example")
    }

    @Test func namesStayOnOneLine() {
        #expect(RemoteAddress.displayName(Array("a.pdf\u{2028}b\u{2029}.app".utf8)) == "a.pdfb.app")
    }

    @Test func foldersComeFirstInOrder() async {
        func entry(_ name: String, _ kind: RemoteEntry.Kind) -> RemoteEntry { RemoteEntry(rawName: Array(name.utf8), kind: kind, size: nil, modified: nil)! }
        let entries = [entry("b", .file), entry("z", .folder), entry("a", .file)]
        #expect(await RemoteFolderView.arrange(entries, query: "", order: [KeyPathComparator(\.name)]).map(\.name) == ["z", "a", "b"])
        #expect(await RemoteFolderView.arrange(entries, query: "A", order: [KeyPathComparator(\.name)]).map(\.name) == ["a"])
    }

    @Test func theMacsProxyIsNotGoneAround() {
        func find(_ settings: [String: Any], _ scheme: RemoteAddress.Scheme = .ftp, _ host: String = "files.example") -> RemoteProxy {
            RemoteProxy.find(for: RemoteAddress(scheme: scheme, host: host), settings: settings as CFDictionary)
        }
        let socks: [String: Any] = ["SOCKSEnable": 1, "SOCKSProxy": "127.0.0.1", "SOCKSPort": 1080, "ExceptionsList": ["*.local", "inside.example"]]
        let web: [String: Any] = ["HTTPSEnable": 1, "HTTPSProxy": "proxy.example", "HTTPSPort": 3128]
        #expect(find([:]) == .none && find([:], .sftp) == .none)
        #expect(find(socks) == .socks("socks5h://127.0.0.1:1080") && find(socks, .ftps) == .socks("socks5h://127.0.0.1:1080"))
        #expect(find(socks, .sftp) == .unusable)
        #expect(find(socks, .sftp, "inside.example") == .none && find(socks, .ftp, "nas.local") == .none)
        #expect(find(web) == .unusable && find(web, .sftp) == .unusable)
    }
}

/// With SAKER_FTP_PORT, a small FTP server's port, and SAKER_SOCKS_PORT, a proxy's.
@Suite(.enabled(if: ProcessInfo.processInfo.environment["SAKER_FTP_PORT"] != nil), .serialized)
struct FTPProxyTests {
    @Test func downloadsResumeDirectlyAndThroughAProxy() async throws {
        let environment = ProcessInfo.processInfo.environment
        let port = try #require(environment["SAKER_FTP_PORT"].flatMap(Int.init)), socks = try #require(environment["SAKER_SOCKS_PORT"])
        let direct = RemoteAddress(scheme: .ftp, host: "127.0.0.1", port: port)
        // Only the proxy knows this name.
        let named = RemoteAddress(scheme: .ftp, host: "only-by-proxy.test", port: port)
        for client in [FTPClient(address: direct, credentials: nil), FTPClient(address: named, credentials: nil, proxy: "socks5h://127.0.0.1:\(socks)")] {
            #expect(try await client.list("/").map(\.name) == ["f.bin"])
            let place = FileManager.default.temporaryDirectory.appendingPathComponent("saker-ftp-\(UUID().uuidString)")
            defer { try? FileManager.default.removeItem(at: place) }
            let file = try DownloadFile.create(at: place)
            try await client.download("/f.bin", to: file, offset: 0, expected: (300_000, nil)) { _, _ in }
            let whole = try Data(contentsOf: place)
            #expect(whole.count == 300_000)
            try whole.prefix(1000).write(to: place)
            try await client.download("/f.bin", to: file, offset: 1000, expected: (300_000, nil)) { _, _ in }
            #expect(try Data(contentsOf: place) == whole)
        }
        await #expect(throws: RemoteError.self) { try await FTPClient(address: named, credentials: nil).list("/") }
    }
}
