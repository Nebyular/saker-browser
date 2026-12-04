import SwiftUI
import WebKit

/// Saker › Settings (⌘,).
struct SettingsView: View {
    var body: some View {
        TabView {
            GeneralSettings().tabItem { Label("General", systemImage: "gearshape") }
            PrivacySettings().tabItem { Label("Privacy & Security", systemImage: "hand.raised") }
            WebsitesSettings().tabItem { Label("Websites", systemImage: "globe") }
            AutofillSettings().tabItem { Label("Autofill", systemImage: "person.text.rectangle") }
            ExtensionsSettings().tabItem { Label("Extensions", systemImage: "puzzlepiece.extension") }
            AdvancedSettings().tabItem { Label("Advanced", systemImage: "wrench.and.screwdriver") }
        }
        .frame(width: 520)
    }
}

private struct GeneralSettings: View {
    @Bindable private var store = ProfileStore.shared

    var body: some View {
        Form {
            Section("Search") {
                SearchEngineSettings(settings: $store.settings)
            }
            Section("Startup") {
                Toggle("Restore tabs and windows when Saker starts", isOn: $store.settings.restoreSession)
            }
            Section("Tabs") {
                Picker("Put unused tabs to sleep", selection: $store.settings.sleepTabsAfterMinutes) {
                    Text("Never").tag(0)
                    ForEach([15, 30, 60, 120, 240], id: \.self) { Text("After \($0) minutes").tag($0) }
                }
                Text("Sleeping tabs free memory and load again when selected. Tabs playing media are left awake. In Low Power Mode, unused tabs sleep after \(BrowserWindowModel.lowPowerSleepMinutes) minutes.")
                    .font(.caption).foregroundStyle(.secondary)
            }
            Section("Default browser") {
                DefaultBrowserControls()
            }
        }
        .formStyle(.grouped)
        .fixedSize(horizontal: false, vertical: true)
    }
}

private struct PrivacySettings: View {
    @Bindable private var store = ProfileStore.shared

    var body: some View {
        Form {
            Section("Security") {
                Toggle("HTTPS-only mode", isOn: $store.settings.httpsOnly)
                Text("Pages are loaded over HTTPS. If a site has no secure version, Saker asks before opening it over HTTP. Servers on this Mac are not changed.")
                    .font(.caption).foregroundStyle(.secondary)
                Toggle("Warn about dangerous websites", isOn: $store.settings.warnAboutDangerousSites)
                Text("Before opening a site known for phishing or malware, Saker shows a warning. Addresses are checked with Apple's Safe Browsing service, which uses lists from Google or Tencent; Saker sends no data of its own. Applies to new tabs.")
                    .font(.caption).foregroundStyle(.secondary)
            }
            Section("Privacy") {
                Toggle("Ask websites not to sell or share my data", isOn: $store.settings.globalPrivacyControl)
                Text("Sends Global Privacy Control with every request. Some websites are required by law to honour it. Cross-site tracking prevention is always on. Applies to new tabs.")
                    .font(.caption).foregroundStyle(.secondary)
            }
            Section("History") {
                HistoryRetentionControls(days: $store.settings.historyRetentionDays)
            }
            Section("Media") {
                Toggle("Block videos and audio that play sound on their own", isOn: $store.settings.blockAutoplayWithSound)
                Text("Applies to tabs opened after the change. Muted videos can still play automatically.")
                    .font(.caption).foregroundStyle(.secondary)
            }
        }
        .formStyle(.grouped)
        .fixedSize(horizontal: false, vertical: true)
    }
}

private struct AdvancedSettings: View {
    @Bindable private var store = ProfileStore.shared

    var body: some View {
        Form {
            SakerUpdatesView()
            Section("Developer") {
                Toggle("Allow Web Inspector from Safari’s Develop menu", isOn: $store.settings.allowWebInspector)
                Text("Applies to tabs opened after the change.").font(.caption).foregroundStyle(.secondary)
            }
        }
        .formStyle(.grouped)
        .fixedSize(horizontal: false, vertical: true)
    }
}

/// Remembered permissions, and the sites that keep cookies or other data, each removable.
private struct WebsitesSettings: View {
    private let store = ProfileStore.shared
    @State private var dataRecords: [WKWebsiteDataRecord] = []
    @State private var loading = true

    var body: some View {
        Form {
            Section("Permissions you remembered") {
                if store.permissions.isEmpty {
                    Text("None. When a site asks for the camera or microphone, tick “Remember for this site” to keep your answer. Sites you let open pop-ups or show notifications are listed here too.")
                        .foregroundStyle(.secondary)
                }
                ForEach(store.permissions.sorted { $0.id < $1.id }) { permission in
                    HStack {
                        VStack(alignment: .leading) {
                            Text(permission.origin)
                            Text("\(permission.kind.name.prefix(1).uppercased() + permission.kind.name.dropFirst()): \(permission.allowed ? "Allowed" : "Blocked")")
                                .font(.caption).foregroundStyle(.secondary)
                        }
                        Spacer()
                        Button("Remove") { store.forget(permission) }
                            .accessibilityLabel("Remove \(permission.kind.name) answer for \(permission.origin)")
                    }
                }
            }
            Section("Websites storing data") {
                if loading {
                    ProgressView().controlSize(.small)
                } else if dataRecords.isEmpty {
                    Text("No websites are storing cookies or other data.").foregroundStyle(.secondary)
                }
                ForEach(dataRecords, id: \.displayName) { record in
                    HStack {
                        Text(record.displayName)
                        Spacer()
                        Button("Remove") { Task { await remove(record) } }
                            .accessibilityLabel("Remove data stored by \(record.displayName)")
                    }
                }
            }
        }
        .formStyle(.grouped)
        .frame(minHeight: 360)
        .task { await reload() }
    }

    private func reload() async {
        let records = await ActiveProfile.shared.websiteDataStore.dataRecords(ofTypes: WKWebsiteDataStore.allWebsiteDataTypes())
        dataRecords = records.sorted { $0.displayName.localizedStandardCompare($1.displayName) == .orderedAscending }
        loading = false
    }

    private func remove(_ record: WKWebsiteDataRecord) async {
        await ActiveProfile.shared.websiteDataStore.removeData(ofTypes: record.dataTypes, for: [record])
        await reload()
    }
}

struct SearchProviderPicker: View {
    @Binding var selection: SearchProvider?

    var body: some View {
        Picker("Search provider", selection: $selection) {
            Text("None — addresses only").tag(SearchProvider?.none)
            ForEach(SearchProvider.allCases, id: \.self) { Text($0.name).tag(SearchProvider?.some($0)) }
        }
        Text("Searches typed in the address bar go to this provider. With none, only addresses are opened.")
            .font(.caption)
            .foregroundStyle(.secondary)
    }
}

/// The search provider, including search engines the user added, with a way to add and remove them.
private struct SearchEngineSettings: View {
    @Binding var settings: BrowserSettings
    @State private var managing = false

    private enum Choice: Hashable { case none, provider(SearchProvider), custom(UUID) }

    private var choice: Binding<Choice> {
        Binding(get: {
            if let id = settings.customSearchEngineID { return .custom(id) }
            return settings.searchProvider.map(Choice.provider) ?? .none
        }, set: { value in
            switch value {
            case .none: settings.searchProvider = nil; settings.customSearchEngineID = nil
            case .provider(let provider): settings.searchProvider = provider; settings.customSearchEngineID = nil
            case .custom(let id): settings.searchProvider = nil; settings.customSearchEngineID = id
            }
        })
    }

    var body: some View {
        Picker("Search provider", selection: choice) {
            Text("None — addresses only").tag(Choice.none)
            ForEach(SearchProvider.allCases, id: \.self) { Text($0.name).tag(Choice.provider($0)) }
            if !settings.customSearchEngines.isEmpty {
                Divider()
                ForEach(settings.customSearchEngines) { Text($0.name).tag(Choice.custom($0.id)) }
            }
            if let id = settings.customSearchEngineID, !settings.customSearchEngines.contains(where: { $0.id == id }) {
                Text("Unavailable custom engine").tag(Choice.custom(id))
            }
        }
        Text("Searches typed in the address bar go to this provider. With none, only addresses are opened.")
            .font(.caption)
            .foregroundStyle(.secondary)
        Button("Custom Search Engines…") { managing = true }
            .sheet(isPresented: $managing) { CustomSearchEnginesView(settings: $settings) }
    }
}

/// Adds and removes search engines by name and search address.
struct CustomSearchEnginesView: View {
    @Binding var settings: BrowserSettings
    @Environment(\.dismiss) private var dismiss
    @State private var name = ""
    @State private var address = ""
    @State private var problem = ""

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            Text("Custom Search Engines").font(.headline)
            if settings.customSearchEngines.isEmpty {
                Text("None added yet.").foregroundStyle(.secondary)
            } else {
                List(settings.customSearchEngines) { engine in
                    HStack {
                        VStack(alignment: .leading) {
                            Text(engine.name)
                            Text(engine.template).font(.caption).foregroundStyle(.secondary).textSelection(.enabled)
                        }
                        Spacer()
                        Button("Remove") { remove(engine) }
                            .accessibilityLabel("Remove \(engine.name)")
                    }
                }
                .frame(minHeight: 90, maxHeight: 180)
            }
            Divider()
            Text("Add a search engine").font(.subheadline.weight(.semibold))
            TextField("Name", text: $name)
            TextField("Search address", text: $address, prompt: Text("https://example.com/search?q={searchTerms}"))
            Text("Search for “saker” on the site, copy the address of the results page, and put {searchTerms} where “saker” appears. Fixed parts of the address can contain personal details, so add only addresses you trust.")
                .font(.caption).foregroundStyle(.secondary)
                .fixedSize(horizontal: false, vertical: true)
            if !problem.isEmpty { Text(problem).font(.caption).foregroundStyle(.red) }
            HStack {
                Spacer()
                Button("Done") { dismiss() }
                Button("Add", action: add)
                    .keyboardShortcut(.defaultAction)
                    .disabled(name.trimmingCharacters(in: .whitespaces).isEmpty || address.isEmpty)
            }
        }
        .padding(20)
        .frame(width: 460)
    }

    private func add() {
        let title = name.trimmingCharacters(in: .whitespaces)
        guard (1...512).contains(title.count), !title.unicodeScalars.contains(where: { CharacterSet.controlCharacters.contains($0) }) else {
            problem = "Enter a name of up to 512 characters."
            return
        }
        guard let template = SearchTemplate.canonical(address) else { problem = SearchTemplate.invalid; return }
        guard !settings.customSearchEngines.contains(where: { $0.template == template }) else {
            problem = "This search address is already added."
            return
        }
        guard settings.customSearchEngines.count < 500 else { problem = "Remove an engine before adding another."; return }
        settings.customSearchEngines.append(CustomSearchEngine(name: title, template: template))
        name = ""
        address = ""
        problem = ""
    }

    /// Removing the chosen engine turns web searches off, rather than silently picking another provider.
    private func remove(_ engine: CustomSearchEngine) {
        settings.customSearchEngines.removeAll { $0.id == engine.id }
        if settings.customSearchEngineID == engine.id { settings.customSearchEngineID = nil }
    }
}

/// Shows whether Saker opens web links, and asks macOS to make it the default (macOS confirms with the user).
private struct DefaultBrowserControls: View {
    @State private var isDefault = DefaultBrowserControls.check()
    @State private var message = ""

    static func check() -> Bool {
        guard let handler = NSWorkspace.shared.urlForApplication(toOpen: URL(string: "https://example.com")!) else { return false }
        return handler.standardizedFileURL == Bundle.main.bundleURL.standardizedFileURL
    }

    var body: some View {
        if isDefault {
            Label("Saker is your default browser", systemImage: "checkmark.circle")
        } else {
            Button("Make Saker the Default Browser") {
                Task {
                    do {
                        try await NSWorkspace.shared.setDefaultApplication(at: Bundle.main.bundleURL, toOpenURLsWithScheme: "http")
                        message = ""
                    } catch {
                        message = "macOS did not change the default browser."
                    }
                    isDefault = Self.check()
                }
            }
            if !message.isEmpty { Text(message).font(.caption).foregroundStyle(.secondary) }
        }
    }
}

private struct HistoryRetentionControls: View {
    @Binding var days: Int

    var body: some View {
        Toggle("Keep history until I clear it", isOn: Binding(get: { days == 0 }, set: { days = $0 ? 0 : 90 }))
        if days > 0 {
            Stepper(value: $days, in: 1...3650) {
                Text("Remove visits older than \(days) days")
            }
        }
    }
}

/// The page a blank tab shows: shortcuts and the first eight bookmarks as favourites, as on Windows.
struct StartPageView: View {
    let tab: BrowserTab
    @Environment(\.openWindow) private var openWindow
    @Environment(\.openSettings) private var openSettings
    private let store = ProfileStore.shared

    var body: some View {
        ScrollView {
            VStack(alignment: .leading, spacing: 20) {
                Text("New tab").font(.largeTitle.weight(.semibold))
                Text(store.settings.searchName == nil
                     ? "Enter an address above. Choose a search provider in Settings to enable web searches."
                     : "Enter an address or search above.")
                    .foregroundStyle(.secondary)
                HStack {
                    Button("Bookmarks") { openWindow(id: "bookmarks") }
                    Button("History") { openWindow(id: "history") }
                    Button("Settings") { openSettings() }
                }
                Text("Favourites").font(.title2)
                let favourites = Array(store.bookmarks.prefix(8))
                if favourites.isEmpty {
                    Text("Bookmark pages with ⌘D to keep them here.").foregroundStyle(.secondary)
                } else {
                    LazyVGrid(columns: [GridItem(.adaptive(minimum: 200), spacing: 10)], spacing: 10) {
                        ForEach(favourites) { bookmark in
                            Button {
                                tab.submitAddress(bookmark.url)
                            } label: {
                                VStack(alignment: .leading, spacing: 2) {
                                    Text(bookmark.title).lineLimit(1)
                                    Text(BrowsingDataRules.stripped(bookmark.url)).font(.caption).foregroundStyle(.secondary).lineLimit(1)
                                }
                                .frame(maxWidth: .infinity, alignment: .leading)
                                .padding(10)
                                .background(.quaternary, in: RoundedRectangle(cornerRadius: 8))
                            }
                            .buttonStyle(.plain)
                            .help(bookmark.url)
                        }
                    }
                }
            }
            .frame(maxWidth: 720, alignment: .leading)
            .padding(40)
            .frame(maxWidth: .infinity)
        }
        .background(.background)
    }
}

/// History › Clear Browsing Data…: history, cookies and site data, and cached files, over a time range.
struct ClearBrowsingDataView: View {
    enum Range: String, CaseIterable, Identifiable {
        case lastHour = "The last hour", today = "Today", lastWeek = "The last 7 days",
             lastMonth = "The last 4 weeks", allTime = "All time"
        var id: Self { self }

        var since: Date {
            switch self {
            case .lastHour: Date(timeIntervalSinceNow: -3600)
            case .today: Calendar.current.startOfDay(for: Date())
            case .lastWeek: Date(timeIntervalSinceNow: -7 * 86_400)
            case .lastMonth: Date(timeIntervalSinceNow: -28 * 86_400)
            case .allTime: .distantPast
            }
        }
    }

    @State private var range = Range.lastHour
    @State private var history = true
    @State private var siteData = false
    @State private var cache = true
    @State private var status = ""
    @State private var working = false
    @Environment(\.dismissWindow) private var dismissWindow

    private static let cacheTypes: Set<String> = [WKWebsiteDataTypeDiskCache, WKWebsiteDataTypeMemoryCache,
                                                  WKWebsiteDataTypeFetchCache]

    var body: some View {
        VStack(alignment: .leading, spacing: 14) {
            Form {
                Picker("Time range", selection: $range) {
                    ForEach(Range.allCases) { Text($0.rawValue).tag($0) }
                }
                Toggle("Browsing history", isOn: $history)
                Toggle("Cookies and website data (signs you out of most websites)", isOn: $siteData)
                Toggle("Cached images and files", isOn: $cache)
            }
            .formStyle(.grouped)
            Text("Bookmarks and downloaded files are kept.").font(.caption).foregroundStyle(.secondary)
            HStack {
                Text(status).font(.callout).foregroundStyle(.secondary)
                Spacer()
                Button("Cancel") { dismissWindow(id: "clear-data") }
                    .keyboardShortcut(.cancelAction)
                Button("Clear Data", role: .destructive) { Task { await clear() } }
                    .keyboardShortcut(.defaultAction)
                    .disabled(working || !(history || siteData || cache))
            }
        }
        .padding(20)
        .frame(width: 460)
        .fixedSize(horizontal: false, vertical: true)
        .onAppear { status = "" }
    }

    private func clear() async {
        working = true
        status = "Clearing…"
        let since = range.since
        if history {
            if range == .allTime { ProfileStore.shared.clearHistory() } else { ProfileStore.shared.clearHistory(since: since) }
        }
        var types = Set<String>()
        if siteData { types.formUnion(WKWebsiteDataStore.allWebsiteDataTypes().subtracting(Self.cacheTypes)) }
        if cache { types.formUnion(Self.cacheTypes) }
        if !types.isEmpty { await ActiveProfile.shared.websiteDataStore.removeData(ofTypes: types, modifiedSince: since) }
        working = false
        status = "Cleared."
    }
}


/// Saved addresses, filled into a page only when chosen from Edit › Fill Address.
private struct AutofillSettings: View {
    private let book = AddressBook.shared
    @State private var editing: AddressCard?
    @State private var message = ""

    var body: some View {
        Form {
            Section {
                if book.cards.isEmpty {
                    Text("None yet. Add an address, or import contact cards from a vCard file (for example, exported from Contacts).")
                        .foregroundStyle(.secondary)
                }
                ForEach(book.cards) { card in
                    HStack {
                        VStack(alignment: .leading) {
                            Text(card.label)
                            Text([card.addressLine1, card.city, card.country].filter { !$0.isEmpty }.joined(separator: ", "))
                                .font(.caption).foregroundStyle(.secondary)
                        }
                        Spacer()
                        Button("Edit") { editing = card }
                            .accessibilityLabel("Edit \(card.label)")
                        Button("Remove") { book.remove([card.id]) }
                            .accessibilityLabel("Remove \(card.label)")
                    }
                }
                HStack {
                    Button("Add Address…") { editing = AddressCard() }
                    Button("Import vCard…", action: importVCard)
                }
                if !message.isEmpty { Text(message).font(.caption).foregroundStyle(.secondary) }
                if let problem = book.problem { Text(problem).font(.caption).foregroundStyle(.red) }
            } header: {
                Text("Saved addresses")
            } footer: {
                Text("Stored encrypted in this profile, with the key in your login keychain. To fill a form, click in it and choose Edit › Fill Address. Saker never fills addresses on its own.")
                    .font(.caption).foregroundStyle(.secondary)
            }
        }
        .formStyle(.grouped)
        .frame(minHeight: 300)
        .sheet(item: $editing) { card in AddressEditor(card: card) { editing = nil } }
    }

    private func importVCard() {
        let panel = NSOpenPanel()
        panel.message = "Choose a vCard file (.vcf)."
        panel.allowedContentTypes = [.vCard]
        guard panel.runModal() == .OK, let file = panel.url, let data = try? Data(contentsOf: file), data.count <= 8 << 20,
              let text = String(data: data, encoding: .utf8) ?? String(data: data, encoding: .isoLatin1) else { return }
        let added = book.importVCard(text)
        message = added == 0 ? "No new addresses in “\(file.lastPathComponent)”." : "Imported \(added) address\(added == 1 ? "" : "es")."
    }
}

private struct AddressEditor: View {
    @State var card: AddressCard
    let done: () -> Void

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            Text(AddressBook.shared.cards.contains { $0.id == card.id } ? "Edit Address" : "Add Address").font(.headline)
            Form {
                TextField("First name", text: $card.givenName)
                TextField("Last name", text: $card.familyName)
                TextField("Organisation", text: $card.organisation)
                TextField("Email", text: $card.email)
                TextField("Phone", text: $card.phone)
                TextField("Address line 1", text: $card.addressLine1)
                TextField("Address line 2", text: $card.addressLine2)
                TextField("City or suburb", text: $card.city)
                TextField("State or region", text: $card.region)
                TextField("Postcode", text: $card.postcode)
                TextField("Country", text: $card.country)
            }
            HStack {
                Spacer()
                Button("Cancel", action: done).keyboardShortcut(.cancelAction)
                Button("Save") { AddressBook.shared.save(card); done() }
                    .keyboardShortcut(.defaultAction)
                    .disabled(card.isEmpty)
            }
        }
        .padding(20)
        .frame(width: 420)
    }
}
