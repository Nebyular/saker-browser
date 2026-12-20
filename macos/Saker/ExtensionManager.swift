import AppKit
import CoreServices
import CryptoKit
import Observation
import UniformTypeIdentifiers
import WebKit

/// A Safari web extension found inside an app on this Mac, or an extension installed from a Firefox package.
struct AvailableExtension: Identifiable, Hashable, Sendable {
    var id: String { appexPath }
    /// The app extension bundle, or the folder of an extension installed from a file.
    let appexPath: String
    let appName: String
    let displayName: String
    var fromFile = false
}

/// What Saker remembers about an extension the user turned on.
struct ExtensionRecord: Codable, Hashable, Sendable {
    var appexPath: String
    /// Keeps the extension's storage and permissions across launches.
    var uniqueIdentifier: String
    var enabled: Bool
    var privateWindows: Bool
    /// Set for extensions installed from a Firefox package; `appexPath` is then their folder.
    var fromFile: Bool?
    var name: String?
    /// The Firefox identifier, which native messaging hosts allow. Nil for a package added from a file.
    var firefoxID: String?
    /// An update the user declined because it asked for new access; not offered again automatically.
    var skippedVersion: String?
    /// Set for a package added from a file (Add from File…). Its manifest's Firefox identifier is unsigned, so only a
    /// claim: it runs under its own identity (`uniqueIdentifier`), with no Firefox identifier, so no native messaging
    /// hosts, no identity redirect and no updates from addons.mozilla.org. Records from before this field keep theirs.
    var localFile: Bool?
    /// The Firefox identifier a local file's manifest claims, kept only to refuse another file claiming it.
    var claimedID: String?

    /// The Firefox identifier Saker vouches for (native messaging hosts, the identity redirect): only for packages
    /// from addons.mozilla.org, never for a file the user added.
    var trustedFirefoxID: String? { fromFile == true && localFile != true ? firefoxID : nil }

    /// The record for a package added from a file: its own identity, and the identifier it claims kept aside.
    static func forLocalFile(folder: URL, name: String, claimedID: String?) -> ExtensionRecord {
        ExtensionRecord(appexPath: folder.path, uniqueIdentifier: UUID().uuidString, enabled: true, privateWindows: false,
                        fromFile: true, name: name, firefoxID: nil, localFile: true, claimedID: claimedID)
    }

    /// The installed extension a file claiming `id` would collide with. A file never replaces an installed extension
    /// or takes its identity and storage, so a match is refused.
    static func installed(claiming id: String?, in records: [ExtensionRecord]) -> ExtensionRecord? {
        guard let id else { return nil }
        return records.first { $0.fromFile == true && ($0.firefoxID == id || $0.claimedID == id) }
    }
}

/// Safari web extensions through the system WebKit (`WKWebExtension`): finds them in installed apps, turns them on
/// after the user reviews what they ask for, and answers WebKit's questions about Saker's windows and tabs.
@MainActor @Observable
final class ExtensionManager: NSObject, WKWebExtensionControllerDelegate {
    static let shared = ExtensionManager()

    let controller = WKWebExtensionController(configuration: ActiveProfile.shared.extensionConfiguration())
    private(set) var available: [AvailableExtension] = []
    private(set) var records: [ExtensionRecord] = [] {
        didSet { if records != oldValue { syncObserver?() } }
    }
    /// Told when the installed extensions change, for Saker Sync's extension list.
    @ObservationIgnored var syncObserver: (@MainActor () -> Void)?
    @ObservationIgnored private var recordsLoaded = false
    /// Loaded (turned on) extensions, in the order they were turned on.
    private(set) var contexts: [WKWebExtensionContext] = []
    /// Bumped when an extension's toolbar button changes, so toolbars redraw.
    private(set) var actionRevision = 0
    private(set) var lastError: String?

    /// The toolbar button of each extension in each window, for anchoring popups.
    @ObservationIgnored private var anchors: [String: WeakView] = [:]
    private final class WeakView { weak var view: NSView?; init(_ view: NSView) { self.view = view } }

    private var recordsFile: URL { ProfileStore.shared.directory.appendingPathComponent("extensions.json") }
    /// Where extensions installed from files are unpacked, inside the profile.
    private var packagesFolder: URL { ProfileStore.shared.directory.appendingPathComponent("Extensions", isDirectory: true) }

    override init() {
        super.init()
        controller.delegate = self
    }

    // MARK: Discovery and loading

    /// True from launch until the extensions turned on before have loaded, so the first pages wait for their rules.
    private(set) var isStarting = true
    @ObservationIgnored private var waitingForStart: [() -> Void] = []

    /// Runs `body` now, or once start-up has finished, so pages restored at launch are filtered by blocking extensions.
    func afterStart(_ body: @escaping () -> Void) {
        if isStarting { waitingForStart.append(body) } else { body() }
    }

    @ObservationIgnored private var keyMonitor: Any?

    /// Extensions' keyboard shortcuts (`commands`). Saker's own menu shortcuts win, as in Chrome: a shortcut an
    /// extension suggests works only when no menu item already uses it.
    private func watchShortcuts() {
        guard keyMonitor == nil else { return }
        keyMonitor = NSEvent.addLocalMonitorForEvents(matching: .keyDown) { incoming in
            // Local monitors run on the main thread.
            nonisolated(unsafe) let event = incoming
            let handled = MainActor.assumeIsolated { () -> Bool in
                let manager = ExtensionManager.shared
                guard !manager.contexts.isEmpty, event.modifierFlags.contains(.command) || event.modifierFlags.contains(.control),
                      !Self.menuUses(event, in: NSApp.mainMenu) else { return false }
                return manager.contexts.contains { $0.performCommand(for: event) }
            }
            return handled ? nil : incoming
        }
    }

    /// True when a menu item (enabled or not) has the event's key equivalent.
    static func menuUses(_ event: NSEvent, in menu: NSMenu?) -> Bool {
        guard let menu, let typed = event.charactersIgnoringModifiers?.lowercased(), !typed.isEmpty else { return false }
        let relevant: NSEvent.ModifierFlags = [.command, .option, .control, .shift]
        let pressed = event.modifierFlags.intersection(relevant)
        for item in menu.items {
            if menuUses(event, in: item.submenu) { return true }
            let key = item.keyEquivalent
            guard !key.isEmpty, key.lowercased() == typed else { continue }
            var needed = item.keyEquivalentModifierMask.intersection(relevant)
            if key != key.lowercased() { needed.insert(.shift) }
            if needed == pressed { return true }
        }
        return false
    }

    /// Finds Safari web extensions in /Applications, then turns on the ones enabled before.
    func start() {
        watchShortcuts()
        if let data = try? Data(contentsOf: recordsFile) {
            let decoded = try? JSONDecoder().decode([ExtensionRecord].self, from: data)
            records = decoded ?? []
            // A list that couldn't be read isn't "no extensions": Saker Sync then leaves the synced list alone.
            recordsLoaded = decoded != nil
        } else {
            records = []
            recordsLoaded = true
        }
        available = Self.discover() + installedFromFiles
        Task {
            for record in records where record.enabled {
                do { try await load(record) } catch {
                    lastError = "“\(URL(fileURLWithPath: record.appexPath).deletingPathExtension().lastPathComponent)” could not be loaded: \(error.localizedDescription)"
                }
            }
            // WebKit compiles blocking rules after loading; wait for them, but never hold pages back for long.
            let deadline = Date(timeIntervalSinceNow: 10)
            while Date() < deadline,
                  contexts.contains(where: { $0.webExtension.hasContentModificationRules && !$0.hasContentModificationRules }) {
                try? await Task.sleep(for: .milliseconds(100))
            }
            isStarting = false
            scheduleUpdateChecks()
            let waiting = waitingForStart
            waitingForStart = []
            waiting.forEach { $0() }
        }
    }

    /// Looks again for installed extensions, so ones installed from the App Store while Saker runs appear without a
    /// restart. Called when Saker comes to the front and when the extension lists open.
    func refreshAvailable() {
        let found = Self.discover() + installedFromFiles
        if found != available { available = found }
    }

    nonisolated static func discover() -> [AvailableExtension] {
        // App Store apps install into /Applications. The sandbox cannot read ~/Applications, so it is not searched.
        var found: [AvailableExtension] = []
        for folder in ["/Applications"] {
            guard let apps = try? FileManager.default.contentsOfDirectory(atPath: folder) else { continue }
            for app in apps where app.hasSuffix(".app") {
                let plugins = folder + "/" + app + "/Contents/PlugIns"
                guard let appexes = try? FileManager.default.contentsOfDirectory(atPath: plugins) else { continue }
                for appex in appexes where appex.hasSuffix(".appex") {
                    let path = plugins + "/" + appex
                    guard let bundle = Bundle(path: path),
                          let point = (bundle.infoDictionary?["NSExtension"] as? [String: Any])?["NSExtensionPointIdentifier"] as? String,
                          point == "com.apple.Safari.web-extension" else { continue }
                    let name = bundle.object(forInfoDictionaryKey: "CFBundleDisplayName") as? String
                        ?? (appex as NSString).deletingPathExtension
                    found.append(AvailableExtension(appexPath: path, appName: (app as NSString).deletingPathExtension, displayName: name))
                }
            }
        }
        return found.sorted { $0.displayName.localizedStandardCompare($1.displayName) == .orderedAscending }
    }

    private var installedFromFiles: [AvailableExtension] {
        records.filter { $0.fromFile == true }
            .map { AvailableExtension(appexPath: $0.appexPath, appName: "a Firefox package", displayName: $0.name ?? "Extension", fromFile: true) }
            .sorted { $0.displayName.localizedStandardCompare($1.displayName) == .orderedAscending }
    }

    private static func webExtension(at path: String, fromFile: Bool) async throws -> WKWebExtension {
        if fromFile { return try await WKWebExtension(resourceBaseURL: URL(fileURLWithPath: path, isDirectory: true)) }
        guard let bundle = Bundle(path: path) else { throw CocoaError(.fileNoSuchFile) }
        return try await WKWebExtension(appExtensionBundle: bundle)
    }

    func record(for item: AvailableExtension) -> ExtensionRecord? {
        records.first { $0.appexPath == item.appexPath }
    }

    func context(for item: AvailableExtension) -> WKWebExtensionContext? {
        guard let record = record(for: item) else { return nil }
        return contexts.first { $0.uniqueIdentifier == record.uniqueIdentifier }
    }

    private func load(_ record: ExtensionRecord) async throws {
        if record.fromFile == true {
            // Packages added by an older Saker get the current added scripts.
            let folder = URL(fileURLWithPath: record.appexPath, isDirectory: true)
            if ExtensionPackage.needsPreparing(folder) {
                let trusted = record.trustedFirefoxID != nil
                _ = try await Task.detached { try ExtensionPackage.prepare(folder, trustsFirefoxID: trusted) }.value
            }
        }
        let webExtension = try await Self.webExtension(at: record.appexPath, fromFile: record.fromFile == true)
        let context = WKWebExtensionContext(for: webExtension)
        context.uniqueIdentifier = record.uniqueIdentifier
        // A fixed address: WebKit otherwise picks a new one each launch, and web storage tied to the old address
        // (IndexedDB, localStorage; for example 1Password's sign-in) would be lost.
        if let base = Self.baseURL(for: record) { context.baseURL = base }
        context.hasAccessToPrivateData = record.privateWindows
        // The user reviewed and accepted these when turning the extension on.
        for permission in webExtension.requestedPermissions {
            context.setPermissionStatus(.grantedExplicitly, for: permission)
        }
        // Includes the sites its content scripts run on, as the review listed them.
        for pattern in webExtension.allRequestedMatchPatterns {
            context.setPermissionStatus(.grantedExplicitly, for: pattern)
        }
        try controller.load(context)
        contexts.append(context)
        ExtensionSurfaces.shared.extensionLoaded(context)
        browserLog.debug("Extension loaded: rules=\(context.hasContentModificationRules, privacy: .public) injected=\(context.hasInjectedContent, privacy: .public) allURLs=\(context.hasAccessToAllURLs, privacy: .public) permissions=\(context.currentPermissions.map(\.rawValue).sorted().joined(separator: ","), privacy: .public) errors=\((webExtension.errors + context.errors).map(\.localizedDescription).joined(separator: " | "), privacy: .public)")
        announceOpenWindows(to: context)
    }

    /// `webkit-extension://<the record's identifier>/`, stable across launches.
    nonisolated static func baseURL(for record: ExtensionRecord) -> URL? {
        guard let id = UUID(uuidString: record.uniqueIdentifier) else { return nil }
        return URL(string: "webkit-extension://\(id.uuidString.lowercased())/")
    }

    /// WebKit learns about windows and tabs opened before the extension was loaded.
    private func announceOpenWindows(to context: WKWebExtensionContext) {
        for model in BrowserWindowModel.orderedOpenWindows() {
            context.didOpenWindow(model)
            for tab in model.tabs { context.didOpenTab(tab) }
            if let tab = model.selectedTab { context.didActivateTab(tab, previousActiveTab: nil) }
        }
        if let focused = BrowserWindowModel.lastActive { context.didFocusWindow(focused) }
    }

    /// Turns an extension on after showing what it asks for, as Windows' capability review does.
    func turnOn(_ item: AvailableExtension) async {
        lastError = nil
        do {
            let webExtension = try await Self.webExtension(at: item.appexPath, fromFile: item.fromFile)
            guard confirmTurnOn(webExtension, name: item.displayName) else { return }
            var record = record(for: item) ?? ExtensionRecord(appexPath: item.appexPath, uniqueIdentifier: UUID().uuidString,
                                                              enabled: true, privateWindows: false)
            record.enabled = true
            upsert(record)
            try await load(record)
        } catch {
            lastError = "“\(item.displayName)” could not be turned on: \(error.localizedDescription)"
        }
    }

    func turnOff(_ item: AvailableExtension) {
        guard var record = record(for: item) else { return }
        if let context = context(for: item) {
            ExtensionSurfaces.shared.extensionUnloaded(context)
            try? controller.unload(context)
            contexts.removeAll { $0 === context }
        }
        record.enabled = false
        upsert(record)
    }

    /// Private windows: off unless the user allows it for the extension.
    func setPrivateWindows(_ allowed: Bool, for item: AvailableExtension) {
        guard var record = record(for: item) else { return }
        record.privateWindows = allowed
        upsert(record)
        context(for: item)?.hasAccessToPrivateData = allowed
        actionRevision += 1  // Private windows show or hide its button.
    }

    /// Settings › Extensions › Add from File…: installs a Firefox extension package (.xpi) after the same review.
    func installFromFile() async {
        lastError = nil
        let panel = NSOpenPanel()
        panel.title = "Add an Extension from a File"
        panel.message = "Choose a Firefox extension package (.xpi)."
        panel.allowedContentTypes = [UTType(filenameExtension: "xpi") ?? .zip, .zip]
        guard panel.runModal() == .OK, let file = panel.url else { return }
        do {
            try await installPackage(try Data(contentsOf: file))
        } catch {
            lastError = "“\(file.lastPathComponent)” could not be added: \(error.localizedDescription)"
        }
    }

    /// Installs a package after the permission review. A package from addons.mozilla.org (`expectedID`) whose Firefox
    /// identifier is already installed replaces it and keeps its identity, so its storage and sign-ins survive the
    /// update. A file the user added (no `expectedID`) is unsigned: it gets its own identity and no Firefox identifier,
    /// and one claiming an installed extension's identifier is refused.
    private func installPackage(_ data: Data, expectedID: String? = nil) async throws {
        try FileManager.default.createDirectory(at: packagesFolder, withIntermediateDirectories: true)
        let parent = packagesFolder
        let fromAMO = expectedID != nil
        let installed = try await Task.detached { try ExtensionPackage.install(data, into: parent, trustsFirefoxID: fromAMO) }.value
        do {
            if let expectedID, installed.firefoxID != expectedID {
                throw NativeMessagingBridge.BridgeError(message: "The package is not the expected extension.")
            }
            if !fromAMO, let existing = ExtensionRecord.installed(claiming: installed.firefoxID, in: records) {
                throw NativeMessagingBridge.BridgeError(message: "It claims to be “\(existing.name ?? "an installed extension")”, which is already installed. A file can’t replace an installed extension; to use this file, remove the installed one first in Settings › Extensions.")
            }
            let webExtension = try await WKWebExtension(resourceBaseURL: installed.folder)
            let name = webExtension.displayName ?? installed.name
            guard confirmTurnOn(webExtension, name: name, fromLocalFile: !fromAMO) else {
                try? FileManager.default.removeItem(at: installed.folder)
                return
            }
            guard fromAMO else {
                let record = ExtensionRecord.forLocalFile(folder: installed.folder, name: name, claimedID: installed.firefoxID)
                upsert(record)
                refreshAvailable()
                try await load(record)
                return
            }
            var record = ExtensionRecord(appexPath: installed.folder.path, uniqueIdentifier: UUID().uuidString, enabled: true,
                                         privateWindows: false, fromFile: true, name: name, firefoxID: installed.firefoxID)
            if let firefoxID = installed.firefoxID, let existing = records.first(where: { $0.trustedFirefoxID == firefoxID }) {
                // An update: the same identity, the new files; the old files go.
                if let context = contexts.first(where: { $0.uniqueIdentifier == existing.uniqueIdentifier }) {
                    try? controller.unload(context)
                    contexts.removeAll { $0 === context }
                }
                record.uniqueIdentifier = existing.uniqueIdentifier
                record.privateWindows = existing.privateWindows
                records.removeAll { $0.appexPath == existing.appexPath }
                let old = URL(fileURLWithPath: existing.appexPath).standardizedFileURL
                if old.deletingLastPathComponent().path == packagesFolder.standardizedFileURL.path { try? FileManager.default.removeItem(at: old) }
            }
            upsert(record)
            refreshAvailable()
            try await load(record)
        } catch {
            try? FileManager.default.removeItem(at: installed.folder)
            throw error
        }
    }

    // MARK: Extensions from addons.mozilla.org

    /// Firefox extensions Saker can fetch for the user, by their addons.mozilla.org listing.
    struct Listing: Sendable {
        let slug: String
        let firefoxID: String
        let name: String
        static let onePassword = Listing(slug: "1password-x-password-manager", firefoxID: "{d634138d-c276-4fc8-924b-40a0ea21d284}",
                                          name: "1Password")
    }

    var hasOnePassword: Bool { records.contains { $0.trustedFirefoxID == Listing.onePassword.firefoxID } }

    /// Settings › Extensions › Get 1Password: the latest package from addons.mozilla.org, after the user agrees to the
    /// download, checked against the listing's SHA-256 and the expected identifier, then the usual review.
    /// The latest release on addons.mozilla.org of the extension with this Firefox identifier (or listing name).
    struct Release: Sendable {
        let version: String
        let url: URL
        let sha256: String
        let size: Int
        /// The extension's name and Firefox identifier, as addons.mozilla.org lists them.
        var name = ""
        var firefoxID = ""
    }

    /// The latest public release of a listing (its slug, or a Firefox identifier). With `firefoxID`, the listing must
    /// be that extension. Follows Windows' rules: a public extension, not disabled, with no extra licence agreement,
    /// a public file from addons.mozilla.org with a SHA-256, at most 32 MiB.
    nonisolated static func latestRelease(listing key: String, firefoxID: String?) async throws -> Release {
        let encoded = key.addingPercentEncoding(withAllowedCharacters: .urlPathAllowed.subtracting(CharacterSet(charactersIn: "{}"))) ?? key
        guard let api = URL(string: "https://addons.mozilla.org/api/v5/addons/addon/\(encoded)/?lang=en-US") else {
            throw NativeMessagingBridge.BridgeError(message: "The extension's listing address is not valid.")
        }
        let (json, response) = try await AMO.session.data(from: api)
        guard (response as? HTTPURLResponse)?.statusCode == 200, json.count <= 2 * 1024 * 1024,
              let root = try JSONSerialization.jsonObject(with: json) as? [String: Any] else {
            throw NativeMessagingBridge.BridgeError(message: "addons.mozilla.org did not describe the package as expected.")
        }
        guard root["type"] as? String == "extension", root["status"] as? String == "public", root["is_disabled"] as? Bool != true
        else { throw NativeMessagingBridge.BridgeError(message: "This listing has no public extension to install.") }
        if root["has_eula"] as? Bool == true {
            throw NativeMessagingBridge.BridgeError(message: "This extension asks you to accept a licence agreement first, which Saker does not support yet.")
        }
        guard let guid = root["guid"] as? String, !guid.isEmpty, guid.count <= 256, firefoxID == nil || guid == firefoxID,
              let version = root["current_version"] as? [String: Any], version["is_disabled"] as? Bool != true,
              let file = version["file"] as? [String: Any], file["status"] as? String == "public",
              let number = version["version"] as? String, number.count <= 200,
              let address = file["url"] as? String, let url = URL(string: address), AMO.isPackage(url),
              let hash = (file["hash"] as? String).flatMap({ $0.hasPrefix("sha256:") ? String($0.dropFirst(7)).lowercased() : nil }),
              hash.count == 64, hash.allSatisfy(\.isHexDigit),
              let size = (file["size"] as? NSNumber)?.intValue, size > 0, size <= min(ZipReader.Limits.extensions.totalSize, AMO.maximumPackageBytes)
        else { throw NativeMessagingBridge.BridgeError(message: "addons.mozilla.org did not describe the package as expected.") }
        let names = root["name"]
        let name = (names as? String) ?? (names as? [String: Any]).flatMap { ($0["en-US"] ?? $0.values.first) as? String } ?? guid
        return Release(version: number, url: url, sha256: hash, size: size, name: String(name.prefix(200)), firefoxID: guid)
    }

    /// Downloads a release and checks it against the listing's size and SHA-256.
    nonisolated static func download(_ release: Release) async throws -> Data {
        let (data, response) = try await AMO.session.data(from: release.url)
        guard (response as? HTTPURLResponse)?.statusCode == 200, response.url.map(AMO.isDownload) == true, data.count == release.size,
              SHA256.hash(data: data).map({ String(format: "%02x", $0) }).joined() == release.sha256 else {
            throw NativeMessagingBridge.BridgeError(message: "The downloaded package did not match addons.mozilla.org’s checksum.")
        }
        return data
    }

    private func installedManifest(_ record: ExtensionRecord) -> [String: Any]? {
        try? JSONSerialization.jsonObject(with: Data(contentsOf: URL(fileURLWithPath: record.appexPath).appendingPathComponent("manifest.json"))) as? [String: Any]
    }

    func installFromListing(_ listing: Listing) async {
        await installFromAMO(slug: listing.slug, firefoxID: listing.firefoxID, name: listing.name)
    }

    /// Installs the extension an addons.mozilla.org listing offers, after asking to download it and the usual review.
    /// Returns a message for the caller when it could not be added.
    @discardableResult
    func installFromAMO(slug: String, firefoxID: String? = nil, name: String? = nil) async -> String? {
        lastError = nil
        let listingName = name ?? "The extension"
        do {
            let release = try await Self.latestRelease(listing: slug, firefoxID: firefoxID)
            let listing = Listing(slug: slug, firefoxID: release.firefoxID, name: name ?? release.name)
            if let existing = records.first(where: { $0.trustedFirefoxID == listing.firefoxID }),
               installedManifest(existing)?["version"] as? String == release.version {
                let current = NSAlert()
                current.messageText = "\(listing.name) is up to date"
                current.informativeText = "Version \(release.version) is installed."
                current.runModal()
                return nil
            }
            let alert = NSAlert()
            alert.messageText = "Download \(listing.name) for Saker?"
            alert.informativeText = "Saker downloads \(listing.name)’s Firefox extension, version \(release.version) (\(ByteCountFormatter.string(fromByteCount: Int64(release.size), countStyle: .file))), from addons.mozilla.org and checks it before installing. You review its permissions next."
            alert.addButton(withTitle: "Download")
            alert.addButton(withTitle: "Cancel")
            guard alert.runModal() == .alertFirstButtonReturn else { return nil }
            try await installPackage(try await Self.download(release), expectedID: listing.firefoxID)
            return nil
        } catch {
            let message = "\(listingName) could not be added: \(error.localizedDescription)"
            lastError = message
            return message
        }
    }

    // MARK: Automatic updates

    @ObservationIgnored private var updateTimer: Timer?
    private(set) var lastUpdateCheck: Date?
    private(set) var updateMessage: String?

    /// Extensions added from Firefox packages update from addons.mozilla.org, as in Firefox: a minute after launch,
    /// then daily.
    private func scheduleUpdateChecks() {
        // Never under the test runner: it runs inside the user's real profile and must not change their extensions.
        guard updateTimer == nil, ProcessInfo.processInfo.environment["XCTestConfigurationFilePath"] == nil else { return }
        Task { @MainActor in
            try? await Task.sleep(for: .seconds(60), tolerance: .seconds(30))
            await checkForUpdates(interactive: false)
        }
        updateTimer = Timer.scheduledTimer(withTimeInterval: 24 * 60 * 60, repeats: true) { _ in
            Task { @MainActor in await ExtensionManager.shared.checkForUpdates(interactive: false) }
        }
        updateTimer?.tolerance = 3600
    }

    /// Updates each extension added from a package whose listing has a newer version. An update that asks for no new
    /// access installs quietly; one that does is shown to the user first (Firefox's rule), and a declined version is
    /// not offered again automatically. `interactive` is the Settings button: it also reports when all are current.
    func checkForUpdates(interactive: Bool) async {
        lastUpdateCheck = Date()
        var updated: [String] = [], failed: [String] = []
        for record in records where record.fromFile == true {
            guard let firefoxID = record.trustedFirefoxID, let installed = installedManifest(record),
                  let version = installed["version"] as? String else { continue }
            let name = record.name ?? "Extension"
            do {
                // Extensions not listed on addons.mozilla.org (a 404) are skipped.
                guard let release = try? await Self.latestRelease(listing: firefoxID, firefoxID: firefoxID),
                      ExtensionPackage.isNewer(release.version, than: version) else { continue }
                if !interactive, record.skippedVersion == release.version { continue }
                let data = try await Self.download(release)
                try FileManager.default.createDirectory(at: packagesFolder, withIntermediateDirectories: true)
                let parent = packagesFolder
                let package = try await Task.detached { try ExtensionPackage.install(data, into: parent, trustsFirefoxID: true) }.value
                guard package.firefoxID == firefoxID,
                      let manifest = try? JSONSerialization.jsonObject(with: Data(contentsOf: package.folder.appendingPathComponent("manifest.json"))) as? [String: Any]
                else {
                    try? FileManager.default.removeItem(at: package.folder)
                    throw NativeMessagingBridge.BridgeError(message: "The update is not the same extension.")
                }
                let added = ExtensionPackage.addedAccess(from: installed, to: manifest)
                if !added.isEmpty, !confirmUpdate(name: name, version: release.version, added: added) {
                    try? FileManager.default.removeItem(at: package.folder)
                    var skipped = record
                    skipped.skippedVersion = release.version
                    upsert(skipped)
                    continue
                }
                try await replace(record, with: package)
                updated.append("\(name) \(release.version)")
                browserLog.notice("Extension updated: \(name, privacy: .public) \(release.version, privacy: .public)")
            } catch {
                failed.append(name)
                browserLog.error("Extension update failed: \(name, privacy: .public): \(error.localizedDescription, privacy: .public)")
            }
        }
        updateMessage = failed.isEmpty
            ? (updated.isEmpty ? "Extensions are up to date." : "Updated " + updated.joined(separator: ", ") + ".")
            : "Could not update " + failed.joined(separator: ", ") + "."
        if interactive {
            let alert = NSAlert()
            alert.messageText = updated.isEmpty && failed.isEmpty ? "Extensions are up to date" : "Extension updates"
            alert.informativeText = updateMessage ?? ""
            alert.runModal()
        }
    }

    private func confirmUpdate(name: String, version: String, added: Set<String>) -> Bool {
        let alert = NSAlert()
        alert.messageText = "Update “\(name)” to version \(version)?"
        alert.informativeText = "The update asks for new access: \(added.sorted().prefix(12).joined(separator: ", "))\(added.count > 12 ? " and more" : "").\n\nIf you choose Not Now, the current version stays and this update is not offered again automatically."
        alert.addButton(withTitle: "Update")
        alert.addButton(withTitle: "Not Now")
        return alert.runModal() == .alertFirstButtonReturn
    }

    /// Puts an update's files in place of an installed extension's, keeping its identity, settings and storage.
    private func replace(_ existing: ExtensionRecord, with package: ExtensionPackage.Installed) async throws {
        if let context = contexts.first(where: { $0.uniqueIdentifier == existing.uniqueIdentifier }) {
            try? controller.unload(context)
            contexts.removeAll { $0 === context }
        }
        var record = existing
        record.appexPath = package.folder.path
        record.skippedVersion = nil
        records.removeAll { $0.appexPath == existing.appexPath }
        let old = URL(fileURLWithPath: existing.appexPath).standardizedFileURL
        if old.deletingLastPathComponent().path == packagesFolder.standardizedFileURL.path { try? FileManager.default.removeItem(at: old) }
        upsert(record)
        refreshAvailable()
        if record.enabled { try await load(record) }
    }


    /// Removes an extension installed from a file, with its files. Its website data in WebKit goes with its context.
    func remove(_ item: AvailableExtension) {
        guard item.fromFile, let record = record(for: item) else { return }
        if let context = context(for: item) {
            ExtensionSurfaces.shared.extensionUnloaded(context)
            try? controller.unload(context)
            contexts.removeAll { $0 === context }
        }
        records.removeAll { $0.appexPath == record.appexPath }
        if let data = try? JSONEncoder().encode(records) { try? data.write(to: recordsFile, options: .atomic) }
        // Only folders Saker made inside the profile's Extensions folder are deleted.
        let folder = URL(fileURLWithPath: record.appexPath).standardizedFileURL
        if folder.deletingLastPathComponent().path == packagesFolder.standardizedFileURL.path {
            try? FileManager.default.removeItem(at: folder)
        }
        refreshAvailable()
    }

    // MARK: Saker Sync

    private struct SafariInfo: Equatable {
        var bundleID: String
        var name: String
        var appStore: String?
    }
    /// Successful lookups only, so an app that is briefly missing (an App Store update) is looked up again.
    @ObservationIgnored private var safariInfo: [String: SafariInfo] = [:]

    /// The extension list Saker Sync carries (spec 5.10): extensions from addons.mozilla.org and Safari web extensions
    /// turned on here, never ones added from a file. Nil until the list is loaded.
    var syncList: [SyncExtension]? {
        guard recordsLoaded else { return nil }
        return records.compactMap { record in
            if let id = record.trustedFirefoxID {
                return SyncExtension(kind: .firefox, id: id, name: record.name ?? id, enabled: record.enabled)
            }
            // A Safari extension whose app is briefly missing keeps what was last read this launch; one never read
            // this launch is left out (its entry is deleted from the list; devices that have it keep it).
            guard record.fromFile != true, let info = info(forAppex: record.appexPath) else { return nil }
            return SyncExtension(kind: .safari, id: info.bundleID, name: info.name, enabled: record.enabled, appStore: info.appStore)
        }
    }

    private func info(forAppex path: String) -> SafariInfo? {
        if let known = safariInfo[path], FileManager.default.fileExists(atPath: path) { return known }
        var found: SafariInfo?
        if let bundle = Bundle(path: path), let id = bundle.bundleIdentifier {
            let name = bundle.object(forInfoDictionaryKey: "CFBundleDisplayName") as? String
                ?? URL(fileURLWithPath: path).deletingPathExtension().lastPathComponent
            // The containing app's App Store id, from Spotlight's metadata, when it came from the App Store.
            let app = URL(fileURLWithPath: path).deletingLastPathComponent().deletingLastPathComponent().deletingLastPathComponent()
            var link: String?
            if let item = MDItemCreateWithURL(nil, app as CFURL),
               let value = MDItemCopyAttribute(item, "kMDItemAppStoreAdamID" as CFString) as? NSNumber, value.int64Value > 0 {
                link = "https://apps.apple.com/app/id\(value.int64Value)"
            }
            found = SafariInfo(bundleID: id, name: name, appStore: link)
        }
        if let found { safariInfo[path] = found }
        return found ?? safariInfo[path]
    }

    /// A Safari web extension on this Mac with this bundle identifier, for a synced suggestion's Turn On.
    func availableSafariExtension(bundleID: String) -> AvailableExtension? {
        available.first { !$0.fromFile && info(forAppex: $0.appexPath)?.bundleID == bundleID }
    }

    private func upsert(_ record: ExtensionRecord) {
        records.removeAll { $0.appexPath == record.appexPath }
        records.append(record)
        if let data = try? JSONEncoder().encode(records) { try? data.write(to: recordsFile, options: .atomic) }
    }

    private func confirmTurnOn(_ webExtension: WKWebExtension, name: String, fromLocalFile: Bool = false) -> Bool {
        let alert = NSAlert()
        alert.messageText = "Turn on “\(name)”?"
        var lines: [String] = []
        if fromLocalFile {
            lines.append("Unverified: this extension comes from a file, not addons.mozilla.org. It runs as a separate extension and can’t talk to apps on this Mac.")
        }
        // For Firefox packages, what the add-on asked for itself, including permissions only Saker provides
        // (bookmarks, history…), not the native messaging Saker adds for its own services.
        let manifest = webExtension.manifest
        let permissions = manifest[ExtensionPackage.sakerKey] != nil
            ? ExtensionPackage.addonPermissions(manifest).sorted()
            : webExtension.requestedPermissions.map(\.rawValue).sorted()
        if !permissions.isEmpty { lines.append("Browser permissions: " + permissions.joined(separator: ", ") + ".") }
        let sites = Self.describe(webExtension.allRequestedMatchPatterns)
        if !sites.isEmpty { lines.append("Website access: " + sites + ".") }
        if lines.isEmpty { lines.append("This extension asks for no permissions.") }
        lines.append("It can be turned off or removed later in Settings › Extensions.")
        alert.informativeText = lines.joined(separator: "\n\n")
        alert.addButton(withTitle: "Turn On")
        alert.addButton(withTitle: "Cancel")
        return alert.runModal() == .alertFirstButtonReturn
    }

    nonisolated static func describe(_ patterns: Set<WKWebExtension.MatchPattern>) -> String {
        if patterns.contains(where: { $0.matchesAllHosts }) { return "all websites" }
        return patterns.map { $0.string }.sorted().prefix(8).joined(separator: ", ") + (patterns.count > 8 ? " and more" : "")
    }

    // MARK: Toolbar

    func registerAnchor(_ view: NSView, for context: WKWebExtensionContext, window: NSWindow?) {
        anchors["\(window?.windowNumber ?? 0)-\(context.uniqueIdentifier)"] = WeakView(view)
    }

    func performAction(_ context: WKWebExtensionContext) {
        if ExtensionSurfaces.shared.actionClicked(context) { return }
        context.performAction(for: BrowserWindowModel.lastActive?.selectedTab)
    }

    // MARK: WKWebExtensionControllerDelegate

    func webExtensionController(_ controller: WKWebExtensionController,
                                openWindowsFor extensionContext: WKWebExtensionContext) -> [any WKWebExtensionWindow] {
        BrowserWindowModel.orderedOpenWindows().filter { !$0.isPrivate || extensionContext.hasAccessToPrivateData }
    }

    func webExtensionController(_ controller: WKWebExtensionController,
                                focusedWindowFor extensionContext: WKWebExtensionContext) -> (any WKWebExtensionWindow)? {
        guard let model = BrowserWindowModel.lastActive, !model.isPrivate || extensionContext.hasAccessToPrivateData else { return nil }
        return model
    }

    func webExtensionController(_ controller: WKWebExtensionController, openNewTabUsing configuration: WKWebExtension.TabConfiguration,
                                for extensionContext: WKWebExtensionContext) async throws -> (any WKWebExtensionTab)? {
        guard let model = (configuration.window as? BrowserWindowModel) ?? BrowserWindowModel.lastActive else {
            throw CocoaError(.featureUnsupported)
        }
        let tab: BrowserTab
        if let url = configuration.url, url.scheme == "webkit-extension" || url.scheme == extensionContext.baseURL.scheme {
            tab = BrowserTab(configuration: extensionContext.webViewConfiguration ?? BrowserTab.makeConfiguration())
            tab.showsExtensionPages = true
            tab.webView.load(URLRequest(url: url))
        } else {
            tab = model.makeTab()
            if let url = configuration.url { tab.webView.load(URLRequest(url: url)) }
        }
        model.insertFromExtension(tab, at: configuration.index, select: configuration.shouldBeActive)
        tab.isPinned = configuration.shouldBePinned
        return tab
    }

    func webExtensionController(_ controller: WKWebExtensionController,
                                openOptionsPageFor extensionContext: WKWebExtensionContext) async throws {
        guard let url = extensionContext.optionsPageURL, let model = BrowserWindowModel.lastActive else {
            throw CocoaError(.featureUnsupported)
        }
        let tab = BrowserTab(configuration: extensionContext.webViewConfiguration ?? BrowserTab.makeConfiguration())
        tab.showsExtensionPages = true
        tab.webView.load(URLRequest(url: url))
        model.insertFromExtension(tab, at: model.tabs.count, select: true)
        model.window?.makeKeyAndOrderFront(nil)
    }

    func webExtensionController(_ controller: WKWebExtensionController, promptForPermissions permissions: Set<WKWebExtension.Permission>,
                                in tab: (any WKWebExtensionTab)?, for extensionContext: WKWebExtensionContext) async -> (Set<WKWebExtension.Permission>, Date?) {
        let list = permissions.map(\.rawValue).sorted().joined(separator: ", ")
        return askForAccess(extensionContext, detail: "Browser permissions: \(list).") ? (permissions, nil) : ([], nil)
    }

    func webExtensionController(_ controller: WKWebExtensionController, promptForPermissionToAccess urls: Set<URL>,
                                in tab: (any WKWebExtensionTab)?, for extensionContext: WKWebExtensionContext) async -> (Set<URL>, Date?) {
        let hosts = Set(urls.compactMap { $0.host() }).sorted().joined(separator: ", ")
        return askForAccess(extensionContext, detail: "Website access: \(hosts).") ? (urls, nil) : ([], nil)
    }

    func webExtensionController(_ controller: WKWebExtensionController, promptForPermissionMatchPatterns matchPatterns: Set<WKWebExtension.MatchPattern>,
                                in tab: (any WKWebExtensionTab)?, for extensionContext: WKWebExtensionContext) async -> (Set<WKWebExtension.MatchPattern>, Date?) {
        askForAccess(extensionContext, detail: "Website access: \(Self.describe(matchPatterns)).") ? (matchPatterns, nil) : ([], nil)
    }

    /// Windows' wording for optional access.
    private func askForAccess(_ context: WKWebExtensionContext, detail: String) -> Bool {
        let name = context.webExtension.displayName ?? "An extension"
        let alert = NSAlert()
        alert.messageText = "Allow additional extension access?"
        alert.informativeText = "\(name) wants additional access in this browser profile.\n\n\(detail)"
        alert.addButton(withTitle: "Allow")
        alert.addButton(withTitle: "Don’t Allow")
        alert.buttons[0].keyEquivalent = ""
        alert.buttons[1].keyEquivalent = "\r"
        return alert.runModal() == .alertFirstButtonReturn
    }

    // MARK: Native messaging

    /// The record of an extension installed from a package; other extensions get no native messaging.
    private func packageRecord(for context: WKWebExtensionContext) -> ExtensionRecord? {
        records.first { $0.uniqueIdentifier == context.uniqueIdentifier && $0.fromFile == true }
    }

    /// The Firefox identifier Saker vouches for (addons.mozilla.org packages only), which native messaging hosts and
    /// the identity redirect go by; nil for packages added from a file.
    func trustedFirefoxID(for context: WKWebExtensionContext) -> String? {
        packageRecord(for: context)?.trustedFirefoxID
    }

    private static let unverifiedMessage = "Extensions added from a file can’t talk to apps on this Mac. Install it from addons.mozilla.org instead."

    // Completion-handler form on purpose: the port's handlers are attached before this returns (see the bridge).
    func webExtensionController(_ controller: WKWebExtensionController, connectUsing port: WKWebExtension.MessagePort,
                                for extensionContext: WKWebExtensionContext, completionHandler: @escaping (Error?) -> Void) {
        guard let record = packageRecord(for: extensionContext) else {
            completionHandler(NativeMessagingBridge.BridgeError(message: "Native messaging is available only to extensions added from a Firefox package."))
            return
        }
        // Saker's own services for the stand-in script; never a native messaging host.
        if port.applicationIdentifier == ExtensionServices.channel {
            ExtensionServices.shared.attach(port, for: extensionContext)
            completionHandler(nil)
            return
        }
        guard let id = record.trustedFirefoxID else {
            completionHandler(NativeMessagingBridge.BridgeError(message: Self.unverifiedMessage))
            return
        }
        // Saker adds the native messaging permission to every package for its own services; apps on this Mac are
        // reachable only by add-ons that asked for it themselves.
        guard ExtensionPackage.asksForNativeMessaging(extensionContext.webExtension.manifest) else {
            completionHandler(NativeMessagingBridge.BridgeError(message: "This extension did not ask for native messaging."))
            return
        }
        NativeMessagingBridge.shared.connect(port, extensionID: id, completion: completionHandler)
    }

    func webExtensionController(_ controller: WKWebExtensionController, sendMessage message: Any, toApplicationWithIdentifier applicationIdentifier: String?,
                                for extensionContext: WKWebExtensionContext) async throws -> Any? {
        guard let record = packageRecord(for: extensionContext) else {
            throw NativeMessagingBridge.BridgeError(message: "Native messaging is available only to extensions added from a Firefox package.")
        }
        guard let id = record.trustedFirefoxID else { throw NativeMessagingBridge.BridgeError(message: Self.unverifiedMessage) }
        guard ExtensionPackage.asksForNativeMessaging(extensionContext.webExtension.manifest) else {
            throw NativeMessagingBridge.BridgeError(message: "This extension did not ask for native messaging.")
        }
        return try await NativeMessagingBridge.shared.sendOnce(message, host: applicationIdentifier, extensionID: id)
    }

    func webExtensionController(_ controller: WKWebExtensionController, didUpdate action: WKWebExtension.Action,
                                forExtensionContext context: WKWebExtensionContext) {
        actionRevision += 1
    }

    func webExtensionController(_ controller: WKWebExtensionController, presentActionPopup action: WKWebExtension.Action,
                                for context: WKWebExtensionContext) async throws {
        let key = "\(NSApp.keyWindow?.windowNumber ?? 0)-\(context.uniqueIdentifier)"
        guard let popover = action.popupPopover, let anchor = anchors[key]?.view ?? anchors.first(where: { $0.key.hasSuffix(context.uniqueIdentifier) })?.value.view else {
            throw CocoaError(.featureUnsupported)
        }
        popover.show(relativeTo: anchor.bounds, of: anchor, preferredEdge: .minY)
    }
}
