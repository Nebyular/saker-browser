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
    /// Set for a package Saker downloaded from addons.mozilla.org itself. Saker 0.1.0 kept no record of where a package
    /// came from, so one without either mark is trusted only once a verified download has replaced it.
    var fromStore: Bool?
    /// The access the user agreed to. Nil in records from before 0.1.3: what the extension asks for then is taken as it.
    var approved: ExtensionAccess?
    /// Newer access the user declined, so it isn't asked about at every launch.
    var declined: ExtensionAccess?
    /// Who signed a Safari extension when it was turned on (`ExtensionSignature`).
    var signedBy: String?
    /// Set once the user was told that Mozilla has disabled the extension, so they are asked about it only once.
    var disabledNoticed: Bool?

    /// The Firefox identifier Saker vouches for (native messaging hosts, the identity redirect): only for packages
    /// from addons.mozilla.org, never for a file the user added.
    var trustedFirefoxID: String? { fromStore == true ? listedFirefoxID : nil }

    /// The identifier to look for updates under, and to list in Saker Sync: also for a package of unknown origin.
    var listedFirefoxID: String? { fromFile == true && localFile != true ? firefoxID : nil }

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
        ExtensionGestures.shared.watch()
        keyMonitor = NSEvent.addLocalMonitorForEvents(matching: .keyDown) { incoming in
            // Local monitors run on the main thread.
            nonisolated(unsafe) let event = incoming
            let handled = MainActor.assumeIsolated { () -> Bool in
                let manager = ExtensionManager.shared
                guard !manager.contexts.isEmpty, event.modifierFlags.contains(.command) || event.modifierFlags.contains(.control),
                      !Self.menuUses(event, in: NSApp.mainMenu) else { return false }
                let isPrivate = BrowserWindowModel.lastActive?.isPrivate == true
                return manager.contexts.contains { context in
                    guard !isPrivate || context.hasAccessToPrivateData, context.performCommand(for: event) else { return false }
                    ExtensionGestures.shared.note(context.uniqueIdentifier)
                    return true
                }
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
                    let name = ExtensionName.clean(bundle.object(forInfoDictionaryKey: "CFBundleDisplayName") as? String
                        ?? (appex as NSString).deletingPathExtension)
                    found.append(AvailableExtension(appexPath: path, appName: (app as NSString).deletingPathExtension, displayName: name))
                }
            }
        }
        return found.sorted { $0.displayName.localizedStandardCompare($1.displayName) == .orderedAscending }
    }

    private var installedFromFiles: [AvailableExtension] {
        records.filter { $0.fromFile == true }
            .map { AvailableExtension(appexPath: $0.appexPath, appName: "a Firefox package", displayName: ExtensionName.clean($0.name ?? ""), fromFile: true) }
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
        var record = record
        if record.fromFile == true, record.approved == nil, let manifest = installedManifest(record), !ExtensionPackage.recordMatches(manifest),
           var unreviewed = records.first(where: { $0.uniqueIdentifier == record.uniqueIdentifier }) {
            // Saker 0.1.0 showed the list a package brought with it, not what it asks for.
            unreviewed.enabled = false
            upsert(unreviewed)
            throw NativeMessagingBridge.BridgeError(message: "It asks for more than you were shown when you added it. Turn it on again in Settings › Extensions to review its access.")
        }
        if record.fromFile != true {
            if let signer = record.signedBy, !ExtensionSignature.matches(signer, at: record.appexPath) {
                // Not the extension the user turned on: it gets neither its access nor its storage.
                record.enabled = false
                record.uniqueIdentifier = UUID().uuidString
                record.approved = nil
                record.declined = nil
                record.signedBy = nil
                record.privateWindows = false
                upsert(record)
                throw NativeMessagingBridge.BridgeError(message: "It is not from the same developer as the one you turned on. Turn it on again in Settings › Extensions if you trust it.")
            }
            record.signedBy = record.signedBy ?? ExtensionSignature.requirement(at: record.appexPath)
        }
        let webExtension = try await Self.webExtension(at: record.appexPath, fromFile: record.fromFile == true)
        // The user may have removed it or turned it off while its files were read.
        guard let current = records.first(where: { $0.uniqueIdentifier == record.uniqueIdentifier }), current.enabled,
              !contexts.contains(where: { $0.uniqueIdentifier == record.uniqueIdentifier }) else { return }
        let signer = record.signedBy
        record = current
        record.signedBy = signer
        let requested = ExtensionAccess.requested(by: webExtension)
        let approved = record.approved ?? requested
        record.approved = approved
        upsert(record)
        let context = WKWebExtensionContext(for: webExtension)
        context.uniqueIdentifier = record.uniqueIdentifier
        // A fixed address: WebKit otherwise picks a new one each launch, and web storage tied to the old address
        // (IndexedDB, localStorage; for example 1Password's sign-in) would be lost.
        if let base = Self.baseURL(for: record) { context.baseURL = base }
        context.hasAccessToPrivateData = record.privateWindows
        // Only what the user reviewed and accepted. An app's update may ask for more: that waits for the user. Saker's
        // own services use the native messaging it adds to every package; hosts need the add-on's own permission.
        for permission in webExtension.requestedPermissions
        where approved.permissions.contains(permission.rawValue) || (record.fromFile == true && permission == .nativeMessaging) {
            context.setPermissionStatus(.grantedExplicitly, for: permission)
        }
        // Includes the sites its content scripts run on, as the review listed them.
        for pattern in webExtension.allRequestedMatchPatterns
        where ExtensionAccess(sites: [pattern.string]).beyond(approved).isEmpty {
            context.setPermissionStatus(.grantedExplicitly, for: pattern)
        }
        try controller.load(context)
        contexts.append(context)
        ExtensionSurfaces.shared.extensionLoaded(context)
        browserLog.debug("Extension loaded: rules=\(context.hasContentModificationRules, privacy: .public) injected=\(context.hasInjectedContent, privacy: .public) allURLs=\(context.hasAccessToAllURLs, privacy: .public) permissions=\(context.currentPermissions.map(\.rawValue).sorted().joined(separator: ","), privacy: .public) errors=\((webExtension.errors + context.errors).map(\.localizedDescription).joined(separator: " | "), privacy: .public)")
        announceOpenWindows(to: context)
        let added = requested.beyond(approved)
        if !added.isEmpty, added != record.declined { reviewAddedAccess(added, requested: requested, record: record) }
    }

    /// The access the user agreed to for a loaded extension.
    func approvedAccess(for context: WKWebExtensionContext) -> ExtensionAccess? {
        records.first { $0.uniqueIdentifier == context.uniqueIdentifier }?.approved
    }

    /// A Safari extension whose app was updated asks for more than the user agreed to: asks once, after loading.
    private func reviewAddedAccess(_ added: ExtensionAccess, requested: ExtensionAccess, record: ExtensionRecord) {
        afterStart { [weak self] in
            Task { @MainActor in
                guard let self, let context = self.contexts.first(where: { $0.uniqueIdentifier == record.uniqueIdentifier }),
                      let host = self.window(for: context)?.window ?? BrowserWindowModel.lastActive?.window else { return }
                let allowed = await Self.confirmAdded(added, title: "Allow “\(context.webExtension.shownName)” more access?",
                                                      text: "The extension was updated and asks for new access.",
                                                      refusal: "If you choose Don’t Allow, it keeps the access it has.",
                                                      buttons: ("Allow", "Don’t Allow"), on: host)
                guard var current = self.records.first(where: { $0.uniqueIdentifier == record.uniqueIdentifier }),
                      self.contexts.contains(where: { $0 === context }) else { return }
                current.approved = allowed ? requested : current.approved
                current.declined = allowed ? nil : added
                self.upsert(current)
                guard allowed else { return }
                for permission in context.webExtension.requestedPermissions { context.setPermissionStatus(.grantedExplicitly, for: permission) }
                for pattern in context.webExtension.allRequestedMatchPatterns { context.setPermissionStatus(.grantedExplicitly, for: pattern) }
            }
        }
    }

    /// Asks about new access, listing it in full, as a sheet: the question can appear while the user is typing.
    private static func confirmAdded(_ added: ExtensionAccess, title: String, text: String, refusal: String, buttons: (String, String),
                                     on host: NSWindow) async -> Bool {
        let alert = NSAlert()
        alert.messageText = title
        alert.informativeText = ([text] + added.description + [refusal]).joined(separator: "\n\n")
        alert.accessoryView = added.siteList
        alert.addButton(withTitle: buttons.0)
        alert.addButton(withTitle: buttons.1)
        return await ExtensionPrompts.confirm(alert, on: host)
    }

    /// `webkit-extension://<the record's identifier>/`, stable across launches.
    nonisolated static func baseURL(for record: ExtensionRecord) -> URL? { baseURL(forIdentifier: record.uniqueIdentifier) }

    nonisolated static func baseURL(forIdentifier identifier: String) -> URL? {
        guard let id = UUID(uuidString: identifier) else { return nil }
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
            record.approved = .requested(by: webExtension)
            record.declined = nil
            if !item.fromFile {
                // Another developer's extension now at the same place starts afresh.
                if let signer = record.signedBy, !ExtensionSignature.matches(signer, at: item.appexPath) { record.uniqueIdentifier = UUID().uuidString }
                record.signedBy = ExtensionSignature.requirement(at: item.appexPath)
            }
            upsert(record)
            try await load(record)
        } catch {
            lastError = "“\(item.displayName)” could not be turned on: \(error.localizedDescription)"
        }
    }

    func turnOff(_ item: AvailableExtension) {
        guard var record = record(for: item) else { return }
        if let context = context(for: item) { unload(context) }
        record.enabled = false
        upsert(record)
    }

    /// Stops an extension with everything of it that could go on alone: its sidebar, its pages open in tabs, and its
    /// connections to Saker's services and to apps on this Mac.
    private func unload(_ context: WKWebExtensionContext) {
        ExtensionSurfaces.shared.extensionUnloaded(context)
        closePages(of: context)
        contexts.removeAll { $0 === context }
        ExtensionServices.shared.disconnect(context.uniqueIdentifier)
        NativeMessagingBridge.shared.disconnect(context.uniqueIdentifier)
        try? controller.unload(context)
    }

    /// The extension each tab made for an extension's page belongs to.
    @ObservationIgnored private let pageOwners = NSMapTable<BrowserTab, NSString>.weakToStrongObjects()

    /// A tab for one of the extension's own pages.
    func makePage(_ url: URL, for context: WKWebExtensionContext) -> BrowserTab {
        let tab = BrowserTab(configuration: context.webViewConfiguration ?? BrowserTab.makeConfiguration())
        tab.showsExtensionPages = true
        pageOwners.setObject(context.uniqueIdentifier as NSString, forKey: tab)
        tab.webView.load(URLRequest(url: url))
        return tab
    }

    /// Closes the extension's own pages, and blank or made-up pages they opened, which run as part of the extension.
    func closePages(of context: WKWebExtensionContext, inPrivateWindowsOnly: Bool = false) {
        func isOwn(_ tab: BrowserTab?) -> Bool { tab.flatMap { pageOwners.object(forKey: $0) } as String? == context.uniqueIdentifier }
        for window in BrowserWindowModel.orderedOpenWindows() where window.isPrivate || !inPrivateWindowsOnly {
            let pages = window.tabs.filter { tab in
                isOwn(tab) || (isOwn(tab.opener) && ["about", "blob", "data"].contains(tab.webView.url?.scheme ?? "about"))
            }
            // A window must not close with its last tab because an extension was turned off.
            if !pages.isEmpty, pages.count == window.tabs.count { window.newTab() }
            pages.forEach(window.close)
        }
    }

    /// Private windows: off unless the user allows it for the extension.
    func setPrivateWindows(_ allowed: Bool, for item: AvailableExtension) {
        guard var record = record(for: item) else { return }
        record.privateWindows = allowed
        upsert(record)
        if let context = context(for: item) {
            context.hasAccessToPrivateData = allowed
            if !allowed {
                ExtensionSurfaces.shared.close(context, inPrivateWindowsOnly: true)
                closePages(of: context, inPrivateWindowsOnly: true)
            }
        }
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
            let name = ExtensionName.clean(webExtension.displayName ?? installed.name)
            guard confirmTurnOn(webExtension, name: name, fromLocalFile: !fromAMO) else {
                try? FileManager.default.removeItem(at: installed.folder)
                return
            }
            guard fromAMO else {
                var record = ExtensionRecord.forLocalFile(folder: installed.folder, name: name, claimedID: installed.firefoxID)
                record.approved = .requested(by: webExtension)
                upsert(record)
                refreshAvailable()
                try await load(record)
                return
            }
            var record = ExtensionRecord(appexPath: installed.folder.path, uniqueIdentifier: UUID().uuidString, enabled: true,
                                         privateWindows: false, fromFile: true, name: name, firefoxID: installed.firefoxID, fromStore: true,
                                         approved: .requested(by: webExtension))
            if let firefoxID = installed.firefoxID, let existing = records.first(where: { $0.listedFirefoxID == firefoxID }) {
                // An update: the same identity, the new files; the old files go.
                if let context = contexts.first(where: { $0.uniqueIdentifier == existing.uniqueIdentifier }) { unload(context) }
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

    var hasOnePassword: Bool { records.contains { $0.listedFirefoxID == Listing.onePassword.firefoxID } }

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

    /// Why addons.mozilla.org offers nothing for an extension that is installed.
    enum ListingProblem: LocalizedError, Equatable {
        case notListed, withdrawn, disabledByMozilla

        var errorDescription: String? {
            switch self {
            case .notListed: "It is not on addons.mozilla.org."
            case .withdrawn: "This listing has no public extension to install."
            case .disabledByMozilla: "Mozilla has disabled this extension."
            }
        }

        /// From the listing API's answer: 404 for an unknown extension; 401 or 403, with the reason, for one that is no
        /// longer public. Nil for any other answer.
        init?(status: Int?, answer: [String: Any]?) {
            switch status {
            case 404: self = .notListed
            case 401, 403:
                if answer?["is_disabled_by_mozilla"] as? Bool == true { self = .disabledByMozilla }
                else if answer?["is_disabled_by_developer"] as? Bool == true { self = .withdrawn }
                else { return nil }
            default: return nil
            }
        }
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
        let status = (response as? HTTPURLResponse)?.statusCode
        if json.count <= 2 * 1024 * 1024,
           let problem = ListingProblem(status: status, answer: try? JSONSerialization.jsonObject(with: json) as? [String: Any]) { throw problem }
        guard status == 200, json.count <= 2 * 1024 * 1024,
              let root = try JSONSerialization.jsonObject(with: json) as? [String: Any] else {
            throw NativeMessagingBridge.BridgeError(message: "addons.mozilla.org did not describe the package as expected.")
        }
        guard root["type"] as? String == "extension", root["status"] as? String == "public", root["is_disabled"] as? Bool != true
        else { throw ListingProblem.withdrawn }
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
        return Release(version: number, url: url, sha256: hash, size: size, name: ExtensionName.clean(name), firefoxID: guid)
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
        guard updateTimer == nil, !SyncManager.isTesting else { return }
        Task { @MainActor in
            // A package of unknown origin (from Saker 0.1.0) can't reach its app until a verified copy replaces it, so soon.
            let unverified = records.contains { $0.listedFirefoxID != nil && $0.trustedFirefoxID == nil }
            try? await Task.sleep(for: .seconds(unverified ? 2 : 60), tolerance: .seconds(unverified ? 1 : 30))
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
        // A question about an update can stay open for as long as the user likes.
        guard !isCheckingForUpdates else {
            updateMessage = "An update check is already under way."
            return
        }
        isCheckingForUpdates = true
        defer { isCheckingForUpdates = false }
        lastUpdateCheck = Date()
        var updated: [String] = [], failed: [String] = [], withdrawn: [String] = [], disabled: [String] = []
        var questions: [Update] = []
        for record in records where record.fromFile == true {
            guard let firefoxID = record.listedFirefoxID, let installed = installedManifest(record),
                  let version = installed["version"] as? String else { continue }
            let name = ExtensionName.clean(record.name ?? "")
            do {
                let release = try await Self.latestRelease(listing: firefoxID, firefoxID: firefoxID)
                guard ExtensionPackage.isNewer(release.version, than: version)
                        || (record.trustedFirefoxID == nil && !ExtensionPackage.isNewer(version, than: release.version)) else { continue }
                if !interactive, record.skippedVersion == release.version { continue }
                let data = try await Self.download(release)
                try FileManager.default.createDirectory(at: packagesFolder, withIntermediateDirectories: true)
                let parent = packagesFolder
                let package = try await Task.detached { try ExtensionPackage.install(data, into: parent, trustsFirefoxID: true) }.value
                do {
                    guard package.firefoxID == firefoxID else {
                        throw NativeMessagingBridge.BridgeError(message: "The update is not the same extension.")
                    }
                    let requested = ExtensionAccess.requested(by: try await WKWebExtension(resourceBaseURL: package.folder))
                    let approved: ExtensionAccess
                    if let known = record.approved { approved = known } else {
                        approved = .requested(by: try await Self.webExtension(at: record.appexPath, fromFile: true))
                    }
                    let update = Update(id: record.uniqueIdentifier, replacing: record.appexPath, name: name, version: release.version, package: package,
                                        requested: requested, added: requested.beyond(approved))
                    if !update.added.isEmpty {
                        // Asked at the end, so an unanswered question doesn't hold up the other extensions' updates.
                        questions.append(update)
                    } else if try await install(update) {
                        updated.append("\(name) \(release.version)")
                    }
                } catch {
                    // Once installed, the package's folder is the extension's.
                    if !records.contains(where: { $0.appexPath == package.folder.path }) { try? FileManager.default.removeItem(at: package.folder) }
                    throw error
                }
            } catch ListingProblem.notListed {
                continue
            } catch ListingProblem.withdrawn {
                withdrawn.append(name)
            } catch ListingProblem.disabledByMozilla {
                disabled.append(name)
                Task { await askAboutDisabled(record.uniqueIdentifier) }
            } catch {
                failed.append(name)
                browserLog.error("Extension update failed: \(name, privacy: .public): \(error.localizedDescription, privacy: .public)")
            }
        }
        for update in questions {
            do {
                if try await ask(about: update), try await install(update) { updated.append("\(update.name) \(update.version)") }
            } catch {
                failed.append(update.name)
                browserLog.error("Extension update failed: \(update.name, privacy: .public): \(error.localizedDescription, privacy: .public)")
            }
        }
        updateMessage = Self.updateSummary(updated: updated, failed: failed, withdrawn: withdrawn, disabled: disabled)
        if interactive {
            let alert = NSAlert()
            alert.messageText = (updated + failed + withdrawn + disabled).isEmpty ? "Extensions are up to date" : "Extension updates"
            alert.informativeText = updateMessage ?? ""
            alert.runModal()
        }
    }

    @ObservationIgnored private var isCheckingForUpdates = false

    /// A newer version, downloaded and unpacked.
    private struct Update {
        let id: String
        /// The installed files it was checked against.
        let replacing: String
        let name: String
        let version: String
        let package: ExtensionPackage.Installed
        let requested: ExtensionAccess
        /// What it asks for beyond what the user agreed to.
        let added: ExtensionAccess
    }

    /// "Up to date" only when every listing could be read and is still public.
    static func updateSummary(updated: [String], failed: [String], withdrawn: [String], disabled: [String]) -> String {
        var lines: [String] = []
        if !updated.isEmpty { lines.append("Updated " + updated.joined(separator: ", ") + ".") }
        if !failed.isEmpty { lines.append("Could not check or update " + failed.joined(separator: ", ") + ".") }
        if !withdrawn.isEmpty { lines.append("No longer offered on addons.mozilla.org, so no updates: " + withdrawn.joined(separator: ", ") + ".") }
        if !disabled.isEmpty { lines.append("Disabled by Mozilla, so consider turning off: " + disabled.joined(separator: ", ") + ".") }
        return lines.isEmpty ? "Extensions are up to date." : lines.joined(separator: " ")
    }

    /// Whether the user accepts an update's new access. A refused version is remembered; one that could not be asked
    /// about (no window open) comes up again at the next check.
    private func ask(about update: Update) async throws -> Bool {
        let host = contexts.first { $0.uniqueIdentifier == update.id }.flatMap { window(for: $0)?.window } ?? BrowserWindowModel.lastActive?.window
        var accepted = false
        if let host, records.contains(where: { $0.uniqueIdentifier == update.id && $0.appexPath == update.replacing }) {
            accepted = await Self.confirmAdded(update.added, title: "Update “\(update.name)” to version \(ExtensionName.clean(update.version))?",
                                               text: "The update asks for new access.",
                                               refusal: "If you choose Not Now, the current version stays and this update is not offered again automatically.",
                                               buttons: ("Update", "Not Now"), on: host)
            if !accepted, var current = records.first(where: { $0.uniqueIdentifier == update.id }) {
                current.skippedVersion = update.version
                upsert(current)
            }
        }
        if !accepted { try? FileManager.default.removeItem(at: update.package.folder) }
        return accepted
    }

    /// Installs an update over the extension as it is now: the user may have removed it, turned it off or changed its
    /// settings while the update downloaded. False when it is gone, or was updated another way.
    private func install(_ update: Update) async throws -> Bool {
        guard let current = records.first(where: { $0.uniqueIdentifier == update.id && $0.appexPath == update.replacing }) else {
            try? FileManager.default.removeItem(at: update.package.folder)
            return false
        }
        try await replace(current, with: update.package, approved: update.requested)
        browserLog.notice("Extension updated: \(update.name, privacy: .public) \(update.version, privacy: .public)")
        return true
    }

    /// Mozilla disables extensions it finds harmful. Said once, with the choice left to the user.
    private func askAboutDisabled(_ id: String) async {
        guard var record = records.first(where: { $0.uniqueIdentifier == id }), record.enabled, record.disabledNoticed != true,
              let host = BrowserWindowModel.lastActive?.window else { return }
        record.disabledNoticed = true
        upsert(record)
        let alert = NSAlert()
        alert.messageText = "Turn off “\(ExtensionName.clean(record.name ?? ""))”?"
        alert.informativeText = "Mozilla has disabled this extension on addons.mozilla.org, which it does when an extension breaks its rules or is unsafe. It gets no more updates."
        alert.addButton(withTitle: "Turn Off")
        alert.addButton(withTitle: "Keep")
        guard await ExtensionPrompts.confirm(alert, on: host), let current = records.first(where: { $0.uniqueIdentifier == id }),
              let item = available.first(where: { $0.appexPath == current.appexPath }) else { return }
        turnOff(item)
    }

    /// Puts an update's files in place of an installed extension's, keeping its identity, settings and storage.
    private func replace(_ existing: ExtensionRecord, with package: ExtensionPackage.Installed, approved: ExtensionAccess) async throws {
        if let context = contexts.first(where: { $0.uniqueIdentifier == existing.uniqueIdentifier }) { unload(context) }
        var record = existing
        record.appexPath = package.folder.path
        record.skippedVersion = nil
        record.disabledNoticed = nil
        record.fromStore = true
        record.approved = approved
        records.removeAll { $0.appexPath == existing.appexPath }
        let old = URL(fileURLWithPath: existing.appexPath).standardizedFileURL
        if old.deletingLastPathComponent().path == packagesFolder.standardizedFileURL.path { try? FileManager.default.removeItem(at: old) }
        upsert(record)
        refreshAvailable()
        if record.enabled { try await load(record) }
    }


    /// Removes an extension installed from a file, with its files and what it stored.
    func remove(_ item: AvailableExtension) {
        guard item.fromFile, let record = record(for: item) else { return }
        if let context = context(for: item) { unload(context) }
        records.removeAll { $0.appexPath == record.appexPath }
        if let data = try? JSONEncoder().encode(records) { try? data.write(to: recordsFile, options: .atomic) }
        // Only folders Saker made inside the profile's Extensions folder are deleted.
        let folder = URL(fileURLWithPath: record.appexPath).standardizedFileURL
        if folder.deletingLastPathComponent().path == packagesFolder.standardizedFileURL.path {
            try? FileManager.default.removeItem(at: folder)
        }
        refreshAvailable()
        Task { await Self.eraseData(of: record.uniqueIdentifier, in: controller) }
    }

    /// Deletes what an extension stored: unloading alone keeps it, for the next time it is on. WebKit deletes what is in
    /// the storage API, but doesn't list what its pages kept themselves (IndexedDB, localStorage, caches).
    static func eraseData(of uniqueIdentifier: String, in controller: WKWebExtensionController) async {
        do { try await erasePageStorage(of: uniqueIdentifier, in: controller) } catch {
            browserLog.error("Extension page storage not deleted: \(error.localizedDescription, privacy: .public)")
        }
        let types = WKWebExtensionController.allExtensionDataTypes
        let records = await controller.dataRecords(ofTypes: types).filter { $0.uniqueIdentifier == uniqueIdentifier }
        guard !records.isEmpty else { return }
        await withCheckedContinuation { done in controller.removeData(ofTypes: types, from: records) { done.resume() } }
        let problems = records.flatMap(\.errors).map(\.localizedDescription)
        if !problems.isEmpty { browserLog.error("Extension data not fully deleted: \(problems.joined(separator: " | "), privacy: .public)") }
    }

    /// Only a page at the extension's own address can clear that storage, so an empty stand-in extension with one blank
    /// page takes the address for a moment. None of the removed extension's code runs.
    private static func erasePageStorage(of uniqueIdentifier: String, in controller: WKWebExtensionController) async throws {
        guard let base = baseURL(forIdentifier: uniqueIdentifier) else { return }
        let folder = FileManager.default.temporaryDirectory.appendingPathComponent("saker-erase-\(UUID().uuidString)", isDirectory: true)
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: folder) }
        try Data(#"{"manifest_version":3,"name":"Removed extension","version":"1"}"#.utf8).write(to: folder.appendingPathComponent("manifest.json"))
        try Data("<!doctype html>".utf8).write(to: folder.appendingPathComponent("blank.html"))
        let context = WKWebExtensionContext(for: try await WKWebExtension(resourceBaseURL: folder))
        context.uniqueIdentifier = uniqueIdentifier
        context.baseURL = base
        try controller.load(context)
        defer { try? controller.unload(context) }
        guard let configuration = context.webViewConfiguration else { return }
        let webView = WKWebView(frame: .zero, configuration: configuration)
        let page = base.appendingPathComponent("blank.html")
        webView.load(URLRequest(url: page))
        for _ in 0..<100 where webView.isLoading || webView.url != page { try await Task.sleep(for: .milliseconds(50)) }
        _ = try await webView.callAsyncJavaScript("""
            localStorage.clear();
            for (const { name } of await indexedDB.databases()) await new Promise(done => {
                const request = indexedDB.deleteDatabase(name);
                request.onsuccess = request.onerror = request.onblocked = done;
            });
            if (globalThis.caches) for (const name of await caches.keys()) await caches.delete(name);
            """, contentWorld: .page)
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
            // One being installed for another device isn't here until it works, or its removal would go to the account.
            if record.uniqueIdentifier == installingSynced { return nil }
            if let id = record.listedFirefoxID {
                return SyncExtension(kind: .firefox, id: id, name: record.name ?? id, enabled: record.enabled, permissions: approvedText(record))
            }
            // A Safari extension whose app is briefly missing keeps what was last read this launch; one never read
            // this launch is left out (its entry is deleted from the list; devices that have it keep it).
            guard record.fromFile != true, let info = info(forAppex: record.appexPath) else { return nil }
            return SyncExtension(kind: .safari, id: info.bundleID, name: info.name, enabled: record.enabled, appStore: info.appStore)
        }
    }

    /// What the user approved, as the manifest writes it. An installed package never asks for more than that.
    private func approvedText(_ record: ExtensionRecord) -> [String]? {
        if let known = requiredText[record.appexPath] { return known }
        guard let manifest = installedManifest(record) else { return nil }
        let required = ExtensionPackage.required(manifest).sorted()
        requiredText[record.appexPath] = required
        return required
    }
    @ObservationIgnored private var requiredText: [String: [String]] = [:]

    /// Installs an add-on from another device by itself: from addons.mozilla.org, with the checks of any install, and only
    /// if it requires nothing beyond `permissions`, which the user approved on that device (spec 5.10).
    func installSynced(firefoxID: String, permissions: [String], refused: String?) async throws(SyncedInstallError) {
        func failure(_ error: any Error, _ version: String? = nil) -> SyncedInstallError { .init(version: version, message: error.localizedDescription) }
        let release: Release, package: ExtensionPackage.Installed
        do { release = try await Self.latestRelease(listing: firefoxID, firefoxID: firefoxID) } catch { throw failure(error) }
        if release.version == refused { throw .init(version: refused, message: nil) }
        do {
            let data = try await Self.download(release)
            try FileManager.default.createDirectory(at: packagesFolder, withIntermediateDirectories: true)
            let parent = packagesFolder
            package = try await Task.detached { try ExtensionPackage.install(data, into: parent, trustsFirefoxID: true) }.value
        } catch { throw failure(error) }
        var isInstalled = false
        defer { if !isInstalled { try? FileManager.default.removeItem(at: package.folder) } }
        guard package.firefoxID == firefoxID, let manifest = ExtensionPackage.manifest(in: package.folder) else {
            throw .init(version: release.version, message: "The package is not the expected extension.")
        }
        guard ExtensionPackage.required(manifest).isSubset(of: permissions) else {
            throw .init(version: release.version, message: "It now asks for more than you allowed on your other device.")
        }
        do {
            let webExtension = try await WKWebExtension(resourceBaseURL: package.folder)
            // Installed another way meanwhile.
            guard ExtensionRecord.installed(claiming: firefoxID, in: records) == nil else { return }
            let record = ExtensionRecord(appexPath: package.folder.path, uniqueIdentifier: UUID().uuidString, enabled: true, privateWindows: false,
                                         fromFile: true, name: ExtensionName.clean(webExtension.displayName ?? package.name), firefoxID: firefoxID,
                                         fromStore: true, approved: .requested(by: webExtension))
            isInstalled = true
            installingSynced = record.uniqueIdentifier
            defer {
                installingSynced = nil
                syncObserver?()
            }
            upsert(record)
            refreshAvailable()
            do { try await load(record) } catch {
                if let item = available.first(where: { $0.appexPath == record.appexPath }) { remove(item) }
                throw error
            }
            browserLog.notice("Extension installed from another device: \(record.name ?? "", privacy: .public)")
        } catch { throw failure(error, release.version) }
    }

    @ObservationIgnored private var installingSynced: String?

    struct SyncedInstallError: Error {
        /// The version that was refused; nil when there was nothing to judge (a failed download, say).
        var version: String?
        /// Nil when that version was refused before.
        var message: String?
    }

    /// The installed add-on with this Firefox id, for the notice's Remove.
    func removeAddOn(firefoxID: String) {
        guard let record = records.first(where: { $0.listedFirefoxID == firefoxID }),
              let item = available.first(where: { $0.appexPath == record.appexPath }) else { return }
        remove(item)
    }

    private func info(forAppex path: String) -> SafariInfo? {
        if let known = safariInfo[path], FileManager.default.fileExists(atPath: path) { return known }
        var found: SafariInfo?
        if let bundle = Bundle(path: path), let id = bundle.bundleIdentifier {
            let name = ExtensionName.clean(bundle.object(forInfoDictionaryKey: "CFBundleDisplayName") as? String
                ?? URL(fileURLWithPath: path).deletingPathExtension().lastPathComponent)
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

    /// A Safari web extension on this Mac with this bundle identifier, for a synced suggestion's Turn On. Only one from
    /// the Mac App Store: any app can claim another's identifier. Others can still be turned on from their own row.
    func availableSafariExtension(bundleID: String) -> AvailableExtension? {
        available.first {
            !$0.fromFile && info(forAppex: $0.appexPath)?.bundleID == bundleID && ExtensionSignature.isFromAppStore(bundleID, at: $0.appexPath)
        }
    }

    private func upsert(_ record: ExtensionRecord) {
        if let index = records.firstIndex(where: { $0.appexPath == record.appexPath }) { records[index] = record } else { records.append(record) }
        if let data = try? JSONEncoder().encode(records) { try? data.write(to: recordsFile, options: .atomic) }
    }

    private func confirmTurnOn(_ webExtension: WKWebExtension, name: String, fromLocalFile: Bool = false) -> Bool {
        let alert = NSAlert()
        alert.messageText = "Turn on “\(name)”?"
        var lines: [String] = []
        if fromLocalFile {
            lines.append("Unverified: this extension comes from a file, not addons.mozilla.org. It runs as a separate extension and can’t talk to apps on this Mac.")
        }
        let access = ExtensionAccess.requested(by: webExtension)
        lines += access.description
        if access.permissions.isEmpty, access.sites.isEmpty { lines.append("This extension asks for no permissions.") }
        alert.accessoryView = access.siteList
        lines.append("You can turn it off or remove it later in Settings › Extensions.")
        alert.informativeText = lines.joined(separator: "\n\n")
        alert.addButton(withTitle: "Turn On")
        alert.addButton(withTitle: "Cancel")
        return alert.runModal() == .alertFirstButtonReturn
    }

    // MARK: Toolbar

    func registerAnchor(_ view: NSView, for context: WKWebExtensionContext, window: NSWindow?) {
        anchors["\(window?.windowNumber ?? 0)-\(context.uniqueIdentifier)"] = WeakView(view)
    }

    /// The user chose the extension's button or its entry in a menu. A private window's tab is given only to extensions
    /// allowed there (the menu lists all of them while another kind of window is in front).
    func performAction(_ context: WKWebExtensionContext) {
        ExtensionGestures.shared.note(context.uniqueIdentifier)
        if ExtensionSurfaces.shared.actionClicked(context) { return }
        let window = BrowserWindowModel.lastActive.flatMap { !$0.isPrivate || context.hasAccessToPrivateData ? $0 : nil }
        context.performAction(for: window?.selectedTab)
    }

    /// The window an extension's page or question goes to: the last used one, or the newest ordinary one when that is a
    /// private window the extension isn't allowed in.
    func window(for context: WKWebExtensionContext) -> BrowserWindowModel? {
        Self.window(among: BrowserWindowModel.orderedOpenWindows(), last: BrowserWindowModel.lastActive, privateAccess: context.hasAccessToPrivateData)
    }

    static func window(among open: [BrowserWindowModel], last: BrowserWindowModel?, privateAccess: Bool) -> BrowserWindowModel? {
        let allowed = open.filter { !$0.isPrivate || privateAccess }
        return allowed.first { $0 === last } ?? allowed.last
    }

    /// As `window(for:)`, opening an ordinary window when only private ones the extension isn't allowed in are open.
    private func windowForPage(of context: WKWebExtensionContext) async throws -> BrowserWindowModel {
        if let window = window(for: context) { return window }
        BrowserWindowModel.openBrowserWindow?()
        for _ in 0..<20 {
            try await Task.sleep(for: .milliseconds(100))
            if let window = window(for: context) { return window }
        }
        throw CocoaError(.featureUnsupported)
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
        let named = (configuration.window as? BrowserWindowModel).flatMap { !$0.isPrivate || extensionContext.hasAccessToPrivateData ? $0 : nil }
        let model: BrowserWindowModel
        if let named { model = named } else { model = try await windowForPage(of: extensionContext) }
        let tab: BrowserTab
        if let url = configuration.url, url.scheme == "webkit-extension" || url.scheme == extensionContext.baseURL.scheme {
            tab = makePage(url, for: extensionContext)
        } else {
            tab = model.makeTab()
            if let url = configuration.url { tab.webView.load(URLRequest(url: url)) }
        }
        model.insertFromExtension(tab, at: configuration.index, select: configuration.shouldBeActive)
        if configuration.shouldBePinned { model.setPinned(tab, true) }
        return tab
    }

    func webExtensionController(_ controller: WKWebExtensionController,
                                openOptionsPageFor extensionContext: WKWebExtensionContext) async throws {
        guard let url = extensionContext.optionsPageURL else { throw CocoaError(.featureUnsupported) }
        let model = try await windowForPage(of: extensionContext)
        let tab = makePage(url, for: extensionContext)
        model.insertFromExtension(tab, at: model.tabs.count, select: true)
        model.window?.makeKeyAndOrderFront(nil)
    }

    func webExtensionController(_ controller: WKWebExtensionController, promptForPermissions permissions: Set<WKWebExtension.Permission>,
                                in tab: (any WKWebExtensionTab)?, for extensionContext: WKWebExtensionContext) async -> (Set<WKWebExtension.Permission>, Date?) {
        await askForAccess(extensionContext, ExtensionAccess(permissions: Set(permissions.map(\.rawValue))), in: tab) ? (permissions, nil) : ([], nil)
    }

    func webExtensionController(_ controller: WKWebExtensionController, promptForPermissionToAccess urls: Set<URL>,
                                in tab: (any WKWebExtensionTab)?, for extensionContext: WKWebExtensionContext) async -> (Set<URL>, Date?) {
        await askForAccess(extensionContext, ExtensionAccess(sites: Set(urls.map { $0.host() ?? $0.absoluteString })), in: tab) ? (urls, nil) : ([], nil)
    }

    func webExtensionController(_ controller: WKWebExtensionController, promptForPermissionMatchPatterns matchPatterns: Set<WKWebExtension.MatchPattern>,
                                in tab: (any WKWebExtensionTab)?, for extensionContext: WKWebExtensionContext) async -> (Set<WKWebExtension.MatchPattern>, Date?) {
        await askForAccess(extensionContext, ExtensionAccess(sites: Set(matchPatterns.map(\.string))), in: tab) ? (matchPatterns, nil) : ([], nil)
    }

    /// Windows' wording for optional access. An extension can ask at any time, with no click.
    private func askForAccess(_ context: WKWebExtensionContext, _ access: ExtensionAccess, in tab: (any WKWebExtensionTab)?) async -> Bool {
        guard !access.isEmpty, let host = (tab as? BrowserTab)?.window?.window ?? window(for: context)?.window ?? BrowserWindowModel.lastActive?.window
        else { return false }
        return await ExtensionPrompts.shared.ask(.access, by: context.uniqueIdentifier) {
            let alert = NSAlert()
            alert.messageText = "Allow additional extension access?"
            alert.informativeText = (["“\(context.webExtension.shownName)” wants additional access in this browser profile."] + access.description).joined(separator: "\n\n")
            alert.accessoryView = access.siteList
            alert.addButton(withTitle: "Allow")
            alert.addButton(withTitle: "Don’t Allow")
            return await ExtensionPrompts.confirm(alert, on: host) ? true : nil
        } ?? false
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
        NativeMessagingBridge.shared.connect(port, extensionID: id, owner: extensionContext.uniqueIdentifier, completion: completionHandler)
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
        return try await NativeMessagingBridge.shared.sendOnce(message, host: applicationIdentifier, extensionID: id, owner: extensionContext.uniqueIdentifier)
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
