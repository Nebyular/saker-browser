import SwiftUI
import WebKit

/// Saker › Settings (⌘,). Settings belong to the running profile.
struct SettingsView: View {
    enum Pane: String, CaseIterable {
        case general, tabs, appearance, search, privacy, websites, autofill, extensions, sync, updates, advanced
    }

    /// The pane to show, chosen by the window or by another part of Saker (Manage Extensions…).
    @MainActor @Observable final class Selection {
        static let shared = Selection()
        var pane = Pane.general
    }

    /// Opens Settings at a pane.
    @MainActor static func show(_ pane: Pane, using openSettings: OpenSettingsAction) {
        Selection.shared.pane = pane
        openSettings()
    }

    @Bindable private var selection = Selection.shared

    var body: some View {
        TabView(selection: $selection.pane) {
            GeneralSettings().tabItem { Label("General", systemImage: "gearshape") }.tag(Pane.general)
            TabsSettings().tabItem { Label("Tabs", systemImage: "square.on.square") }.tag(Pane.tabs)
            AppearanceSettings().tabItem { Label("Appearance", systemImage: "paintbrush") }.tag(Pane.appearance)
            SearchSettings().tabItem { Label("Search", systemImage: "magnifyingglass") }.tag(Pane.search)
            PrivacySettings().tabItem { Label("Privacy & Security", systemImage: "hand.raised") }.tag(Pane.privacy)
            WebsitesSettings().tabItem { Label("Websites", systemImage: "globe") }.tag(Pane.websites)
            AutofillSettings().tabItem { Label("Autofill", systemImage: "person.text.rectangle") }.tag(Pane.autofill)
            ExtensionsSettings().tabItem { Label("Extensions", systemImage: "puzzlepiece.extension") }.tag(Pane.extensions)
            SyncSettingsPane().tabItem { Label("Sync", systemImage: "arrow.left.arrow.right.circle") }.tag(Pane.sync)
            UpdatesSettings().tabItem { Label("Updates", systemImage: "arrow.triangle.2.circlepath") }.tag(Pane.updates)
            AdvancedSettings().tabItem { Label("Advanced", systemImage: "wrench.and.screwdriver") }.tag(Pane.advanced)
        }
        // Wide enough for eleven tabs; panes with lists scroll inside a fixed height instead of resizing the window.
        .frame(width: 780)
    }
}

/// A pane's form: grouped, and a steady height so the window does not jump between panes.
private struct SettingsPane<Content: View>: View {
    @ViewBuilder let content: Content

    var body: some View {
        Form { content }
            .formStyle(.grouped)
            .frame(height: 480)
    }
}

/// Which profile these settings belong to, with a way to the profiles.
struct ProfileHeader: View {
    @Environment(\.openWindow) private var openWindow

    var body: some View {
        LabeledContent("Settings for profile") {
            HStack {
                Text(ActiveProfile.shared.name).fontWeight(.semibold)
                Button("Profiles…") { openWindow(id: "profiles") }
            }
        }
    }
}

private struct GeneralSettings: View {
    @Bindable private var store = ProfileStore.shared
    @State private var homeText = ProfileStore.shared.settings.homePage

    private var homeInvalid: Bool {
        !homeText.isEmpty && BrowserSettings.homeURL(from: homeText) == nil
    }

    var body: some View {
        SettingsPane {
            Section { ProfileHeader() }
            Section("Startup and new tabs") {
                Picker("Saker opens with", selection: $store.settings.restoreSession) {
                    Text("Tabs and windows from last time").tag(true)
                    Text("A new window").tag(false)
                }
                Picker("New windows open with", selection: $store.settings.newWindowsOpenWith) {
                    ForEach(BrowserSettings.PageChoice.allCases, id: \.self) { Text($0.title).tag($0) }
                }
                Picker("New tabs open with", selection: $store.settings.newTabsOpenWith) {
                    ForEach(BrowserSettings.PageChoice.allCases, id: \.self) { Text($0.title).tag($0) }
                }
                LabeledContent("Home page") {
                    HStack {
                        TextField("Home page", text: $homeText, prompt: Text("Start page"))
                            .labelsHidden()
                            .onSubmit(saveHome)
                            .onChange(of: homeText) { saveHome() }
                        Button("Set to Current Page") {
                            if let url = BrowserWindowModel.lastActive?.selectedTab?.url, ["http", "https"].contains(url.scheme ?? "") {
                                homeText = url.absoluteString
                                saveHome()
                            }
                        }
                        .disabled(BrowserWindowModel.lastActive?.selectedTab?.url.map { ["http", "https"].contains($0.scheme ?? "") } != true)
                    }
                }
                Text(homeInvalid ? "Enter a web address (http or https). Until then, Home opens the start page."
                     : "Leave empty to use the start page. History › Home (⇧⌘H) goes there.")
                    .font(.caption).foregroundStyle(homeInvalid ? .red : .secondary)
            }
            Section("Downloads") {
                Toggle("Ask where to save each file", isOn: $store.settings.askWhereToSave)
                Text("Otherwise files go straight to your Downloads folder, without replacing files already there.")
                    .font(.caption).foregroundStyle(.secondary)
            }
            Section("Default browser") {
                DefaultBrowserControls()
            }
        }
    }

    private func saveHome() {
        let text = homeText.trimmingCharacters(in: .whitespacesAndNewlines)
        if store.settings.homePage != text { store.settings.homePage = text }
    }
}

private struct TabsSettings: View {
    @Bindable private var store = ProfileStore.shared

    var body: some View {
        SettingsPane {
            Section("Sleeping tabs") {
                Picker("Put unused tabs to sleep", selection: $store.settings.sleepTabsAfterMinutes) {
                    Text("Never").tag(0)
                    ForEach([15, 30, 60, 120, 240], id: \.self) { Text("After \($0) minutes").tag($0) }
                }
                Text("Sleeping tabs free memory and load again when selected. Tabs playing media are left awake. In Low Power Mode, unused tabs sleep after \(BrowserWindowModel.lowPowerSleepMinutes) minutes.")
                    .font(.caption).foregroundStyle(.secondary)
            }
            Section("Links") {
                LabeledContent("⌘-click or middle-click", value: "Opens the link in a new tab behind this one")
                LabeledContent("⇧⌘-click", value: "Opens the link in a new tab and shows it")
                LabeledContent("⌘1 to ⌘9", value: "Show the first nine tabs")
            }
        }
    }
}

private struct AppearanceSettings: View {
    @Bindable private var store = ProfileStore.shared

    var body: some View {
        SettingsPane {
            Section("Toolbar") {
                Toggle("Show Home button", isOn: $store.settings.showHomeButton)
                Toggle("Show Favourites button", isOn: $store.settings.showFavouritesButton)
                Toggle("Show Downloads button", isOn: $store.settings.showDownloadsButton)
                Toggle("Show Saker Sync button", isOn: $store.settings.showSyncButton)
                Toggle("Show favourites bar", isOn: $store.settings.showFavouritesBar)
                Text("With its button off, Downloads still appears while there are downloads in progress. The favourites bar also turns on and off with ⇧⌘B. Extensions are pinned to the toolbar from its Extensions menu.")
                    .font(.caption).foregroundStyle(.secondary)
            }
            Section("Address bar") {
                Toggle("Show full website address", isOn: $store.settings.showFullAddress)
                Text("Otherwise the bar shows only the website's name until you click it, as Safari does, so a long address can't hide which site you're on.")
                    .font(.caption).foregroundStyle(.secondary)
            }
            Section("Accessibility") {
                Picker("Never use font sizes smaller than", selection: $store.settings.minimumFontSize) {
                    Text("No minimum").tag(0)
                    ForEach([9, 10, 11, 12, 14, 16, 18, 20, 24], id: \.self) { Text("\($0) points").tag($0) }
                }
                Text("Applies to tabs opened after the change.").font(.caption).foregroundStyle(.secondary)
            }
        }
    }
}

private struct SearchSettings: View {
    @Bindable private var store = ProfileStore.shared

    var body: some View {
        SettingsPane {
            Section("Address bar searches") {
                SearchEngineSettings(settings: $store.settings)
                Text("Suggestions under the address bar come only from your history and favourites on this Mac; nothing you type is sent anywhere until you press Return.")
                    .font(.caption).foregroundStyle(.secondary)
            }
        }
    }
}

private struct PrivacySettings: View {
    @Bindable private var store = ProfileStore.shared
    @Environment(\.openWindow) private var openWindow

    var body: some View {
        SettingsPane {
            Section("Security") {
                Toggle("HTTPS-only mode", isOn: $store.settings.httpsOnly)
                Text("Pages are loaded over HTTPS. If a site has no secure version, Saker asks before opening it over HTTP. Servers on this Mac, and names ending in .local on your network, are not changed.")
                    .font(.caption).foregroundStyle(.secondary)
                Toggle("Warn about dangerous websites", isOn: $store.settings.warnAboutDangerousSites)
                Text("Before opening a site known for phishing or malware, Saker shows a warning. Addresses are checked with Apple's Safe Browsing service, which uses lists from Google or Tencent; Saker sends no data of its own. Applies to new tabs.")
                    .font(.caption).foregroundStyle(.secondary)
            }
            Section("Privacy") {
                Toggle("Prevent cross-site tracking", isOn: .constant(true)).disabled(true)
                Text("Always on: WebKit's tracking prevention limits cookies and storage that follow you across sites.")
                    .font(.caption).foregroundStyle(.secondary)
                Toggle("Ask websites not to sell or share my data", isOn: $store.settings.globalPrivacyControl)
                Text("Sends Global Privacy Control with every request. Some websites are required by law to honour it. Applies to new tabs.")
                    .font(.caption).foregroundStyle(.secondary)
            }
            Section("History") {
                HistoryRetentionControls(days: $store.settings.historyRetentionDays)
                Button("Clear Browsing Data…") { openWindow(id: "clear-data") }
            }
            Section("Media") {
                Toggle("Block videos and audio that play sound on their own", isOn: $store.settings.blockAutoplayWithSound)
                Text("Applies to tabs opened after the change. Muted videos can still play automatically.")
                    .font(.caption).foregroundStyle(.secondary)
            }
        }
    }
}

private struct UpdatesSettings: View {
    var body: some View {
        SettingsPane {
            SakerUpdatesView()
            Section {
                LabeledContent("This version", value: SakerVersion.display)
            }
        }
    }
}

private struct AdvancedSettings: View {
    @Bindable private var store = ProfileStore.shared

    var body: some View {
        SettingsPane {
            Section("Developer") {
                Toggle("Allow Web Inspector from Safari’s Develop menu", isOn: $store.settings.allowWebInspector)
                    .onChange(of: store.settings.allowWebInspector) { _, allowed in
                        // Open tabs follow at once.
                        for window in BrowserWindowModel.orderedOpenWindows() {
                            for tab in window.tabs { tab.webView.isInspectable = allowed }
                        }
                    }
                Text("View › View Source shows a page's HTML in Saker.").font(.caption).foregroundStyle(.secondary)
            }
        }
    }
}

private struct WebsitesSettings: View {
    private let store = ProfileStore.shared
    @State private var dataCount: Int?
    @State private var managingData = false

    var body: some View {
        Form {
            Section("When a website asks") {
                PermissionDefaultPicker(kind: .camera)
                PermissionDefaultPicker(kind: .microphone)
                PermissionDefaultPicker(kind: .notifications)
                PermissionDefaultPicker(kind: .popups)
                Text("Answers you remembered for a site, below, come first. Private windows never show notifications.")
                    .font(.caption).foregroundStyle(.secondary)
            }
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
            Section("Website data") {
                LabeledContent {
                    Button("Manage Website Data…") { managingData = true }
                } label: {
                    Text(dataCount.map { $0 == 0 ? "No websites are storing data" : "\($0) website\($0 == 1 ? "" : "s") storing data" } ?? "Websites storing data")
                }
                Text("Cookies, caches and other data websites keep on this Mac. Search the list and remove some or all of it.")
                    .font(.caption).foregroundStyle(.secondary)
            }
        }
        .formStyle(.grouped)
        .frame(height: 480)
        .task { dataCount = await WebsiteDataView.load().count }
        .sheet(isPresented: $managingData, onDismiss: { Task { dataCount = await WebsiteDataView.load().count } }) { WebsiteDataView() }
    }
}

/// Ask or Block for every site (pop-ups: Block or Allow).
private struct PermissionDefaultPicker: View {
    let kind: SitePermissionKind
    @Bindable private var store = ProfileStore.shared

    var body: some View {
        let title = kind.name.prefix(1).uppercased() + kind.name.dropFirst()
        if kind == .popups {
            Picker(title, selection: Binding(get: { store.settings.permissionDefaults[kind.rawValue] == true },
                                             set: { store.settings.permissionDefaults[kind.rawValue] = $0 ? true : nil })) {
                Text("Block and show a notice").tag(false)
                Text("Allow").tag(true)
            }
        } else {
            Picker(title, selection: Binding(get: { store.settings.permissionDefaults[kind.rawValue] == false },
                                             set: { store.settings.permissionDefaults[kind.rawValue] = $0 ? false : nil })) {
                Text("Ask").tag(false)
                Text("Block").tag(true)
            }
        }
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
                    Button("Favourites") { openWindow(id: "bookmarks") }
                    Button("History") { openWindow(id: "history") }
                    Button("Settings") { openSettings() }
                }
                Text("Favourites").font(.title2)
                let favourites = Array(store.bookmarks.prefix(8))
                if favourites.isEmpty {
                    Text("Add pages to Favourites with ⌘D or the star to keep them here.").foregroundStyle(.secondary)
                } else {
                    LazyVGrid(columns: [GridItem(.adaptive(minimum: 200), spacing: 10)], spacing: 10) {
                        ForEach(favourites) { bookmark in
                            Button {
                                tab.submitAddress(bookmark.url)
                            } label: {
                                HStack(spacing: 10) {
                                    SiteIcon(url: URL(string: bookmark.url))
                                    VStack(alignment: .leading, spacing: 2) {
                                        Text(bookmark.title).lineLimit(1)
                                        Text(BrowsingDataRules.stripped(bookmark.url)).font(.caption).foregroundStyle(.secondary).lineLimit(1)
                                    }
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
    @State private var downloads = true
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
                Toggle("List of downloads", isOn: $downloads)
                Toggle("Cookies and website data (signs you out of most websites)", isOn: $siteData)
                Toggle("Cached images and files", isOn: $cache)
            }
            .formStyle(.grouped)
            Text("Favourites and downloaded files are kept.").font(.caption).foregroundStyle(.secondary)
            HStack {
                Text(status).font(.callout).foregroundStyle(.secondary)
                Spacer()
                Button("Cancel") { dismissWindow(id: "clear-data") }
                    .keyboardShortcut(.cancelAction)
                Button("Clear Data", role: .destructive) { Task { await clear() } }
                    .keyboardShortcut(.defaultAction)
                    .disabled(working || !(history || downloads || siteData || cache))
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
        if downloads { DownloadManager.shared.forget { $0.started >= since } }
        var types = Set<String>()
        // Sites write the fetch cache themselves (the Cache API), so it goes with their data as well.
        if siteData { types.formUnion(WKWebsiteDataStore.allWebsiteDataTypes().subtracting([WKWebsiteDataTypeDiskCache, WKWebsiteDataTypeMemoryCache])) }
        if cache { types.formUnion(Self.cacheTypes) }
        if !types.isEmpty { await ActiveProfile.shared.websiteDataStore.removeData(ofTypes: types, modifiedSince: since) }
        if siteData { HTTPSignIns.clear(in: ActiveProfile.shared.websiteDataStore) }
        if siteData || cache { SiteIcons.shared.clear(since: since) }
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
        .frame(height: 480)
        .sheet(item: $editing) { card in AddressEditor(card: card) { editing = nil } }
        .onAppear { book.open() }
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
