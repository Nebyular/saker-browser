import Foundation
import Testing
@testable import Saker

struct DownloadNamingTests {
    @Test func unsafeNamesAreCleaned() {
        #expect(DownloadNaming.safeFilename("../../etc/passwd") == "-..-etc-passwd")
        #expect(DownloadNaming.safeFilename(".hidden") == "hidden")
        #expect(DownloadNaming.safeFilename("a\u{0}b\nc.txt") == "abc.txt")
        #expect(DownloadNaming.safeFilename("   ") == "download")
        #expect(DownloadNaming.safeFilename("report.pdf") == "report.pdf")
        #expect(DownloadNaming.safeFilename(String(repeating: "x", count: 300)).count == 200)
    }

    @Test func existingFilesAreNotOverwritten() throws {
        let folder = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: folder) }
        #expect(DownloadNaming.uniqueDestination(in: folder, for: "a.zip").lastPathComponent == "a.zip")
        try Data().write(to: folder.appendingPathComponent("a.zip"))
        #expect(DownloadNaming.uniqueDestination(in: folder, for: "a.zip").lastPathComponent == "a (1).zip")
        try Data().write(to: folder.appendingPathComponent("a (1).zip"))
        #expect(DownloadNaming.uniqueDestination(in: folder, for: "a.zip").lastPathComponent == "a (2).zip")
        try Data().write(to: folder.appendingPathComponent("README"))
        #expect(DownloadNaming.uniqueDestination(in: folder, for: "README").lastPathComponent == "README (1)")
    }
}
