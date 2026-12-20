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
    @ObservationIgnored lazy var websiteDataStore: WKWebsiteDataStore =
        ProfileCatalog.storageIdentifier(for: id).map { WKWebsiteDataStore(forIdentifier: $0) } ?? .default()

    /// Extension storage for this profile, with its website data.
    func extensionConfiguration() -> WKWebExtensionController.Configuration {
        let configuration = ProfileCatalog.storageIdentifier(for: id).map { WKWebExtensionController.Configuration(identifier: $0) }
            ?? .default()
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

    /// Saves this profile, makes `profileID` the one Saker opens, and restarts Saker in it.
    func switchTo(_ profileID: String) throws {
        guard profileID != id, !isSwitching else { return }
        try change { try $0.select(profileID) }
        isSwitching = true
        ProfileStore.shared.prepareForQuit()
        let configuration = NSWorkspace.OpenConfiguration()
        configuration.createsNewApplicationInstance = true
        configuration.activates = true
        NSWorkspace.shared.openApplication(at: Bundle.main.bundleURL, configuration: configuration) { _, error in
            Task { @MainActor in
                if let error {
                    // Stay in this profile; the next start opens the chosen one.
                    browserLog.error("Restarting into another profile failed: \(error.localizedDescription, privacy: .public)")
                    self.isSwitching = false
                    let alert = NSAlert()
                    alert.messageText = "Saker could not restart"
                    alert.informativeText = "The other profile opens the next time you start Saker."
                    alert.runModal()
                } else {
                    NSApp.terminate(nil)
                }
            }
        }
    }
}
