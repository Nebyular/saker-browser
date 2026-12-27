import Foundation
import Testing
@testable import Saker

/// The app's side of updating: when it looks, and when it has an update downloaded.
@MainActor
struct SakerUpdatesTests {
    private func release(_ version: String) throws -> UpdateProtocol.Release {
        UpdateProtocol.Release(version: try UpdateProtocol.Version(parsing: version), notes: "", published: .now, expires: .distantFuture,
                               minimumSystemVersion: "27.0", diskImage: .init(assetName: "Saker.dmg", sha256: "", bytes: 1), envelope: Data(),
                               channel: "development", tag: "macos-dev-v" + version, profileSchema: 1, engineCompatibility: "", keyID: "")
    }

    private final class Log { var staged: [String] = [] }

    private func updates(_ version: String, automatic: Bool, log: Log, error: String? = nil) throws -> SakerUpdates {
        let defaults = try #require(UserDefaults(suiteName: "saker-updates-test-\(UUID().uuidString)"))
        let release = try release(version)
        let updates = SakerUpdates(defaults: defaults, find: { _ in release }, stage: { release, _ in
            log.staged.append(release.version.description)
            return error == nil ? (release.version.description, nil) : (nil, error)
        })
        updates.automatic = automatic
        return updates
    }

    @Test func automaticUpdatesAreDownloaded() async throws {
        let log = Log()
        let updates = try updates("99.0.0", automatic: true, log: log)
        await updates.check()
        #expect(log.staged == ["99.0.0"])
        #expect(updates.readyVersion == "99.0.0")
        #expect(updates.status == "Saker 99.0.0 is ready. It installs when you quit Saker.")
        #expect(!updates.busy)
        // Ready: the hourly check doesn't download it again.
        await updates.check()
        #expect(log.staged.count == 1)
    }

    @Test func aFailedDownloadIsTriedAgain() async throws {
        let log = Log()
        let updates = try updates("99.0.0", automatic: true, log: log, error: "no network")
        await updates.check()
        await updates.check()
        #expect(log.staged.count == 2 && updates.readyVersion == nil)
    }

    @Test func otherwiseTheUserDecides() async throws {
        let log = Log()
        let updates = try updates("99.0.0", automatic: false, log: log)
        await updates.check()
        #expect(log.staged.isEmpty && updates.available != nil)
        let old = try self.updates("0.0.1", automatic: true, log: log)
        await old.check()
        #expect(log.staged.isEmpty && old.available == nil)
    }
}
