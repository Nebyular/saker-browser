import AppKit
import Foundation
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
    /// Records too large for the server, waiting until they're smaller.
    private(set) var tooLarge = 0
    /// The server presented a certificate other than the pinned one. Nothing is sent until the user trusts it.
    private(set) var changedCertificate: SyncCertificate?
    /// Other devices' open tabs, for History › Tabs on Other Devices (spec 5.7).
    private(set) var otherDevices: [SyncRemoteDevice] = []
    /// Extensions on other devices that this one doesn't have, for Settings › Extensions (spec 5.10).
    private(set) var extensionSuggestions: [SyncExtensionSuggestion] = []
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

    var link: SyncLink? { session.link }

    static var isTesting: Bool { ProcessInfo.processInfo.environment["XCTestConfigurationFilePath"] != nil }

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
        ActiveProfile.shared.onChange = { [weak self] in self?.localDidChange() }
    }

    /// At launch: syncs if this profile has sync turned on. Reads nothing from the Keychain otherwise.
    func start() {
        guard !started, !Self.isTesting else { return }
        started = true
        guard session.link != nil else { return }
        activate()
    }

    private func activate() {
        do {
            try session.loadSecrets()
        } catch {
            lastError = error.localizedDescription
        }
        refreshStatus()
        refreshRemote()
        if status == .idle {
            tabsDidChange()
            scheduleSync(after: 0)
            startLive()
        } else if status == .confirmingFirstSync {
            Task { await prepareFirstSync() }
        }
    }

    private func refreshStatus() {
        lastSync = session.state?.lastSync
        if session.link == nil { status = .off }
        else if !session.hasToken { status = .signedOut }
        else if !session.isLinked { status = .choosingSpace }
        else if session.needsFirstSync { status = .confirmingFirstSync }
        else if !running { status = .idle }
    }

    // MARK: Setting up

    /// The device name the server shows: this Mac's name, and the profile's when there is more than one.
    static var defaultDeviceName: String {
        let mac = Host.current().localizedName ?? "Mac"
        let name = ActiveProfile.shared.showsName ? "\(mac) (\(ActiveProfile.shared.name))" : mac
        return String(name.unicodeScalars.filter { !CharacterSet.controlCharacters.contains($0) }.map(Character.init).prefix(64))
    }

    func createAccount(server: SyncServerAddress, username: String, invite: String, passphrase: String) async {
        await perform {
            try await self.session.createAccount(server: server, username: username, invite: invite, passphrase: passphrase,
                                                 deviceName: Self.defaultDeviceName)
            self.refreshStatus()
            await self.prepareFirstSync()
        }
    }

    func signIn(server: SyncServerAddress, username: String, passphrase: String) async {
        await perform {
            try await self.session.signIn(server: server, username: username, passphrase: passphrase, deviceName: Self.defaultDeviceName)
            self.refreshStatus()
            if self.status == .idle {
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

    func prepareFirstSync() async {
        firstSyncPlan = nil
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
        refreshStatus()
        refreshRemote()
        if status == .idle {
            tabsDidChange()
            startLive()
        }
    }

    /// Turns sync off for this profile: local data stays, the link, token and keys are forgotten. A sync that is
    /// running is cancelled and finished first, so it can't write anything back afterwards.
    func turnOff() async {
        stopLive()
        if let syncTask {
            syncTask.cancel()
            await syncTask.value
        }
        tabsDebounce?.cancel()
        tabsDebounce = nil
        store.tabs = nil
        await session.turnOff()
        otherDevices = []
        extensionSuggestions = []
        changedCertificate = nil
        tooLarge = 0
        firstSyncPlan = nil
        devices = []
        lastError = nil
        skipped = 0
        refreshStatus()
    }

    func signInAgain(passphrase: String) async {
        guard let link = session.link else { return }
        await signIn(server: link.server, username: link.username, passphrase: passphrase)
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
        await perform { self.devices = try await self.session.devices() }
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

    /// Pins the server's new certificate after the user compared its fingerprint (spec 7.1), and syncs again.
    func trustChangedCertificate() {
        guard let certificate = changedCertificate else { return }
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

    private func handle(_ error: any Error) {
        if error is CancellationError { return }
        if case SyncError.cancelled = error { return }
        if case SyncError.certificateChanged(let certificate) = error {
            changedCertificate = certificate
            stopLive()
        }
        if case SyncError.signedOut = error {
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

    /// A local change: stamp it now and send it after 5 seconds of quiet (spec 8).
    private func localDidChange() {
        // Before the first sync's merge, local items have no stamps (spec 6.3).
        guard session.engine != nil, !session.needsFirstSync else { return }
        session.captureLocalChanges()
        if status == .idle || status == .syncing { scheduleSync(after: 5) }
    }

    func syncNow() { scheduleSync(after: 0) }

    /// History changed here: deletions and clears are noted now, and everything is sent after 5 seconds of quiet.
    private func historyDidChange(_ change: ProfileStore.HistoryChange) {
        guard session.engine != nil, !session.needsFirstSync else { return }
        switch change {
        case .added: session.historyAdded()
        case .deleted(let ids): session.historyDeleted(ids)
        case .cleared(let after, let before): session.historyCleared(after: after, before: before)
        }
        if status == .idle || status == .syncing { scheduleSync(after: 5) }
    }

    /// Open windows or tabs changed: this device's tabs are read again 10 seconds later, at most that often (spec 5.7).
    private func tabsDidChange() {
        guard session.engine != nil, !session.needsFirstSync, tabsDebounce == nil else { return }
        tabsDebounce = Task { [weak self] in
            try? await Task.sleep(for: .seconds(10))
            guard let self, !Task.isCancelled else { return }
            self.tabsDebounce = nil
            let tabs = Self.currentTabs()
            guard tabs != self.store.tabs else { return }
            self.store.tabs = tabs
            self.localDidChange()
        }
    }

    /// The tabs of every ordinary window; private windows are never included.
    static func currentTabs() -> [SyncTabWindow] {
        BrowserWindowModel.orderedOpenWindows().filter { !$0.isPrivate }
            .map { SyncTabWindow(tabs: $0.tabs.compactMap { $0.syncTab() }) }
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
        guard session.isLinked, session.hasToken, !session.needsFirstSync, changedCertificate == nil else { return }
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
        running = false
        refreshStatus()
        refreshRemote()
        if again {
            again = false
            scheduleSync(after: 0)
        }
    }

    /// Change notifications, with reconnects backing off from 1 s to 5 min, and a poll every 5 minutes while there is
    /// no stream (spec 7.8).
    private func startLive() {
        guard eventsTask == nil, !Self.isTesting else { return }
        eventsTask = Task { [weak self] in
            var delay = 1.0
            while !Task.isCancelled {
                guard let self, let client = self.session.client, client.token != nil else { return }
                do {
                    let stream = try await client.events()
                    self.eventsConnected = true
                    delay = 1
                    // Anything written while there was no stream.
                    self.scheduleSync(after: 0)
                    for try await cursor in stream where cursor > (self.session.state?.cursor ?? 0) {
                        self.scheduleSync(after: 0.5)
                    }
                } catch SyncError.signedOut {
                    self.eventsConnected = false
                    self.handle(SyncError.signedOut)
                    return
                } catch SyncError.certificateChanged(let certificate) {
                    self.eventsConnected = false
                    self.handle(SyncError.certificateChanged(certificate))
                    return
                } catch {
                    if Task.isCancelled { break }
                }
                self.eventsConnected = false
                try? await Task.sleep(for: .seconds(delay))
                delay = min(delay * 2, 300)
            }
        }
        pollTask = Task { [weak self] in
            while !Task.isCancelled {
                try? await Task.sleep(for: .seconds(300))
                guard let self, !Task.isCancelled else { return }
                if !self.eventsConnected { self.scheduleSync(after: 0) }
            }
        }
    }

    private func stopLive() {
        eventsTask?.cancel()
        eventsTask = nil
        pollTask?.cancel()
        pollTask = nil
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
        return SyncLocalData(favourites: store.bookmarks, readingList: store.readingList, settings: store.settings,
                             profileName: profile.name, profileColour: profile.colour.rawValue, history: store.history,
                             tabs: tabs, addresses: AddressBook.shared.cardsForSync(), extensions: ExtensionManager.shared.syncList)
    }

    var syncExtensions: [SyncExtension]? { ExtensionManager.shared.syncList }

    func applySyncData(_ data: SyncLocalData) {
        ProfileStore.shared.applySynced(bookmarks: data.favourites, readingList: data.readingList, settings: data.settings,
                                        history: data.history)
        if let cards = data.addresses { AddressBook.shared.applySynced(cards) }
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
