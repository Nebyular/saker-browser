import CryptoKit
import Foundation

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
}

struct SyncSpaceKeys: Equatable, Sendable {
    var dataKey: Data
    var idKey: Data
    /// During a key rotation (spec 3.5): records are sealed with it, and opened with it or `dataKey`.
    var dataKeyNext: Data?
    /// Keys of rotations given up for a fresh one: only for opening records not yet sealed again.
    var dataKeysOld: [Data] = []

    init(dataKey: Data, idKey: Data, dataKeyNext: Data? = nil, dataKeysOld: [Data] = []) {
        self.dataKey = dataKey
        self.idKey = idKey
        self.dataKeyNext = dataKeyNext
        self.dataKeysOld = dataKeysOld
    }

    /// Every key a record of the space may be sealed with, the one new records use first.
    var openingKeys: [Data] { (dataKeyNext.map { [$0] } ?? []) + [dataKey] + dataKeysOld.reversed() }

    /// The key new records are sealed with (spec 3.3).
    var sealKey: Data { dataKeyNext ?? dataKey }

    func seal(_ plaintext: Data, aad: Data) throws -> SyncCrypto.Sealed {
        try SyncCrypto.seal(plaintext, key: sealKey, aad: aad)
    }

    /// Opens with `dataKeyNext`, then `dataKey`, then any key of a given-up rotation.
    func open(_ sealed: SyncCrypto.Sealed, aad: Data) throws -> Data {
        for key in openingKeys {
            if let plaintext = try? SyncCrypto.open(sealed, key: key, aad: aad) { return plaintext }
        }
        throw SyncCrypto.CryptoError.damaged
    }

    /// Seals what this device keeps at rest (spec 5.9). From `idKey`, which a rotation doesn't change.
    var localKey: Data { SyncCrypto.hkdf(idKey, info: "saker-sync v1 local state") }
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

    init(device: String) { clock = SyncClock(device: device) }

    static func key(_ collection: String, _ id: String) -> String { collection + "/" + id }
}

/// Merging (spec section 6): the larger stamp wins, per record. Pure: no network, files or Keychain.
struct SyncEngine {
    static let favourites = "favourites", readingList = "readingList", settings = "settings", profile = "profile"
    static let collections: Set<String> = [favourites, readingList, settings, profile, history, tabs, addresses, extensions]

    var space: String
    var keys: SyncSpaceKeys
    var state: SyncSpaceState
    /// The name other devices show for this one's tabs.
    var deviceName = ""
    /// The ids of the local visits, kept between applies so a large history isn't indexed again for every page.
    /// Extra ids (visits pruned locally since) do no harm; `historyAdded` drops it when visits are added here.
    var visitIDs: Set<UUID>?
    private var visitCount = -1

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
    }

    // MARK: Local items as records

    /// Every local item as the record it would be, with favourites' positions kept where their order allows.
    func items(of local: SyncLocalData) -> [String: Item] {
        var result: [String: Item] = [:]
        func add(_ collection: String, _ id: String, _ content: [String: JSONValue]) {
            let key = SyncSpaceState.key(collection, id)
            guard result[key] == nil else { return }
            result[key] = Item(collection: collection, id: id, content: content, digest: digest(collection, content))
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
                                       "added": .string(Self.isoDate(entry.added)), "read": .bool(entry.isRead)])
        }
        for name in SyncSettings.names {
            add(Self.settings, settingID(name), ["value": SyncSettings.value(of: name, in: local.settings)])
        }
        add(Self.profile, profileID, ["name": .string(local.profileName), "colour": .string(local.profileColour)])
        if let tabs = local.tabs { add(Self.tabs, tabsID, tabsContent(tabs)) }
        for card in local.addresses ?? [] where !card.isEmpty && Self.addressCard(id: card.id.uuidString.lowercased(), fields: Self.addressContent(card)) != nil {
            add(Self.addresses, card.id.uuidString.lowercased(), Self.addressContent(card))
        }
        for item in local.extensions ?? [] where Self.validExtension(item) {
            add(Self.extensions, extensionID(item), Self.extensionContent(item))
        }
        return result
    }

    /// Addresses' digests are keyed, so the state file reveals nothing of them (spec 5.9).
    func digest(_ collection: String, _ content: [String: JSONValue]) -> String {
        guard collection == Self.addresses else { return Self.digest(content) }
        let mac = HMAC<SHA256>.authenticationCode(for: JSONValue.object(content).canonicalData, using: SymmetricKey(data: keys.idKey))
        return Data(mac).prefix(16).map { String(format: "%02x", $0) }.joined()
    }

    func readingListID(_ url: String) -> String? {
        SyncCrypto.normalisedURL(url).map { SyncCrypto.recordID(idKey: keys.idKey, collection: Self.readingList, naturalKey: $0) }
    }

    func settingID(_ name: String) -> String { SyncCrypto.recordID(idKey: keys.idKey, collection: Self.settings, naturalKey: name) }
    var profileID: String { SyncCrypto.recordID(idKey: keys.idKey, collection: Self.profile, naturalKey: "profile") }

    static func digest(_ content: [String: JSONValue]) -> String {
        SHA256.hash(data: JSONValue.object(content).canonicalData).prefix(16).map { String(format: "%02x", $0) }.joined()
    }

    static func validURL(_ text: String) -> Bool {
        text.utf8.count <= 8192 && BrowsingDataRules.isRecordable(URL(string: text))
    }

    static func isoDate(_ date: Date) -> String {
        Date(timeIntervalSince1970: date.timeIntervalSince1970.rounded(.down)).formatted(.iso8601)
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
            let known: [(String, String)?] = items.map { item in
                let id = item.id.uuidString.lowercased()
                guard let record = state.records[SyncSpaceState.key(Self.favourites, id)], !record.deleted,
                      let position = record.payload?["position"]?.string, FractionalIndex.isValid(position) else { return nil }
                return (position, id)
            }
            let keep = Self.longestIncreasing(known)
            var assigned: [String] = []
            var ok = true
            var index = 0
            while index < items.count {
                if keep.contains(index), let kept = known[index] {
                    assigned.append(kept.0)
                    index += 1
                    continue
                }
                // A run of items without a kept position, up to the next kept one.
                var end = index
                while end < items.count, !keep.contains(end) { end += 1 }
                var previous = assigned.last
                let next = end < items.count ? known[end]?.0 : nil
                for _ in index..<end {
                    guard let key = FractionalIndex.between(previous, next) else { ok = false; break }
                    assigned.append(key)
                    previous = key
                }
                if !ok { break }
                index = end
            }
            if !ok || assigned.count != items.count { assigned = FractionalIndex.evenlySpaced(items.count) }
            for (item, position) in zip(items, assigned) { result[item.id] = position }
        }
        return result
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
        for (key, item) in current {
            let known = state.records[key]
            if let known, known.digest == item.digest { continue }
            var payload = (known?.deleted == false ? known?.payload?.object : nil) ?? [:]
            for (field, value) in item.content { payload[field] = value }
            let version = max(1, payload["v"]?.int ?? 1)
            payload["v"] = .int(version)
            let changed = stamp()
            payload["changed"] = .string(changed)
            state.records[key] = SyncRecordState(collection: item.collection, id: item.id, changed: changed, deleted: false,
                                                 payload: .object(payload), digest: item.digest, dirty: true)
            changes += 1
        }
        func deletesWhenAbsent(_ collection: String) -> Bool {
            switch collection {
            case Self.favourites, Self.readingList: true
            case Self.addresses: local.addresses != nil
            case Self.extensions: local.extensions != nil
            default: false
            }
        }
        // A saved address this device can't send (too long, say) is still here: it is held, never deleted.
        let localAddresses = Set((local.addresses ?? []).map { $0.id.uuidString.lowercased() })
        for (key, record) in state.records where !record.deleted && !record.held && current[key] == nil
            && deletesWhenAbsent(record.collection)
            && !(record.collection == Self.addresses && localAddresses.contains(record.id)) {
            state.records[key] = SyncRecordState(collection: record.collection, id: record.id, changed: stamp(), deleted: true,
                                                 payload: nil, digest: "", dirty: true)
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
                                                                                  deleted: true, dirty: true)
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
    mutating func apply(_ records: [Opened], to local: inout SyncLocalData) -> ApplyResult {
        var result = ApplyResult()
        var accepted: Set<String> = []
        var settingValues: [String: JSONValue] = [:]
        var favouriteIndex = Dictionary(local.favourites.enumerated().map { ($0.element.id.uuidString.lowercased(), $0.offset) },
                                        uniquingKeysWith: { first, _ in first })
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

        for record in records where record.envelope.space == space && Self.collections.contains(record.envelope.collection) {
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
                if let deletionStamp {
                    // Visits are never changed (spec 5.6), so an authentic deletion always applies.
                    state.clock.receive(deletionStamp)
                    historyState.deletions.remove(id)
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
                guard historyState.known[id] == nil, localVisits?.contains(id) != true, !historyState.deletions.contains(id) else { continue }
                // Refused, not shown: anything but an http(s) address, or a visit without a time.
                guard let url = fields["url"]?.string, Self.validURL(url),
                      let visited = fields["visited"]?.string.flatMap(Self.parseDate) else { continue }
                let seconds = Self.seconds(visited)
                if historyState.isCleared(seconds, stamp: changed) {
                    historyState.deletions.insert(id)
                    continue
                }
                historyState.known[id] = seconds
                localVisits?.insert(id)
                removedVisits.remove(id)
                addedVisits.append(HistoryRecord(id: id, url: url, title: String((fields["title"]?.string ?? "").prefix(4096)), visited: visited))
                result.applied += 1
                result.received[Self.history, default: 0] += 1
                continue
            }
            let key = SyncSpaceState.key(envelope.collection, envelope.id)
            let known = state.records[key]
            if let changed = deletionStamp {
                // A deletion is a record with a stamp: the larger stamp wins (spec 6.2). It never removes a local item
                // that was never synced: that has no record yet, and is sent as new.
                state.clock.receive(changed)
                if let known {
                    if known.changed == changed { state.records[key]?.dirty = false; continue }
                    if known.changed > changed {
                        // This device's version is newer: the server has an older one, so ours is sent again.
                        state.records[key]?.dirty = true
                        continue
                    }
                }
                guard let known, !known.deleted else {
                    // Nothing here to delete: remember the deletion, so an older version that arrives later loses.
                    state.records[key] = SyncRecordState(collection: envelope.collection, id: envelope.id, changed: changed,
                                                         deleted: true, digest: known?.digest ?? "", held: known?.held ?? false)
                    continue
                }
                // Settings and the profile stay as they are; an extension installed here stays installed and isn't
                // sent back (spec 5.10); addresses stay while the address book can't be read.
                let keepsLocal = envelope.collection == Self.settings || envelope.collection == Self.profile
                    || envelope.collection == Self.extensions || (envelope.collection == Self.addresses && local.addresses == nil)
                state.records[key] = SyncRecordState(collection: envelope.collection, id: envelope.id, changed: changed,
                                                     deleted: true, payload: nil, digest: keepsLocal ? known.digest : "",
                                                     held: keepsLocal)
                switch envelope.collection {
                case Self.favourites:
                    local.favourites.removeAll { $0.id.uuidString.lowercased() == envelope.id }
                    // Positions moved: index again.
                    favouriteIndex = Dictionary(local.favourites.enumerated().map { ($0.element.id.uuidString.lowercased(), $0.offset) },
                                                uniquingKeysWith: { first, _ in first })
                case Self.readingList: local.readingList.removeAll { readingListID($0.url) == envelope.id }
                case Self.addresses: local.addresses?.removeAll { $0.id.uuidString.lowercased() == envelope.id }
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
                if known.changed > changed {
                    // The server has an older version than this device: send ours again.
                    state.records[key]?.dirty = true
                    continue
                }
            }
            state.records[key] = SyncRecordState(collection: envelope.collection, id: envelope.id, changed: changed,
                                                 deleted: false, payload: payload)
            accepted.insert(key)
            result.applied += 1
            result.received[envelope.collection, default: 0] += 1

            switch envelope.collection {
            case Self.favourites:
                guard UUID(uuidString: envelope.id) != nil, envelope.id == envelope.id.lowercased(),
                      let url = fields["url"]?.string, Self.validURL(url) else { continue }
                let title = String((fields["title"]?.string ?? url).prefix(4096))
                let folder = String((fields["folder"]?.string ?? "").prefix(256))
                if let index = favouriteIndex[envelope.id], local.favourites.indices.contains(index) {
                    local.favourites[index].title = title
                    local.favourites[index].url = url
                    local.favourites[index].folder = folder
                } else if let index = local.favourites.indices.first(where: { i in
                    let candidate = local.favourites[i], id = candidate.id.uuidString.lowercased()
                    return candidate.url == url && candidate.folder == folder && !matched.contains(id)
                        && state.records[SyncSpaceState.key(Self.favourites, id)] == nil
                }) {
                    // The same favourite saved on both devices before they synced (6.3): one record, not two.
                    favouriteIndex[local.favourites[index].id.uuidString.lowercased()] = nil
                    local.favourites[index].id = UUID(uuidString: envelope.id)!
                    local.favourites[index].title = title
                    favouriteIndex[envelope.id] = index
                } else {
                    local.favourites.append(BookmarkRecord(id: UUID(uuidString: envelope.id)!, title: title, url: url, folder: folder))
                    favouriteIndex[envelope.id] = local.favourites.count - 1
                }
                matched.insert(envelope.id)
            case Self.readingList:
                guard let url = fields["url"]?.string, Self.validURL(url), readingListID(url) == envelope.id else { continue }
                let title = String((fields["title"]?.string ?? url).prefix(4096))
                let read = fields["read"]?.bool ?? false
                let added = fields["added"]?.string.flatMap(Self.parseDate)
                if let index = local.readingList.firstIndex(where: { readingListID($0.url) == envelope.id }) {
                    local.readingList[index].title = title
                    local.readingList[index].url = url
                    if read, !local.readingList[index].isRead { local.readingList[index].lastRead = Date() }
                    local.readingList[index].isRead = read
                    if let added { local.readingList[index].added = added }
                } else {
                    local.readingList.append(ReadingListRecord(title: title, url: url, isRead: read, added: added ?? Date(),
                                                               lastRead: read ? Date() : nil, source: "Saker Sync"))
                }
            case Self.settings:
                if envelope.id == clearID {
                    if let clear = Self.historyClear(fields, changed: changed) { newClears.append(clear) }
                } else if let name = settingNames[envelope.id], let value = fields["value"] { settingValues[name] = value }
            case Self.addresses:
                guard local.addresses != nil, let card = Self.addressCard(id: envelope.id, fields: fields) else { continue }
                if let index = local.addresses?.firstIndex(where: { $0.id == card.id }) {
                    local.addresses?[index] = card
                } else {
                    local.addresses?.append(card)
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

        // What each accepted record now looks like here. One this device refused stays held, never deleted.
        let current = items(of: local)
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
        result.accepted = accepted
        return result
    }

    /// After the local store applied `applied`: a received value it didn't take (a profile name another local profile
    /// already uses, say) counts as what this device has, so it isn't sent back over the other devices' newer one
    /// (spec 5.8, 6.2). It is sent only when the user changes it here.
    mutating func settle(_ keys: Set<String>, applied: SyncLocalData, actual: SyncLocalData) {
        guard applied != actual else { return }
        let wanted = items(of: applied), current = items(of: actual)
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
    /// out; items go only with an authentic deletion. Deletions the server no longer has are forgotten (unless
    /// waiting to be sent, or keeping an extension here that was removed elsewhere), and so are other devices' tabs.
    ///
    /// History works the same way: visits the server no longer has are forgotten as synced and sent again. Visits go
    /// only with a received deletion or `history-clear` command (spec 5.6).
    mutating func reconcile(seen: Set<String>) {
        let ownTabs = tabsID
        for (key, record) in state.records where !seen.contains(key) && Self.collections.contains(record.collection) {
            if record.dirty { continue }
            if record.deleted {
                if !record.held { state.records[key] = nil }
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
    }

    // MARK: Uploads

    struct Upload {
        var key: String
        var changed: String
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
                payload = Self.tombstone(record.changed)
            } else {
                guard let live = record.payload else { return nil }
                payload = live
            }
            guard let sealed = try? keys.seal(payload.canonicalData, aad: SyncCrypto.recordAAD(space: space, collection: record.collection, id: record.id)),
                  sealed.ciphertext.count <= maxRecordBytes else { return nil }
            return Upload(key: key, changed: record.changed,
                          envelope: .init(space: space, collection: record.collection, id: record.id, nonce: sealed.nonce,
                                          ciphertext: sealed.ciphertext, deleted: record.deleted))
        }.sorted { $0.key < $1.key }
    }

    /// A deletion's payload (spec 5.1), sealed like any record so only a device with the keys can delete.
    static func tombstone(_ changed: String) -> JSONValue {
        .object(["v": .int(1), "changed": .string(changed), "deleted": .bool(true)])
    }

    /// A payload's `changed` stamp, if it has a valid one and a version.
    static func stamp(of payload: JSONValue?) -> String? {
        guard let changed = payload?["changed"]?.string, SyncClock.Stamp(changed) != nil, let version = payload?["v"]?.int,
              version >= 1 else { return nil }
        return changed
    }

    mutating func markUploaded(_ uploads: [Upload]) {
        for upload in uploads where state.records[upload.key]?.changed == upload.changed {
            state.records[upload.key]?.dirty = false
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
