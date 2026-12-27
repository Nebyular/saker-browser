import CryptoKit
import Foundation

// What version 2 of Saker Sync adds to the engine (saker-sync-server: docs/sync/saker-sync-v2.md): natural keys in payloads,
// known records, key rotation that replaces the id key too, and pinned tabs and tab groups shared between devices.

extension SyncEngine {
    static let sharedTabs = "sharedTabs", tabGroups = "tabGroups"
    static let maxSharedTabs = 500, maxTabGroups = 100

    static func isShared(_ collection: String) -> Bool { collection == sharedTabs || collection == tabGroups }

    /// Collections whose record ids come from a natural key.
    static func needsKey(_ collection: String) -> Bool {
        [readingList, settings, extensions, profile, tabs].contains(collection)
    }

    /// Every name a settings record's id may come from.
    static var settingKeys: [String] { SyncSettings.names + [historyClearKey] }

    static func keyDigest(_ key: Data) -> Data { SyncCrypto.shortDigest(Data("saker-sync key|".utf8) + key) }

    // MARK: Natural keys (section 3.4)

    /// The natural key a live payload's other fields say it has; nil when they don't say.
    static func naturalKey(_ collection: String, _ payload: JSONValue) -> String? {
        switch collection {
        case readingList: payload["url"]?.string.flatMap(SyncCrypto.normalisedURL)
        case profile: "profile"
        case tabs: payload["changed"]?.string.flatMap(SyncClock.Stamp.init)?.device
        case extensions: payload["kind"]?.string.flatMap { kind in payload["id"]?.string.map { kind + ":" + $0 } }
        default: nil
        }
    }

    /// Checks a received record's `key`, and gives the record under the id used here now. Nil for one that must be refused.
    /// A version 1 deletion doesn't say what it deleted: one left under an old id is matched with what this device has.
    func accept(_ record: Opened) -> Opened? {
        guard let payload = record.payload else { return record }
        var record = record
        let collection = record.envelope.collection, deleted = payload["deleted"]?.bool == true
        if let value = payload["key"] {
            guard let key = value.string,
                  SyncCrypto.recordID(idKey: keys.currentIDKey, collection: collection, naturalKey: key) == record.envelope.id else { return nil }
            if !deleted, collection != Self.settings, Self.needsKey(collection), Self.naturalKey(collection, payload) != key { return nil }
            record.key = key
            return record
        }
        guard Self.needsKey(collection) else { return record }
        guard deleted, payload["v"]?.int == 1 else { return nil }
        if let key = oldIDs[SyncSpaceState.key(collection, record.envelope.id)] {
            record.key = key
            record.envelope.id = SyncCrypto.recordID(idKey: keys.currentIDKey, collection: collection, naturalKey: key)
        }
        return record
    }

    /// Whether the space holds this record, for a full resync: one this device can't open or refuses doesn't count, so what
    /// it has itself is sent again. A record from a newer version of the protocol does.
    func counts(_ record: Opened, now: Int64 = SyncClock.currentMillis()) -> Bool {
        if record.isVoid || record.waiting { return false }
        guard let payload = record.payload, let version = payload["v"]?.int, version >= 1 else { return false }
        if version > 2 { return true }
        guard let changed = payload["changed"]?.string, SyncClock.Stamp(changed) != nil, !SyncClock.isTooFarAhead(changed, now: now),
              record.envelope.deleted == (payload["deleted"]?.bool == true) else { return false }
        return keys.version != 2 || accept(record) != nil
    }

    /// What this device's records were called under the space's earlier id keys: natural keys by "collection/old id".
    mutating func rememberOldIDs(_ idKeys: [Data]) {
        oldIDs = [:]
        for idKey in idKeys where idKey != keys.currentIDKey {
            for record in state.records.values {
                guard let key = record.key, Self.needsKey(record.collection) else { continue }
                oldIDs[SyncSpaceState.key(record.collection, SyncCrypto.recordID(idKey: idKey, collection: record.collection, naturalKey: key))] = key
            }
        }
    }

    // MARK: Known records (section 3.5)

    /// Remembers the latest version of a record this device has opened.
    mutating func note(_ record: Opened, now: Int64) {
        // Visits are kept in their own, smaller state.
        guard let digest = record.digest, record.envelope.collection != Self.history, let stamp = record.payload?["changed"]?.string else { return }
        let key = SyncSpaceState.key(record.envelope.collection, record.envelope.id)
        if let known = state.known?[key], known.stamp > stamp, !SyncClock.isTooFarAhead(known.stamp, now: now) { return }
        if state.known == nil { state.known = [:] }
        state.known?[key] = SyncKnownRecord(stamp: stamp, digest: digest, key: record.key)
    }

    // MARK: Moving to other keys

    /// Uses `new` from now on. Everything saved by record id moves to the ids of the new id key, stamps unchanged (section
    /// 3.5, step 4). State from version 1 gets its natural keys and known records first.
    mutating func adopt(_ new: SyncSpaceKeys, oldIDKeys: [Data]) {
        let old = keys
        keys = new
        guard new.version == 2 else { return }
        let candidates = [old.currentIDKey, old.idKey, new.idKey] + oldIDKeys
        if state.known == nil || state.idKey == nil { prepareVersion2(idKeys: candidates) }
        let digest = Self.keyDigest(new.currentIDKey)
        if state.idKey != digest {
            var moved: [String: SyncRecordState] = [:], ownTabs = state.tabsRecord
            for (key, var record) in state.records {
                defer { if record.collection == Self.tabs, key == SyncSpaceState.key(Self.tabs, state.tabsRecord ?? "") { ownTabs = record.id } }
                if let natural = record.key, Self.needsKey(record.collection) {
                    record.id = SyncCrypto.recordID(idKey: new.currentIDKey, collection: record.collection, naturalKey: natural)
                }
                let name = record.key == nil ? key : SyncSpaceState.key(record.collection, record.id)
                if let other = moved[name], other.changed >= record.changed { continue }
                moved[name] = record
            }
            state.records = moved
            var known: [String: SyncKnownRecord] = [:]
            for (key, record) in state.known ?? [:] {
                var name = key
                if let natural = record.key, let slash = key.firstIndex(of: "/") {
                    let collection = String(key[..<slash])
                    name = SyncSpaceState.key(collection, SyncCrypto.recordID(idKey: new.currentIDKey, collection: collection, naturalKey: natural))
                }
                if let other = known[name], other.stamp >= record.stamp { continue }
                known[name] = record
            }
            state.known = known
            state.tabsRecord = ownTabs
            state.idKey = digest
        }
        rememberOldIDs(candidates)
    }

    /// State kept by version 1: finds each record's natural key, notes what the server has of it, and adds the key to its
    /// payload.
    private mutating func prepareVersion2(idKeys: [Data]) {
        var known: [String: SyncKnownRecord] = [:]
        for (name, var record) in state.records {
            let payload = record.payload ?? Self.tombstone(record.changed)
            if Self.needsKey(record.collection), record.key == nil {
                var names: [String]
                switch record.collection {
                case Self.settings: names = Self.settingKeys
                case Self.profile: names = ["profile"]
                case Self.tabs: names = SyncClock.Stamp(record.changed).map { [$0.device] } ?? []
                default: names = record.payload.flatMap { Self.naturalKey(record.collection, $0) }.map { [$0] } ?? []
                }
                record.key = names.first { key in
                    idKeys.contains { SyncCrypto.recordID(idKey: $0, collection: record.collection, naturalKey: key) == record.id }
                }
            }
            // An address that couldn't be read back has no payload to compare.
            if record.deleted || record.payload != nil {
                known[name] = SyncKnownRecord(stamp: record.changed, digest: SyncCrypto.shortDigest(payload.canonicalData), key: record.key)
            }
            if !record.deleted, let key = record.key, record.payload != nil, record.payload?["key"] == nil {
                record.payload?["key"] = .string(key)
                record.payload?["v"] = .int(2)
            }
            // Digests of addresses were made with the id key.
            if record.collection == Self.addresses, !record.digest.isEmpty, let fields = record.payload?.object {
                let content = fields.filter { field in Self.addressFields.contains { $0.0 == field.key } }
                record.digest = digest(Self.addresses, content)
            }
            state.records[name] = record
        }
        if let dismissed = state.dismissedExtensions {
            state.dismissedExtensions = dismissed.map { state.records[SyncSpaceState.key(Self.extensions, $0)]?.key ?? $0 }
        }
        if state.known == nil { state.known = known }
    }

    // MARK: Sealing again (section 3.5, step 2)

    static func voidRecord(_ changed: String) -> JSONValue {
        .object(["v": .int(2), "changed": .string(changed), "deleted": .bool(true), "void": .bool(true)])
    }

    /// What step 2 needs of this device's state, to work off the main actor.
    struct Knowledge: Sendable {
        var known: [String: SyncKnownRecord]
        var visits: [UUID: SyncHistoryState.Visit]
        var deletedVisits: Set<UUID>
        var oldIDs: [String: String]
        /// This device's own copies of visits version 1 kept no digest of.
        var ownVisits: [UUID: HistoryRecord]
        /// The user said no other device is left: every record that opens counts as known.
        var trustsAll = false
        var stamp: String
    }

    mutating func knowledge(history: [HistoryRecord], trustsAll: Bool) -> Knowledge {
        let visits = historyState.known
        let own = Dictionary(history.filter { visits[$0.id].map { $0.digest == nil } ?? false }.map { ($0.id, $0) }, uniquingKeysWith: { a, _ in a })
        return Knowledge(known: state.known ?? [:], visits: visits, deletedVisits: Set(historyState.deleted.keys).union(historyState.deletions),
                         oldIDs: oldIDs, ownVisits: own, trustsAll: trustsAll, stamp: state.clock.tick())
    }

    struct Resealed: Sendable {
        /// Each group goes in one batch: a record under its new id with the void record for its old one.
        var groups: [[SyncAPI.Envelope]] = []
        /// The new version of records whose payload gained a `key`, by "collection/id".
        var changed: [String: SyncKnownRecord] = [:]
        var tooLarge = 0, unknown = 0
    }

    /// Seals again, with `dataKeyNext` and ids from `idKeyNext`, each record this device knows; every other id gets a void
    /// record. All are sent only if nobody has written them since they were read.
    static func reseal(_ envelopes: [SyncAPI.Envelope], space: String, keys: SyncSpaceKeys, knowledge: Knowledge, maxRecordBytes: Int) -> Resealed {
        var out = Resealed()
        guard let next = keys.dataKeyNext, let idNext = keys.idKeyNext else { return out }
        func sealed(_ plaintext: Data, _ collection: String, _ id: String, deleted: Bool, ifCursor: Int64) -> SyncAPI.Envelope? {
            guard let box = try? SyncCrypto.seal(plaintext, key: next, aad: SyncCrypto.recordAAD(space: space, collection: collection, id: id)) else { return nil }
            var envelope = SyncAPI.Envelope(space: space, collection: collection, id: id, nonce: box.nonce, ciphertext: box.ciphertext, deleted: deleted)
            envelope.ifCursor = ifCursor
            return envelope
        }
        for envelope in envelopes where envelope.space == space {
            guard let cursor = envelope.cursor else { continue }
            let collection = envelope.collection, id = envelope.id
            let aad = SyncCrypto.recordAAD(space: space, collection: collection, id: id)
            let box = SyncCrypto.Sealed(nonce: envelope.nonce ?? Data(), ciphertext: envelope.ciphertext ?? Data())
            if (try? SyncCrypto.open(box, key: next, aad: aad)) != nil { continue }
            guard let void = sealed(voidRecord(knowledge.stamp).canonicalData, collection, id, deleted: true, ifCursor: cursor) else { continue }
            guard let plaintext = keys.everyKey.dropFirst().lazy.compactMap({ try? SyncCrypto.open(box, key: $0, aad: aad) }).first,
                  let payload = try? JSONValue.decode(plaintext), payload.object != nil,
                  (payload["deleted"]?.bool == true) == envelope.deleted, payload["void"]?.bool != true else {
                out.groups.append([void])
                continue
            }
            let deleted = envelope.deleted
            // Its natural key: written in it, or worked out for one from version 1.
            var key = payload["key"]?.string
            var bytes = plaintext, addedKey = false
            if key == nil, needsKey(collection) {
                guard payload["v"]?.int == 1 else { out.groups.append([void]); out.unknown += 1; continue }
                let spaceIDs = [keys.idKey]
                func matches(_ name: String) -> Bool { spaceIDs.contains { SyncCrypto.recordID(idKey: $0, collection: collection, naturalKey: name) == id } }
                if collection == settings { key = settingKeys.first(where: matches) }
                else if !deleted { key = naturalKey(collection, payload).flatMap { matches($0) ? $0 : nil } }
                if deleted, key == nil { key = knowledge.oldIDs[SyncSpaceState.key(collection, id)] }
                if key == nil, !deleted { out.groups.append([void]); continue }
                if let key {
                    var changed = payload
                    changed["key"] = .string(key)
                    changed["v"] = .int(2)
                    bytes = changed.canonicalData
                    addedKey = true
                }
            }
            let newID = key.map { SyncCrypto.recordID(idKey: idNext, collection: collection, naturalKey: $0) } ?? id
            let name = SyncSpaceState.key(collection, newID), digest = SyncCrypto.shortDigest(plaintext)
            var isKnown = knowledge.trustsAll
            if collection == history {
                if let visit = canonicalUUID(id) {
                    if deleted { isKnown = isKnown || knowledge.deletedVisits.contains(visit) }
                    else if let seen = knowledge.visits[visit] {
                        if let expected = seen.digest { isKnown = isKnown || expected == digest }
                        // From version 1, only the time was kept: this device's own copy is what counts, if it has one.
                        else if payload["visited"]?.string.flatMap(parseDate).map({ seconds($0) }) == seen.seconds {
                            isKnown = true
                            if !knowledge.trustsAll, let own = knowledge.ownVisits[visit], var mine = payload.object {
                                mine["url"] = .string(own.url)
                                mine["title"] = .string(String(own.title.prefix(4096)))
                                bytes = JSONValue.object(mine).canonicalData
                            }
                        }
                    }
                }
            } else if knowledge.known[name]?.digest == digest {
                isKnown = true
            }
            guard isKnown else { out.groups.append([void]); out.unknown += 1; continue }
            guard bytes.count + 16 <= maxRecordBytes else {
                out.tooLarge += 1
                out.groups.append([void])
                continue
            }
            if newID == id {
                if let again = sealed(bytes, collection, id, deleted: deleted, ifCursor: cursor) { out.groups.append([again]) }
            } else if let moved = sealed(bytes, collection, newID, deleted: deleted, ifCursor: 0) {
                out.groups.append([moved, void])
            }
            if addedKey, let stamp = payload["changed"]?.string {
                out.changed[name] = SyncKnownRecord(stamp: stamp, digest: SyncCrypto.shortDigest(bytes), key: key)
            }
        }
        return out
    }

    // MARK: Pinned tabs and tab groups (sections 5.11 and 5.12)

    /// The list as records: positions order groups among each other, pinned tabs, and the tabs of each group.
    func sharedContent(_ shared: SharedTabsData) -> [(collection: String, id: String, content: [String: JSONValue])] {
        var out: [(collection: String, id: String, content: [String: JSONValue])] = []
        for (group, position) in zip(shared.groups, positions(shared.groups.map(\.id), in: Self.tabGroups)) {
            out.append((Self.tabGroups, group.id.uuidString.lowercased(),
                        ["name": .string(group.name), "colour": .string(group.colour), "position": .string(position)]))
        }
        func add(_ tabs: [SharedTabsData.Tab]) {
            for (tab, position) in zip(tabs, positions(tabs.map(\.id), in: Self.sharedTabs)) where Self.validURL(tab.url) {
                var content: [String: JSONValue] = ["title": .string(String(tab.title.prefix(4096))), "url": .string(tab.url),
                                                    "pinned": .bool(tab.pinned), "position": .string(position)]
                if tab.pinned, let colour = tab.colour { content["colour"] = .string(colour) }
                if !tab.pinned, let group = tab.group { content["group"] = .string(group.uuidString.lowercased()) }
                out.append((Self.sharedTabs, tab.id.uuidString.lowercased(), content))
            }
        }
        add(shared.tabs.filter(\.pinned))
        for group in shared.groups { add(shared.tabs.filter { !$0.pinned && $0.group == group.id }) }
        return out
    }

    private func liveRecords(_ collection: String) -> [(id: UUID, position: String, fields: [String: JSONValue])] {
        state.records.values.compactMap { record in
            guard record.collection == collection, !record.deleted, let id = Self.canonicalUUID(record.id), let fields = record.payload?.object else { return nil }
            return (id, fields["position"]?.string ?? "", fields)
        }.sorted { a, b in
            a.position != b.position ? a.position.utf8.lexicographicallyPrecedes(b.position.utf8) : a.id.uuidString < b.id.uuidString
        }
    }

    /// The space's pinned tabs and groups as this device shows them: checked, in order, within the limits. A tab whose group
    /// isn't there isn't shown, nor is a group without tabs.
    func sharedFromState() -> SharedTabsData {
        var groups: [UUID: SharedTabsData.Group] = [:], order: [UUID] = []
        for record in liveRecords(Self.tabGroups).prefix(Self.maxTabGroups) {
            groups[record.id] = .init(id: record.id, name: Self.cleanText(record.fields["name"]?.string, max: 64) ?? "",
                                      colour: TabColour.valid(record.fields["colour"]?.string) ?? TabColour.presets[0].hex)
            order.append(record.id)
        }
        var pinned: [SharedTabsData.Tab] = [], grouped: [UUID: [SharedTabsData.Tab]] = [:], count = 0
        for record in liveRecords(Self.sharedTabs) where count < Self.maxSharedTabs {
            guard let url = record.fields["url"]?.string.flatMap(Self.receivedURL) else { continue }
            let title = Self.receivedTitle(record.fields["title"]?.string ?? url)
            if record.fields["pinned"]?.bool == true {
                pinned.append(.init(id: record.id, title: title, url: url, pinned: true, colour: TabColour.valid(record.fields["colour"]?.string)))
            } else if let group = record.fields["group"]?.string.flatMap(Self.canonicalUUID), groups[group] != nil {
                grouped[group, default: []].append(.init(id: record.id, title: title, url: url, pinned: false, group: group))
            } else { continue }
            count += 1
        }
        let shown = order.filter { grouped[$0] != nil }
        return SharedTabsData(groups: shown.compactMap { groups[$0] }, tabs: pinned + shown.flatMap { grouped[$0] ?? [] })
    }

    /// A tab here whose group was deleted on another device goes on as an ordinary one, and leaves the space (section 5.12).
    /// Returns the records that changed.
    mutating func dropTabsOfDeletedGroups(_ local: SharedTabsData, now: Int64) -> [String] {
        local.tabs.compactMap { tab in
            let key = SyncSpaceState.key(Self.sharedTabs, tab.id.uuidString.lowercased())
            guard let record = state.records[key], !record.deleted, record.payload?["pinned"]?.bool != true, let group = record.payload?["group"]?.string,
                  state.records[SyncSpaceState.key(Self.tabGroups, group)]?.deleted == true else { return nil }
            state.records[key] = SyncRecordState(collection: record.collection, id: record.id, changed: state.clock.tick(now: now), deleted: true,
                                                 payload: nil, digest: "", dirty: true, key: record.key, kept: true)
            return key
        }
    }

    /// The space's list, with what this device hasn't sent yet. A pinned tab with the same address, and a group with the same
    /// name and colour, become the space's (section 5.12, first sync).
    func mergedShared(with local: SharedTabsData) -> SharedTabsData {
        var merged = sharedFromState()
        func isNew(_ collection: String, _ id: UUID) -> Bool { state.records[SyncSpaceState.key(collection, id.uuidString.lowercased())] == nil }
        var became: [UUID: UUID] = [:]
        for group in local.groups where isNew(Self.tabGroups, group.id) {
            if let same = merged.groups.first(where: { $0.name == group.name && $0.colour == group.colour }) { became[group.id] = same.id }
            else { merged.groups.append(group) }
        }
        var taken: Set<UUID> = []
        for var tab in local.tabs where isNew(Self.sharedTabs, tab.id) {
            if let group = tab.group {
                tab.group = became[group] ?? group
                guard merged.groups.contains(where: { $0.id == tab.group }) else { continue }
            }
            if let same = merged.tabs.first(where: { $0.url == tab.url && $0.pinned == tab.pinned && $0.group == tab.group && !taken.contains($0.id)
                                                     && !isNew(Self.sharedTabs, $0.id) && !local.tabs.map(\.id).contains($0.id) }) {
                taken.insert(same.id)
                continue
            }
            merged.tabs.append(tab)
        }
        merged.groups.removeAll { group in !merged.tabs.contains { $0.group == group.id } }
        merged.tabs = merged.tabs.filter(\.pinned) + merged.groups.flatMap { group in merged.tabs.filter { !$0.pinned && $0.group == group.id } }
        return merged
    }
}
