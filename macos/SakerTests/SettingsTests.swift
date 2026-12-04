import Foundation
import Testing
@testable import Saker

@MainActor
struct SettingsTests {
    private func temporaryDirectory() throws -> URL {
        let url = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        try FileManager.default.createDirectory(at: url, withIntermediateDirectories: true)
        return url
    }

    @Test func defaultsMatchWindows() throws {
        let settings = try JSONDecoder().decode(BrowserSettings.self, from: Data("{}".utf8))
        #expect(settings.searchProvider == nil)
        #expect(settings.restoreSession)
        #expect(settings.historyRetentionDays == 90)
        #expect(!settings.setupDone)
        #expect(settings.warnAboutDangerousSites)
        #expect(settings.globalPrivacyControl)
        let negative = try JSONDecoder().decode(BrowserSettings.self, from: Data(#"{"historyRetentionDays":-5,"searchProvider":"brave"}"#.utf8))
        #expect(negative.historyRetentionDays == 0)
        #expect(negative.searchProvider == .brave)
    }

    @Test func setupResumesAtItsSavedStep() throws {
        let older = try JSONDecoder().decode(BrowserSettings.self, from: Data(#"{"setupDone":true}"#.utf8))
        #expect(older.setupStep == 0)
        let later = try JSONDecoder().decode(BrowserSettings.self, from: Data(#"{"setupDone":true,"setupStep":3}"#.utf8))
        #expect(later.setupStep == 3)
        let damaged = try JSONDecoder().decode(BrowserSettings.self, from: Data(#"{"setupStep":-2}"#.utf8))
        #expect(damaged.setupStep == 0)
    }

    @Test func retentionRemovesOldVisitsAndSettingsPersist() throws {
        let directory = try temporaryDirectory()
        defer { try? FileManager.default.removeItem(at: directory) }
        let old = HistoryRecord(url: "https://old.test/", title: "Old", visited: Date(timeIntervalSinceNow: -100 * 86_400))
        let recent = HistoryRecord(url: "https://new.test/", title: "New", visited: Date(timeIntervalSinceNow: -86_400))
        let encoder = JSONEncoder()
        encoder.dateEncodingStrategy = .iso8601
        try encoder.encode([old, recent]).write(to: directory.appendingPathComponent("history.json"))

        let store = ProfileStore(directory: directory)
        #expect(store.history.map(\.title) == ["New"])  // 90-day default
        store.settings.historyRetentionDays = 0
        store.settings.searchProvider = .google
        store.settings.restoreSession = false
        store.sessionProvider = { SessionSnapshot(windows: [.init(selected: 0, tabs: [.init(url: "https://a.test/", title: "A", state: nil)])]) }
        store.prepareForQuit()

        let reopened = ProfileStore(directory: directory)
        #expect(reopened.settings.searchProvider == .google)
        #expect(reopened.settings.historyRetentionDays == 0)
        #expect(reopened.takeRestoredSession().isEmpty)  // restore turned off
    }

    @Test func clearingByTimeRangeKeepsOlderVisits() throws {
        let directory = try temporaryDirectory()
        defer { try? FileManager.default.removeItem(at: directory) }
        let store = ProfileStore(directory: directory)
        _ = store.addVisit(url: URL(string: "https://a.test/")!, title: "A")
        store.clearHistory(since: Date(timeIntervalSinceNow: 60))
        #expect(store.history.count == 1)
        store.clearHistory(since: Date(timeIntervalSinceNow: -60))
        #expect(store.history.isEmpty)
    }
}
