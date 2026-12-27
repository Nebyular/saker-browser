import CryptoKit
import Foundation

// History, open tabs, saved addresses and the extension list (spec sections 5.6, 5.7, 5.9 and 5.10).

// MARK: Local values

/// One open tab, as the `tabs` record carries it.
struct SyncTab: Equatable, Hashable, Sendable {
    var title: String
    var url: String
    var pinned = false
    var lastUsed = Date(timeIntervalSince1970: 0)
}

struct SyncTabWindow: Equatable, Sendable {
    var tabs: [SyncTab]
}

/// An extension the list syncs: one from addons.mozilla.org, or a Safari web extension. Never one from a local file.
struct SyncExtension: Equatable, Hashable, Sendable {
    enum Kind: String, Sendable { case firefox, safari }
    var kind: Kind
    var id: String
    var name: String
    var enabled: Bool
    /// For Safari web extensions: the containing app's App Store page, when known.
    var appStore: String?
    /// For ones from addons.mozilla.org: everything the user approved, as the manifest writes it (section 5.10).
    var permissions: [String]?

    var naturalKey: String { kind.rawValue + ":" + id }
}

/// Another device's open tabs, checked for showing (spec 5.7).
struct SyncRemoteDevice: Identifiable, Equatable, Sendable {
    var id: String
    var name: String
    var platform: String
    var updated: Date?
    var windows: [[SyncTab]]
}

/// An extension another device has that this one doesn't (spec 5.10).
struct SyncExtensionSuggestion: Identifiable, Equatable, Sendable {
    var id: String
    var kind: SyncExtension.Kind
    var extensionID: String
    var name: String
    var appStore: URL?
    /// What the user approved on the other device; nil when it isn't known, and then the add-on is only offered.
    var permissions: [String]?
}

/// History that commands from before this device's first sync would remove, for the user to decide.
struct SyncLateRemoval: Error, Equatable, Sendable {
    var stamps: Set<String>
    /// The visits here that following it would remove.
    var ids: Set<UUID>
    var visits: Int { ids.count }
}

// MARK: History state

/// What this device knows of the space's history (spec 5.6), kept compact: visits never change, so their ids and times
/// are enough.
struct SyncHistoryState: Equatable, Sendable {
    /// Visits the server holds, by id.
    var known: [UUID: Visit] = [:]

    /// When a visit was made (seconds since 1970), and the start of its payload's SHA-256, kept as two numbers because
    /// there can be hundreds of thousands. Zero when it isn't known: visits from version 1.
    struct Visit: Equatable, Sendable {
        var seconds: Int64
        private var high: UInt64 = 0, low: UInt64 = 0

        init(seconds: Int64, digest: Data? = nil) {
            self.seconds = seconds
            self.digest = digest
        }

        var digest: Data? {
            get {
                guard high != 0 || low != 0 else { return nil }
                return withUnsafeBytes(of: high.bigEndian) { Data($0) } + withUnsafeBytes(of: low.bigEndian) { Data($0) }
            }
            set {
                guard let newValue, newValue.count == 16 else { (high, low) = (0, 0); return }
                func number(_ bytes: Data) -> UInt64 { bytes.reduce(0) { $0 << 8 | UInt64($1) } }
                (high, low) = (number(newValue.prefix(8)), number(newValue.suffix(8)))
            }
        }
    }
    /// Deletions waiting to be sent.
    var deletions: Set<UUID> = []
    /// Ranges cleared by `history-clear` commands, newest last.
    var clears: [Clear] = []
    /// Visits deleted from sync, here or elsewhere, with when (seconds since 1970): a server that kept an old copy
    /// can't bring one back.
    private(set) var deleted: [UUID: Int64] = [:]

    struct Clear: Codable, Equatable, Sendable {
        var after: Int64
        var before: Int64
        var changed: String

        func contains(_ seconds: Int64) -> Bool { after <= seconds && seconds <= before }

        /// Whether this range makes `other` pointless: it holds all of it, and is no older.
        func covers(_ other: Clear) -> Bool { after <= other.after && other.before <= before && other.changed <= changed }

        /// Only history from before the command can be cleared (give or take five minutes): a range that reaches into
        /// the future would go on deleting every new visit.
        var isPossible: Bool {
            guard after <= before, let made = SyncClock.Stamp(changed) else { return false }
            return before <= made.millis / 1000 + 300
        }
    }

    static let maxClears = 512
    /// About 2.4 MB in the state file; past it, the oldest deletions are forgotten.
    static let maxDeleted = 100_000

    mutating func rememberDeleted(_ id: UUID, at seconds: Int64) {
        deleted[id] = seconds
        guard deleted.count > Self.maxDeleted else { return }
        for (id, _) in deleted.sorted(by: { $0.value < $1.value }).prefix(deleted.count - Self.maxDeleted * 9 / 10) { deleted[id] = nil }
    }

    /// Deletions the server lacks after a key rotation are sent once more.
    mutating func sendDeletionsAgain(where missing: (UUID, Int64) -> Bool) {
        for (id, seconds) in deleted where missing(id, seconds) { deletions.insert(id) }
    }

    /// A received visit is dropped when a command newer than it cleared its time.
    func isCleared(_ seconds: Int64, stamp: String) -> Bool {
        clears.contains { $0.contains(seconds) && stamp < $0.changed }
    }

    mutating func remember(_ clear: Clear) {
        guard !clears.contains(where: { $0.covers(clear) }) else { return }
        clears.removeAll { clear.covers($0) }
        clears.append(clear)
        // Full: the shortest of the earlier ranges goes, never a wide one because many small ones followed it.
        if clears.count > Self.maxClears, let shortest = clears.indices.dropLast().min(by: { clears[$0].before - clears[$0].after < clears[$1].before - clears[$1].after }) {
            clears.remove(at: shortest)
        }
    }

    /// Known visits in `clear`'s range are deleted from sync.
    mutating func prune(_ clear: Clear) {
        prune { clear.contains($0) }
    }

    /// Known visits whose time matches are deleted from sync. The ids are collected first, so the dictionary is
    /// changed in place, never copied.
    mutating func prune(where matches: (Int64) -> Bool) {
        let gone = known.compactMap { matches($0.value.seconds) ? $0.key : nil }
        for id in gone {
            known[id] = nil
            deletions.insert(id)
        }
    }
}

extension SyncHistoryState: Codable {
    private enum CodingKeys: String, CodingKey { case known, visits, deletions, clears, deleted }

    /// 16 bytes of id and 8 of time (big-endian) per visit, so a large history stays small in the state file.
    init(from decoder: any Decoder) throws {
        let values = try decoder.container(keyedBy: CodingKeys.self)
        let packed = try values.decodeIfPresent(Data.self, forKey: .known) ?? Data()
        let ids = try values.decodeIfPresent(Data.self, forKey: .deletions) ?? Data()
        // Not in files from before 0.1.3.
        let gone = try values.decodeIfPresent(Data.self, forKey: .deleted) ?? Data()
        guard packed.count % 24 == 0, ids.count % 16 == 0, gone.count % 24 == 0 else {
            throw DecodingError.dataCorruptedError(forKey: .known, in: values, debugDescription: "Bad history state")
        }
        deleted = Self.unpack(gone)
        // Files from before version 2 have `known`, without digests.
        known = Self.unpack(packed).mapValues { Visit(seconds: $0) }
        let visits = try values.decodeIfPresent(Data.self, forKey: .visits) ?? Data()
        guard visits.count % 40 == 0 else {
            throw DecodingError.dataCorruptedError(forKey: .visits, in: values, debugDescription: "Bad history state")
        }
        visits.withUnsafeBytes { raw in
            for offset in stride(from: 0, to: raw.count, by: 40) {
                let id = UUID(uuid: raw.loadUnaligned(fromByteOffset: offset, as: uuid_t.self))
                known[id] = Visit(seconds: Int64(bigEndian: raw.loadUnaligned(fromByteOffset: offset + 16, as: Int64.self)),
                                  digest: Data(raw[offset + 24..<offset + 40]))
            }
        }
        ids.withUnsafeBytes { raw in
            var offset = 0
            while offset + 16 <= raw.count {
                deletions.insert(UUID(uuid: raw.loadUnaligned(fromByteOffset: offset, as: uuid_t.self)))
                offset += 16
            }
        }
        clears = (try values.decodeIfPresent([Clear].self, forKey: .clears) ?? [])
            .filter { $0.isPossible && !SyncClock.isTooFarAhead($0.changed) }
    }

    private static func unpack(_ packed: Data) -> [UUID: Int64] {
        var times: [UUID: Int64] = [:]
        times.reserveCapacity(packed.count / 24)
        packed.withUnsafeBytes { raw in
            var offset = 0
            while offset + 24 <= raw.count {
                let id = UUID(uuid: raw.loadUnaligned(fromByteOffset: offset, as: uuid_t.self))
                times[id] = Int64(bigEndian: raw.loadUnaligned(fromByteOffset: offset + 16, as: Int64.self))
                offset += 24
            }
        }
        return times
    }

    private static func pack(_ times: [UUID: Int64]) -> Data {
        var packed = Data(capacity: times.count * 24)
        for (id, time) in times {
            withUnsafeBytes(of: id.uuid) { packed.append(contentsOf: $0) }
            withUnsafeBytes(of: time.bigEndian) { packed.append(contentsOf: $0) }
        }
        return packed
    }

    func encode(to encoder: any Encoder) throws {
        var values = encoder.container(keyedBy: CodingKeys.self)
        var ids = Data(capacity: deletions.count * 16)
        for id in deletions { withUnsafeBytes(of: id.uuid) { ids.append(contentsOf: $0) } }
        var visits = Data(capacity: known.count * 40)
        for (id, visit) in known {
            withUnsafeBytes(of: id.uuid) { visits.append(contentsOf: $0) }
            withUnsafeBytes(of: visit.seconds.bigEndian) { visits.append(contentsOf: $0) }
            visits += visit.digest ?? Data(count: 16)
        }
        try values.encode(visits, forKey: .visits)
        try values.encode(Self.pack(deleted), forKey: .deleted)
        try values.encode(ids, forKey: .deletions)
        try values.encode(clears, forKey: .clears)
    }
}

// MARK: Engine

extension SyncEngine {
    static let history = "history", tabs = "tabs", addresses = "addresses", extensions = "extensions"
    static let historyClearKey = "history-clear"
    /// Tabs are kept well under the server's record size (spec 5.7).
    static let tabsBudget = 160_000
    static let maxRemoteTabs = 1000
    /// Shown for all devices together, and the devices an account may have (spec 7.1): a device can make up others.
    static let maxRemoteTabsInAll = 10_000, maxRemoteDevices = 50

    /// Changed in place: a large history's state is never copied for a change.
    var historyState: SyncHistoryState {
        get { state.history ?? SyncHistoryState() }
        _modify {
            if state.history == nil { state.history = SyncHistoryState() }
            yield &state.history!
        }
    }

    var historyClearID: String { settingID(Self.historyClearKey) }
    var tabsID: String { tabsID(for: state.clock.device) }
    func tabsID(for device: String) -> String { SyncCrypto.recordID(idKey: keys.currentIDKey, collection: Self.tabs, naturalKey: device) }
    func extensionID(_ item: SyncExtension) -> String {
        SyncCrypto.recordID(idKey: keys.currentIDKey, collection: Self.extensions, naturalKey: item.naturalKey)
    }

    /// A lower-case UUID exactly as spec 3.4 writes them, or nil.
    static func canonicalUUID(_ text: String) -> UUID? {
        guard text.count == 36, let id = UUID(uuidString: text), id.uuidString.lowercased() == text else { return nil }
        return id
    }

    /// Characters received text may not carry: control characters (Cc), line and paragraph separators, and the
    /// bidirectional marks, embeddings, overrides and isolates that can disguise text. Other format characters stay,
    /// such as the zero-width (non-)joiners Persian, Arabic and Indic names and emoji need.
    static func isUnsafe(_ scalar: Unicode.Scalar) -> Bool {
        switch scalar.value {
        case 0x2028, 0x2029, 0x200E, 0x200F, 0x061C, 0x202A...0x202E, 0x2066...0x2069: true
        default: scalar.properties.generalCategory == .control
        }
    }

    static func hasControlCharacters(_ text: String) -> Bool {
        text.unicodeScalars.contains(where: isUnsafe)
    }

    /// Text received for showing: unsafe characters removed, at most `max` characters; nil when empty.
    static func cleanText(_ text: String?, max: Int) -> String? {
        guard let text else { return nil }
        let clean = String(String.UnicodeScalarView(text.unicodeScalars.filter { !isUnsafe($0) }).prefix(max * 2))
        let trimmed = String(clean.trimmingCharacters(in: .whitespacesAndNewlines).prefix(max))
        return trimmed.isEmpty ? nil : trimmed
    }

    /// Whole seconds since 1970, kept to the years 1 to 9999: extensions and other devices can give any date.
    static func seconds(_ date: Date, _ rule: FloatingPointRoundingRule = .down) -> Int64 {
        let seconds = date.timeIntervalSince1970
        return seconds.isNaN ? 0 : Int64(min(max(seconds, -62_135_596_800), 253_402_300_799).rounded(rule))
    }

    static func retentionCutoff(_ settings: BrowserSettings, now: Date = Date()) -> Int64? {
        settings.historyRetentionDays > 0 ? seconds(now) - Int64(settings.historyRetentionDays) * 86_400 : nil
    }

    // MARK: History

    /// The user deleted visits here: synced ones are deleted everywhere.
    mutating func historyDeleted(_ ids: Set<UUID>) {
        for id in ids where historyState.known.removeValue(forKey: id) != nil { historyState.deletions.insert(id) }
    }

    /// "Clear history" here: the `history-clear` command for the range, and deletions for the synced visits in it
    /// (spec 5.6). Both ends are whole seconds and inclusive.
    mutating func historyCleared(after: Date, before: Date, now: Int64? = nil) {
        let changed = now.map { state.clock.tick(now: $0) } ?? state.clock.tick()
        let start = max(0, Self.seconds(after)), end = Self.seconds(before, .up)
        guard start <= end else { return }
        let clear = SyncHistoryState.Clear(after: start, before: end, changed: changed)
        var payload = JSONValue.object(["v": .int(Int64(keys.version)), "changed": .string(changed),
                                        "after": .string(Self.isoDate(Date(timeIntervalSince1970: Double(start)))),
                                        "before": .string(Self.isoDate(Date(timeIntervalSince1970: Double(end))))])
        if keys.version == 2 { payload["key"] = .string(Self.historyClearKey) }
        let id = historyClearID
        state.records[SyncSpaceState.key(Self.settings, id)] = SyncRecordState(
            collection: Self.settings, id: id, changed: changed, deleted: false, payload: payload, digest: "", dirty: true, held: true,
            key: Self.historyClearKey)
        historyState.remember(clear)
        historyState.prune(clear)
    }

    /// `privacy.historyRetentionDays` (spec 5.6): visits older than the setting allows are deleted from sync.
    mutating func pruneHistory(olderThan cutoff: Int64?) {
        guard let cutoff else { return }
        historyState.prune { $0 < cutoff }
    }

    /// The space's history retention as a cutoff: only a value this device accepted from the space or set itself,
    /// never a default from before the setting arrived or a value it refused (spec 5.6), nor one nobody chose (stamp 0): a
    /// server that hides the real one from a new device could have that default delete history everywhere. Nil keeps
    /// everything.
    func spaceRetentionCutoff(now: Date = Date()) -> Int64? {
        guard let record = state.records[SyncSpaceState.key(Self.settings, settingID("privacy.historyRetentionDays"))],
              !record.deleted, !record.held, let stamp = SyncClock.Stamp(record.changed), stamp.millis > 0, let days = record.payload?["value"]?.int, (1...3650).contains(days) else { return nil }
        return Self.seconds(now) - days * 86_400
    }

    /// Commands to clear history, and a shorter history limit, that are older than this device's first sync but weren't in its
    /// summary: a server may have held them back until the user agreed (0.1.2 scan, F269). Nil if they remove nothing here.
    func lateHistoryRemoval(_ records: [Opened], from history: [HistoryRecord], answered: Set<String>, now: Date = Date()) -> SyncLateRemoval? {
        guard let joined = state.joined else { return nil }
        let clearID = historyClearID, retentionID = settingID("privacy.historyRetentionDays")
        var stamps: Set<String> = [], clears: [SyncHistoryState.Clear] = [], cutoff = Int64.min
        for record in records where record.envelope.space == space && record.envelope.collection == Self.settings && !record.envelope.deleted {
            let id = record.envelope.id
            guard id == clearID || id == retentionID, let fields = record.payload?.object, let changed = fields["changed"]?.string,
                  let made = SyncClock.Stamp(changed), made.millis <= joined, !answered.contains(changed),
                  state.records[SyncSpaceState.key(Self.settings, id)].map({
                      $0.changed < changed || SyncClock.isTooFarAhead($0.changed, now: Self.seconds(now) * 1000)
                  }) ?? true else { continue }
            if id == clearID, let clear = Self.historyClear(fields, changed: changed) {
                clears.append(clear)
                stamps.insert(changed)
            } else if id == retentionID, let days = fields["value"]?.int, (1...3650).contains(days) {
                cutoff = max(cutoff, Self.seconds(now) - days * 86_400)
                stamps.insert(changed)
            }
        }
        guard !stamps.isEmpty else { return nil }
        let ids = history.filter { visit in
            let seconds = Self.seconds(visit.visited)
            return seconds < cutoff || clears.contains { $0.contains(seconds) }
        }.map(\.id)
        return ids.isEmpty ? nil : SyncLateRemoval(stamps: stamps, ids: Set(ids))
    }

    static func historyClear(_ fields: [String: JSONValue], changed: String) -> SyncHistoryState.Clear? {
        guard let after = fields["after"]?.string.flatMap(parseDate), let before = fields["before"]?.string.flatMap(parseDate),
              after <= before else { return nil }
        let clear = SyncHistoryState.Clear(after: seconds(after), before: seconds(before, .up), changed: changed)
        return clear.isPossible ? clear : nil
    }

    /// Local visits not yet on the server, oldest first.
    func pendingVisits(_ visits: [HistoryRecord], cutoff: Int64?) -> [HistoryRecord] {
        let history = historyState
        return visits.filter { visit in
            history.known[visit.id] == nil && !history.deletions.contains(visit.id) && history.deleted[visit.id] == nil && Self.validURL(visit.url)
                && cutoff.map { Self.seconds(visit.visited) >= $0 } ?? true
        }
    }

    /// Payloads for visits about to be sent, each with its stamp.
    mutating func visitPayloads(_ visits: [HistoryRecord], now: Int64? = nil) -> [(id: UUID, visited: Int64, payload: JSONValue)] {
        visits.map { visit in
            let changed = now.map { state.clock.tick(now: $0) } ?? state.clock.tick()
            return (visit.id, Self.seconds(visit.visited),
                    .object(["v": .int(Int64(keys.version)), "changed": .string(changed), "url": .string(visit.url),
                             "title": .string(String(visit.title.prefix(4096))), "visited": .string(Self.isoDate(visit.visited))]))
        }
    }

    mutating func visitsUploaded(_ visits: [(id: UUID, visited: Int64, digest: Data)]) {
        for visit in visits { historyState.known[visit.id] = .init(seconds: visit.visited, digest: visit.digest) }
    }

    /// Visits deleted here and waiting to be sent, in a fixed order.
    var pendingHistoryDeletions: [UUID] {
        historyState.deletions.sorted { $0.uuidString < $1.uuidString }
    }

    /// Tombstones for visits deleted here (spec 5.1), each with its stamp; sealed by `seal`.
    mutating func historyTombstones(_ ids: [UUID], now: Int64? = nil) -> [(collection: String, id: String, payload: JSONValue)] {
        ids.map { id in
            (Self.history, id.uuidString.lowercased(), Self.tombstone(now.map { state.clock.tick(now: $0) } ?? state.clock.tick(), version: keys.version))
        }
    }

    mutating func historyDeletionsSent(_ envelopes: [SyncAPI.Envelope]) {
        let now = Self.seconds(Date())
        for envelope in envelopes {
            guard let id = UUID(uuidString: envelope.id) else { continue }
            historyState.deletions.remove(id)
            historyState.rememberDeleted(id, at: now)
        }
    }

    /// Merges visits, oldest first, into a list already in that order.
    static func mergeVisits(_ visits: [HistoryRecord], _ added: [HistoryRecord]) -> [HistoryRecord] {
        let added = added.sorted { $0.visited < $1.visited }
        guard let first = added.first else { return visits }
        if visits.last.map({ $0.visited <= first.visited }) ?? true { return visits + added }
        var result: [HistoryRecord] = []
        result.reserveCapacity(visits.count + added.count)
        var i = 0, j = 0
        while i < visits.count || j < added.count {
            if j >= added.count || (i < visits.count && visits[i].visited <= added[j].visited) {
                result.append(visits[i]); i += 1
            } else {
                result.append(added[j]); j += 1
            }
        }
        return result
    }

    // MARK: Tabs

    func tabsContent(_ windows: [SyncTabWindow]) -> [String: JSONValue] {
        var remaining = Self.tabsBudget, total = 0
        var out: [JSONValue] = []
        windows: for window in windows.prefix(50) {
            var tabs: [JSONValue] = []
            for tab in window.tabs where Self.validURL(tab.url) {
                let title = Self.cleanText(tab.title, max: 256) ?? ""
                let cost = tab.url.utf8.count + title.utf8.count * 2 + 120
                guard remaining >= cost, total < Self.maxRemoteTabs else {
                    if !tabs.isEmpty { out.append(.object(["tabs": .array(tabs)])) }
                    break windows
                }
                remaining -= cost
                total += 1
                tabs.append(.object(["title": .string(title), "url": .string(tab.url), "pinned": .bool(tab.pinned),
                                     "lastUsed": .string(Self.isoDate(tab.lastUsed))]))
            }
            if !tabs.isEmpty { out.append(.object(["tabs": .array(tabs)])) }
        }
        let name = Self.cleanText(deviceName, max: 64) ?? "Mac"
        return ["deviceName": .string(name), "platform": .string("macos"), "windows": .array(out)]
    }

    static func validPlatform(_ text: String) -> Bool {
        (1...32).contains(text.utf8.count) && text.utf8.allSatisfy { (97...122).contains($0) || (48...57).contains($0) || $0 == 45 }
    }

    /// Other devices' tabs records, the latest written first, at most `maxRemoteDevices`.
    func remoteTabs() -> [SyncRecordState] {
        let own = tabsID
        let records = state.records.values.filter { $0.collection == Self.tabs && !$0.deleted && $0.id != own }
        return Array(records.sorted { $0.changed == $1.changed ? $0.id < $1.id : $0.changed > $1.changed }.prefix(Self.maxRemoteDevices))
    }

    /// Other devices' open tabs, each checked as untrusted (spec 5.7): http(s) addresses only, short titles, at most
    /// 1000 tabs a device. Devices with nothing to show are left out.
    func otherDevices() -> [SyncRemoteDevice] {
        var devices: [SyncRemoteDevice] = [], all = 0
        for record in remoteTabs() {
            guard let fields = record.payload?.object else { continue }
            var windows: [[SyncTab]] = [], total = 0
            for window in (fields["windows"]?.array ?? []).prefix(100) {
                var tabs: [SyncTab] = []
                for tab in window["tabs"]?.array ?? [] {
                    guard total < Self.maxRemoteTabs, all < Self.maxRemoteTabsInAll else { break }
                    guard let url = tab["url"]?.string.flatMap(Self.receivedURL) else { continue }
                    tabs.append(SyncTab(title: Self.cleanText(tab["title"]?.string, max: 256) ?? url, url: url,
                                        pinned: tab["pinned"]?.bool ?? false,
                                        lastUsed: tab["lastUsed"]?.string.flatMap(Self.parseDate) ?? Date(timeIntervalSince1970: 0)))
                    total += 1
                    all += 1
                }
                if !tabs.isEmpty { windows.append(tabs) }
            }
            guard !windows.isEmpty else { continue }
            let platform = fields["platform"]?.string.flatMap { Self.validPlatform($0) ? $0 : nil } ?? ""
            let updated = SyncClock.Stamp(record.changed).map { Date(timeIntervalSince1970: Double($0.millis) / 1000) }
            devices.append(SyncRemoteDevice(id: record.id, name: Self.cleanText(fields["deviceName"]?.string, max: 64) ?? "Another device",
                                            platform: platform, updated: updated, windows: windows))
        }
        return devices.sorted { a, b in
            let order = a.name.localizedStandardCompare(b.name)
            return order == .orderedSame ? a.id < b.id : order == .orderedAscending
        }
    }

    /// Another device was removed from the account: its tabs go too (spec 5.7).
    mutating func deleteTabs(ofDevice device: String) {
        let id = tabsID(for: device)
        let key = SyncSpaceState.key(Self.tabs, id)
        guard id != tabsID, let record = state.records[key], !record.deleted else { return }
        state.records[key] = SyncRecordState(collection: Self.tabs, id: id, changed: state.clock.tick(), deleted: true, dirty: true, key: device)
    }

    /// This device's own tabs record, deleted, for when sync is turned off.
    mutating func ownTabsDeletion() -> SyncAPI.Envelope? {
        Self.seal([(Self.tabs, tabsID, Self.tombstone(state.clock.tick(), version: keys.version, key: state.clock.device))], space: space, keys: keys, maxRecordBytes: .max).first
    }

    // MARK: Addresses

    static var addressFields: [(String, WritableKeyPath<AddressCard, String>)] {
        [("givenName", \.givenName), ("familyName", \.familyName), ("organisation", \.organisation), ("email", \.email),
         ("phone", \.phone), ("addressLine1", \.addressLine1), ("addressLine2", \.addressLine2), ("city", \.city),
         ("region", \.region), ("postcode", \.postcode), ("country", \.country)]
    }

    static func addressContent(_ card: AddressCard) -> [String: JSONValue] {
        var content: [String: JSONValue] = [:]
        for (name, path) in addressFields { content[name] = .string(card[keyPath: path]) }
        return content
    }

    /// A received address, or nil if it breaks the rules of spec 5.9.
    static func addressCard(id: String, fields: [String: JSONValue]) -> AddressCard? {
        guard let uuid = canonicalUUID(id) else { return nil }
        var card = AddressCard(id: uuid)
        for (name, path) in addressFields {
            guard let value = fields[name] else { continue }
            guard let text = value.string, text.count <= 1024, !hasControlCharacters(text) else { return nil }
            card[keyPath: path] = text
        }
        return card.isEmpty ? nil : card
    }

    /// Address payloads are kept sealed in the state file, with a key kept in the Keychain, so saved addresses stay
    /// encrypted at rest (spec 5.9).
    private func diskAAD(_ record: SyncRecordState) -> Data {
        SyncCrypto.recordAAD(space: space, collection: record.collection, id: record.id) + Data("|local".utf8)
    }

    func diskState() -> SyncSpaceState {
        var copy = state
        for (key, record) in copy.records where record.collection == Self.addresses && record.payload != nil {
            let sealed = try? SyncCrypto.seal(record.payload!.canonicalData, key: keys.localKey, aad: diskAAD(record))
            copy.records[key]?.payload = nil
            copy.records[key]?.sealed = sealed.map { $0.nonce + $0.ciphertext }
        }
        return copy
    }

    /// Opens what `diskState` sealed (with the data key, in files from before key rotation). A payload that can't be
    /// opened is dropped (the record is sent again from the local card if it changes).
    mutating func openDiskState(oldIDKeys: [Data] = []) {
        for (key, record) in state.records {
            guard let sealed = record.sealed else { continue }
            state.records[key]?.sealed = nil
            guard sealed.count >= 28 else { continue }
            let box = SyncCrypto.Sealed(nonce: sealed.prefix(12), ciphertext: sealed.dropFirst(12))
            let aad = diskAAD(record), candidates = [keys.localKey, keys.localKey1]
                + oldIDKeys.map { SyncSpaceKeys(dataKey: Data(), idKey: $0).localKey1 } + keys.everyKey
            guard let plaintext = candidates.lazy.compactMap({ try? SyncCrypto.open(box, key: $0, aad: aad) }).first,
                  let payload = try? JSONValue.decode(plaintext) else { continue }
            state.records[key]?.payload = payload
        }
    }

    // MARK: Extensions

    static func validFirefoxID(_ id: String) -> Bool {
        guard (3...255).contains(id.utf8.count), id.allSatisfy(\.isASCII) else { return false }
        if id.hasPrefix("{"), id.hasSuffix("}") {
            return id.count == 38 && UUID(uuidString: String(id.dropFirst().dropLast())) != nil
        }
        let parts = id.split(separator: "@", omittingEmptySubsequences: false)
        guard parts.count == 2, !parts[1].isEmpty else { return false }
        let allowed: (Character) -> Bool = { $0.isLetter || $0.isNumber || $0 == "-" || $0 == "." || $0 == "_" }
        return parts[0].allSatisfy { allowed($0) || $0 == "+" } && parts[1].allSatisfy(allowed)
    }

    static func validBundleID(_ id: String) -> Bool {
        guard (3...255).contains(id.utf8.count) else { return false }
        let parts = id.split(separator: ".", omittingEmptySubsequences: false)
        return parts.count >= 2 && parts.allSatisfy { part in
            !part.isEmpty && part.utf8.allSatisfy { (48...57).contains($0) || (65...90).contains($0) || (97...122).contains($0) || $0 == 45 }
        }
    }

    /// Only an App Store page on apps.apple.com: `/[cc/]app/[name/]id<digits>`, with nothing else.
    static func appStoreURL(_ text: String?) -> URL? {
        guard let text, text.utf8.count <= 512, let components = URLComponents(string: text), components.scheme == "https",
              components.host == "apps.apple.com", components.port == nil, components.user == nil, components.password == nil,
              components.query == nil, components.fragment == nil, let url = components.url else { return nil }
        var parts = components.percentEncodedPath.split(separator: "/", omittingEmptySubsequences: false).map(String.init)
        guard parts.first == "" else { return nil }
        parts.removeFirst()
        if parts.last == "" { parts.removeLast() }
        if let first = parts.first, first != "app" {
            guard first.count == 2 || first.count == 5, first.allSatisfy({ $0.isASCII && ($0.isLowercase || $0 == "-") }) else { return nil }
            parts.removeFirst()
        }
        guard parts.first == "app" else { return nil }
        parts.removeFirst()
        if parts.count == 2 {
            guard (1...200).contains(parts[0].count), parts[0].allSatisfy({ $0.isASCII && ($0.isLetter || $0.isNumber || $0 == "-" || $0 == "%") }) else { return nil }
            parts.removeFirst()
        }
        guard parts.count == 1, let last = parts.first, last.hasPrefix("id"), (3...14).contains(last.count),
              last.dropFirst(2).allSatisfy({ $0.isASCII && $0.isNumber }) else { return nil }
        return url
    }

    /// The most permissions a record lists, and the longest (section 5.10).
    static let maxPermissions = 500, maxPermissionLength = 1024, maxPermissionsLength = 65_536

    static func validPermissions(_ list: [String]) -> Bool {
        list.count <= maxPermissions && list.allSatisfy { !$0.isEmpty && $0.count <= maxPermissionLength }
            && list.reduce(0) { $0 + $1.count } <= maxPermissionsLength
    }

    static func extensionContent(_ item: SyncExtension, permissions: Bool = false) -> [String: JSONValue] {
        var content: [String: JSONValue] = ["kind": .string(item.kind.rawValue), "id": .string(item.id),
                                            "name": .string(cleanText(item.name, max: 200) ?? item.id), "enabled": .bool(item.enabled)]
        if item.kind == .safari, let link = appStoreURL(item.appStore) { content["appStore"] = .string(link.absoluteString) }
        if permissions, item.kind == .firefox, let list = item.permissions, validPermissions(list) {
            content["permissions"] = .array(list.sorted().map(JSONValue.string))
        }
        return content
    }

    static func validExtension(_ item: SyncExtension) -> Bool {
        item.kind == .firefox ? validFirefoxID(item.id) : validBundleID(item.id)
    }

    /// A received extension record, checked (spec 5.10); nil for `windows` and anything that breaks the rules.
    func receivedExtension(_ record: SyncRecordState) -> SyncExtension? {
        guard let fields = record.payload?.object, let kind = fields["kind"]?.string.flatMap(SyncExtension.Kind.init(rawValue:)),
              let id = fields["id"]?.string, let rawName = fields["name"]?.string, rawName.count <= 200,
              let name = Self.cleanText(rawName, max: 200) else { return nil }
        let item = SyncExtension(kind: kind, id: id, name: name, enabled: fields["enabled"]?.bool ?? true,
                                 appStore: kind == .safari ? Self.appStoreURL(fields["appStore"]?.string)?.absoluteString : nil,
                                 // Installed by itself only when the record says it is turned on.
                                 permissions: kind == .firefox && fields["enabled"]?.bool != nil ? Self.receivedPermissions(fields["permissions"]) : nil)
        guard Self.validExtension(item), extensionID(item) == record.id else { return nil }
        return item
    }

    private static func receivedPermissions(_ value: JSONValue?) -> [String]? {
        guard let list = value?.array, list.count <= maxPermissions else { return nil }
        let texts = list.compactMap(\.string)
        return texts.count == list.count && validPermissions(texts) ? texts : nil
    }

    /// Extensions turned on elsewhere that this device doesn't have (or hasn't turned on), minus ones dismissed here.
    func extensionSuggestions(installed: [SyncExtension]?) -> [SyncExtensionSuggestion] {
        guard let installed else { return [] }
        let have = Set(installed.map(\.naturalKey))
        let dismissed = Set(state.dismissedExtensions ?? [])
        return state.records.values.filter { $0.collection == Self.extensions && !$0.deleted && !dismissed.contains($0.id) && !dismissed.contains($0.key ?? "") }
            .compactMap { record -> SyncExtensionSuggestion? in
                guard let item = receivedExtension(record), item.enabled, !have.contains(item.naturalKey) else { return nil }
                return SyncExtensionSuggestion(id: record.id, kind: item.kind, extensionID: item.id, name: item.name,
                                               appStore: item.appStore.flatMap(Self.appStoreURL), permissions: item.permissions)
            }
            .sorted { $0.name.localizedStandardCompare($1.name) == .orderedAscending }
    }

    mutating func dismissSuggestion(_ id: String) {
        var dismissed = state.dismissedExtensions ?? []
        // By natural key where it is known, so a key rotation doesn't bring it back.
        let id = state.records[SyncSpaceState.key(Self.extensions, id)]?.key ?? id
        if !dismissed.contains(id) { dismissed.append(id) }
        state.dismissedExtensions = dismissed
    }

    // MARK: Encryption off the main actor

    /// A received record, decrypted and parsed (a deletion's tombstone too). `payload` is nil for damaged records and
    /// for deletions that aren't authentic.
    struct Opened: Sendable {
        var envelope: SyncAPI.Envelope
        var payload: JSONValue?
        /// The start of the payload's SHA-256; nil when it didn't open.
        var digest: Data?
        /// Version 2, during a rotation: sealed with an older key, so it waits for step 2 (section 3.3).
        var waiting = false
        /// The natural key its id comes from, once `accept` has checked it.
        var key: String?

        /// Holds nothing (section 3.5): never a deletion of an item.
        var isVoid: Bool { payload?["void"]?.bool == true && payload?["deleted"]?.bool == true && envelope.deleted }
    }

    static func open(_ envelopes: [SyncAPI.Envelope], space: String, keys: SyncSpaceKeys) -> [Opened] {
        envelopes.map { envelope in
            guard envelope.space == space, let nonce = envelope.nonce, let ciphertext = envelope.ciphertext else { return Opened(envelope: envelope) }
            let box = SyncCrypto.Sealed(nonce: nonce, ciphertext: ciphertext)
            let aad = SyncCrypto.recordAAD(space: space, collection: envelope.collection, id: envelope.id)
            guard let plaintext = try? keys.open(box, aad: aad), let payload = try? JSONValue.decode(plaintext) else {
                let waiting = keys.version == 2 && keys.dataKeyNext != nil && keys.everyKey.contains { (try? SyncCrypto.open(box, key: $0, aad: aad)) != nil }
                return Opened(envelope: envelope, waiting: waiting)
            }
            return Opened(envelope: envelope, payload: payload, digest: SyncCrypto.shortDigest(plaintext))
        }
    }

    /// Encrypts records for sending; ones larger than `maxRecordBytes` are left out. A tombstone payload is sent as a
    /// deletion.
    static func seal(_ records: [(collection: String, id: String, payload: JSONValue)], space: String, keys: SyncSpaceKeys,
                     maxRecordBytes: Int) -> [SyncAPI.Envelope] {
        records.compactMap { record in
            guard let sealed = try? keys.seal(record.payload.canonicalData,
                                              aad: SyncCrypto.recordAAD(space: space, collection: record.collection, id: record.id)),
                  sealed.ciphertext.count <= maxRecordBytes else { return nil }
            return SyncAPI.Envelope(space: space, collection: record.collection, id: record.id, nonce: sealed.nonce,
                                    ciphertext: sealed.ciphertext, deleted: record.payload["deleted"]?.bool == true)
        }
    }
}
