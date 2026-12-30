import Foundation
import WebKit

/// Deletes everything a removed profile kept on this Mac: its files, website data, extension storage and Keychain items. Files the
/// user downloaded stay. If something can't be deleted now, Saker tries again at its next start.
@MainActor
enum ProfileRemoval {
    /// Returns whether everything is gone.
    static func erase(_ id: String, in root: URL) async -> Bool {
        guard ProfileCatalog.isID(id), !ProfileCatalog.load(from: root).entries.contains(where: { $0.id == id }) else { return false }
        let directory = ProfileCatalog.directory(for: id, in: root)
        // The Saker that had it open may still be quitting.
        var lock = ProfileLock.take(directory)
        for _ in 0..<100 where lock == nil {
            try? await Task.sleep(for: .milliseconds(100))
            lock = ProfileLock.take(directory)
        }
        guard let lock else { return false }
        defer { if lock >= 0 { close(lock) } }

        let tellServer = leaveSync(id, directory)
        AddressBook.deleteKey(account: directory.lastPathComponent)
        CertificateExceptions.forgetSites(ofProfile: id)
        do {
            try await eraseWebsiteData(id)
            try eraseFiles(id, in: root)
        } catch {
            browserLog.error("Deleting a removed profile's data failed: \(error.localizedDescription, privacy: .public)")
            return false
        }
        // Last, as a server that doesn't answer must not keep anything here.
        Task { await tellServer?() }
        return true
    }

    /// The same as turning sync off in the profile: other devices and the server keep what was synced.
    private static func leaveSync(_ id: String, _ directory: URL) -> (@MainActor () async -> Void)? {
        let file = directory.appendingPathComponent("sync.json"), account = "profile." + id, keychain = KeychainSyncSecretStore()
        guard FileManager.default.fileExists(atPath: file.path) else { keychain.delete(account); return nil }
        let session = SyncSession(file: file, secretStore: keychain, secretAccount: account, local: NoLocalData())
        try? session.loadSecrets()
        return session.leave()
    }

    private final class NoLocalData: SyncLocalStore {
        var syncData: SyncLocalData { SyncLocalData(favourites: [], readingList: [], settings: BrowserSettings(), profileName: "", profileColour: "") }
        func applySyncData(_ data: SyncLocalData) {}
    }

    private static func eraseWebsiteData(_ id: String) async throws {
        let identifier = ProfileCatalog.storageIdentifier(for: id)
        // Extensions' storage API; what their pages kept is with the website data.
        let configuration = identifier.map { WKWebExtensionController.Configuration(identifier: $0) } ?? .default()
        configuration.defaultWebsiteDataStore = .nonPersistent()
        let controller = WKWebExtensionController(configuration: configuration)
        // Session storage is only in a running extension's memory, and asking for it here is an error.
        let types: Set<WKWebExtension.DataType> = [.local, .synchronized]
        let records = await controller.dataRecords(ofTypes: types)
        if !records.isEmpty {
            await withCheckedContinuation { done in controller.removeData(ofTypes: types, from: records) { done.resume() } }
            if let problem = records.flatMap(\.errors).first { throw problem }
        }
        // WebKit keeps the extensions' folders, with little in them, under the profile's id.
        let folder = URL.libraryDirectory.appending(path: "WebKit/WebExtensions/" + (identifier?.uuidString ?? "Default"), directoryHint: .isDirectory)
        if FileManager.default.fileExists(atPath: folder.path) { try FileManager.default.removeItem(at: folder) }
        if let identifier {
            if await WKWebsiteDataStore.allDataStoreIdentifiers.contains(identifier) {
                try await WKWebsiteDataStore.remove(forIdentifier: identifier)
            }
        } else {
            await WKWebsiteDataStore.default().removeData(ofTypes: WKWebsiteDataStore.allWebsiteDataTypes(), modifiedSince: .distantPast)
        }
    }

    /// The first profile's files are in Saker's own folder, beside the profile list and the other profiles, which stay.
    static func eraseFiles(_ id: String, in root: URL) throws {
        let files = FileManager.default, directory = ProfileCatalog.directory(for: id, in: root)
        guard id == ProfileCatalog.defaultID else {
            if files.fileExists(atPath: directory.path) { try files.removeItem(at: directory) }
            return
        }
        for file in try files.contentsOfDirectory(at: root, includingPropertiesForKeys: nil) {
            let name = file.lastPathComponent
            if name == ProfileCatalog.fileName || name == "Profiles" || name.hasPrefix("profiles.damaged-") { continue }
            try files.removeItem(at: file)
        }
    }
}
