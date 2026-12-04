import AppKit
import SwiftUI

/// Bookmarks › Show Reading List: pages saved to read later, as on Windows. Opening a page marks it read; pages can be
/// marked read or unread, edited, searched and deleted.
struct ReadingListView: View {
    enum Filter: String, CaseIterable, Identifiable {
        case all = "All entries", unread = "Unread", read = "Read"
        var id: Self { self }
    }

    @State private var query = ""
    @State private var filter = Filter.all
    @State private var selection = Set<ReadingListRecord.ID>()
    @State private var editing: ReadingListDraft?
    @State private var confirmDelete: Set<ReadingListRecord.ID>?
    @Environment(\.openWindow) private var openWindow
    private let store = ProfileStore.shared

    private var results: [ReadingListRecord] {
        store.queryReadingList(query).filter {
            switch filter {
            case .all: true
            case .unread: !$0.isRead
            case .read: $0.isRead
            }
        }
    }

    var body: some View {
        VStack(spacing: 0) {
            Picker("Show", selection: $filter) {
                ForEach(Filter.allCases) { Text($0.rawValue).tag($0) }
            }
            .pickerStyle(.segmented)
            .labelsHidden()
            .padding(10)
            Table(results, selection: $selection) {
                TableColumn("Title") { record in
                    Text(record.title).lineLimit(1).fontWeight(record.isRead ? .regular : .semibold)
                }
                TableColumn("Address") { Text($0.url).lineLimit(1).foregroundStyle(.secondary) }
                TableColumn("Status") { Text($0.isRead ? "Read" : "Unread").foregroundStyle(.secondary) }
                    .width(min: 50, ideal: 60)
                TableColumn("Added") { Text($0.added, format: .dateTime.day().month().year()).foregroundStyle(.secondary) }
                    .width(min: 70, ideal: 90)
            }
            .contextMenu(forSelectionType: ReadingListRecord.ID.self) { ids in
                Button("Open") { open(ids) }
                Button("Mark Read") { store.setReadingListRead(ids, read: true) }
                Button("Mark Unread") { store.setReadingListRead(ids, read: false) }
                Button("Edit…") { edit(ids) }.disabled(ids.count != 1)
                Button("Delete…") { confirmDelete = ids }
            } primaryAction: { open($0) }
            .onDeleteCommand { if !selection.isEmpty { confirmDelete = selection } }
            .overlay {
                if results.isEmpty {
                    Text(query.isEmpty && filter == .all
                         ? "No pages saved. Press ⇧⌘D on a page to add it to your Reading List."
                         : "No matching pages.")
                        .foregroundStyle(.secondary)
                }
            }
            Divider()
            HStack {
                Spacer()
                Button("Delete…") { confirmDelete = selection }
                    .disabled(selection.isEmpty)
                Button(allSelectedRead ? "Mark Unread" : "Mark Read") {
                    store.setReadingListRead(selection, read: !allSelectedRead)
                }
                .disabled(selection.isEmpty)
                Button("Edit…") { edit(selection) }
                    .disabled(selection.count != 1)
                Button("Open") { open(selection) }
                    .keyboardShortcut(.defaultAction)
                    .disabled(selection.isEmpty)
            }
            .padding(10)
        }
        .searchable(text: $query, placement: .toolbar, prompt: "Search Reading List")
        .navigationTitle("Reading List")
        .sheet(item: $editing) { draft in
            ReadingListEditor(draft: draft) { editing = nil }
        }
        .confirmationDialog(confirmDelete?.count == 1 ? "Delete Reading List entry?" : "Delete Reading List entries?",
                            isPresented: Binding(get: { confirmDelete != nil }, set: { if !$0 { confirmDelete = nil } })) {
            Button("Delete", role: .destructive) {
                if let ids = confirmDelete {
                    store.removeReadingListEntries(ids)
                    selection.subtract(ids)
                }
                confirmDelete = nil
            }
        } message: {
            Text("This cannot be undone.")
        }
    }

    private var allSelectedRead: Bool {
        let chosen = store.readingList.filter { selection.contains($0.id) }
        return !chosen.isEmpty && chosen.allSatisfy(\.isRead)
    }

    private func open(_ ids: Set<ReadingListRecord.ID>) {
        for record in store.readingList where ids.contains(record.id) {
            if let url = URL(string: record.url) { openInBrowser(url, openWindow: openWindow) }
        }
        store.setReadingListRead(ids, read: true)
    }

    private func edit(_ ids: Set<ReadingListRecord.ID>) {
        guard ids.count == 1, let record = store.readingList.first(where: { ids.contains($0.id) }) else { return }
        editing = ReadingListDraft(existing: record.id, title: record.title, address: record.url)
    }
}

struct ReadingListDraft: Identifiable {
    let id = UUID()
    var existing: ReadingListRecord.ID
    var title: String
    var address: String
}

struct ReadingListEditor: View {
    @State var draft: ReadingListDraft
    @State private var problem = ""
    let done: () -> Void

    var body: some View {
        VStack(alignment: .leading, spacing: 14) {
            Text("Edit Reading List entry").font(.headline)
            Form {
                TextField("Name", text: $draft.title)
                TextField("Website address", text: $draft.address)
            }
            if !problem.isEmpty { Text(problem).font(.callout).foregroundStyle(.red) }
            HStack {
                Spacer()
                Button("Cancel", role: .cancel, action: done)
                    .keyboardShortcut(.cancelAction)
                Button("Save") { save() }
                    .keyboardShortcut(.defaultAction)
            }
        }
        .padding(20)
        .frame(width: 440)
    }

    private func save() {
        let address = draft.address.trimmingCharacters(in: .whitespacesAndNewlines)
        guard let url = URL(string: address), BrowsingDataRules.isRecordable(url) else {
            problem = "Enter an HTTP or HTTPS website address without embedded credentials."
            return
        }
        guard ProfileStore.shared.saveReadingListEntry(id: draft.existing, title: draft.title, url: url) else {
            problem = "Another Reading List entry already has this address."
            return
        }
        done()
    }
}
