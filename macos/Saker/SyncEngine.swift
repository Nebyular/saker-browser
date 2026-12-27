import CryptoKit
import Foundation
import Synchronization

/// What Saker Sync carries for a profile: favourites, the Reading List, the profile's name and colour, the settings of
/// spec section 5.8, history, this device's open tabs, saved addresses and the extension list.
struct SyncLocalData: Equatable, Sendable {
    var favourites: [BookmarkRecord]
    var readingList: [ReadingListRecord]
    var settings: BrowserSettings
    var profileName: String
    var profileColour: String
    /// Oldest first. History is never compared for deletions: those come from what the user does (spec 5.6).
    var history: [HistoryRecord] = []
    /// This device's open tabs, private windows never included; nil until known.
    var tabs: [SyncTabWindow]? = nil
    /// Nil when the address book isn't available: address records are then left alone.
    var addresses: [AddressCard]? = nil
    /// Extensions from addons.mozilla.org and Safari web extensions turned on here; nil before the list is loaded.
    var extensions: [SyncExtension]? = nil
    /// Pinned tabs and tab groups (version 2, sections 5.11 and 5.12); nil while they aren't shared.
    var shared: SharedTabsData? = nil
    /// Shared tabs unpinned or taken out of a group here, not closed.
    var keptTabs: Set<UUID> = []
    /// From an apply only: shared tabs another device closed.
    var closedTabs: Set<UUID> = []
}

struct SyncSpaceKeys: Equatable, Sendable {
    var dataKey: Data
    var idKey: Data
    /// During a key rotation (spec 3.5): records are sealed with it, and opened with it or `dataKey`.
    var dataKeyNext: Data?
    /// Keys of rotations given up for a fresh one: only for opening records not yet sealed again.
    var dataKeysOld: [Data] = []
    /// With `dataKeyNext` (version 2): record ids come from it.
    var idKeyNext: Data?
    /// The account's version of the protocol.
    var version = 2
    /// Encrypts saved addresses at rest. Not in the bundle: each device has its own.
    var deviceKey: Data?

    init(dataKey: Data, idKey: Data, dataKeyNext: Data? = nil, dataKeysOld: [Data] = [], idKeyNext: Data? = nil, version: Int = 2) {
        self.dataKey = dataKey
        self.idKey = idKey
        self.dataKeyNext = dataKeyNext
        self.dataKeysOld = dataKeysOld
        self.idKeyNext = idKeyNext
        self.version = version
    }

    /// Record ids are derived with this one (version 2, section 3.4).
    var currentIDKey: Data { idKeyNext ?? idKey }

    /// The keys whose records are applied. In version 2, only the one new records use: during a rotation, records under an
    /// older key wait until a device that knows them seals them again (section 3.3).
    var openingKeys: [Data] { version == 2 ? [sealKey] : everyKey }

    /// Every key a record of the space may be sealed with, the one new records use first.
    var everyKey: [Data] { (dataKeyNext.map { [$0] } ?? []) + [dataKey] + dataKeysOld.reversed() }

    /// The key new records are sealed with (spec 3.3).
    var sealKey: Data { dataKeyNext ?? dataKey }

    func seal(_ plaintext: Data, aad: Data) throws -> SyncCrypto.Sealed {
        try SyncCrypto.seal(plaintext, key: sealKey, aad: aad)
    }

    func open(_ sealed: SyncCrypto.Sealed, aad: Data) throws -> Data {
        for key in openingKeys {
            if let plaintext = try? SyncCrypto.open(sealed, key: key, aad: aad) { return plaintext }
        }
        throw SyncCrypto.CryptoError.damaged
    }

    /// Seals what this device keeps at rest (spec 5.9). Version 1 made it from `idKey`, which a rotation now changes.
    var localKey: Data { deviceKey ?? localKey1 }
    var localKey1: Data { SyncCrypto.hkdf(idKey, info: "saker-sync v1 local state") }
}

/// What this device knows of one record: its newest version (payload, unknown fields included), and how the local
/// item looked when it matched that version.
struct SyncRecordState: Codable, Equatable, Sendable {
    var collection: String
    var id: String
    /// The newest version's stamp, made here or received. Kept for deletions too.
    var changed: String
    var deleted = false
    var payload: JSONValue?
    /// A digest of the local item's synced fields when it last matched `payload`; "" when there is no local item.
    var digest = ""
    /// Needs uploading.
    var dirty = false
    /// Kept but not shown here (a value this device refuses); never deleted for being absent locally.
    var held = false
    /// The natural key the id comes from, where it has one (version 2, section 3.4). Kept for deletions too.
    var key: String?
    /// A deletion of a shared tab that stays open as an ordinary one (section 5.12).
    var kept: Bool?
    /// In the state file only: an address payload, sealed with the space's data key (spec 5.9).
    var sealed: Data?
}

/// A profile's sync state for its space, kept in the profile folder (no keys).
struct SyncSpaceState: Codable, Equatable, Sendable {
    var cursor: Int64 = 0
    var clock: SyncClock
    var records: [String: SyncRecordState] = [:]
    var lastSync: Date?
    /// The first sync's merge (spec 6.3) is done.
    var merged: Bool?
    /// History this device knows (spec 5.6).
    var history: SyncHistoryState?
    /// The id of the tabs record this device last wrote, so an old one goes when the device id changes.
    var tabsRecord: String?
    /// Extension suggestions the user dismissed here.
    var dismissedExtensions: [String]?
    /// When the first sync was confirmed (milliseconds since 1970); nil for one done by 0.1.2 or earlier.
    var joined: Int64?

    // Version 2.
    /// The latest version this device has seen of each record but history's, so a rotation seals again only what it knows.
    var known: [String: SyncKnownRecord]?
    /// A digest of the id key the ids here come from; nil for state from version 1.
    var idKey: Data?
    /// A digest of the data key the last completed full resync used (section 3.5, step 5).
    var resynced: Data?
    /// Pinned tabs and groups here were matched with the space's: from now on, what is new here is sent.
    var sharedMerged: Bool?
    /// When a sync last completed with no rotation under way (milliseconds since 1970).
    var lastSettled: Int64?
    /// The last full resync because records from the future were refused (section 6.1).
    var futureResync: Date?
    /// Add-ons installed by themselves are named to the user once before the first (section 5.10).
    var extensionsConfirmed: Bool?
    /// Add-ons that couldn't be installed by themselves, by Firefox id.
    var addOnTries: [String: SyncAddOnTry]?

    mutating func setAddOnTry(_ id: String, _ attempt: SyncAddOnTry?) {
        var tries = addOnTries ?? [:]
        tries[id] = attempt
        addOnTries = tries.isEmpty ? nil : tries
    }

    init(device: String) { clock = SyncClock(device: device) }

    static func key(_ collection: String, _ id: String) -> String { collection + "/" + id }
}

/// Why an add-on from another device wasn't installed by itself, and the version that was refused, which isn't tried again.
struct SyncAddOnTry: Codable, Equatable, Sendable {
    var when: Date
    var version: String?
    var reason: String
    /// What was approved on the other device then: approving more there is a reason to try again.
    var permissions: [String]?
}

/// The latest version seen of a record: its stamp, the first 16 bytes of its payload's SHA-256, and the natural key.
struct SyncKnownRecord: Codable, Equatable, Sendable {
    var stamp: String
    var digest: Data
    var key: String?
}

/// Where each record's item is in a local list, by record id, so applying many records doesn't search the list for each.
/// Positions stay as they are while records are applied; removed items go at the end (`compact`).
private struct SyncPositions {
    private var positions: [String: [Int]] = [:]
    private(set) var removed: Set<Int> = []

    init(_ ids: some Sequence<String?>) {
        for (index, id) in ids.enumerated() { if let id { positions[id, default: []].append(index) } }
    }

    func first(_ id: String) -> Int? { positions[id]?.first }
    mutating func add(_ id: String, at index: Int) { positions[id, default: []].append(index) }
    mutating func remove(_ id: String) { removed.formUnion(positions.removeValue(forKey: id) ?? []) }
    mutating func rename(_ old: String, to new: String, at index: Int) {
        positions[old]?.removeAll { $0 == index }
        if positions[old]?.isEmpty == true { positions[old] = nil }
        add(new, at: index)
    }

    func compact<Item>(_ list: inout [Item]) {
        if !removed.isEmpty { list = list.enumerated().filter { !removed.contains($0.offset) }.map(\.element) }
    }
}

/// Reading List ids already worked out: each is an HMAC, and the whole list's are needed for every page of a sync.
private final class SyncIDCache: Sendable {
    private let ids = Mutex<(key: Data, ids: [String: String])>((Data(), [:]))

    func id(_ url: String, key: Data, make: () -> String?) -> String? {
        if let id = ids.withLock({ $0.key == key ? $0.ids[url] : nil }) { return id }
        guard let id = make() else { return nil }
        ids.withLock { cache in
            if cache.key != key || cache.ids.count >= 100_000 { cache = (key, [:]) }
            cache.ids[url] = id
        }
        return id
    }
}

/// Merging (spec section 6): the larger stamp wins, per record. Pure: no network, files or Keychain.
struct SyncEngine {
    static let favourites = "favourites", readingList = "readingList", settings = "settings", profile = "profile"
    static let collections: Set<String> = [favourites, readingList, settings, profile, history, tabs, addresses, extensions, sharedTabs, tabGroups]

    var space: String
    var keys: SyncSpaceKeys
    var state: SyncSpaceState
    /// The name other devices show for this one's tabs.
    var deviceName = ""
    /// The ids of the local visits, kept between applies so a large history isn't indexed again for every page.
    /// Extra ids (visits pruned locally since) do no harm; `historyAdded` drops it when visits are added here.
    var visitIDs: Set<UUID>?
    private var visitCount = -1
    private let readingIDs = SyncIDCache()
    /// Natural keys by the ids they had under earlier id keys (`rememberOldIDs`).
    var oldIDs: [String: String] = [:]

    /// The most items sync adds to a list here (the same as an import of bookmarks). Records past it are kept but not
    /// shown, never deleted (`overLimit`), so another device can't fill the menus until Saker freezes.
    static let maxItems = [favourites: 50_000, readingList: 50_000, addresses: 2_000]

    mutating func historyAdded() { visitIDs = nil }

    init(space: String, keys: SyncSpaceKeys, state: SyncSpaceState, deviceName: String = "") {
        self.space = space
        self.keys = keys
        self.state = state
        self.deviceName = deviceName
    }

    struct Item {
        var collection: String
        var id: String
        var content: [String: JSONValue]
        var digest: String
        var key: String?
    }

    struct ApplyResult: Equatable {
        var applied = 0
        var skipped = 0
        var changedLocal = false
        var received: [String: Int] = [:]
        /// Records whose newer version was taken, for `settle`.
        var accepted: Set<String> = []
        /// Local visits removed by deletions or `history-clear` commands.
        var removedVisits = 0
        /// Records refused for a stamp from the future.
        var fromFuture = 0
    }

    // MARK: Local items as records

    /// Every local item as the record it would be, with favourites' positions kept where their order allows. With
    /// `only`, just the items of those records.
    func items(of local: SyncLocalData, only: Set<String>? = nil) -> [String: Item] {
        var result: [String: Item] = [:]
        func add(_ collection: String, _ id: String, _ content: [String: JSONValue], key naturalKey: String? = nil) {
            let key = SyncSpaceState.key(collection, id)
            guard result[key] == nil, only?.contains(key) != false else { return }
            result[key] = Item(collection: collection, id: id, content: content, digest: digest(collection, content), key: naturalKey)
        }
        let positions = favouritePositions(local.favourites)
        for favourite in local.favourites where Self.validURL(favourite.url) {
            let id = favourite.id.uuidString.lowercased()
            add(Self.favourites, id, ["title": .string(favourite.title), "url": .string(favourite.url),
                                      "folder": .string(favourite.folder), "position": .string(positions[favourite.id] ?? "V")])
        }
        for entry in local.readingList {
            guard Self.validURL(entry.url), let id = readingListID(entry.url) else { continue }
            add(Self.readingList, id, ["title": .string(entry.title), "url": .string(entry.url),
                                       "added": .string(Self.isoDate(entry.added)), "read": .bool(entry.isRead)],
                key: SyncCrypto.normalisedURL(entry.url))
        }
        for name in SyncSettings.names {
            add(Self.settings, settingID(name), ["value": SyncSettings.value(of: name, in: local.settings)], key: name)
        }
        add(Self.profile, profileID, ["name": .string(local.profileName), "colour": .string(local.profileColour)], key: "profile")
        if let tabs = local.tabs { add(Self.tabs, tabsID, tabsContent(tabs), key: state.clock.device) }
        for card in local.addresses ?? [] where !card.isEmpty && Self.addressCard(id: card.id.uuidString.lowercased(), fields: Self.addressContent(card)) != nil {
            add(Self.addresses, card.id.uuidString.lowercased(), Self.addressContent(card))
        }
        for item in local.extensions ?? [] where Self.validExtension(item) {
            add(Self.extensions, extensionID(item), Self.extensionContent(item, permissions: keys.version == 2), key: item.naturalKey)
        }
        if keys.version == 2, let shared = local.shared {
            for (collection, id, content) in sharedContent(shared) { add(collection, id, content) }
        }
        return result
    }

    /// Addresses' digests are keyed, so the state file reveals nothing of them (spec 5.9).
    func digest(_ collection: String, _ content: [String: JSONValue]) -> String {
        guard collection == Self.addresses else { return Self.digest(content) }
        let mac = HMAC<SHA256>.authenticationCode(for: JSONValue.object(content).canonicalData, using: SymmetricKey(data: keys.deviceKey ?? keys.idKey))
        return Data(mac).prefix(16).map { String(format: "%02x", $0) }.joined()
    }

    /// Stands for an extension that was removed elsewhere and kept here.
    static func keptExtensionDigest(_ enabled: Bool) -> String { "kept:\(enabled)" }

    func readingListID(_ url: String) -> String? {
        readingIDs.id(url, key: keys.currentIDKey) {
            SyncCrypto.normalisedURL(url).map { SyncCrypto.recordID(idKey: keys.currentIDKey, collection: Self.readingList, naturalKey: $0) }
        }
    }

    func settingID(_ name: String) -> String { SyncCrypto.recordID(idKey: keys.currentIDKey, collection: Self.settings, naturalKey: name) }
    var profileID: String { SyncCrypto.recordID(idKey: keys.currentIDKey, collection: Self.profile, naturalKey: "profile") }

    static func digest(_ content: [String: JSONValue]) -> String {
        SHA256.hash(data: JSONValue.object(content).canonicalData).prefix(16).map { String(format: "%02x", $0) }.joined()
    }

    static func validURL(_ text: String) -> Bool {
        text.utf8.count <= 8192 && BrowsingDataRules.isRecordable(URL(string: text))
    }

    /// A received address as Saker stores and shows it. Saker's own are plain ASCII, with the host's encoded form, which
    /// the address bar shows too; one that isn't is encoded the same way, so a look-alike host or a text-direction mark
    /// can't hide in a list. Nil when it isn't an address Saker takes.
    static func receivedURL(_ text: String) -> String? {
        guard validURL(text) else { return nil }
        func plain(_ text: String) -> Bool { text.utf8.allSatisfy { (0x21...0x7E).contains($0) } }
        if plain(text) { return text }
        guard let encoded = URL(string: text)?.absoluteString, plain(encoded), validURL(encoded) else { return nil }
        return encoded
    }

    /// A received title, without characters that disguise text.
    static func receivedTitle(_ text: String?) -> String { cleanText(text, max: 4096) ?? "" }

    static func isoDate(_ date: Date) -> String {
        Date(timeIntervalSince1970: Double(seconds(date))).formatted(.iso8601)
    }

    static func parseDate(_ text: String) -> Date? {
        if let date = try? Date(text, strategy: .iso8601) { return date }
        return try? Date(text, strategy: Date.ISO8601FormatStyle(includingFractionalSeconds: true))
    }

    /// Positions for every favourite: the ones already synced keep theirs when their order still holds (the longest
    /// run in order); the others get new ones between their neighbours.
    func favouritePositions(_ favourites: [BookmarkRecord]) -> [UUID: String] {
        var result: [UUID: String] = [:]
        var folders: [String: [BookmarkRecord]] = [:], order: [String] = []
        for favourite in favourites {
            if folders[favourite.folder] == nil { order.append(favourite.folder) }
            folders[favourite.folder, default: []].append(favourite)
        }
        for folder in order {
            let items = folders[folder]!
            for (item, position) in zip(items, positions(items.map(\.id), in: Self.favourites)) { result[item.id] = position }
        }
        return result
    }

    /// A position for each item of a list, in its order.
    func positions(_ ids: [UUID], in collection: String) -> [String] {
        let known: [(String, String)?] = ids.map { uuid in
            let id = uuid.uuidString.lowercased()
            guard let record = state.records[SyncSpaceState.key(collection, id)], !record.deleted,
                  let position = record.payload?["position"]?.string, FractionalIndex.isValid(position) else { return nil }
            return (position, id)
        }
        let keep = Self.longestIncreasing(known)
        var assigned: [String] = []
        var index = 0
        while index < ids.count {
            if keep.contains(index), let kept = known[index] {
                assigned.append(kept.0)
                index += 1
                continue
            }
            // A run of items without a kept position, up to the next kept one.
            var end = index
            while end < ids.count, !keep.contains(end) { end += 1 }
            var previous = assigned.last
            let next = end < ids.count ? known[end]?.0 : nil
            for _ in index..<end {
                guard let key = FractionalIndex.between(previous, next) else { return FractionalIndex.evenlySpaced(ids.count) }
                assigned.append(key)
                previous = key
            }
            index = end
        }
        return assigned
    }

    /// Indices of a longest strictly increasing run (by position, then id) among the known items.
    static func longestIncreasing(_ values: [(String, String)?]) -> Set<Int> {
        var tails: [Int] = [], previous = [Int](repeating: -1, count: values.count)
        func less(_ a: (String, String), _ b: (String, String)) -> Bool {
            a.0.utf8.lexicographicallyPrecedes(b.0.utf8) || (a.0 == b.0 && a.1 < b.1)
        }
        for (i, value) in values.enumerated() {
            guard let value else { continue }
            var low = 0, high = tails.count
            while low < high {
                let mid = (low + high) / 2
                if less(values[tails[mid]]!, value) { low = mid + 1 } else { high = mid }
            }
            if low > 0 { previous[i] = tails[low - 1] }
            if low == tails.count { tails.append(i) } else { tails[low] = i }
        }
        var result = Set<Int>(), index = tails.last ?? -1
        while index >= 0 {
            result.insert(index)
            index = previous[index]
        }
        return result
    }

    // MARK: Local changes

    /// Stamps every local change since the last look: new and changed items, and deletions of synced ones.
    /// Returns how many records changed.
    @discardableResult
    mutating func capture(_ local: SyncLocalData, now: Int64? = nil) -> Int {
        let current = items(of: local)
        var changes = 0
        func stamp() -> String { now.map { state.clock.tick(now: $0) } ?? state.clock.tick() }
        let defaults = BrowserSettings()
        let untouched = Dictionary(SyncSettings.names.map { name in
            (settingID(name), digest(Self.settings, ["value": SyncSettings.value(of: name, in: defaults)]))
        }, uniquingKeysWith: { a, _ in a })
        for (key, item) in current {
            // Until this device's pinned tabs and groups were matched with the space's, they wait (section 5.12).
            if Self.isShared(item.collection), state.sharedMerged != true { continue }
            let known = state.records[key]
            // Removed elsewhere and kept here: sent back only when the user turns it on or off, not for a new name or an
            // update's permissions (section 5.10).
            if item.collection == Self.extensions, let known, known.deleted, known.held, !known.digest.isEmpty {
                let digest = Self.keptExtensionDigest(item.content["enabled"]?.bool == true)
                if known.digest == digest { continue }
                if !known.digest.hasPrefix("kept:") { state.records[key]?.digest = digest; continue }
            }
            // A stamp from the far future, taken by an earlier version, would win for good: the record is stamped again.
            if let known, known.digest == item.digest, !SyncClock.isTooFarAhead(known.changed, now: now ?? SyncClock.currentMillis()) { continue }
            var payload = (known?.deleted == false ? known?.payload?.object : nil) ?? [:]
            // Fields a shared tab may no longer have.
            if item.collection == Self.sharedTabs { payload["colour"] = nil; payload["group"] = nil }
            for (field, value) in item.content { payload[field] = value }
            if keys.version == 2 { payload["key"] = item.key.map(JSONValue.string) }
            let version = max(Int64(keys.version), payload["v"]?.int ?? 1)
            payload["v"] = .int(version)
            // A setting nobody has changed is sent with the oldest stamp, so it never replaces one a user chose, even if
            // the server hides that one from a new device.
            let isUntouched = known == nil && item.collection == Self.settings && untouched[item.id] == item.digest
            let changed = isUntouched ? SyncClock.Stamp(millis: 0, counter: 0, device: state.clock.device).text : stamp()
            payload["changed"] = .string(changed)
            state.records[key] = SyncRecordState(collection: item.collection, id: item.id, changed: changed, deleted: false,
                                                 payload: .object(payload), digest: item.digest, dirty: true, key: item.key)
            changes += 1
        }
        func deletesWhenAbsent(_ collection: String) -> Bool {
            switch collection {
            case Self.favourites, Self.readingList: true
            case Self.addresses: local.addresses != nil
            case Self.extensions: local.extensions != nil
            case Self.sharedTabs, Self.tabGroups: keys.version == 2 && local.shared != nil && state.sharedMerged == true
            default: false
            }
        }
        // A saved address this device can't send (too long, say) is still here: it is held, never deleted.
        let localAddresses = Set((local.addresses ?? []).map { $0.id.uuidString.lowercased() })
        for (key, record) in state.records where !record.deleted && !record.held && current[key] == nil
            && deletesWhenAbsent(record.collection)
            && !(record.collection == Self.addresses && localAddresses.contains(record.id)) {
            let kept = record.collection == Self.sharedTabs && UUID(uuidString: record.id).map(local.keptTabs.contains) == true
            state.records[key] = SyncRecordState(collection: record.collection, id: record.id, changed: stamp(), deleted: true,
                                                 payload: nil, digest: "", dirty: true, key: record.key, kept: kept ? true : nil)
            // One the user removed here isn't installed again when another device changes its record (section 5.10).
            if record.collection == Self.extensions, let natural = record.key, natural.hasPrefix("firefox:") { dismissSuggestion(record.id) }
            changes += 1
        }
        // An extension removed elsewhere but kept here, then removed here too: installing it again later sends it.
        for (key, record) in state.records where record.collection == Self.extensions && record.deleted && record.held
            && !record.digest.isEmpty && current[key] == nil && local.extensions != nil {
            state.records[key]?.digest = ""
        }
        // The device's id changed (signed in again): its old tabs record goes.
        if local.tabs != nil, state.tabsRecord != tabsID {
            if let old = state.tabsRecord, let record = state.records[SyncSpaceState.key(Self.tabs, old)], !record.deleted {
                state.records[SyncSpaceState.key(Self.tabs, old)] = SyncRecordState(collection: Self.tabs, id: old, changed: stamp(),
                                                                                  deleted: true, dirty: true, key: record.key)
                changes += 1
            }
            state.tabsRecord = tabsID
        }
        return changes
    }

    // MARK: Remote changes

    /// Applies records from the server: decrypts each, keeps the newer version of each record, and changes the local
    /// data to match. Damaged records are counted and skipped, never applied.
    mutating func apply(_ envelopes: [SyncAPI.Envelope], to local: inout SyncLocalData) -> ApplyResult {
        apply(Self.open(envelopes, space: space, keys: keys), to: &local)
    }

    /// As above, with records decrypted already (off the main actor, by `open`).
    mutating func apply(_ records: [Opened], to local: inout SyncLocalData, now: Int64 = SyncClock.currentMillis(),
                        keepingHistoryFrom kept: Set<String> = []) -> ApplyResult {
        var result = ApplyResult()
        var accepted: Set<String> = []
        var settingValues: [String: JSONValue] = [:]
        var favouritePositions = SyncPositions(local.favourites.map { $0.id.uuidString.lowercased() })
        // Made when the first record needs them.
        var readingPositions: SyncPositions?, addressPositions: SyncPositions?
        /// Local favourites that were never synced, by address and folder.
        var unsynced: [String: [Int]]?
        var matched: Set<String> = []
        let settingNames = Dictionary(SyncSettings.names.map { (settingID($0), $0) }, uniquingKeysWith: { a, _ in a })
        let before = local
        let clearID = historyClearID
        // Taken, not copied, so adding to it changes it in place.
        var localVisits: Set<UUID>?
        if visitCount == local.history.count {
            localVisits = visitIDs
            visitIDs = nil
        }
        var addedVisits: [HistoryRecord] = [], removedVisits: Set<UUID> = [], newClears: [SyncHistoryState.Clear] = []
        var sharedChanged = false, closed: Set<UUID> = []

        for var record in records where record.envelope.space == space {
            if keys.version == 2 {
                // Waiting for a rotation's step 2, or holding nothing.
                if record.waiting || record.isVoid { continue }
                guard let checked = accept(record) else {
                    result.skipped += 1
                    syncLog.error("Refused a \(record.envelope.collection, privacy: .public) record with a wrong key")
                    continue
                }
                record = checked
                // Known from now on, whatever becomes of it here (section 3.5).
                note(record, now: now)
            }
            guard Self.collections.contains(record.envelope.collection) else { continue }
            if keys.version != 2, Self.isShared(record.envelope.collection) { continue }
            let envelope = record.envelope
            // A deletion counts only if its tombstone decrypts, says so and carries a stamp (spec 5.1): a server can't
            // delete anything by itself, or turn a record into a deletion.
            let tombstone = record.payload?["deleted"]?.bool == true
            let deletionStamp = tombstone ? Self.stamp(of: record.payload) : nil
            if envelope.deleted != tombstone || (tombstone && deletionStamp == nil) {
                result.skipped += 1
                if envelope.deleted, record.payload == nil {
                    syncLog.error("Ignored a \(envelope.collection, privacy: .public) deletion that isn't authentic")
                } else {
                    syncLog.error("Ignored a \(envelope.collection, privacy: .public) record whose deletion flag doesn't match it")
                }
                continue
            }
            if envelope.collection == Self.history {
                // Visits (spec 5.6): never edited, so a copy already here is ignored; ids are the visits' own UUIDs.
                guard let id = Self.canonicalUUID(envelope.id) else {
                    if !envelope.deleted { result.skipped += 1 }
                    continue
                }
                if localVisits == nil { localVisits = Set(local.history.map(\.id)) }
                if keys.version == 2, let stamp = deletionStamp ?? record.payload?["changed"]?.string, SyncClock.isTooFarAhead(stamp, now: now) {
                    result.skipped += 1
                    result.fromFuture += 1
                    continue
                }
                if let deletionStamp {
                    // Visits are never changed (spec 5.6), so an authentic deletion always applies.
                    state.clock.receive(deletionStamp)
                    historyState.deletions.remove(id)
                    historyState.rememberDeleted(id, at: min(SyncClock.Stamp(deletionStamp)?.millis ?? 0, now) / 1000)
                    let wasKnown = historyState.known.removeValue(forKey: id) != nil
                    if localVisits?.contains(id) == true {
                        removedVisits.insert(id)
                        localVisits?.remove(id)
                    }
                    if wasKnown {
                        result.applied += 1
                        result.received[Self.history, default: 0] += 1
                    }
                    continue
                }
                guard let fields = record.payload?.object, let changed = fields["changed"]?.string, SyncClock.Stamp(changed) != nil,
                      let version = fields["v"]?.int, version >= 1 else {
                    result.skipped += 1
                    syncLog.error("Skipped a damaged history record")
                    continue
                }
                state.clock.receive(changed)
                // Already here, or deleted here and waiting to be sent.
                guard historyState.known[id] == nil, localVisits?.contains(id) != true, !historyState.deletions.contains(id) else {
                    if let digest = record.digest, historyState.known[id] != nil { historyState.known[id]?.digest = digest }
                    continue
                }
                // Deleted before, here or elsewhere, and visits never come back: a server is sending an old copy again,
                // or a device that was away too long to hear of the deletion. Its tombstone is sent again.
                if historyState.deleted[id] != nil {
                    historyState.deletions.insert(id)
                    continue
                }
                // Refused, not shown: anything but an http(s) address, or a visit without a time.
                guard let url = fields["url"]?.string.flatMap(Self.receivedURL),
                      let visited = fields["visited"]?.string.flatMap(Self.parseDate) else { continue }
                let seconds = Self.seconds(visited)
                if historyState.isCleared(seconds, stamp: changed) {
                    historyState.deletions.insert(id)
                    continue
                }
                historyState.known[id] = .init(seconds: seconds, digest: record.digest)
                localVisits?.insert(id)
                removedVisits.remove(id)
                addedVisits.append(HistoryRecord(id: id, url: url, title: Self.receivedTitle(fields["title"]?.string), visited: visited))
                result.applied += 1
                result.received[Self.history, default: 0] += 1
                continue
            }
            let key = SyncSpaceState.key(envelope.collection, envelope.id)
            let known = state.records[key]
            // A stamp from the far future would pin the record on every device for good (spec 6.1).
            if let stamp = deletionStamp ?? record.payload?.object?["changed"]?.string, SyncClock.isTooFarAhead(stamp, now: now) {
                result.skipped += 1
                result.fromFuture += 1
                syncLog.error("Refused a \(envelope.collection, privacy: .public) record stamped in the future")
                continue
            }
            // A copy an earlier version kept with such a stamp loses to any other.
            let knownWins = known.map { !SyncClock.isTooFarAhead($0.changed, now: now) } ?? false
            if let changed = deletionStamp {
                // A deletion is a record with a stamp: the larger stamp wins (spec 6.2). It never removes a local item
                // that was never synced: that has no record yet, and is sent as new.
                state.clock.receive(changed)
                if let known {
                    if known.changed == changed { state.records[key]?.dirty = false; continue }
                    if known.changed > changed, knownWins {
                        // This device's version is newer: the server has an older one, so ours is sent again.
                        state.records[key]?.dirty = true
                        continue
                    }
                }
                guard let known, !known.deleted else {
                    // Nothing here to delete: remember the deletion, so an older version that arrives later loses.
                    state.records[key] = SyncRecordState(collection: envelope.collection, id: envelope.id, changed: changed,
                                                         deleted: true, digest: known?.digest ?? "", held: known?.held ?? false,
                                                         key: record.key ?? known?.key, kept: record.payload?["kept"]?.bool)
                    continue
                }
                // Settings and the profile stay as they are; an extension installed here stays installed and isn't
                // sent back (spec 5.10); addresses stay while the address book can't be read.
                let keepsLocal = envelope.collection == Self.settings || envelope.collection == Self.profile
                    || envelope.collection == Self.extensions || (envelope.collection == Self.addresses && local.addresses == nil)
                state.records[key] = SyncRecordState(collection: envelope.collection, id: envelope.id, changed: changed,
                                                     deleted: true, payload: nil, digest: !keepsLocal || known.digest.isEmpty ? ""
                                                        : envelope.collection == Self.extensions
                                                        ? Self.keptExtensionDigest(known.payload?["enabled"]?.bool == true) : known.digest,
                                                     held: keepsLocal, key: record.key ?? known.key, kept: record.payload?["kept"]?.bool)
                if Self.isShared(envelope.collection) {
                    sharedChanged = true
                    if envelope.collection == Self.sharedTabs, record.payload?["kept"]?.bool != true, let id = UUID(uuidString: envelope.id) { closed.insert(id) }
                }
                switch envelope.collection {
                case Self.favourites: favouritePositions.remove(envelope.id)
                case Self.readingList:
                    if readingPositions == nil { readingPositions = SyncPositions(local.readingList.map { readingListID($0.url) }) }
                    readingPositions?.remove(envelope.id)
                case Self.addresses:
                    if addressPositions == nil { addressPositions = SyncPositions((local.addresses ?? []).map { $0.id.uuidString.lowercased() }) }
                    addressPositions?.remove(envelope.id)
                default: break
                }
                result.applied += 1
                result.received[envelope.collection, default: 0] += 1
                continue
            }
            guard let payload = record.payload, let fields = payload.object,
                  let changed = fields["changed"]?.string, SyncClock.Stamp(changed) != nil,
                  let version = fields["v"]?.int, version >= 1 else {
                result.skipped += 1
                syncLog.error("Skipped a damaged \(envelope.collection, privacy: .public) record")
                continue
            }
            // A device's tabs are written only by that device (spec 5.7): the device in the encrypted stamp, not the
            // envelope's, which the server sets.
            if envelope.collection == Self.tabs, let device = SyncClock.Stamp(changed)?.device, envelope.id != tabsID(for: device) {
                result.skipped += 1
                syncLog.error("Refused a tabs record that another device wrote")
                continue
            }
            state.clock.receive(changed)
            if let known {
                if known.changed == changed { state.records[key]?.dirty = false; continue }
                if known.changed > changed, knownWins {
                    // The server has an older version than this device: send ours again.
                    state.records[key]?.dirty = true
                    continue
                }
                if envelope.collection == Self.settings, envelope.id != clearID, kept.contains(changed) {
                    // The user keeps this device's history limit: it is stamped again, as if just chosen, and sent.
                    state.records[key]?.digest = ""
                    continue
                }
            }
            state.records[key] = SyncRecordState(collection: envelope.collection, id: envelope.id, changed: changed,
                                                 deleted: false, payload: payload, key: record.key ?? known?.key)
            accepted.insert(key)
            if Self.isShared(envelope.collection) { sharedChanged = true }
            result.applied += 1
            result.received[envelope.collection, default: 0] += 1

            switch envelope.collection {
            case Self.favourites:
                guard UUID(uuidString: envelope.id) != nil, envelope.id == envelope.id.lowercased(),
                      let url = fields["url"]?.string.flatMap(Self.receivedURL) else { continue }
                let title = Self.receivedTitle(fields["title"]?.string ?? url)
                let folder = Self.cleanText(fields["folder"]?.string, max: 256) ?? ""
                if unsynced == nil {
                    unsynced = [:]
                    for (index, item) in local.favourites.enumerated()
                    where state.records[SyncSpaceState.key(Self.favourites, item.id.uuidString.lowercased())] == nil {
                        unsynced?[item.url + "\n" + item.folder, default: []].append(index)
                    }
                }
                if let index = favouritePositions.first(envelope.id) {
                    local.favourites[index].title = title
                    local.favourites[index].url = url
                    local.favourites[index].folder = folder
                } else if let index = unsynced?[url + "\n" + folder]?.first(where: { i in
                    let candidate = local.favourites[i], id = candidate.id.uuidString.lowercased()
                    return candidate.url == url && candidate.folder == folder && !matched.contains(id)
                        && state.records[SyncSpaceState.key(Self.favourites, id)] == nil
                }) {
                    // The same favourite saved on both devices before they synced (6.3): one record, not two.
                    favouritePositions.rename(local.favourites[index].id.uuidString.lowercased(), to: envelope.id, at: index)
                    unsynced?[url + "\n" + folder]?.removeAll { $0 == index }
                    local.favourites[index].id = UUID(uuidString: envelope.id)!
                    local.favourites[index].title = title
                } else {
                    guard hasRoom(Self.favourites, local.favourites.count - favouritePositions.removed.count) else { continue }
                    local.favourites.append(BookmarkRecord(id: UUID(uuidString: envelope.id)!, title: title, url: url, folder: folder))
                    favouritePositions.add(envelope.id, at: local.favourites.count - 1)
                }
                matched.insert(envelope.id)
            case Self.readingList:
                guard let url = fields["url"]?.string.flatMap(Self.receivedURL), readingListID(url) == envelope.id else { continue }
                if readingPositions == nil { readingPositions = SyncPositions(local.readingList.map { readingListID($0.url) }) }
                let title = Self.receivedTitle(fields["title"]?.string ?? url)
                let read = fields["read"]?.bool ?? false
                let added = fields["added"]?.string.flatMap(Self.parseDate)
                if let index = readingPositions?.first(envelope.id) {
                    local.readingList[index].title = title
                    local.readingList[index].url = url
                    if read, !local.readingList[index].isRead { local.readingList[index].lastRead = Date() }
                    local.readingList[index].isRead = read
                    if let added { local.readingList[index].added = added }
                } else {
                    guard hasRoom(Self.readingList, local.readingList.count - (readingPositions?.removed.count ?? 0)) else { continue }
                    local.readingList.append(ReadingListRecord(title: title, url: url, isRead: read, added: added ?? Date(),
                                                               lastRead: read ? Date() : nil, source: "Saker Sync"))
                    readingPositions?.add(envelope.id, at: local.readingList.count - 1)
                }
            case Self.settings:
                if envelope.id == clearID {
                    if let clear = Self.historyClear(fields, changed: changed) {
                        // Kept visits were sent after the command was made, so other devices keep them too.
                        if kept.contains(changed) { historyState.remember(clear) } else { newClears.append(clear) }
                    } else {
                        syncLog.error("Ignored a command to clear history with an impossible range")
                    }
                } else if let name = settingNames[envelope.id], let value = fields["value"] { settingValues[name] = value }
            case Self.addresses:
                guard let cards = local.addresses, let card = Self.addressCard(id: envelope.id, fields: fields) else { continue }
                if addressPositions == nil { addressPositions = SyncPositions(cards.map { $0.id.uuidString.lowercased() }) }
                if let index = addressPositions?.first(envelope.id) {
                    local.addresses?[index] = card
                } else {
                    guard hasRoom(Self.addresses, cards.count - (addressPositions?.removed.count ?? 0)) else { continue }
                    local.addresses?.append(card)
                    addressPositions?.add(envelope.id, at: cards.count)
                }
            case Self.profile:
                guard envelope.id == profileID else { continue }
                if let name = fields["name"]?.string, let clean = try? ProfileCatalog.validName(name) { local.profileName = clean }
                if let colour = fields["colour"]?.string, ProfileCatalog.ProfileColour(rawValue: colour) != nil {
                    local.profileColour = colour
                }
            default: break
            }
        }

        favouritePositions.compact(&local.favourites)
        readingPositions?.compact(&local.readingList)
        if var cards = local.addresses, let addressPositions {
            addressPositions.compact(&cards)
            local.addresses = cards
        }

        // History: visits removed, added in order, then any range cleared (spec 5.6).
        if !removedVisits.isEmpty {
            local.history.removeAll { removedVisits.contains($0.id) }
            addedVisits.removeAll { removedVisits.contains($0.id) }
        }
        if !addedVisits.isEmpty { local.history = Self.mergeVisits(local.history, addedVisits) }
        if let localVisits {
            visitIDs = localVisits
        }
        for clear in newClears {
            historyState.remember(clear)
            historyState.prune(clear)
            let count = local.history.count
            local.history.removeAll { clear.contains(Self.seconds($0.visited)) }
            result.removedVisits += count - local.history.count
        }
        result.removedVisits += removedVisits.count
        visitCount = visitIDs == nil ? -1 : local.history.count

        // Settings in a fixed order, so a custom engine arrives before the choice of it.
        for name in SyncSettings.names {
            guard let value = settingValues[name] else { continue }
            if !SyncSettings.apply(name, value, to: &local.settings) {
                syncLog.error("Ignored an invalid synced value for \(name, privacy: .public)")
            }
        }
        orderFavourites(&local.favourites)
        if keys.version == 2, local.shared != nil, sharedChanged || state.sharedMerged != true {
            dropTabsOfDeletedGroups(local.shared!, now: now).forEach { accepted.remove($0) }
            local.shared = mergedShared(with: local.shared!)
            local.closedTabs = closed
            // One that was held (its group hadn't arrived, say) may show now, and the other way round.
            for (key, record) in state.records where Self.isShared(record.collection) && !record.deleted { accepted.insert(key) }
        }

        // What each accepted record now looks like here. One this device refused stays held, never deleted.
        let current = accepted.isEmpty ? [:] : items(of: local, only: accepted)
        for key in accepted {
            guard var record = state.records[key] else { continue }
            if let item = current[key] {
                record.digest = item.digest
                record.held = false
            } else {
                record.digest = ""
                record.held = true
            }
            state.records[key] = record
        }
        result.changedLocal = local != before
        local.keptTabs = before.keptTabs
        result.accepted = accepted
        return result
    }

    private func hasRoom(_ collection: String, _ count: Int) -> Bool { count < Self.maxItems[collection] ?? .max }

    /// Records kept but not shown because a list here is full.
    func overLimit(_ local: SyncLocalData) -> Int {
        let full = [(Self.favourites, local.favourites.count), (Self.readingList, local.readingList.count),
                    (Self.addresses, local.addresses?.count ?? 0)].filter { !hasRoom($0.0, $0.1) }.map(\.0)
        guard !full.isEmpty else { return 0 }
        return state.records.values.count { $0.held && !$0.deleted && full.contains($0.collection) }
    }

    /// After the local store applied `applied`: a received value it didn't take (a profile name another local profile
    /// already uses, say) counts as what this device has, so it isn't sent back over the other devices' newer one
    /// (spec 5.8, 6.2). It is sent only when the user changes it here.
    mutating func settle(_ keys: Set<String>, applied: SyncLocalData, actual: SyncLocalData) {
        guard applied != actual else { return }
        let wanted = items(of: applied, only: keys), current = items(of: actual, only: keys)
        for key in keys {
            guard var record = state.records[key], !record.deleted, wanted[key]?.digest != current[key]?.digest else { continue }
            record.digest = current[key]?.digest ?? ""
            record.held = current[key] == nil
            state.records[key] = record
        }
    }

    /// Puts synced favourites in each folder in order of position (then id), leaving unsynced ones where they are.
    func orderFavourites(_ favourites: inout [BookmarkRecord]) {
        var slots: [String: [Int]] = [:]
        for (index, favourite) in favourites.enumerated() {
            let key = SyncSpaceState.key(Self.favourites, favourite.id.uuidString.lowercased())
            guard let record = state.records[key], !record.deleted, record.payload?["position"]?.string != nil else { continue }
            slots[favourite.folder, default: []].append(index)
        }
        for (_, indices) in slots {
            let sorted = indices.map { favourites[$0] }.sorted { a, b in
                let pa = position(a), pb = position(b)
                if pa != pb { return pa.utf8.lexicographicallyPrecedes(pb.utf8) }
                return a.id.uuidString.lowercased() < b.id.uuidString.lowercased()
            }
            for (slot, favourite) in zip(indices, sorted) { favourites[slot] = favourite }
        }
    }

    private func position(_ favourite: BookmarkRecord) -> String {
        state.records[SyncSpaceState.key(Self.favourites, favourite.id.uuidString.lowercased())]?.payload?["position"]?.string ?? ""
    }

    /// After reading the whole space again (spec 7.7): what the server no longer has is sent again, with its stamp and
    /// payload. Nothing here is dropped for being absent, since a server could otherwise delete anything by leaving it
    /// out; items go only with an authentic deletion. Deletions the server no longer has are remembered too, or it
    /// could leave them out and then bring the items back; each is sent again if an older version turns up. Only other
    /// devices' tabs are forgotten.
    ///
    /// History works the same way: visits the server no longer has are forgotten as synced and sent again. Visits go
    /// only with a received deletion or `history-clear` command (spec 5.6).
    /// After a key rotation (`afterRotation`), deletions the server lacks are sent again too, while it would still keep them.
    mutating func reconcile(seen: Set<String>, afterRotation: Bool = false, now: Int64 = SyncClock.currentMillis()) {
        let ownTabs = tabsID, keptSince = now - 180 * 86_400_000
        for (key, record) in state.records where !seen.contains(key) && Self.collections.contains(record.collection) {
            if record.dirty { continue }
            if record.deleted {
                if afterRotation, record.collection != Self.tabs, !Self.needsKey(record.collection) || record.key != nil,
                   let made = SyncClock.Stamp(record.changed)?.millis, made > keptSince { state.records[key]?.dirty = true }
            } else if record.collection == Self.tabs && record.id != ownTabs {
                state.records[key] = nil
            } else if record.payload != nil {
                state.records[key]?.dirty = true
            } else {
                // Nothing to send (an address this device couldn't read back): made again from the local item.
                state.records[key] = nil
            }
        }
        let gone = historyState.known.keys.filter { !seen.contains(SyncSpaceState.key(Self.history, $0.uuidString.lowercased())) }
        for id in gone { historyState.known[id] = nil }
        if afterRotation {
            historyState.sendDeletionsAgain { id, seconds in
                seconds * 1000 > keptSince && !seen.contains(SyncSpaceState.key(Self.history, id.uuidString.lowercased()))
            }
        }
    }

    // MARK: Uploads

    struct Upload {
        var key: String
        var changed: String
        var digest: Data
        var naturalKey: String?
        var envelope: SyncAPI.Envelope
    }

    /// Records waiting to be sent that are larger than the server accepts. They stay waiting; the pane says so.
    func tooLarge(maxRecordBytes: Int) -> Int {
        state.records.values.filter { record in
            guard record.dirty, !record.deleted, let payload = record.payload else { return false }
            return payload.canonicalData.count + 16 > maxRecordBytes
        }.count
    }

    /// Every record waiting to be sent, encrypted; deletions as tombstones (spec 5.1).
    func pendingUploads(maxRecordBytes: Int) -> [Upload] {
        state.records.compactMap { key, record in
            guard record.dirty else { return nil }
            let payload: JSONValue
            if record.deleted {
                guard SyncClock.Stamp(record.changed) != nil else { return nil }
                payload = Self.tombstone(record.changed, version: keys.version, key: record.key, kept: record.kept == true)
            } else {
                guard let live = record.payload else { return nil }
                payload = live
            }
            guard let sealed = try? keys.seal(payload.canonicalData, aad: SyncCrypto.recordAAD(space: space, collection: record.collection, id: record.id)),
                  sealed.ciphertext.count <= maxRecordBytes else { return nil }
            return Upload(key: key, changed: record.changed, digest: SyncCrypto.shortDigest(payload.canonicalData), naturalKey: record.key,
                          envelope: .init(space: space, collection: record.collection, id: record.id, nonce: sealed.nonce,
                                          ciphertext: sealed.ciphertext, deleted: record.deleted))
        }.sorted { $0.key < $1.key }
    }

    /// A deletion's payload (spec 5.1), sealed like any record so only a device with the keys can delete.
    static func tombstone(_ changed: String, version: Int = 1, key: String? = nil, kept: Bool = false) -> JSONValue {
        var payload: [String: JSONValue] = ["v": .int(Int64(version)), "changed": .string(changed), "deleted": .bool(true)]
        if version == 2, let key { payload["key"] = .string(key) }
        if version == 2, kept { payload["kept"] = .bool(true) }
        return .object(payload)
    }

    /// A payload's `changed` stamp, if it has a valid one and a version.
    static func stamp(of payload: JSONValue?) -> String? {
        guard let changed = payload?["changed"]?.string, SyncClock.Stamp(changed) != nil, let version = payload?["v"]?.int,
              version >= 1 else { return nil }
        return changed
    }

    mutating func markUploaded(_ uploads: [Upload]) {
        for upload in uploads {
            if keys.version == 2 { state.known?[upload.key] = SyncKnownRecord(stamp: upload.changed, digest: upload.digest, key: upload.naturalKey) }
            if state.records[upload.key]?.changed == upload.changed { state.records[upload.key]?.dirty = false }
        }
    }

    /// What a first sync would send: new local items per collection (this device's tabs aren't counted).
    func waitingCounts(_ local: SyncLocalData) -> [String: Int] {
        var counts: [String: Int] = [:]
        for record in state.records.values where record.dirty && !record.deleted && record.collection != Self.tabs {
            counts[record.collection, default: 0] += 1
        }
        let visits = pendingVisits(local.history, cutoff: Self.retentionCutoff(local.settings)).count
        if visits > 0 { counts[Self.history] = visits }
        return counts
    }
}

// MARK: Positions

/// Fractional indexes (spec 5.3): base-62 strings compared as bytes, so an item can move between two others without
/// renumbering them.
enum FractionalIndex {
    static let digits = Array("0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz".utf8)

    static func digit(_ byte: UInt8) -> Int? {
        switch byte {
        case 48...57: Int(byte) - 48
        case 65...90: Int(byte) - 55
        case 97...122: Int(byte) - 61
        default: nil
        }
    }

    static func isValid(_ text: String) -> Bool { !text.isEmpty && text.utf8.count <= 256 && text.utf8.allSatisfy { digit($0) != nil } }

    private static func string(_ values: [Int]) -> String { String(decoding: values.map { digits[$0] }, as: UTF8.self) }

    private static func after(_ values: [Int]) -> [Int] {
        if let index = values.firstIndex(where: { $0 < 61 }) { return Array(values[..<index]) + [(values[index] + 62) / 2] }
        return values + [31]
    }

    /// A key strictly between `a` and `b` (either may be nil for an open end), or nil if none exists.
    static func between(_ a: String?, _ b: String?) -> String? {
        let low = (a ?? "").utf8.compactMap(digit)
        guard low.count == (a ?? "").utf8.count else { return nil }
        guard let b else { return string(after(low)) }
        let high = b.utf8.compactMap(digit)
        guard high.count == b.utf8.count, (a ?? "").utf8.lexicographicallyPrecedes(b.utf8) else { return nil }
        var i = 0
        while i < low.count, i < high.count, low[i] == high[i] { i += 1 }
        guard i < high.count else { return nil }
        if i == low.count {
            let d = high[i]
            if d > 0 { return string(low + [d / 2]) }
            return high.count > i + 1 ? string(low + [0]) : nil
        }
        let (dl, dh) = (low[i], high[i])
        if dh - dl >= 2 { return string(Array(low[..<i]) + [(dl + dh) / 2]) }
        return string(Array(low[...i]) + after(Array(low[(i + 1)...])))
    }

    /// `count` keys of the same length, spread evenly.
    static func evenlySpaced(_ count: Int) -> [String] {
        guard count > 0 else { return [] }
        var width = 1, range = 62
        while range < 2 * count + 2 { width += 1; range *= 62 }
        let step = range / (count + 1)
        return (1...count).map { i in
            var value = i * step, out = [Int](repeating: 0, count: width)
            for place in stride(from: width - 1, through: 0, by: -1) {
                out[place] = value % 62
                value /= 62
            }
            return string(out)
        }
    }
}

// MARK: Settings

/// The settings that sync (spec 5.8), with the same checks as when the user changes them.
enum SyncSettings {
    static let names = [
        "search.customEngines", "search.provider", "startup.homePage", "startup.newTabs", "startup.newWindows",
        "privacy.httpsOnly", "privacy.gpc", "privacy.blockAutoplayWithSound", "privacy.historyRetentionDays",
        "appearance.showHomeButton", "appearance.showFavouritesBar", "appearance.showFullAddress",
    ]

    /// Saker for Windows' provider names, used on the wire.
    static let providerIDs: [SearchProvider: String] = [.duckDuckGo: "DuckDuckGo", .google: "Google", .bing: "Bing", .brave: "Brave"]
    static let customPrefix = "custom:"

    static func value(of name: String, in settings: BrowserSettings) -> JSONValue {
        switch name {
        case "search.provider":
            if let id = settings.customSearchEngineID {
                return settings.customSearchEngines.first { $0.id == id }.map { .string(customPrefix + $0.template) } ?? .null
            }
            return settings.searchProvider.flatMap { providerIDs[$0] }.map(JSONValue.string) ?? .null
        case "search.customEngines":
            return .array(settings.customSearchEngines.map { .object(["name": .string($0.name), "template": .string($0.template)]) })
        case "startup.homePage": return .string(settings.homePage)
        case "startup.newTabs": return .string(settings.newTabsOpenWith.rawValue)
        case "startup.newWindows": return .string(settings.newWindowsOpenWith.rawValue)
        case "privacy.httpsOnly": return .bool(settings.httpsOnly)
        case "privacy.gpc": return .bool(settings.globalPrivacyControl)
        case "privacy.blockAutoplayWithSound": return .bool(settings.blockAutoplayWithSound)
        case "privacy.historyRetentionDays": return .int(Int64(settings.historyRetentionDays))
        case "appearance.showHomeButton": return .bool(settings.showHomeButton)
        case "appearance.showFavouritesBar": return .bool(settings.showFavouritesBar)
        case "appearance.showFullAddress": return .bool(settings.showFullAddress)
        default: return .null
        }
    }

    /// Applies a received value if it is valid; false leaves the setting as it is.
    static func apply(_ name: String, _ value: JSONValue, to settings: inout BrowserSettings) -> Bool {
        switch name {
        case "search.provider":
            if value == .null {
                settings.searchProvider = nil
                settings.customSearchEngineID = nil
                return true
            }
            guard let text = value.string else { return false }
            if text.hasPrefix(customPrefix) {
                let template = String(text.dropFirst(customPrefix.count))
                guard let engine = settings.customSearchEngines.first(where: { $0.template == template }) else { return false }
                settings.customSearchEngineID = engine.id
                settings.searchProvider = nil
                return true
            }
            guard let provider = providerIDs.first(where: { $0.value == text })?.key else { return false }
            settings.searchProvider = provider
            settings.customSearchEngineID = nil
            return true
        case "search.customEngines":
            guard let list = value.array, list.count <= 100 else { return false }
            var engines: [CustomSearchEngine] = []
            for entry in list {
                guard let name = entry["name"]?.string?.trimmingCharacters(in: .whitespacesAndNewlines), (1...100).contains(name.count),
                      let template = entry["template"]?.string, SearchTemplate.canonical(template) == template,
                      !engines.contains(where: { $0.template == template }) else { return false }
                let id = settings.customSearchEngines.first { $0.template == template }?.id ?? UUID()
                engines.append(CustomSearchEngine(id: id, name: name, template: template))
            }
            settings.customSearchEngines = engines
            if let chosen = settings.customSearchEngineID, !engines.contains(where: { $0.id == chosen }) {
                settings.customSearchEngineID = nil
            }
            return true
        case "startup.homePage":
            guard let text = value.string, text.isEmpty || BrowserSettings.homeURL(from: text) != nil else { return false }
            settings.homePage = text
            return true
        case "startup.newTabs", "startup.newWindows":
            guard let choice = value.string.flatMap(BrowserSettings.PageChoice.init(rawValue:)) else { return false }
            if name == "startup.newTabs" { settings.newTabsOpenWith = choice } else { settings.newWindowsOpenWith = choice }
            return true
        case "privacy.historyRetentionDays":
            guard let days = value.int, (0...3650).contains(days) else { return false }
            settings.historyRetentionDays = Int(days)
            return true
        default:
            guard let flag = value.bool else { return false }
            switch name {
            case "privacy.httpsOnly": settings.httpsOnly = flag
            case "privacy.gpc": settings.globalPrivacyControl = flag
            case "privacy.blockAutoplayWithSound": settings.blockAutoplayWithSound = flag
            case "appearance.showHomeButton": settings.showHomeButton = flag
            case "appearance.showFavouritesBar": settings.showFavouritesBar = flag
            case "appearance.showFullAddress": settings.showFullAddress = flag
            default: return false
            }
            return true
        }
    }
}
