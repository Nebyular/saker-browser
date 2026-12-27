import Foundation
import Testing
@testable import Saker

struct RemoteAddressTests {
    private func address(_ text: String) -> RemoteAddress? { URL(string: text).flatMap(RemoteAddress.init) }

    @Test func acceptsServerAddressesWithoutPasswords() throws {
        let sftp = try #require(address("sftp://jane@files.example.com:2222/srv/data/"))
        #expect(sftp.scheme == .sftp && sftp.host == "files.example.com" && sftp.port == 2222 && sftp.user == "jane" && sftp.path == "/srv/data/")
        #expect(sftp.url.absoluteString == "sftp://jane@files.example.com:2222/srv/data/")
        #expect(address("ftp://[::1]/pub")?.host == "::1")
        #expect(address("ftp://[::1]/pub")?.url.absoluteString == "ftp://[::1]/pub")
        #expect(address("ftp://jane:secret@files.example.com/") == nil)
        #expect(address("https://example.com/") == nil)
        #expect(address("ftp:///nohost") == nil)
    }

    @Test func refusesWhatCouldBecomeACommandOrOption() {
        #expect(address("ftp://example.com/a%0D%0ADELE%20b") == nil)
        #expect(address("ftp://example.com/a%00b") == nil)
        #expect(!RemoteAddress.isValidHost("-oProxyCommand=x"))
        #expect(!RemoteAddress.isValidHost("a b"))
        #expect(!RemoteAddress.isValidHost("a;b"))
        #expect(!RemoteAddress.isValidUser("-l"))
        #expect(!RemoteAddress.isValidUser("a\nb"))
    }

    @Test func movesThroughFolders() throws {
        let top = try #require(address("sftp://h/a/b%20c/"))
        #expect(top.name == "b c")
        #expect(top.trail.map(\.name) == ["h", "a", "b c"])
        #expect(top.trail.map(\.address.path) == ["/", "/a/", "/a/b%20c/"])
        #expect(top.parent?.path == "/a/")
        #expect(address("sftp://h/")?.parent == nil)
        let odd = try #require(RemoteEntry(rawName: Array("50% #1?.txt".utf8), kind: .file))
        #expect(top.child(odd).path == "/a/b%20c/50%25%20%231%3F.txt")
        // A name that is not UTF-8 keeps its bytes.
        let latin = try #require(RemoteEntry(rawName: [0x66, 0xFC, 0x72], kind: .folder))
        #expect(latin.name == "für")
        #expect(RemoteAddress.bytes(of: top.child(latin).path).suffix(4) == [0x66, 0xFC, 0x72, 0x2F])
    }

    @Test func namesThatEscapeTheFolderAreDropped() {
        for name in ["", ".", "..", "a/b", "../x", "a\nb"] { #expect(RemoteEntry(rawName: Array(name.utf8), kind: .file) == nil) }
        // "gpj.exe" written backwards to look like a picture.
        #expect(RemoteEntry(rawName: Array("photo\u{202E}gpj.exe".utf8), kind: .file)?.name == "photogpj.exe")
    }

    @Test func addressBarShowsServersItself() {
        #expect(AddressResolver.resolve("sftp://jane@example.com", provider: nil) == .remote(URL(string: "sftp://jane@example.com")!))
        #expect(AddressResolver.resolve("ftp://example.com/pub/", provider: nil) == .remote(URL(string: "ftp://example.com/pub/")!))
        #expect(AddressResolver.resolve("sftp://jane:pw@example.com", provider: nil) == .rejected(AddressResolver.unsupportedAddress))
        #expect(AddressResolver.externalAppURL("sftp://example.com") == nil)
    }
}

struct RemoteTabTests {
    /// Each folder is a step in Back and Forward, and leaving one takes it off the screen.
    @Test @MainActor func foldersAreShownInTheTab() async throws {
        let window = BrowserWindowModel(isPrivate: true)
        let tab = window.makeTab()
        func wait(_ done: () -> Bool) async throws { for _ in 0..<300 where !done() { try await Task.sleep(for: .milliseconds(50)) } }
        let a = try #require(URL(string: "sftp://127.0.0.1:1/a/").flatMap(RemoteAddress.init)), b = a.with(path: "/b/")
        tab.openRemote(a)
        try await wait { tab.remote?.address == a && !tab.showsStartPage && !tab.isLoading }
        #expect(tab.remote?.address == a)
        #expect(!tab.showsStartPage && !tab.isLoading)
        #expect(tab.displayAddress == "sftp://127.0.0.1:1/a/")
        // Nothing answered, so the padlock must not say the connection is encrypted.
        try await wait { if case .failed = tab.remote?.phase { true } else { false } }
        #expect(tab.remote?.isConnected == false)
        #expect(tab.webView.url == tab.url)
        tab.openRemote(b)
        try await wait { tab.remote?.address == b && tab.webView.canGoBack }
        #expect(tab.remote?.address == b && tab.webView.canGoBack)
        tab.webView.goBack()
        try await wait { tab.remote?.address == a }
        #expect(tab.remote?.address == a)
        tab.goHome()
        try await wait { tab.remote == nil && tab.showsStartPage }
        #expect(tab.remote == nil && tab.showsStartPage)
    }
}

struct FTPListingTests {
    private func date(_ text: String) -> Date { ISO8601DateFormatter().date(from: text)! }

    @Test func readsMLSD() {
        let text = "type=cdir;modify=20261225021900; .\r\ntype=dir;modify=20261225021900; My folder\r\nsize=6;type=file;modify=20261225021901.123; readme.txt\r\nTYPE=OS.unix=slink:/x; link\r\ntype=file; ../evil\r\n"
        let entries = FTPListing.parseMLSD(Data(text.utf8))
        #expect(entries.map(\.name) == ["My folder", "readme.txt", "link"])
        #expect(entries.map(\.kind) == [.folder, .file, .link])
        #expect(entries[1].size == 6 && entries[1].modified == date("2026-12-25T02:19:01Z"))
    }

    @Test func readsUnixAndWindowsLists() {
        let text = """
            total 12
            drwxr-xr-x   3 jack     wheel          96 Dec 25 02:19 My folder
            -rw-r--r--   1 jack     wheel    41943040 Jan 03  2024  spaced name.bin
            lrwxrwxrwx   1 root     root            7 Dec 30 10:00 bin -> usr/bin
            12-25-26  01:19PM       <DIR>          Windows folder
            12-24-2026  12:05AM               1234 file.txt
            nonsense
            """
        let entries = FTPListing.parseLIST(Data(text.utf8), now: date("2026-12-25T12:00:00Z"))
        #expect(entries.map(\.name) == ["My folder", " spaced name.bin", "bin", "Windows folder", "file.txt"])
        #expect(entries.map(\.kind) == [.folder, .file, .link, .folder, .file])
        #expect(entries[0].modified == date("2026-12-25T02:19:00Z"))
        #expect(entries[1].size == 41_943_040 && entries[1].modified == date("2024-01-03T00:00:00Z"))
        // 30 December has not come yet this year, so it was last year's.
        #expect(entries[2].modified == date("2025-12-30T10:00:00Z"))
        #expect(entries[3].modified == date("2026-12-25T13:19:00Z"))
        #expect(entries[4].size == 1234 && entries[4].modified == date("2026-12-24T00:05:00Z"))
    }
}

struct SSHTests {
    private static let ed = "AAAAC3NzaC1lZDI1NTE5AAAAIPBHqqq5atQwVneb1oFNPDzWJg+02P6mXctPhxD6Ymrn"

    @Test func showsTheStrongestKeyOnly() throws {
        let scan = "# comment\n[h]:22 ssh-rsa AAAAB3NzaC1yc2EAAAADAQABAAABAQDexampleexampleexample\n[h]:22 ssh-ed25519 \(Self.ed)\n[h]:22 made-up \(Self.ed)\n"
        let key = try #require(SSHHostKey.best(inScan: scan))
        #expect(key.type == "ssh-ed25519" && key.typeName == "ED25519")
        #expect(key.fingerprint.hasPrefix("SHA256:") && key.fingerprint.count == 50)
        #expect(SSHHostKey.best(inScan: "") == nil)
    }

    @Test @MainActor func confirmedServersAreKept() throws {
        let file = FileManager.default.temporaryDirectory.appendingPathComponent("saker-known-\(UUID().uuidString)")
        defer { try? FileManager.default.removeItem(at: file) }
        let key = try #require(SSHHostKey(line: "h ssh-ed25519 \(Self.ed)"))
        let server = RemoteAddress(scheme: .sftp, host: "h", port: 2222), other = RemoteAddress(scheme: .sftp, host: "h")
        SSHTrust(file: file).trust(key, for: server)
        let again = SSHTrust(file: file)
        #expect(again.line(for: server) == "[h]:2222 ssh-ed25519 \(Self.ed)")
        #expect(again.line(for: other) == nil)
        again.forget(server)
        #expect(SSHTrust(file: file).line(for: server) == nil)
    }

    @Test func explainsFailures() {
        #expect(SFTPClient.explain("@ WARNING: REMOTE HOST IDENTIFICATION HAS CHANGED! @", host: "h") == .changedHost)
        #expect(SFTPClient.explain("tester@h: Permission denied (password).", host: "h") == .signInNeeded(refused: true))
        #expect(SFTPClient.explain("", host: "h") == .failed("h closed the connection."))
    }

    @Test func damagedPacketsAreErrorsNotCrashes() throws {
        var short = SFTPReader(bytes: [0, 0, 0, 9, 1])
        #expect(throws: RemoteError.self) { try short.string() }
        var huge = SFTPReader(bytes: [0xFF, 0xFF, 0xFF, 0xFF])
        #expect(throws: RemoteError.self) { try huge.string() }
        var flags = SFTPReader(bytes: [0xFF, 0xFF, 0xFF, 0xFF, 0, 0])
        #expect(throws: RemoteError.self) { try SFTPAttributes(&flags) }
        var extended = SFTPReader(bytes: [0x80, 0, 0, 0, 0xFF, 0xFF, 0xFF, 0xFF])
        #expect(throws: RemoteError.self) { try SFTPAttributes(&extended) }
        var writer = SFTPWriter()
        writer.int(0b1101); writer.long(5); writer.int(0o040755); writer.int(1); writer.int(2)
        var good = SFTPReader(bytes: writer.bytes)
        let attributes = try SFTPAttributes(&good)
        #expect(attributes.size == 5 && attributes.kind == .folder && attributes.modified == Date(timeIntervalSince1970: 2))
    }
}

/// Against real servers, when SAKER_REMOTE_TESTS names a folder with the certificate and key (see the test record).
@Suite(.enabled(if: ProcessInfo.processInfo.environment["SAKER_REMOTE_TESTS"] != nil), .serialized)
struct RemoteServerTests {
    private let environment = ProcessInfo.processInfo.environment
    private var credentials: RemoteCredentials { RemoteCredentials(user: "tester", password: environment["SAKER_REMOTE_PASSWORD"] ?? "") }
    private let names: Set<String> = ["My folder", "a <b>&\"q\".txt", "big.bin", "readme.txt"]
    private let bigSize: Int64 = 40 << 20

    private func temporary() -> URL { FileManager.default.temporaryDirectory.appendingPathComponent("saker-remote-\(UUID().uuidString)") }
    private func size(_ file: URL) -> Int64 { ((try? FileManager.default.attributesOfItem(atPath: file.path)[.size]) as? NSNumber)?.int64Value ?? -1 }

    @Test func ftp() async throws {
        let client = FTPClient(address: RemoteAddress(scheme: .ftp, host: "127.0.0.1", port: 2121), credentials: nil)
        let entries = try await client.list("/")
        #expect(Set(entries.map(\.name)) == names)
        #expect(entries.first { $0.name == "My folder" }?.kind == .folder)
        #expect(try await client.info("/readme.txt")?.size == 6)
        #expect(try await client.info("/My%20folder") == nil)
        #expect(!(try await client.list("/My%20folder/")).isEmpty)
        await #expect(throws: RemoteError.notFound) { try await client.list("/none/") }
        let locked = FTPClient(address: RemoteAddress(scheme: .ftp, host: "127.0.0.1", port: 2122), credentials: nil)
        await #expect(throws: RemoteError.signInNeeded(refused: false)) { try await locked.list("/") }
        let wrong = FTPClient(address: RemoteAddress(scheme: .ftp, host: "127.0.0.1", port: 2122), credentials: RemoteCredentials(user: "tester", password: "no"))
        await #expect(throws: RemoteError.signInNeeded(refused: true)) { try await wrong.list("/") }
        let right = FTPClient(address: RemoteAddress(scheme: .ftp, host: "127.0.0.1", port: 2122), credentials: credentials)
        #expect(try await right.list("/").count == 4)
    }

    @Test func ftpResumes() async throws {
        let client = FTPClient(address: RemoteAddress(scheme: .ftp, host: "127.0.0.1", port: 2121), credentials: nil)
        let whole = temporary(), part = temporary()
        defer { [whole, part].forEach { try? FileManager.default.removeItem(at: $0) } }
        try await client.download("/big.bin", to: DownloadFile.create(at: whole), offset: 0, expected: (bigSize, nil)) { _, _ in }
        let data = try Data(contentsOf: whole)
        #expect(data.count == Int(bigSize))
        try data.prefix(10_000_001).write(to: part)
        try await client.download("/big.bin", to: #require(DownloadFile(existing: part)), offset: 10_000_001, expected: (bigSize, nil)) { _, _ in }
        #expect(try Data(contentsOf: part) == data)
        // The file on the server is another one now (its size differs), so it starts again.
        try Data(repeating: 1, count: 100).write(to: part)
        try await client.download("/big.bin", to: #require(DownloadFile(existing: part)), offset: 100, expected: (5, nil)) { _, _ in }
        #expect(try Data(contentsOf: part) == data)
    }

    @Test func ftpsChecksCertificates() async throws {
        let address = RemoteAddress(scheme: .ftps, host: "localhost", port: 2123)
        let trusting = FTPClient(address: address, credentials: credentials, caFile: environment["SAKER_REMOTE_CA"])
        #expect(Set(try await trusting.list("/").map(\.name)) == names)
        // The system doesn't trust the test certificate.
        do {
            _ = try await FTPClient(address: address, credentials: credentials).list("/")
            Issue.record("An untrusted certificate was accepted")
        } catch RemoteError.failed(let message) { #expect(message.contains("doesn't trust the certificate")) }
        // A server without TLS is never used unencrypted.
        await #expect(throws: RemoteError.self) {
            try await FTPClient(address: RemoteAddress(scheme: .ftps, host: "127.0.0.1", port: 2121), credentials: nil).list("/")
        }
    }

    @Test func sftp() async throws {
        let address = RemoteAddress(scheme: .sftp, host: "127.0.0.1", port: 2222)
        let key = try await SFTPClient.hostKey(of: address)
        #expect(key.type == "ssh-ed25519")
        let known = "\(SSHTrust.name(of: address)) \(key.type) \(key.key)"
        let client = try await SFTPClient.connect(to: address, credentials: credentials, knownHost: known)
        defer { client.close() }
        #expect(try await client.home() == Array("/".utf8))
        let entries = try await client.list(Array("/".utf8))
        #expect(Set(entries.map(\.name)) == names)
        #expect(try await client.info(Array("/My folder".utf8)).kind == .folder)
        await #expect(throws: RemoteError.notFound) { try await client.info(Array("/none".utf8)) }
        // The connection goes on after an error.
        #expect(try await client.info(Array("/readme.txt".utf8)).size == 6)

        let file = temporary()
        defer { try? FileManager.default.removeItem(at: file) }
        let started = Date()
        var handle = try DownloadFile.create(at: file).open(from: 0)
        try await client.download(Array("/big.bin".utf8), to: handle, offset: 0, size: bigSize) { _, _ in }
        print("SFTP: \(Int(40 / Date().timeIntervalSince(started))) MB/s")
        try handle.close()
        let data = try Data(contentsOf: file)
        #expect(data.count == Int(bigSize))
        handle = try #require(DownloadFile(existing: file)).open(from: 7_654_321)
        #expect(size(file) == 7_654_321)
        try await client.download(Array("/big.bin".utf8), to: handle, offset: 7_654_321, size: bigSize) { _, _ in }
        try handle.close()
        #expect(try Data(contentsOf: file) == data)
        #expect(try await client.list(Array("/".utf8)).count == 4)

        var wrong = credentials
        wrong.password = "no"
        await #expect(throws: RemoteError.signInNeeded(refused: true)) { try await SFTPClient.connect(to: address, credentials: wrong, knownHost: known) }
        // Another key than the confirmed one: nothing is sent.
        let other = "\(SSHTrust.name(of: address)) ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA"
        await #expect(throws: RemoteError.changedHost) { try await SFTPClient.connect(to: address, credentials: credentials, knownHost: other) }
        if let key = environment["SAKER_REMOTE_KEY_DATA"].flatMap({ Data(base64Encoded: $0) }) {
            let signed = try await SFTPClient.connect(to: address, credentials: RemoteCredentials(user: "tester", privateKey: key), knownHost: known)
            #expect(try await signed.list(Array("/".utf8)).count == 4)
            signed.close()
        }
        // Nothing is left behind.
        #expect(try FileManager.default.contentsOfDirectory(atPath: FileManager.default.temporaryDirectory.path).filter { $0.hasPrefix("sftp-") }.isEmpty)
    }
}
