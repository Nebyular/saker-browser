import Foundation

/// Named browser profiles, as on Windows: each keeps its own history, bookmarks, Reading List, settings, session,
/// extensions and website data. One profile runs at a time; switching saves it and restarts Saker in the other.
///
/// Saker starts with one profile, "Personal". Any profile can be removed except the default one, and the user can make
/// another the default first.
///
/// The catalog is `profiles.json` in Saker's folder. The first profile keeps its data in that folder
/// itself, so data from before profiles existed is simply the first profile's. Other profiles live in
/// `Profiles/<id>/`, and their WebKit website data and extension storage use the same id.
struct ProfileCatalog: Codable, Equatable, Sendable {
    struct Entry: Codable, Equatable, Identifiable, Sendable {
        /// `defaultID` for the first profile; a UUID string otherwise.
        var id: String
        var name: String
        /// One of the macOS accent colours (`ProfileColour`), for the profile button; nil uses the default for its place.
        /// Kept as text so an unknown value never makes the catalog unreadable.
        var color: String?
    }

    /// The macOS accent colours, in System Settings' order.
    enum ProfileColour: String, CaseIterable, Sendable {
        case blue, purple, pink, red, orange, yellow, green, graphite

        var title: String { rawValue.prefix(1).uppercased() + rawValue.dropFirst() }
    }

    /// A profile's colour: its own choice, or blue for the first profile and the next colour along for the others.
    func colour(of id: String) -> ProfileColour {
        guard let index = entries.firstIndex(where: { $0.id == id }) else { return .blue }
        if let chosen = entries[index].color.flatMap(ProfileColour.init(rawValue:)) { return chosen }
        let all = ProfileColour.allCases
        return all[index % all.count]
    }

    mutating func setColour(_ id: String, to colour: ProfileColour) throws {
        guard let index = entries.firstIndex(where: { $0.id == id }) else { throw CatalogError.unknownProfile }
        entries[index].color = colour.rawValue
    }

    enum CatalogError: Error, Equatable, LocalizedError {
        case invalidName, duplicateName, full, unknownProfile, isDefault, openElsewhere

        var errorDescription: String? {
            switch self {
            case .invalidName: "Use a profile name of 1 to 80 characters without control characters."
            case .duplicateName: "A profile already uses that name."
            case .full: "Saker supports up to 32 profiles."
            case .unknownProfile: "That profile no longer exists."
            case .isDefault: "The default profile can't be removed. Make another profile the default first."
            case .openElsewhere: "Another copy of Saker has that profile open. Quit it, then remove the profile."
            }
        }
    }

    /// The first profile's id, whatever the user has named it or chosen as the default since.
    static let defaultID = "default"
    static let limit = 32
    static let fileName = "profiles.json"

    var version = 1
    var entries: [Entry] = [Entry(id: ProfileCatalog.defaultID, name: "Personal")]
    /// The profile Saker opens.
    var current = ProfileCatalog.defaultID
    /// The default profile the user chose; nil is the first one. It can't be removed, and Saker goes to it when the open one is.
    var preferred: String?
    /// Removed profiles whose data isn't all deleted yet (see `ProfileRemoval`).
    var removed: [String]?

    var defaultEntry: Entry { entries.first { $0.id == preferred } ?? entries.first { $0.id == Self.defaultID } ?? entries[0] }

    var currentEntry: Entry { entries.first { $0.id == current } ?? entries[0] }

    // MARK: Changes

    /// Adds a profile and returns it. It is not opened.
    mutating func create(named name: String) throws -> Entry {
        let clean = try Self.validName(name)
        guard entries.count < Self.limit else { throw CatalogError.full }
        guard !entries.contains(where: { $0.name.caseInsensitiveCompare(clean) == .orderedSame }) else { throw CatalogError.duplicateName }
        // A colour no other profile uses, when one is left.
        let used = Set(entries.map { colour(of: $0.id) })
        let free = ProfileColour.allCases.first { !used.contains($0) } ?? ProfileColour.allCases[entries.count % ProfileColour.allCases.count]
        let entry = Entry(id: UUID().uuidString, name: clean, color: free.rawValue)
        entries.append(entry)
        return entry
    }

    mutating func rename(_ id: String, to name: String) throws {
        let clean = try Self.validName(name)
        guard let index = entries.firstIndex(where: { $0.id == id }) else { throw CatalogError.unknownProfile }
        guard !entries.contains(where: { $0.id != id && $0.name.caseInsensitiveCompare(clean) == .orderedSame }) else {
            throw CatalogError.duplicateName
        }
        entries[index].name = clean
    }

    mutating func select(_ id: String) throws {
        guard entries.contains(where: { $0.id == id }) else { throw CatalogError.unknownProfile }
        current = id
    }

    mutating func makeDefault(_ id: String) throws {
        guard entries.contains(where: { $0.id == id }) else { throw CatalogError.unknownProfile }
        preferred = id
    }

    /// Takes a profile off the list and notes that its data is to be deleted.
    mutating func remove(_ id: String) throws {
        guard entries.contains(where: { $0.id == id }) else { throw CatalogError.unknownProfile }
        let kept = defaultEntry.id
        guard id != kept else { throw CatalogError.isDefault }
        // Colours that follow from a profile's place stay as they are when places change.
        let colours = entries.map { colour(of: $0.id).rawValue }
        for index in entries.indices { entries[index].color = colours[index] }
        entries.removeAll { $0.id == id }
        preferred = kept
        if current == id { current = kept }
        removed = (removed ?? []) + [id]
    }

    mutating func removalFinished(_ id: String) {
        removed?.removeAll { $0 == id }
        if removed?.isEmpty == true { removed = nil }
    }

    /// Whether an id can name a profile's folder.
    static func isID(_ id: String) -> Bool { id == defaultID || UUID(uuidString: id) != nil }

    static func validName(_ name: String) throws -> String {
        let clean = name.trimmingCharacters(in: .whitespacesAndNewlines).precomposedStringWithCanonicalMapping
        guard (1...80).contains(clean.count), !clean.unicodeScalars.contains(where: { CharacterSet.controlCharacters.contains($0) }) else {
            throw CatalogError.invalidName
        }
        return clean
    }

    // MARK: Folders and identifiers

    /// Where a profile keeps its files, under Saker's folder.
    static func directory(for id: String, in root: URL) -> URL {
        id == defaultID ? root : root.appendingPathComponent("Profiles", isDirectory: true).appendingPathComponent(id, isDirectory: true)
    }

    /// The identifier for a profile's own WebKit website data and extension storage; nil for the first profile,
    /// which uses WebKit's default storage.
    static func storageIdentifier(for id: String) -> UUID? {
        id == defaultID ? nil : UUID(uuidString: id)
    }

    // MARK: Reading and saving

    /// The catalog in `root`, or a new one with only the first profile. A damaged catalog is set aside, as other
    /// damaged files are, and profile folders are never touched.
    static func load(from root: URL) -> ProfileCatalog {
        let file = root.appendingPathComponent(fileName)
        guard let data = try? Data(contentsOf: file) else { return ProfileCatalog() }
        if let catalog = try? JSONDecoder().decode(ProfileCatalog.self, from: data), catalog.isValid { return catalog }
        let aside = root.appendingPathComponent("profiles.damaged-\(Int(Date().timeIntervalSince1970)).json")
        try? FileManager.default.moveItem(at: file, to: aside)
        return ProfileCatalog()
    }

    func save(to root: URL) throws {
        try FileManager.default.createDirectory(at: root, withIntermediateDirectories: true)
        let encoder = JSONEncoder()
        encoder.outputFormatting = [.prettyPrinted, .sortedKeys]
        try encoder.encode(self).write(to: root.appendingPathComponent(Self.fileName), options: .atomic)
    }

    var isValid: Bool {
        version == 1 && (1...Self.limit).contains(entries.count)
            && Set(entries.map(\.id)).count == entries.count
            && Set(entries.map { $0.name.lowercased() }).count == entries.count
            && entries.allSatisfy { Self.isID($0.id) }
            && (removed ?? []).allSatisfy { id in Self.isID(id) && !entries.contains { $0.id == id } }
            && entries.allSatisfy { (try? Self.validName($0.name)) == $0.name }
            && entries.contains { $0.id == current }
    }
}
