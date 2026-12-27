import AppKit
import SwiftUI

/// Opens an address from the History or Bookmarks window in a new tab of the browser window used last,
/// or in a new browser window if none is open.
@MainActor
func openInBrowser(_ url: URL, openWindow: OpenWindowAction) {
    if let model = BrowserWindowModel.lastActive, BrowserWindowModel.open.contains(model) {
        model.open(url, select: true)
        model.window?.makeKeyAndOrderFront(nil)
    } else {
        BrowserWindowModel.pendingAddresses.append(url)
        openWindow(id: "browser")
    }
}

// MARK: History

struct HistoryView: View {
    @State private var query = ""
    @State private var selection = Set<HistoryRecord.ID>()
    @State private var confirmClear = false
    /// Shows Saker Sync's tabs on other devices instead of this profile's history.
    @AppStorage(HistoryView.otherDevicesKey) private var showsOtherDevices = false
    @Environment(\.openWindow) private var openWindow
    private let store = ProfileStore.shared

    static let otherDevicesKey = "historyShowsOtherDevices"
    private var syncsTabs: Bool { !SyncManager.isTesting && SyncManager.shared.status != .off }

    private var results: [HistoryRecord] { Array(store.queryHistory(query).prefix(2000)) }

    var body: some View {
        Group {
            if showsOtherDevices && syncsTabs {
                OtherDevicesTabsList(query: query)
            } else {
                historyList
            }
        }
        .toolbar {
            if syncsTabs {
                ToolbarItem(placement: .navigation) {
                    Picker("Show", selection: $showsOtherDevices) {
                        Text("This Mac").tag(false)
                        Text("Other Devices").tag(true)
                    }
                    .pickerStyle(.segmented)
                    .help("This profile’s history, or the tabs open on your other devices")
                }
            }
        }
        .searchable(text: $query, placement: .toolbar, prompt: showsOtherDevices && syncsTabs ? "Search tabs by title or address" : "Search history by title or address")
        .navigationTitle(showsOtherDevices && syncsTabs ? "Tabs on Other Devices" : "History")
    }

    private var historyList: some View {
        VStack(spacing: 0) {
            Table(results, selection: $selection) {
                TableColumn("Title") { record in
                    HStack(spacing: 6) {
                        SiteIcon(url: URL(string: record.url))
                        Text(record.title.isEmpty ? record.url : record.title).lineLimit(1)
                    }
                }
                TableColumn("Address") { Text($0.url).lineLimit(1).foregroundStyle(.secondary) }
                TableColumn("Visited") { Text($0.visited, format: .dateTime.day().month().hour().minute()) }
                    .width(min: 110, ideal: 130)
            }
            .contextMenu(forSelectionType: HistoryRecord.ID.self) { ids in
                Button("Open") { open(ids) }
                Button("Delete") { delete(ids) }
            } primaryAction: { open($0) }
            .onDeleteCommand { delete(selection) }
            .overlay {
                if results.isEmpty {
                    Text(query.isEmpty ? "No history." : "No matching history.").foregroundStyle(.secondary)
                }
            }
            Divider()
            HStack {
                Button("Clear History…") { confirmClear = true }
                    .disabled(store.history.isEmpty)
                Spacer()
                Button("Delete") { delete(selection) }
                    .disabled(selection.isEmpty)
                Button("Open") { open(selection) }
                    .keyboardShortcut(.defaultAction)
                    .disabled(selection.isEmpty)
            }
            .padding(10)
        }
        .confirmationDialog("Clear browsing history?", isPresented: $confirmClear) {
            Button("Clear History", role: .destructive) { store.clearHistory(); selection.removeAll() }
        } message: {
            Text(syncsTabs
                 ? "Remove saved page visits here and on your other devices that sync this profile. Favourites, website cookies and downloaded files are kept."
                 : "Remove saved page visits. Favourites, website cookies and downloaded files are kept.")
        }
    }

    private func delete(_ ids: Set<HistoryRecord.ID>) {
        store.deleteVisits(ids)
        selection.subtract(ids)
    }

    private func open(_ ids: Set<HistoryRecord.ID>) {
        for record in store.history where ids.contains(record.id) {
            if let url = URL(string: record.url) { openInBrowser(url, openWindow: openWindow) }
        }
    }
}

// MARK: Tabs on other devices

/// Saker Sync's open tabs from the profile's other devices (spec 5.7), to open here with a click.
struct OtherDevicesTabsList: View {
    var query: String
    private var sync = SyncManager.shared

    init(query: String) { self.query = query }

    var body: some View {
        let devices = sync.otherDevices
        List {
            ForEach(devices) { device in
                Section {
                    ForEach(Array(device.windows.enumerated()), id: \.offset) { index, tabs in
                        let shown = tabs.filter { BrowsingDataRules.matches(query, title: $0.title, url: $0.url) }
                        if !shown.isEmpty {
                            if device.windows.count > 1 { Text("Window \(index + 1)").font(.caption).foregroundStyle(.secondary) }
                            ForEach(Array(shown.enumerated()), id: \.offset) { _, tab in
                                Button { sync.open(tab) } label: {
                                    VStack(alignment: .leading) {
                                        Text(tab.title).lineLimit(1)
                                        Text(tab.url).lineLimit(1).font(.caption).foregroundStyle(.secondary)
                                    }
                                    .frame(maxWidth: .infinity, alignment: .leading)
                                    .contentShape(Rectangle())
                                }
                                .buttonStyle(.plain)
                                .help("Open in a new tab")
                            }
                        }
                    }
                } header: {
                    HStack {
                        Text(device.name)
                        Spacer()
                        if let updated = device.updated {
                            Text("Updated \(updated, format: .relative(presentation: .named))").foregroundStyle(.secondary)
                        }
                    }
                }
            }
        }
        .overlay {
            if devices.isEmpty {
                Text("No tabs from your other devices yet. They appear here when those devices sync.")
                    .foregroundStyle(.secondary).multilineTextAlignment(.center).padding()
            }
        }
    }
}

/// History › Tabs on Other Devices: each device's tabs (the first 25), to open with a click.
struct OtherDevicesMenuItems: View {
    private var sync = SyncManager.shared
    @Environment(\.openWindow) private var openWindow

    var body: some View {
        if sync.otherDevices.isEmpty {
            Text("No Tabs from Other Devices")
        }
        ForEach(sync.otherDevices) { device in
            Section(device.name) {
                ForEach(Array(device.windows.joined().prefix(25).enumerated()), id: \.offset) { _, tab in
                    Button(String(tab.title.prefix(70))) { sync.open(tab) }
                }
            }
        }
        Divider()
        Button("Show All Tabs on Other Devices") {
            UserDefaults.standard.set(true, forKey: HistoryView.otherDevicesKey)
            openWindow(id: "history")
        }
    }
}

// MARK: Bookmarks

struct BookmarksView: View {
    @State private var query = ""
    @State private var selection = Set<BookmarkRecord.ID>()
    @State private var editing: BookmarkDraft?
    @State private var status = ""
    @Environment(\.openWindow) private var openWindow
    private let store = ProfileStore.shared

    private var results: [BookmarkRecord] { store.queryBookmarks(query) }

    private func importBookmarks() {
        if let message = importBrowsingDataFromFile() { status = message }
    }

    private func exportBookmarks() {
        let panel = NSSavePanel()
        panel.allowedContentTypes = [.html]
        panel.nameFieldStringValue = "Saker Favourites.html"
        guard panel.runModal() == .OK, let file = panel.url else { return }
        do {
            try Data(BookmarkHTML.export(store.bookmarks).utf8).write(to: file, options: .atomic)
            status = "Exported \(store.bookmarks.count) favourites."
        } catch {
            status = "The favourites could not be saved there."
        }
    }

    var body: some View {
        VStack(spacing: 0) {
            Table(results, selection: $selection) {
                TableColumn("Folder") { Text($0.folder).lineLimit(1).foregroundStyle(.secondary) }
                    .width(min: 80, ideal: 120)
                TableColumn("Title") { record in
                    HStack(spacing: 6) {
                        SiteIcon(url: URL(string: record.url))
                        Text(record.title).lineLimit(1)
                    }
                }
                TableColumn("Address") { Text($0.url).lineLimit(1).foregroundStyle(.secondary) }
            }
            .contextMenu(forSelectionType: BookmarkRecord.ID.self) { ids in
                Button("Open") { open(ids) }
                Button("Edit…") { edit(ids) }.disabled(ids.count != 1)
                Button("Delete") { delete(ids) }
            } primaryAction: { open($0) }
            .onDeleteCommand { delete(selection) }
            .overlay {
                if results.isEmpty {
                    Text(query.isEmpty ? "No favourites. Press ⌘D on a page to add one." : "No matching favourites.")
                        .foregroundStyle(.secondary)
                }
            }
            Divider()
            HStack {
                Button("Import…") { importBookmarks() }
                Button("Export…") { exportBookmarks() }
                    .disabled(store.bookmarks.isEmpty)
                Text(status).font(.callout).foregroundStyle(.secondary).lineLimit(2)
                Spacer()
                Button("Delete") { delete(selection) }
                    .disabled(selection.isEmpty)
                Button("Edit…") { edit(selection) }
                    .disabled(selection.count != 1)
                Button("Open") { open(selection) }
                    .keyboardShortcut(.defaultAction)
                    .disabled(selection.isEmpty)
            }
            .padding(10)
        }
        .searchable(text: $query, placement: .toolbar, prompt: "Search favourites")
        .navigationTitle("Favourites")
        .sheet(item: $editing) { draft in
            BookmarkEditor(draft: draft) { editing = nil }
        }
    }

    private func open(_ ids: Set<BookmarkRecord.ID>) {
        for record in store.bookmarks where ids.contains(record.id) {
            if let url = URL(string: record.url) { openInBrowser(url, openWindow: openWindow) }
        }
    }

    private func delete(_ ids: Set<BookmarkRecord.ID>) {
        store.removeBookmarks(ids)
        selection.subtract(ids)
    }

    private func edit(_ ids: Set<BookmarkRecord.ID>) {
        guard ids.count == 1, let record = store.bookmarks.first(where: { ids.contains($0.id) }),
              let url = URL(string: record.url) else { return }
        editing = BookmarkDraft(existing: record.id, title: record.title, url: url, folder: record.folder)
    }
}

// MARK: Bookmark editor

/// A bookmark being added or edited.
struct BookmarkDraft: Identifiable {
    let id = UUID()
    var existing: BookmarkRecord.ID?
    /// Just added by the star or ⌘D (it is saved already; the editor only changes or removes it).
    var isNew = false
    var title: String
    var url: URL
    var folder: String
}

struct BookmarkEditor: View {
    @State var draft: BookmarkDraft
    let done: () -> Void
    private let store = ProfileStore.shared

    var body: some View {
        VStack(alignment: .leading, spacing: 14) {
            Text(draft.isNew ? "Added to Favourites" : "Edit favourite")
                .font(.headline)
            Form {
                TextField("Name", text: $draft.title)
                TextField("Folder", text: $draft.folder, prompt: Text("None"))
                    .textInputSuggestions {
                        ForEach(store.folders, id: \.self) { Text($0).textInputCompletion($0) }
                    }
                LabeledContent("Address") {
                    Text(draft.url.absoluteString).lineLimit(1).truncationMode(.middle).foregroundStyle(.secondary)
                }
            }
            HStack {
                if let existing = draft.existing {
                    Button("Remove", role: .destructive) {
                        store.removeBookmarks([existing])
                        done()
                    }
                }
                Spacer()
                Button(draft.existing == nil ? "Save" : "Done") {
                    store.saveBookmark(id: draft.existing, title: draft.title, url: draft.url, folder: draft.folder)
                    done()
                }
                .keyboardShortcut(.defaultAction)
            }
        }
        .padding(20)
        .frame(width: 360)
        .onExitCommand(perform: done)
    }
}

/// Asks for browsing data exported by another browser and imports it: Safari's "Export Browsing Data" ZIP, a history
/// JSON (Safari or Chrome), or a bookmarks HTML file from any browser. Returns what happened, or nil if cancelled.
@MainActor
func importBrowsingDataFromFile() -> String? {
    let panel = NSOpenPanel()
    panel.allowedContentTypes = [.zip, .json, .html]
    panel.message = "Choose Safari's exported browsing data (ZIP), a history JSON file, or a bookmarks HTML file."
    guard panel.runModal() == .OK, let file = panel.url else { return nil }
    let store = ProfileStore.shared
    do {
        let payload = try BrowsingDataImport.read(file)
        var parts: [String] = []
        if let bookmarks = payload.bookmarks {
            let (added, duplicates) = store.importBookmarks(bookmarks.entries)
            parts.append("Imported \(added) bookmark\(added == 1 ? "" : "s")" + (duplicates > 0 ? " (\(duplicates) already saved)." : "."))
            parts += ProfileStore.leftOut(bookmarks.entries.count - added - duplicates, limit: ProfileStore.bookmarkLimit, of: "favourites")
            if !bookmarks.readingList.isEmpty {
                let reading = store.importReadingList(bookmarks.readingList, source: payload.sources.first ?? "Import")
                parts.append("\(reading.added) added to Reading List.")
            }
            if bookmarks.skipped > 0 { parts.append("\(bookmarks.skipped) links skipped (not web pages).") }
        }
        if !payload.visits.isEmpty || payload.skippedVisits > 0 {
            let result = store.importHistory(payload.visits)
            parts.append("Imported \(result.added) history visit\(result.added == 1 ? "" : "s").")
            if result.duplicates > 0 { parts.append("\(result.duplicates) already in history.") }
            parts += ProfileStore.leftOut(payload.visits.count - result.added - result.duplicates - result.tooOld, limit: ProfileStore.historyLimit, of: "history visits")
            if result.tooOld > 0 { parts.append("\(result.tooOld) older than your history setting keeps.") }
            if payload.skippedVisits > 0 { parts.append("\(payload.skippedVisits) history records skipped.") }
        }
        return parts.isEmpty ? "Nothing to import was found in that file." : parts.joined(separator: " ")
    } catch BookmarkHTML.ImportError.notABookmarkFile {
        return "That file has no bookmarks in it."
    } catch is BookmarkHTML.ImportError {
        return "That bookmarks file is beyond Saker's limits (50,000 bookmarks, 64 folder levels)."
    } catch BrowsingDataImport.ImportError.unsupportedHistory {
        return "That JSON file is not a history export Saker can read (Safari history version 1, or Chrome history)."
    } catch BrowsingDataImport.ImportError.tooLarge {
        return "That file is beyond Saker's import limits."
    } catch BrowsingDataImport.ImportError.nothingToImport {
        return "That archive has no bookmarks or history Saker can read."
    } catch BrowsingDataImport.ImportError.damagedArchive {
        return "That ZIP file could not be read. If it came from Safari, export it again."
    } catch {
        return "The file could not be read."
    }
}

/// File › Import Browsing Data…: the import, with the result in an alert.
@MainActor
func importBrowsingDataWithAlert() {
    guard let message = importBrowsingDataFromFile() else { return }
    let alert = NSAlert()
    alert.messageText = "Import Browsing Data"
    alert.informativeText = message
    alert.runModal()
}

/// File › Import from Chrome or Edge…: the user chooses a profile folder, then which of its bookmarks, history and
/// search engine to bring in, as Windows' import does. The sandbox reads only the folder chosen.
@MainActor
func importFromChromiumWithAlert() {
    let home = URL(fileURLWithPath: String(cString: getpwuid(getuid()).pointee.pw_dir), isDirectory: true)
    let support = home.appendingPathComponent("Library/Application Support", isDirectory: true)
    let candidates = ["Google/Chrome", "Microsoft Edge"].map { support.appendingPathComponent($0, isDirectory: true) }
    let panel = NSOpenPanel()
    panel.canChooseDirectories = true
    panel.canChooseFiles = false
    panel.showsHiddenFiles = false
    panel.directoryURL = candidates.first { FileManager.default.fileExists(atPath: $0.path) } ?? support
    panel.prompt = "Choose Profile"
    panel.message = "Choose a Chrome or Edge profile folder, such as “Default” or “Profile 1”. Quit that browser first for the most recent history."
    guard panel.runModal() == .OK, let folder = panel.url else { return }

    let alert = NSAlert()
    let result: ChromiumImport.Result
    do {
        result = try ChromiumImport.read(folder)
    } catch {
        alert.messageText = "Import from Chrome or Edge"
        alert.informativeText = switch error {
        case ChromiumImport.ImportError.notAProfile: "That folder is not a Chrome or Edge profile. Choose a folder such as “Default” inside the browser’s folder."
        case ChromiumImport.ImportError.unsupportedHistory: "That profile’s history is in a format Saker does not read."
        case ChromiumImport.ImportError.damagedBookmarks: "That profile’s bookmarks file could not be read."
        case is BookmarkHTML.ImportError: "Those bookmarks are beyond Saker’s limits (50,000 bookmarks, 64 folder levels)."
        default: "The profile could not be read."
        }
        alert.runModal()
        return
    }

    // Which parts to import, with what was found.
    func checkbox(_ title: String, enabled: Bool) -> NSButton {
        let box = NSButton(checkboxWithTitle: title, target: nil, action: nil)
        box.state = enabled ? .on : .off
        box.isEnabled = enabled
        return box
    }
    let bookmarks = checkbox("Bookmarks (\(result.bookmarks.count))", enabled: !result.bookmarks.isEmpty)
    let history = checkbox("History (\(result.visits.count) visits\(result.visitsTrimmed ? ", the most recent" : ""))",
                           enabled: !result.visits.isEmpty)
    let search = checkbox("Search engine (\(result.searchProvider?.name ?? "none to import"))", enabled: result.searchProvider != nil)
    let stack = NSStackView(views: [bookmarks, history, search])
    stack.orientation = .vertical
    stack.alignment = .leading
    stack.frame = NSRect(x: 0, y: 0, width: 320, height: 70)
    alert.accessoryView = stack
    alert.messageText = "Import from “\(folder.lastPathComponent)”"
    var details = ["Choose what to bring into this Saker profile. Nothing in the other browser is changed."]
    if let note = result.searchNote { details.append(note) }
    if !result.foundHistory { details.append("This profile has no history database.") }
    alert.informativeText = details.joined(separator: "\n\n")
    alert.addButton(withTitle: "Import")
    alert.addButton(withTitle: "Cancel")
    guard alert.runModal() == .alertFirstButtonReturn else { return }

    let store = ProfileStore.shared
    var parts: [String] = []
    if bookmarks.state == .on {
        let (added, duplicates) = store.importBookmarks(result.bookmarks)
        parts.append("Imported \(added) bookmark\(added == 1 ? "" : "s")" + (duplicates > 0 ? " (\(duplicates) already saved)." : "."))
        parts += ProfileStore.leftOut(result.bookmarks.count - added - duplicates, limit: ProfileStore.bookmarkLimit, of: "favourites")
    }
    if history.state == .on {
        let imported = store.importHistory(result.visits)
        parts.append("Imported \(imported.added) history visit\(imported.added == 1 ? "" : "s").")
        if imported.duplicates > 0 { parts.append("\(imported.duplicates) already in history.") }
        parts += ProfileStore.leftOut(result.visits.count - imported.added - imported.duplicates - imported.tooOld, limit: ProfileStore.historyLimit, of: "history visits")
        if imported.tooOld > 0 { parts.append("\(imported.tooOld) older than your history setting keeps.") }
    }
    if search.state == .on, let provider = result.searchProvider {
        store.settings.searchProvider = provider
        store.settings.customSearchEngineID = nil
        parts.append("Search engine set to \(provider.name).")
    }
    let done = NSAlert()
    done.messageText = "Import from Chrome or Edge"
    done.informativeText = parts.isEmpty ? "Nothing was imported." : parts.joined(separator: " ")
    done.runModal()
}
