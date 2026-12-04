import Foundation
import Testing
@testable import Saker

@MainActor
struct BrowsingDataImportTests {
    private let now = Int64(Date().timeIntervalSince1970 * 1_000_000)

    private func safariHistory(_ items: String, version: Int = 1) -> Data {
        Data("""
        {"metadata":{"browser_name":"Safari","browser_version":"26.0","data_type":"history","export_time_usec":\(now),
        "schema_version":\(version)},"history":[\(items)]}
        """.utf8)
    }

    @Test func safariHistoryKeepsVisitedWebPages() throws {
        let data = safariHistory("""
        {"url":"https://a.test/","title":"A","time_usec":\(now - 1_000_000),"visits_count":3},
        {"url":"https://never.test/","title":"Never","time_usec":\(now),"visits_count":0},
        {"url":"javascript:alert(1)","title":"Script","time_usec":\(now),"visits_count":1},
        {"url":"https://nodate.test/","visits_count":1},
        {"url":"https://future.test/","time_usec":\(now + 10 * 86_400 * 1_000_000),"visits_count":1}
        """)
        let (visits, skipped, source) = try BrowsingDataImport.parseHistory(data)
        #expect(visits.map(\.url) == ["https://a.test/"])
        #expect(visits.first?.title == "A")
        #expect(skipped == 4)
        #expect(source == "Safari history")
        #expect(throws: BrowsingDataImport.ImportError.unsupportedHistory) {
            try BrowsingDataImport.parseHistory(safariHistory("", version: 2))
        }
        #expect(throws: BrowsingDataImport.ImportError.unsupportedHistory) {
            try BrowsingDataImport.parseHistory(Data(#"{"something":[]}"#.utf8))
        }
    }

    @Test func chromeHistoryExport() throws {
        let data = Data(#"{"Browser History":[{"url":"https://c.test/","title":"C","time_usec":\#(now)}]}"#.utf8)
        let (visits, skipped, source) = try BrowsingDataImport.parseHistory(data)
        #expect(visits.map(\.url) == ["https://c.test/"] && skipped == 0 && source == "Chrome history")
    }

    @Test func safariExportArchive() throws {
        let folder = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: folder) }
        let export = folder.appendingPathComponent("Safari Export", isDirectory: true)
        try FileManager.default.createDirectory(at: export, withIntermediateDirectories: true)
        try safariHistory(#"{"url":"https://h.test/","title":"H","time_usec":\#(now),"visits_count":1}"#)
            .write(to: export.appendingPathComponent("History.json"))
        try Data("""
        <DL><p><DT><A HREF="https://b.test/">B</A>
        <DT><H3 ID="com.apple.ReadingList">Reading List</H3><DL><p><DT><A HREF="https://r.test/">R</A></DL><p></DL><p>
        """.utf8).write(to: export.appendingPathComponent("Bookmarks.html"))
        try Data("name,url,password\n".utf8).write(to: export.appendingPathComponent("Passwords.csv"))
        let zip = Process()
        zip.executableURL = URL(fileURLWithPath: "/usr/bin/zip")
        zip.currentDirectoryURL = folder
        zip.arguments = ["-qr", "export.zip", "Safari Export"]
        try zip.run()
        zip.waitUntilExit()

        let payload = try BrowsingDataImport.read(folder.appendingPathComponent("export.zip"))
        #expect(payload.visits.map(\.url) == ["https://h.test/"])
        #expect(payload.bookmarks?.entries.map(\.url) == ["https://b.test/"])
        #expect(payload.bookmarks?.readingList.map(\.url) == ["https://r.test/"])
        #expect(payload.sources == ["Safari export"])

        #expect(throws: BrowsingDataImport.ImportError.damagedArchive) {
            try ZipReader.entries(in: Data("not a zip".utf8))
        }
    }

    @Test func historyImportSkipsDuplicatesAndOldVisits() throws {
        let directory = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        try FileManager.default.createDirectory(at: directory, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: directory) }
        let store = ProfileStore(directory: directory)
        let recent = Date(timeIntervalSinceNow: -3_600)
        let visits = [BrowsingDataImport.Visit(url: "https://a.test/", title: "A", visited: recent),
                      BrowsingDataImport.Visit(url: "https://a.test/", title: "A", visited: recent),
                      BrowsingDataImport.Visit(url: "https://old.test/", title: "Old", visited: Date(timeIntervalSinceNow: -200 * 86_400))]
        let result = store.importHistory(visits)
        #expect(result.added == 1 && result.duplicates == 1 && result.tooOld == 1)
        #expect(store.importHistory(Array(visits.prefix(1))).duplicates == 1)
        #expect(store.history.map(\.url) == ["https://a.test/"])
    }
}
