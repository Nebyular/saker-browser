import SwiftUI
import WebKit

/// One website's stored data in the list.
struct WebsiteDataItem: Identifiable {
    let record: WKWebsiteDataRecord
    var id: String { record.displayName }
    var name: String { record.displayName }
    /// "Cookies, cache": what is stored, in plain words.
    let kinds: String
    let hasCookies: Bool

    init(_ record: WKWebsiteDataRecord) {
        self.record = record
        kinds = WebsiteDataKinds.summary(record.dataTypes)
        hasCookies = record.dataTypes.contains(WKWebsiteDataTypeCookies)
    }
}

enum WebsiteDataKinds {
    /// Plain names for WebKit's data types, each once, the ones people know first.
    static func summary(_ types: Set<String>) -> String {
        var names: [String] = []
        if types.contains(WKWebsiteDataTypeCookies) { names.append("Cookies") }
        if !types.isDisjoint(with: [WKWebsiteDataTypeDiskCache, WKWebsiteDataTypeMemoryCache, WKWebsiteDataTypeFetchCache,
                                    WKWebsiteDataTypeOfflineWebApplicationCache]) { names.append("Cache") }
        if !types.isDisjoint(with: [WKWebsiteDataTypeLocalStorage, WKWebsiteDataTypeSessionStorage, WKWebsiteDataTypeFileSystem,
                                    WKWebsiteDataTypeIndexedDBDatabases, WKWebsiteDataTypeWebSQLDatabases]) { names.append("Saved data") }
        if types.contains(WKWebsiteDataTypeServiceWorkerRegistrations) { names.append("Background scripts") }
        return names.isEmpty ? "Other data" : names.joined(separator: ", ")
    }
}

/// Settings › Websites › Manage Website Data…: every site storing data, searchable and sortable, to remove some or all.
struct WebsiteDataView: View {
    @Environment(\.dismiss) private var dismiss
    @State private var items: [WebsiteDataItem] = []
    @State private var loading = true
    @State private var query = ""
    @State private var cookiesOnly = false
    @State private var selection = Set<WebsiteDataItem.ID>()
    @State private var order = [KeyPathComparator(\WebsiteDataItem.name, comparator: .localizedStandard)]
    @State private var confirmingAll = false

    private var shown: [WebsiteDataItem] {
        let text = query.trimmingCharacters(in: .whitespaces)
        return items.filter { (text.isEmpty || $0.name.localizedCaseInsensitiveContains(text)) && (!cookiesOnly || $0.hasCookies) }
            .sorted(using: order)
    }

    var body: some View {
        let shown = shown
        VStack(alignment: .leading, spacing: 12) {
            HStack {
                Text("Website Data").font(.headline)
                Spacer()
                Toggle("Only sites with cookies", isOn: $cookiesOnly)
                TextField("Search websites", text: $query)
                    .textFieldStyle(.roundedBorder)
                    .frame(width: 200)
            }
            Table(shown, selection: $selection, sortOrder: $order) {
                TableColumn("Website", value: \.name, comparator: .localizedStandard) { item in
                    HStack(spacing: 6) {
                        SiteIcon(url: URL(string: "https://\(item.name)"))
                        Text(item.name).lineLimit(1)
                    }
                }
                TableColumn("Stores", value: \.kinds) { Text($0.kinds).foregroundStyle(.secondary).lineLimit(1) }
            }
            .contextMenu(forSelectionType: WebsiteDataItem.ID.self) { ids in
                Button("Remove") { remove(items.filter { ids.contains($0.id) }) }.disabled(ids.isEmpty)
            }
            .onDeleteCommand { remove(items.filter { selection.contains($0.id) }) }
            .overlay {
                if loading { ProgressView() }
                else if shown.isEmpty {
                    Text(items.isEmpty ? "No websites are storing cookies or other data." : "No matching websites.")
                        .foregroundStyle(.secondary)
                }
            }
            HStack {
                Text(count(shown.count)).font(.callout).foregroundStyle(.secondary)
                Spacer()
                Button("Remove") { remove(shown.filter { selection.contains($0.id) }) }
                    .disabled(!shown.contains { selection.contains($0.id) })
                Button(shown.count == items.count ? "Remove All…" : "Remove All Shown…") { confirmingAll = true }
                    .disabled(shown.isEmpty)
                Button("Done") { dismiss() }.keyboardShortcut(.defaultAction)
            }
        }
        .padding(16)
        .frame(width: 620, height: 480)
        .task { await reload() }
        .confirmationDialog("Remove data stored by \(shown.count) website\(shown.count == 1 ? "" : "s")?", isPresented: $confirmingAll) {
            Button("Remove", role: .destructive) { remove(shown) }
        } message: {
            Text("This signs you out of those websites and can remove settings they saved.")
        }
    }

    private func count(_ shown: Int) -> String {
        shown == items.count ? "\(items.count) website\(items.count == 1 ? "" : "s")" : "\(shown) of \(items.count) websites"
    }

    private func reload() async {
        items = await Self.load()
        loading = false
    }

    static func load() async -> [WebsiteDataItem] {
        await ActiveProfile.shared.websiteDataStore.dataRecords(ofTypes: WKWebsiteDataStore.allWebsiteDataTypes()).map(WebsiteDataItem.init)
    }

    private func remove(_ chosen: [WebsiteDataItem]) {
        guard !chosen.isEmpty else { return }
        let types = chosen.reduce(into: Set<String>()) { $0.formUnion($1.record.dataTypes) }
        selection.subtract(chosen.map(\.id))
        Task {
            await ActiveProfile.shared.websiteDataStore.removeData(ofTypes: types, for: chosen.map(\.record))
            // Both are kept by server, not by the names listed here, so all of them go.
            if types.contains(WKWebsiteDataTypeCookies) { HTTPSignIns.clear(in: ActiveProfile.shared.websiteDataStore) }
            SiteIcons.shared.clear(since: .distantPast)
            await reload()
        }
    }
}
