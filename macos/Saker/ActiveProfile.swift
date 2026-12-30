import AppKit
import Observation
import WebKit

/// The running profile's WebKit storage, and the profile list for menus and the Profiles window.
@MainActor @Observable
final class ActiveProfile {
    static let shared = ActiveProfile()

    let id = ProfileStore.activeProfileID
    /// The catalog as last read or saved; reloaded before every change, so another Saker never loses an edit.
    private(set) var catalog = ProfileCatalog.load(from: ProfileStore.defaultDirectory)
    private(set) var isSwitching = false

    var name: String { catalog.entries.first { $0.id == id }?.name ?? "Personal" }
    /// Profile names are shown only once there is more than one.
    var showsName: Bool { catalog.entries.count > 1 }
    /// The running profile's colour, for the profile button.
    var colour: ProfileCatalog.ProfileColour { catalog.colour(of: id) }

    func setColour(_ profileID: String, to colour: ProfileCatalog.ProfileColour) throws {
        try change { try $0.setColour(profileID, to: colour) }
        if profileID == id { onChange?() }
    }

    /// Told when this profile's name or colour changes, for Saker Sync.
    @ObservationIgnored var onChange: (@MainActor () -> Void)?

    /// Websites' cookies, storage and caches for this profile (private windows use their own).
    @ObservationIgnored lazy var websiteDataStore: WKWebsiteDataStore = SyncManager.isTesting ? .nonPersistent() :
        ProfileCatalog.storageIdentifier(for: id).map { WKWebsiteDataStore(forIdentifier: $0) } ?? .default()

    /// Extension storage for this profile, with its website data.
    func extensionConfiguration() -> WKWebExtensionController.Configuration {
        let configuration = SyncManager.isTesting ? .nonPersistent() :
            ProfileCatalog.storageIdentifier(for: id).map { WKWebExtensionController.Configuration(identifier: $0) } ?? .default()
        configuration.defaultWebsiteDataStore = websiteDataStore
        return configuration
    }

    // MARK: Changes

    private var root: URL { ProfileStore.defaultDirectory }

    private func change(_ edit: (inout ProfileCatalog) throws -> Void) throws {
        var latest = ProfileCatalog.load(from: root)
        try edit(&latest)
        try latest.save(to: root)
        catalog = latest
    }

    func reload() { catalog = ProfileCatalog.load(from: root) }

    @discardableResult
    func create(named name: String) throws -> ProfileCatalog.Entry {
        var created: ProfileCatalog.Entry?
        try change { created = try $0.create(named: name) }
        guard let created else { throw ProfileCatalog.CatalogError.unknownProfile }
        try FileManager.default.createDirectory(at: ProfileCatalog.directory(for: created.id, in: root), withIntermediateDirectories: true)
        return created
    }

    func rename(_ profileID: String, to name: String) throws {
        try change { try $0.rename(profileID, to: name) }
        if profileID == id { onChange?() }
    }

    func makeDefault(_ profileID: String) throws { try change { try $0.makeDefault(profileID) } }

    /// Removes a profile and everything it keeps on this Mac. The open one goes once Saker has restarted in the default.
    func remove(_ profileID: String) throws {
        let latest = ProfileCatalog.load(from: root)
        guard latest.defaultEntry.id != profileID else { throw ProfileCatalog.CatalogError.isDefault }
        if profileID == id {
            removesThisProfile = true
            try switchTo(latest.defaultEntry.id)
            return
        }
        guard let lock = ProfileLock.take(ProfileCatalog.directory(for: profileID, in: root)) else { throw ProfileCatalog.CatalogError.openElsewhere }
        if lock >= 0 { close(lock) }
        try change { try $0.remove(profileID) }
        Task { await finishRemovals() }
    }

    @ObservationIgnored private var removesThisProfile = false
    @ObservationIgnored private var isFinishingRemovals = false

    /// Deletes what removed profiles kept, also what an earlier Saker didn't get to.
    func finishRemovals() async {
        guard !isFinishingRemovals else { return }
        isFinishingRemovals = true
        defer { isFinishingRemovals = false }
        var tried: Set<String> = [id]
        while let next = ProfileCatalog.load(from: root).removed?.first(where: { !tried.contains($0) }) {
            tried.insert(next)
            guard await ProfileRemoval.erase(next, in: root) else { continue }
            do { try change { $0.removalFinished(next) } } catch {
                browserLog.error("Saving the profile list failed: \(error.localizedDescription, privacy: .public)")
            }
        }
    }

    /// The profile to open once this Saker has finished quitting.
    @ObservationIgnored private var next: String?
    /// A new Saker starts as this one quits, so an update waits for the next time: it would replace the app under it.
    var isRestarting: Bool { next != nil }

    /// Makes `profileID` the one Saker opens, and restarts Saker in it. Quitting comes first: it can be refused, and two
    /// Sakers must never have one profile open.
    func switchTo(_ profileID: String) throws {
        guard profileID != id, !isSwitching else { return }
        var latest = ProfileCatalog.load(from: root)
        try latest.select(profileID)
        next = profileID
        isSwitching = true
        // Not from inside a task: quitting waits for others, such as pausing downloads.
        RunLoop.main.perform {
            MainActor.assumeIsolated {
                NSApp.terminate(nil)
                // Only when the user chose to keep Saker open.
                self.next = nil
                self.removesThisProfile = false
                self.isSwitching = false
            }
        }
    }

    /// Called as Saker quits, with this profile saved.
    func openNext() {
        guard let next else { return }
        do {
            try change {
                try $0.select(next)
                if removesThisProfile { try $0.remove(id) }
            }
        } catch {
            browserLog.error("Choosing the next profile failed: \(error.localizedDescription, privacy: .public)")
        }
        let configuration = NSWorkspace.OpenConfiguration()
        configuration.createsNewApplicationInstance = true
        configuration.activates = true
        let started = DispatchSemaphore(value: 0)
        NSWorkspace.shared.openApplication(at: Bundle.main.bundleURL, configuration: configuration) { @Sendable _, error in
            if let error { browserLog.error("Restarting into another profile failed: \(error.localizedDescription, privacy: .public)") }
            started.signal()
        }
        _ = started.wait(timeout: .now() + 5)
    }
}

/// Keeps a second Saker out of a profile that is open: the last one to save would undo what the other changed.
enum ProfileLock {
    /// Nil if another Saker has the profile. The lock goes when the returned file is closed or Saker ends.
    static func take(_ directory: URL) -> Int32? {
        try? FileManager.default.createDirectory(at: directory, withIntermediateDirectories: true)
        let file = open(directory.appendingPathComponent(".lock").path, O_RDWR | O_CREAT | O_CLOEXEC | O_NOFOLLOW, 0o600)
        // On a disk without locks, or one that can't be written to, Saker still opens.
        guard file >= 0 else { return -1 }
        if flock(file, LOCK_EX | LOCK_NB) == 0 { return file }
        let isTaken = errno == EWOULDBLOCK
        close(file)
        return isTaken ? nil : -1
    }

    @MainActor
    static func takeOrQuit(_ directory: URL) {
        // The other one may be about to finish quitting.
        for _ in 0..<50 {
            if take(directory) != nil { return }
            usleep(100_000)
        }
        browserLog.error("Another Saker has this profile open")
        NSApplication.shared.setActivationPolicy(.regular)
        let alert = NSAlert()
        alert.messageText = "This profile is already open"
        alert.informativeText = "Another copy of Saker is using it. Use that one, or quit it and open Saker again."
        alert.addButton(withTitle: "Quit")
        alert.runModal()
        exit(0)
    }
}
