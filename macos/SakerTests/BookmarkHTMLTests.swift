import Foundation
import Testing
@testable import Saker

@MainActor
struct BookmarkHTMLTests {
    private let chromeExport = """
    <!DOCTYPE NETSCAPE-Bookmark-file-1>
    <META HTTP-EQUIV="Content-Type" CONTENT="text/html; charset=UTF-8">
    <TITLE>Bookmarks</TITLE>
    <H1>Bookmarks</H1>
    <DL><p>
        <DT><H3 ADD_DATE="1" PERSONAL_TOOLBAR_FOLDER="true">Bookmarks bar</H3>
        <DL><p>
            <DT><A HREF="https://webkit.org/" ADD_DATE="1">WebKit &amp; friends</A>
            <DT><H3>Work</H3>
            <DL><p>
                <DT><A HREF='https://example.com/a?b=1&amp;c=2'>Caf&#233; &lt;docs&gt;</A>
                <DT><A HREF="javascript:alert(1)">Bookmarklet</A>
            </DL><p>
        </DL><p>
        <DT><A HREF="https://top.test/">Top <b>level</b></A>
        <DT><H3 ID="com.apple.ReadingList">Reading List</H3>
        <DL><p>
            <DT><A HREF="https://later.test/">Read later</A>
        </DL><p>
    </DL><p>
    """

    /// Tags that never end took minutes; so did a title full of "<".
    @Test func malformedAndLargeFilesAreReadQuickly() throws {
        let start = Date()
        for tag in ["<h3>", "<h3 ", "<a href=x>", "<a ", "</dl ", "<dl "] {
            _ = try? BookmarkHTML.parse("<DL><p>" + String(repeating: tag, count: 200_000))
        }
        let odd = try BookmarkHTML.parse("<DL><p><A HREF=\"https://a.test/\">" + String(repeating: "<", count: 1_000_000) + "</A>")
        #expect(odd.entries.count == 1)
        let many = (0..<20_000).map { "<DT><A HREF=\"https://a.test/\($0)\">Café 🎄 \($0)</A>\n" }.joined()
        let result = try BookmarkHTML.parse("<DL><p>" + many + "</DL><p>")
        #expect(result.entries.count == 20_000 && result.entries.last?.title == "Café 🎄 19999")
        #expect(Date().timeIntervalSince(start) < 30)
    }

    @Test func parsesFoldersEntitiesSkipsNonWebAndKeepsReadingListApart() throws {
        let result = try BookmarkHTML.parse(chromeExport)
        #expect(result.entries == [
            .init(title: "WebKit & friends", url: "https://webkit.org/", folder: "Bookmarks bar"),
            .init(title: "Café <docs>", url: "https://example.com/a?b=1&c=2", folder: "Bookmarks bar / Work"),
            .init(title: "Top level", url: "https://top.test/", folder: ""),
        ])
        #expect(result.readingList == [.init(title: "Read later", url: "https://later.test/", folder: "")])
        #expect(result.skipped == 1)
    }

    @Test func exportRoundTrips() throws {
        let bookmarks = [
            BookmarkRecord(title: "A & B", url: "https://a.test/?x=1&y=2", folder: "Work / Deep"),
            BookmarkRecord(title: "Plain", url: "https://b.test/", folder: ""),
        ]
        let parsed = try BookmarkHTML.parse(BookmarkHTML.export(bookmarks))
        #expect(parsed.entries.map(\.title) == ["A & B", "Plain"])
        #expect(parsed.entries.map(\.folder) == ["Work / Deep", ""])
        #expect(parsed.entries.first?.url == "https://a.test/?x=1&y=2")
    }

    @Test func notABookmarkFileAndLimits() {
        #expect(throws: BookmarkHTML.ImportError.notABookmarkFile) { try BookmarkHTML.parse("<html>hello</html>") }
        let deep = String(repeating: "<DT><H3>x</H3><DL>", count: 70)
        #expect(throws: BookmarkHTML.ImportError.nestedTooDeeply) { try BookmarkHTML.parse(deep) }
    }

    @Test func importSkipsDuplicates() throws {
        let directory = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        try FileManager.default.createDirectory(at: directory, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: directory) }
        let store = ProfileStore(directory: directory)
        let entries = try BookmarkHTML.parse(chromeExport).entries
        #expect(store.importBookmarks(entries) == (3, 0))
        #expect(store.importBookmarks(entries) == (0, 3))
        #expect(store.folders == ["Bookmarks bar", "Bookmarks bar / Work"])
    }
}
