import AppKit
import Foundation
import Network
import Observation

/// Saker Sync for the running profile: Settings › Sync drives it, and it keeps the profile's favourites, Reading List,
/// name and colour, settings, history, open tabs, saved addresses and extension list in step with its space. Private
/// windows' browsing (history, open tabs) never syncs; what the user explicitly saves to the profile from one (a
/// favourite, a Reading List page) is the profile's, and syncs (spec 8).
///
/// The Keychain is read only when the profile has sync turned on, or while the user sets it up; never in tests.
@MainActor @Observable
final class SyncManager {
    static let shared = SyncManager()

    enum Status: Equatable {
        /// Not set up for this profile.
        case off
        /// Signed in, choosing a space.
        case choosingSpace
        /// Waiting for the user to confirm the first sync's summary.
        case confirmingFirstSync
        case idle
        case syncing
        /// The token no longer works; the passphrase signs in again.
        case signedOut
    }

    private(set) var status = Status.off
    private(set) var lastError: String?
    private(set) var lastSync: Date?
    private(set) var skipped = 0
    private(set) var devices: [SyncAPI.Device] = []
    private(set) var firstSyncPlan: SyncFirstSyncPlan?
    private(set) var eventsConnected = false
    /// This launch found favourites, the Reading List or settings damaged or missing, so the first sync is asked for again.
    private(set) var startedAgain = false
    /// Records too large for the server, waiting until they're smaller.
    private(set) var tooLarge = 0
    /// Records kept but not shown, because this profile has as many as sync adds.
    private(set) var overLimit = 0
    /// The server presented a certificate other than the pinned one. Nothing is sent until the user trusts it.
    private(set) var changedCertificate: SyncCertificate?
    /// Signing in again was refused because the server says the passphrase was changed: the user says whether it was.
    private(set) var askingPassphraseChanged = false
    /// Older commands arrived after the first sync's summary and would remove history here. Nothing syncs until the user answers.
    private(set) var lateRemoval: SyncLateRemoval?
    /// Other devices' open tabs, for History › Tabs on Other Devices (spec 5.7).
    private(set) var otherDevices: [SyncRemoteDevice] = []
    /// Extensions on other devices that this one doesn't have, for Settings › Extensions (spec 5.10).
    private(set) var extensionSuggestions: [SyncExtensionSuggestion] = []
    /// The account still uses version 1 of Saker Sync, and waits for the passphrase to move to version 2.
    var needsUpgrade: Bool { session.link.map { $0.accountVersion < 2 } ?? false }
    /// Another device started changing the space's keys, and this one can't finish that by itself.
    private(set) var waitsForRotation = false
    /// Add-ons installed by themselves that the user hasn't seen yet.
    private(set) var installedAddOns: [InstalledAddOn] = []
    struct InstalledAddOn: Identifiable, Equatable { let id: String; let name: String }
    /// "Install extensions from my other devices", for this profile on this Mac.
    var installsExtensions = true {
        didSet {
            guard installsExtensions != oldValue else { return }
            session.installsExtensions = installsExtensions
            installAddOns()
        }
    }
    var isRunning: Bool { running }

    @ObservationIgnored let session: SyncSession
    @ObservationIgnored private let store: ProfileSyncStore
    @ObservationIgnored private var started = false
    @ObservationIgnored private var running = false
    @ObservationIgnored private var again = false
    @ObservationIgnored private var debounce: Task<Void, Never>?
    @ObservationIgnored private var eventsTask: Task<Void, Never>?
    @ObservationIgnored private var pollTask: Task<Void, Never>?
    @ObservationIgnored private var retryAfter: Date?
    @ObservationIgnored private var syncTask: Task<Void, Never>?
    @ObservationIgnored private var tabsDebounce: Task<Void, Never>?
    @ObservationIgnored private var sharedDebounce: Task<Void, Never>?
    /// When the oldest change not sent yet was made.
    @ObservationIgnored private var changedSince: ContinuousClock.Instant?
    @ObservationIgnored private var tabsRead: ContinuousClock.Instant?
    @ObservationIgnored private var network: NWPathMonitor?
    @ObservationIgnored private var wakeObserver: (any NSObjectProtocol)?
    @ObservationIgnored private var installing: Task<Void, Never>?

    var link: SyncLink? { session.link }

    /// Only in Debug builds: in the app people use, whoever sets the environment can't switch saved SSH keys, extension
    /// updates or sync off.
    nonisolated static var isTesting: Bool {
        #if DEBUG
        ProcessInfo.processInfo.environment["XCTestConfigurationFilePath"] != nil
        #else
        false
        #endif
    }

    private init() {
        store = ProfileSyncStore()
        session = SyncSession(file: ProfileStore.shared.directory.appendingPathComponent("sync.json"),
                              secretStore: KeychainSyncSecretStore(), secretAccount: "profile." + ActiveProfile.shared.id, local: store)
        session.spacesLinkedElsewhere = { Self.spacesOfOtherProfiles() }
        lastSync = session.state?.lastSync
        ProfileStore.shared.syncObserver = { [weak self] in self?.localDidChange() }
        ProfileStore.shared.historyObserver = { [weak self] change in self?.historyDidChange(change) }
        ProfileStore.shared.tabsObserver = { [weak self] in self?.tabsDidChange() }
        AddressBook.shared.syncObserver = { [weak self] in self?.localDidChange() }
        ExtensionManager.shared.syncObserver = { [weak self] in
            self?.localDidChange()
            self?.refreshRemote()
        }
        ProfileStore.shared.saveObserver = { [weak self] in self?.session.saveIfApplied() }
        ActiveProfile.shared.onChange = { [weak self] in self?.localDidChange() }
        SharedTabs.shared.changed = { [weak self] in self?.localDidChange() }
        SharedTabs.shared.deleted = { [weak self] id in self?.session.sharedTabDeletion(id) }
        installsExtensions = session.installsExtensions
    }

    /// At launch: syncs if this profile has sync turned on. Reads nothing from the Keychain otherwise.
    func start() {
        guard !started, !Self.isTesting else { return }
        started = true
        guard session.link != nil else { return }
        activate()
    }

    private func activate() {
        // Before anything is compared with the account.
        let collections: [ProfileStore.FileKind: String] = [.bookmarks: SyncEngine.favourites, .readingList: SyncEngine.readingList, .settings: SyncEngine.settings]
        let lost = ProfileStore.shared
        // Without a settings file everything may simply be as it was at first.
        startedAgain = session.startAgain(damaged: Set(lost.damaged.compactMap { collections[$0] }),
                                          missing: Set(lost.missing.filter { $0 != .settings }.compactMap { collections[$0] }))
        do {
            try session.loadSecrets()
        } catch {
            lastError = error.localizedDescription
        }
        refreshStatus()
        refreshRemote()
        // Signed out too: a tab closed here meanwhile is noted, and sent after signing in again.
        if session.isLinked, !session.needsFirstSync {
            shareTabs()
            tabsDidChange()
        }
        if status == .idle {
            scheduleSync(after: 0)
            startLive()
        } else if status == .confirmingFirstSync {
            Task { await prepareFirstSync() }
        }
    }

    /// Pinned tabs and tab groups are shared from now on, once the account can (spec 5.12).
    private func shareTabs() {
        guard session.engine != nil, !needsUpgrade else { return }
        SharedTabs.shared.start(session.savedSharedTabs)
    }

    private func refreshStatus() {
        lastSync = session.state?.lastSync
        if installsExtensions != session.installsExtensions { installsExtensions = session.installsExtensions }
        if session.link == nil { status = .off }
        else if !session.hasToken { status = .signedOut }
        else if !session.isLinked { status = .choosingSpace }
        else if session.needsFirstSync { status = .confirmingFirstSync }
        else if !running { status = .idle }
    }

    // MARK: Setting up

    /// The name your other devices show (in the encrypted tabs record): this Mac's name, and the profile's when there is
    /// more than one.
    static var defaultDeviceName: String {
        let mac = Host.current().localizedName ?? "Mac"
        return deviceName(mac, suffix: ActiveProfile.shared.showsName ? ActiveProfile.shared.name : nil)
    }

    /// The name the server is told, and can read: the profile's number in place of its name, which is only ever sent
    /// encrypted.
    static var serverDeviceName: String {
        let entries = ActiveProfile.shared.catalog.entries
        let number = entries.firstIndex { $0.id == ActiveProfile.shared.id }.map { $0 + 1 }
        return deviceName(Host.current().localizedName ?? "Mac", suffix: entries.count > 1 ? number.map { "profile \($0)" } : nil)
    }

    static func deviceName(_ mac: String, suffix: String?) -> String {
        let name = suffix.map { "\(mac) (\($0))" } ?? mac
        return String(name.unicodeScalars.filter { !CharacterSet.controlCharacters.contains($0) }.map(Character.init).prefix(64))
    }

    func createAccount(server: SyncServerAddress, username: String, invite: String, passphrase: String) async {
        await perform {
            try await self.session.createAccount(server: server, username: username, invite: invite, passphrase: passphrase,
                                                 deviceName: Self.defaultDeviceName, serverName: Self.serverDeviceName)
            self.refreshStatus()
            await self.prepareFirstSync()
        }
    }

    func signIn(server: SyncServerAddress, username: String, passphrase: String, passphraseChanged: Bool = false) async {
        askingPassphraseChanged = false
        await perform {
            try await self.session.signIn(server: server, username: username, passphrase: passphrase, deviceName: Self.defaultDeviceName,
                                          serverName: Self.serverDeviceName, passphraseChanged: passphraseChanged)
            self.refreshStatus()
            if self.status == .idle {
                self.shareTabs()
                self.scheduleSync(after: 0)
                self.startLive()
            } else if self.status == .confirmingFirstSync {
                await self.prepareFirstSync()
            }
        }
    }

    func spaces() async -> [SyncSpaceSummary] {
        var result: [SyncSpaceSummary] = []
        await perform { result = try await self.session.spaces() }
        return result
    }

    /// Links this profile to a space (nil for a new one), then works out the first sync's summary.
    func link(space: String?) async {
        await perform {
            if let space { try self.session.linkExistingSpace(space) } else { try await self.session.linkNewSpace() }
            self.refreshStatus()
            await self.prepareFirstSync()
        }
    }

    /// Moves the account to version 2 of Saker Sync (spec 9).
    func upgradeAccount(passphrase: String) async {
        // Signed out, another device may have moved it already: signing in tries that first, then moves it.
        guard session.hasToken else { return await signInAgain(passphrase: passphrase) }
        await perform { try await self.session.upgradeAccount(passphrase: passphrase) }
        refreshStatus()
        guard !needsUpgrade, status == .idle else { return }
        stopLive()
        shareTabs()
        scheduleSync(after: 0)
        startLive()
        await refreshDevices()
    }

    /// The user said the device that started changing the keys is gone.
    func finishAsOnlyDevice() async {
        await perform { try await self.session.finishAsOnlyDevice() }
        guard lastError == nil else { return }
        waitsForRotation = false
        if status == .confirmingFirstSync { await prepareFirstSync() } else { scheduleSync(after: 0) }
    }

    func prepareFirstSync() async {
        firstSyncPlan = nil
        waitsForRotation = false
        shareTabs()
        await perform { self.firstSyncPlan = try await self.session.prepareFirstSync() }
    }

    func confirmFirstSync() async {
        guard let plan = firstSyncPlan, !running else { return }
        running = true
        status = .syncing
        let task = Task {
            await perform {
                try await self.session.commitFirstSync(plan)
                self.firstSyncPlan = nil
            }
        }
        syncTask = task
        await task.value
        running = false
        tooLarge = session.tooLarge
        overLimit = session.overLimit
        refreshStatus()
        refreshRemote()
        if status == .idle {
            tabsDidChange()
            startLive()
        }
    }

    /// Turns sync off for this profile: local data stays, the link, token and keys are forgotten. A sync that is
    /// running is cancelled and finished first, so it can't write anything back afterwards. The server is told last, so
    /// one that doesn't answer can't keep sync on.
    func turnOff() async {
        stopLive()
        again = false
        if let syncTask {
            syncTask.cancel()
            await syncTask.value
        }
        tabsDebounce?.cancel()
        tabsDebounce = nil
        sharedDebounce?.cancel()
        sharedDebounce = nil
        installing?.cancel()
        store.tabs = nil
        SharedTabs.shared.stop()
        waitsForRotation = false
        installedAddOns = []
        let tellServer = session.leave()
        otherDevices = []
        extensionSuggestions = []
        changedCertificate = nil
        askingPassphraseChanged = false
        lateRemoval = nil
        tooLarge = 0
        overLimit = 0
        firstSyncPlan = nil
        devices = []
        lastError = nil
        skipped = 0
        refreshStatus()
        await tellServer()
    }

    /// `passphraseChanged`: the user confirmed changing the passphrase, so a new salt from the server is expected.
    func signInAgain(passphrase: String, passphraseChanged: Bool = false) async {
        guard let link = session.link else { return }
        await signIn(server: link.server, username: link.username, passphrase: passphrase, passphraseChanged: passphraseChanged)
    }

    func changePassphrase(current: String, new: String) async -> Bool {
        var done = false
        await perform {
            try await self.session.changePassphrase(current: current, new: new)
            done = true
        }
        // Anything the key rotation left for later, and this device's changes, go now.
        if done, status == .idle || status == .syncing { scheduleSync(after: 0) }
        return done
    }

    func refreshDevices() async {
        // An error already shown stays: this runs whenever the pane opens, and it may be why the user opened it.
        do { devices = try await session.devices() } catch { handle(error) }
    }

    /// Removes a device from the account, and its open tabs from the space, then rotates the data keys (spec 3.5).
    /// The device list is read again even if the rotation has to wait for a later sync.
    func removeDevice(_ id: String) async {
        await perform { try await self.session.removeDevice(id) }
        let error = lastError
        await perform { self.devices = try await self.session.devices() }
        if lastError == nil { lastError = error }
        refreshRemote()
        if status == .idle || status == .syncing { scheduleSync(after: 0) }
    }

    /// Runs an action, keeping its error for the pane.
    private func perform(_ action: @MainActor () async throws -> Void) async {
        do {
            try await action()
            lastError = nil
        } catch {
            handle(error)
        }
    }

    /// Pins the server's new certificate after the user compared its fingerprint (spec 7.1), and syncs again. It is the
    /// one the user was shown, not whichever arrived since.
    func trustChangedCertificate(_ certificate: SyncCertificate) {
        guard changedCertificate != nil else { return }
        session.trustCertificate(certificate)
        changedCertificate = nil
        lastError = nil
        stopLive()
        refreshStatus()
        if status == .idle {
            scheduleSync(after: 0)
            startLive()
        }
    }

    func answerLateRemoval(_ removal: SyncLateRemoval, keep: Bool) {
        guard lateRemoval == removal else { return }
        session.answer(removal, keep: keep)
        lateRemoval = nil
        scheduleSync(after: 0)
    }

    private func handle(_ error: any Error) {
        if error is CancellationError { return }
        if let late = error as? SyncLateRemoval {
            lateRemoval = late
            lastError = nil
            return
        }
        if case SyncError.cancelled = error { return }
        if case SyncError.certificateChanged(let certificate) = error {
            changedCertificate = certificate
            stopLive()
        }
        if case SyncError.passphraseChanged = error { askingPassphraseChanged = true }
        if case SyncError.rotationElsewhere = error { waitsForRotation = true }
        if case SyncError.wrongVersion = error { session.accountMoved() }
        if [SyncError.signedOut, .wrongVersion].contains(error as? SyncError) {
            session.forgetToken()
            stopLive()
            refreshStatus()
        }
        if case SyncError.server(429, _, _, let retry) = error { retryAfter = Date().addingTimeInterval(Double(retry ?? 60)) }
        lastError = error.localizedDescription
        // Never what the server wrote (spec 7.1): only Saker's own description of the error.
        syncLog.error("Sync: \((error as? SyncError)?.logDescription ?? error.localizedDescription, privacy: .public)")
    }

    // MARK: Syncing

    /// A local change: stamp it now and send it after a second of quiet, or 5 seconds after the first change (spec 8).
    private func localDidChange() {
        // Before the first sync's merge, local items have no stamps (spec 6.3).
        guard session.engine != nil, !session.needsFirstSync else { return }
        session.captureLocalChanges()
        scheduleSend()
    }

    private func scheduleSend() {
        guard status == .idle || status == .syncing else { return }
        let now = ContinuousClock.now, since = changedSince ?? now
        changedSince = since
        let waited = Double((now - since).components.seconds)
        scheduleSync(after: max(0, min(1, 5 - waited)))
    }

    func syncNow() { scheduleSync(after: 0) }

    /// History changed here: deletions and clears are noted now, and sent like any other change.
    private func historyDidChange(_ change: ProfileStore.HistoryChange) {
        guard session.engine != nil, !session.needsFirstSync else { return }
        switch change {
        case .added: session.historyAdded()
        case .deleted(let ids): session.historyDeleted(ids)
        case .cleared(let after, let before): session.historyCleared(after: after, before: before)
        }
        scheduleSend()
    }

    /// Open windows or tabs changed: pinned tabs and groups are read again almost at once, and this device's other tabs 3
    /// seconds later, at most every 10 seconds (spec 8).
    private func tabsDidChange() {
        if SharedTabs.shared.data != nil, sharedDebounce == nil {
            sharedDebounce = Task { [weak self] in
                try? await Task.sleep(for: .milliseconds(300))
                guard let self, !Task.isCancelled else { return }
                self.sharedDebounce = nil
                SharedTabs.shared.collect()
                // Also what a sync under way read first.
                if SharedTabs.shared.takeChanges() { self.localDidChange() }
            }
        }
        guard session.engine != nil, !session.needsFirstSync, tabsDebounce == nil else { return }
        let since = tabsRead.map { ContinuousClock.now - $0 } ?? .seconds(10)
        tabsDebounce = Task { [weak self] in
            try? await Task.sleep(for: max(.seconds(3), .seconds(10) - since))
            guard let self, !Task.isCancelled else { return }
            self.tabsDebounce = nil
            self.tabsRead = .now
            let tabs = Self.currentTabs()
            guard tabs != self.store.tabs else { return }
            self.store.tabs = tabs
            self.localDidChange()
        }
    }

    /// The tabs of every ordinary window; private windows are never included.
    static func currentTabs() -> [SyncTabWindow] {
        BrowserWindowModel.orderedOpenWindows().filter { !$0.isPrivate }
            // One that syncs by itself isn't listed here too (spec 5.7).
            .map { SyncTabWindow(tabs: $0.tabs.compactMap { SharedTabs.shared.data != nil && $0.sharedID != nil ? nil : $0.syncTab() }) }
            .filter { !$0.tabs.isEmpty }
    }

    private func refreshRemote() {
        let devices = session.otherDevices
        if devices != otherDevices { otherDevices = devices }
        let suggestions = session.extensionSuggestions
        if suggestions != extensionSuggestions { extensionSuggestions = suggestions }
    }

    /// Opens another device's tab in an ordinary window, when the user chooses it.
    func open(_ tab: SyncTab) {
        guard let url = URL(string: tab.url), BrowsingDataRules.isRecordable(url) else { return }
        BrowserWindowModel.handleOpen([url])
    }

    func dismissSuggestion(_ suggestion: SyncExtensionSuggestion) {
        session.dismissSuggestion(suggestion.id)
        refreshRemote()
    }

    // MARK: Add-ons from other devices (spec 5.10)

    /// Why an add-on on another device wasn't installed here by itself.
    func addOnProblem(_ suggestion: SyncExtensionSuggestion) -> String? {
        guard suggestion.kind == .firefox, installsExtensions, !needsUpgrade else { return nil }
        if suggestion.permissions == nil { return "Update Saker on the device that has it." }
        return session.addOnTries[suggestion.extensionID]?.reason
    }

    func dismissInstalled(_ addOn: InstalledAddOn) { installedAddOns.removeAll { $0 == addOn } }

    func removeInstalled(_ addOn: InstalledAddOn) {
        dismissInstalled(addOn)
        ExtensionManager.shared.removeAddOn(firefoxID: addOn.id)
    }

    /// Installs what other devices have and this one lacks, one after another.
    private func installAddOns() {
        guard installsExtensions, installing == nil, !needsUpgrade, session.isLinked, !session.needsFirstSync, status == .idle || status == .syncing,
              !nextAddOns.isEmpty, !Self.isTesting else { return }
        installing = Task { [weak self] in
            await self?.installNextAddOns()
            self?.installing = nil
        }
    }

    /// Those not tried in the last day.
    private var nextAddOns: [SyncExtensionSuggestion] {
        extensionSuggestions.filter { item in
            item.kind == .firefox && item.permissions != nil && SyncEngine.validFirefoxID(item.extensionID)
                && (session.addOnTries[item.extensionID].map {
                    $0.permissions != item.permissions || Date().timeIntervalSince($0.when) > 86_400 || $0.when > Date()
                } ?? true)
        }
    }

    private func installNextAddOns() async {
        if !session.extensionsConfirmed {
            // A profile that synced before is asked once, with the names (new ones saw them in the first sync's summary).
            guard let window = BrowserWindowModel.lastActive?.window else { return }
            let alert = NSAlert(), names = nextAddOns.map(\.name)
            alert.messageText = names.count == 1 ? "Install an extension from your other devices?" : "Install \(names.count) extensions from your other devices?"
            alert.informativeText = names.prefix(15).joined(separator: "\n") + (names.count > 15 ? "\nand \(names.count - 15) more" : "")
                + "\n\nSaker gets them from addons.mozilla.org, with the permissions you allowed on the other device. From now on it does this automatically. You can turn it off in Settings › Sync."
            alert.addButton(withTitle: "Install")
            alert.addButton(withTitle: "Not Now")
            let agreed = await ExtensionPrompts.confirm(alert, on: window)
            guard session.isLinked else { return }
            session.confirmExtensions()
            if !agreed { installsExtensions = false }
        }
        while installsExtensions, !Task.isCancelled, let next = nextAddOns.first, let permissions = next.permissions {
            let id = next.extensionID, before = session.addOnTries[id]
            do {
                try await ExtensionManager.shared.installSynced(firefoxID: id, permissions: permissions, refused: before?.permissions == permissions ? before?.version : nil)
                guard !Task.isCancelled else { return }
                session.noteAddOnTry(id, nil)
                if let record = ExtensionManager.shared.records.first(where: { $0.listedFirefoxID == id }) {
                    installedAddOns.append(.init(id: id, name: record.name ?? next.name))
                }
            } catch {
                guard !Task.isCancelled else { return }
                session.noteAddOnTry(id, .init(when: Date(), version: error.version, reason: error.message ?? before?.reason ?? "", permissions: permissions))
            }
            let suggestions = session.extensionSuggestions
            // Never the same one twice in a row, whatever happened.
            extensionSuggestions = suggestions
            if nextAddOns.contains(where: { $0.extensionID == id }) { return }
        }
    }

    /// The user's click on a suggestion: the usual addons.mozilla.org install with its review, Turn On with its review,
    /// or the App Store page. Never anything silent.
    func act(on suggestion: SyncExtensionSuggestion) async {
        let manager = ExtensionManager.shared
        switch suggestion.kind {
        case .firefox:
            guard SyncEngine.validFirefoxID(suggestion.extensionID) else { return }
            // AMO's own name is shown, never one another device sent.
            await manager.installFromAMO(slug: suggestion.extensionID, firefoxID: suggestion.extensionID, name: nil)
        case .safari:
            if let item = manager.availableSafariExtension(bundleID: suggestion.extensionID) {
                await manager.turnOn(item)
            } else if let link = suggestion.appStore, SyncEngine.appStoreURL(link.absoluteString) != nil {
                NSWorkspace.shared.open(link)
            }
        }
        refreshRemote()
    }

    private func scheduleSync(after seconds: Double) {
        debounce?.cancel()
        debounce = Task { [weak self] in
            if seconds > 0 { try? await Task.sleep(for: .seconds(seconds)) }
            guard !Task.isCancelled else { return }
            self?.startSync()
        }
    }

    /// Starts a sync in its own task, so a new debounce never cancels one that is running.
    private func startSync() {
        if running {
            again = true
            return
        }
        guard session.isLinked, session.hasToken, !session.needsFirstSync, changedCertificate == nil, lateRemoval == nil else { return }
        changedSince = nil
        syncTask = Task { await self.runSync() }
    }

    private func runSync() async {
        guard session.isLinked, session.hasToken, !session.needsFirstSync else { return }
        if let retryAfter, retryAfter > Date() {
            scheduleSync(after: retryAfter.timeIntervalSinceNow + 1)
            return
        }
        if running {
            again = true
            return
        }
        running = true
        status = .syncing
        do {
            try await session.sync()
            lastError = nil
            retryAfter = nil
        } catch {
            handle(error)
        }
        skipped = session.lastSkipped
        tooLarge = session.tooLarge
        overLimit = session.overLimit
        running = false
        refreshStatus()
        refreshRemote()
        installAddOns()
        if again {
            again = false
            scheduleSync(after: 0)
        }
    }

    /// Change notifications, with reconnects backing off from 1 s to a minute, and at once when the network returns or the
    /// Mac wakes; and a poll every 5 minutes while there is no stream or something is left to do (spec 8).
    private func startLive() {
        guard eventsTask == nil, !Self.isTesting else { return }
        listen()
        let monitor = NWPathMonitor()
        monitor.pathUpdateHandler = { [weak self] path in
            let isUp = path.status == .satisfied
            Task { @MainActor in self?.networkChanged(isUp) }
        }
        monitor.start(queue: .main)
        network = monitor
        wakeObserver = NSWorkspace.shared.notificationCenter.addObserver(forName: NSWorkspace.didWakeNotification, object: nil, queue: .main) { [weak self] _ in
            MainActor.assumeIsolated { self?.reconnect() }
        }
        pollTask = Task { [weak self] in
            while !Task.isCancelled {
                try? await Task.sleep(for: .seconds(300))
                guard let self, !Task.isCancelled else { return }
                if !self.eventsConnected || self.lastError != nil || self.session.isRotating { self.scheduleSync(after: 0) }
            }
        }
    }

    @ObservationIgnored private var networkIsUp = true

    private func networkChanged(_ isUp: Bool) {
        defer { networkIsUp = isUp }
        if isUp, !networkIsUp { reconnect() }
    }

    /// A stream from before the Mac slept or lost its network may look open and be dead.
    private func reconnect() {
        guard eventsTask != nil else { return }
        eventsTask?.cancel()
        eventsConnected = false
        listen()
    }

    private func listen() {
        eventsTask = Task { [weak self] in
            var delay = 1.0
            while !Task.isCancelled {
                guard let self, let client = self.session.client, client.token != nil else { return }
                do {
                    let stream = try await client.events()
                    if Task.isCancelled { return }
                    self.eventsConnected = true
                    delay = 1
                    // Anything written while there was no stream.
                    self.scheduleSync(after: 0)
                    for try await cursor in stream where cursor > (self.session.state?.cursor ?? 0) {
                        self.scheduleSync(after: 0.1)
                    }
                } catch let error as SyncError where [.signedOut, .wrongVersion].contains(error) {
                    self.eventsConnected = false
                    self.handle(error)
                    return
                } catch SyncError.certificateChanged(let certificate) {
                    self.eventsConnected = false
                    self.handle(SyncError.certificateChanged(certificate))
                    return
                } catch {
                }
                // One that was replaced says nothing about the new one.
                if Task.isCancelled { return }
                self.eventsConnected = false
                try? await Task.sleep(for: .seconds(delay))
                delay = min(delay * 2, 60)
            }
        }
    }

    private func stopLive() {
        eventsTask?.cancel()
        eventsTask = nil
        pollTask?.cancel()
        pollTask = nil
        network?.cancel()
        network = nil
        networkIsUp = true
        if let wakeObserver { NSWorkspace.shared.notificationCenter.removeObserver(wakeObserver) }
        wakeObserver = nil
        debounce?.cancel()
        eventsConnected = false
    }

    // MARK: Other profiles

    /// Spaces that other profiles on this Mac use, from their sync files.
    static func spacesOfOtherProfiles() -> Set<String> {
        struct Saved: Decodable { struct Link: Decodable { var space: String? }; var link: Link }
        let root = ProfileStore.defaultDirectory
        var result = Set<String>()
        for entry in ProfileCatalog.load(from: root).entries where entry.id != ActiveProfile.shared.id {
            let file = ProfileCatalog.directory(for: entry.id, in: root).appendingPathComponent("sync.json")
            if let data = try? Data(contentsOf: file), let space = (try? JSONDecoder().decode(Saved.self, from: data))?.link.space {
                result.insert(space)
            }
        }
        return result
    }
}

/// The running profile's data, as Saker Sync sees it. Only read while sync runs for this profile, so the address book
/// (and its key in the Keychain) is opened only then.
@MainActor final class ProfileSyncStore: SyncLocalStore {
    /// This device's open tabs as last read (at most every 10 seconds); nil until then.
    var tabs: [SyncTabWindow]?

    var syncData: SyncLocalData {
        let store = ProfileStore.shared, profile = ActiveProfile.shared
        // What the user did in the last moment comes before what another device sends.
        SharedTabs.shared.collect()
        return SyncLocalData(favourites: store.bookmarks, readingList: store.readingList, settings: store.settings,
                             profileName: profile.name, profileColour: profile.colour.rawValue, history: store.history,
                             tabs: tabs, addresses: AddressBook.shared.cardsForSync(), extensions: ExtensionManager.shared.syncList,
                             shared: SharedTabs.shared.data, keptTabs: SharedTabs.shared.keptOpen)
    }

    var syncExtensions: [SyncExtension]? { ExtensionManager.shared.syncList }

    func saveNow() -> Bool { ProfileStore.shared.flush(only: [.bookmarks, .readingList, .settings, .history]) }

    func applySyncData(_ data: SyncLocalData) {
        ProfileStore.shared.applySynced(bookmarks: data.favourites, readingList: data.readingList, settings: data.settings,
                                        history: data.history)
        if let cards = data.addresses { AddressBook.shared.applySynced(cards) }
        if let shared = data.shared { SharedTabs.shared.apply(shared, closed: data.closedTabs) }
        let profile = ActiveProfile.shared
        if data.profileName != profile.name {
            do { try profile.rename(profile.id, to: data.profileName) } catch {
                syncLog.error("The synced profile name wasn't used: \(error.localizedDescription, privacy: .public)")
            }
        }
        if data.profileColour != profile.colour.rawValue, let colour = ProfileCatalog.ProfileColour(rawValue: data.profileColour) {
            try? profile.setColour(profile.id, to: colour)
        }
    }
}
