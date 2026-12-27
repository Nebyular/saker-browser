import CryptoKit
import Foundation
import Testing
@testable import Saker

/// Stamps from the far future, and settings nobody chose (0.1.2 scan: F7, F11).
struct SyncStampTests {
    private let now = SyncClock.currentMillis()
    private func stamp(_ millis: Int64) -> String { SyncClock.Stamp(millis: millis, counter: 0, device: "x").text }

    @Test func aStampFarInTheFutureIsNotCarriedOn() {
        #expect(SyncClock.isTooFarAhead("9999999999999-9999-x"))
        #expect(!SyncClock.isTooFarAhead(stamp(now + 3_600_000)))
        #expect(!SyncClock.isTooFarAhead(stamp(0)))
        var clock = SyncClock(device: "me", last: "9999999999999-9999-x")
        #expect(clock.tick(now: now) == String(format: "%013lld-0000-me", now))
        // A clock a few minutes ahead still orders changes.
        clock = SyncClock(device: "me", last: stamp(now + 60_000))
        #expect(clock.tick(now: now) > stamp(now + 60_000))
    }

    /// A linked device that stamps a setting in the far future can't pin it.
    @Test func aFarFutureRecordIsRefused() {
        let server = SyncMergeTests.Server()
        var a = SyncMergeTests.Device("a"), bad = SyncMergeTests.Device("bad")
        a.data.settings.httpsOnly = true
        a.sync(server)
        bad.sync(server)
        #expect(bad.data.settings.httpsOnly)
        bad.data.settings.httpsOnly = false
        // The attacker's stamps run far ahead of the clock.
        bad.sync(server, now: 9_999_999_999_000)
        let result = a.sync(server)
        #expect(result.skipped >= 1)
        #expect(a.data.settings.httpsOnly)
    }

    /// A device that took such a record with an earlier version stamps it again with today's date.
    @Test func anOldPinnedRecordIsStampedAgain() throws {
        let server = SyncMergeTests.Server()
        var a = SyncMergeTests.Device("a")
        a.data.settings.httpsOnly = true
        a.sync(server)
        let key = SyncSpaceState.key(SyncEngine.settings, a.engine.settingID("privacy.httpsOnly"))
        a.engine.state.records[key]?.changed = "9999999999999-9999-x"
        a.sync(server)
        let changed = try #require(a.engine.state.records[key]?.changed)
        #expect(!SyncClock.isTooFarAhead(changed))
    }

    /// F11: nor can they delete history: nobody chose that limit.
    @Test func aNewDevicesDefaultLimitDeletesNoHistory() throws {
        let server = SyncMergeTests.Server()
        let old = try SyncCollectionsTests.envelope(SyncEngine.history, UUID().uuidString.lowercased(),
                                                    ["url": .string("https://old.example/"),
                                                     "visited": .string(SyncEngine.isoDate(Date().addingTimeInterval(-200 * 86_400)))])
        server.post([old])
        var b = SyncCollectionsTests.Peer("b")
        b.data.settings = BrowserSettings()
        #expect(b.data.settings.historyRetentionDays == 90)
        b.sync(server, now: SyncCollectionsTests.base)
        b.sync(server, now: SyncCollectionsTests.base + 100)
        let key = SyncSpaceState.key(SyncEngine.settings, b.engine.settingID("privacy.historyRetentionDays"))
        #expect(b.engine.state.records[key]?.payload?["value"]?.int == 90 && b.engine.spaceRetentionCutoff() == nil)
        #expect(server.records[SyncSpaceState.key(SyncEngine.history, old.id)]?.deleted == false)
        // Chosen, it applies.
        b.data.settings.historyRetentionDays = 30
        b.sync(server, now: SyncCollectionsTests.base + 200)
        #expect(server.records[SyncSpaceState.key(SyncEngine.history, old.id)]?.deleted == true)
    }

    /// A server that hides the settings from a new device can't use its defaults to reset the others.
    @Test func aNewDevicesDefaultsNeverReplaceAChoice() {
        let server = SyncMergeTests.Server()
        var a = SyncMergeTests.Device("a")
        a.data.settings.httpsOnly = true
        a.sync(server)
        let hidden = server.records.filter { $0.value.collection == SyncEngine.settings }
        for key in hidden.keys { server.records[key] = nil }
        var b = SyncMergeTests.Device("b")
        b.sync(server)
        a.sync(server)
        #expect(a.data.settings.httpsOnly)
        // A's own choice goes out again and reaches the new device.
        a.sync(server)
        b.sync(server)
        #expect(b.data.settings.httpsOnly)
        // A choice made on the new device still wins afterwards.
        b.data.settings.httpsOnly = false
        b.sync(server)
        a.sync(server)
        #expect(!a.data.settings.httpsOnly)
    }
}
