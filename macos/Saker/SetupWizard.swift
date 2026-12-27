import AppKit
import SwiftUI

/// "Make Saker yours": first-launch setup in steps, as on Windows. It opens once in the first window, can be finished
/// later (it then stays closed and resumes at the same step from Saker › Set Up Saker…), and every step is optional.
///
/// PDFs open in the tab and downloads go to the Downloads folder, so the Windows PDF and download-folder choices
/// are left out. Extensions
/// come from the App Store, so the extension steps offer the Safari web extensions installed on this Mac.
struct SetupWizard: View {
    let done: () -> Void

    enum Step: Int, CaseIterable {
        case profile, data, search, passwords, adBlocking, extensions, startup, ready

        var title: String {
            switch self {
            case .profile: "Your profile"
            case .data: "Bring your data"
            case .search: "Search"
            case .passwords: "Passwords"
            case .adBlocking: "Ad blocking"
            case .extensions: "Useful extensions"
            case .startup: "Startup"
            case .ready: "Ready to browse"
            }
        }
    }

    @State private var step: Step
    @State private var provider: SearchProvider?
    @State private var restore: Bool
    @State private var importStatus = ""
    @State private var profileName = ActiveProfile.shared.name
    @State private var problem = ""
    @State private var busy: String?
    private let manager = ExtensionManager.shared

    init(done: @escaping () -> Void) {
        self.done = done
        let settings = ProfileStore.shared.settings
        // Finished setup starts again from the beginning; setup finished later resumes where it stopped.
        let resume = settings.setupDone && settings.setupStep == 0 ? 0 : settings.setupStep
        _step = State(initialValue: Step(rawValue: resume) ?? .profile)
        _provider = State(initialValue: settings.searchProvider)
        _restore = State(initialValue: settings.restoreSession)
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 14) {
            HStack(spacing: 14) {
                if let artwork = NSImage(named: "saker-about") {
                    Image(nsImage: artwork).resizable().scaledToFit().frame(width: 56, height: 56)
                        .accessibilityHidden(true)
                }
                VStack(alignment: .leading, spacing: 2) {
                    Text("Make Saker yours").font(.title2.bold())
                        .accessibilityAddTraits(.isHeader)
                    Text("Step \(step.rawValue + 1) of \(Step.allCases.count): \(step.title)").foregroundStyle(.secondary)
                }
            }
            ScrollView { content.frame(maxWidth: .infinity, alignment: .leading) }
                .frame(minHeight: 260, maxHeight: 360)
            HStack {
                if step != .ready {
                    Button("Finish later") { finishLater() }
                        .keyboardShortcut(.cancelAction)
                }
                Spacer()
                if !problem.isEmpty { Text(problem).font(.callout).foregroundStyle(.red).lineLimit(2) }
                if step != .profile { Button("Back") { move(by: -1) } }
                Button(step == .ready ? "Start browsing" : "Continue") { proceed() }
                    .keyboardShortcut(.defaultAction)
            }
        }
        .padding(24)
        .frame(width: 540)
        // VoiceOver hears which step is now showing.
        .onChange(of: step) { _, step in
            AccessibilityNotification.Announcement("Step \(step.rawValue + 1) of \(Step.allCases.count): \(step.title)").post()
        }
    }

    // MARK: Steps

    @ViewBuilder private var content: some View {
        VStack(alignment: .leading, spacing: 12) {
            switch step {
            case .profile:
                Text("Start with a profile of your own. Each profile keeps its browsing data, settings and extensions separate.")
                TextField("Name your profile", text: $profileName, prompt: Text("Personal, Work, or a name you like"))
                    .textFieldStyle(.roundedBorder)
                    .accessibilityLabel("Profile name")
                Text("Continue saves this name. You can create and switch profiles later from Saker › Profiles….")
                    .font(.caption).foregroundStyle(.secondary)
            case .data:
                Text("Bring your bookmarks, Reading List and history from another browser, or start fresh.")
                Text("For Safari, choose File › Export Browsing Data to File in Safari, then choose that ZIP file here. For Chrome or Edge, choose its profile folder to bring bookmarks, history and the search engine. Firefox exports bookmarks as an HTML file.")
                    .foregroundStyle(.secondary)
                HStack {
                    Button("Import Browsing Data…") { if let message = importBrowsingDataFromFile() { importStatus = message } }
                    Button("Import from Chrome or Edge…") { importFromChromiumWithAlert() }
                }
                if !importStatus.isEmpty { Text(importStatus).font(.callout) }
                Text("This step is optional. File › Import Browsing Data… stays available.")
                    .font(.caption).foregroundStyle(.secondary)
            case .search:
                Text("Choose where an address-bar search goes when you press Return.")
                Form { SearchProviderPicker(selection: $provider) }.formStyle(.grouped)
                Text("Continue saves your choice. You can change it later in Settings.")
                    .font(.caption).foregroundStyle(.secondary)
            case .passwords:
                Text("Bring your own password manager. Your passwords stay with the service you choose.")
                extensionList(.passwordManager, none: "No password manager’s Safari extension is installed on this Mac.")
            case .adBlocking:
                Text("Choose one ad blocker, or continue without one. Running several blockers together can cause conflicts.")
                extensionList(.adBlocker, none: "No ad blocker’s Safari extension is installed on this Mac.")
            case .extensions:
                Text("Extensions for everyday browsing. Each one shows what it can access before it turns on.")
                extensionList(.other, none: "No other Safari extensions are installed on this Mac.")
            case .startup:
                Text("Choose how Saker starts.")
                Toggle("Restore previous tabs and windows when Saker starts", isOn: $restore)
                Text("Continue saves this choice. You can change it in Settings.").font(.caption).foregroundStyle(.secondary)
            case .ready:
                Text("Saker is ready. You can open setup again from Saker › Set Up Saker…, or change these choices in Settings.")
                summary
            }
        }
    }

    private func extensionList(_ kind: ExtensionKind, none: String) -> some View {
        let items = manager.available.filter { ExtensionKind(of: $0) == kind }
        let installedNames = manager.available.map { ($0.displayName + " " + $0.appName).lowercased() }
        let suggestions = SetupCatalog.items(kind).filter { item in !installedNames.contains { $0.contains(item.match) } }
        return VStack(alignment: .leading, spacing: 10) {
            if items.isEmpty {
                Text(none).foregroundStyle(.secondary)
                    .onAppear { manager.refreshAvailable() }
            } else {
                ForEach(items) { item in
                    ExtensionRow(item: item, busy: $busy)
                    Divider()
                }
            }
            if !suggestions.isEmpty {
                Text("From the App Store").font(.headline).padding(.top, 4)
                ForEach(Self.grouped(suggestions), id: \.title) { group in
                    if !group.title.isEmpty {
                        Text(group.title).font(.subheadline.bold()).foregroundStyle(.secondary).padding(.top, 2)
                            .accessibilityAddTraits(.isHeader)
                    }
                    ForEach(group.items) { item in
                        HStack(alignment: .firstTextBaseline) {
                            VStack(alignment: .leading, spacing: 2) {
                                Text(item.paid ? "\(item.name) · Paid" : item.name)
                                Text(item.summary).font(.caption).foregroundStyle(.secondary)
                            }
                            Spacer()
                            Button("View in App Store") { NSWorkspace.shared.open(item.storeURL) }
                                .accessibilityLabel("View \(item.name) in the App Store")
                        }
                    }
                }
            }
            HStack {
                Button("More Safari Extensions…") { NSWorkspace.shared.open(SetupCatalog.storeGallery) }
                    .help("Opens the App Store's Safari extensions page")
                Button("Firefox Add-ons…") { BrowserWindowModel.handleOpen([SetupCatalog.firefoxAddOns]) }
                    .help("Opens addons.mozilla.org in a tab; on an extension’s page, choose Add to Saker")
            }
            .padding(.top, 4)
            Text("Safari extensions are installed from the App Store, then turned on here or in Settings › Extensions. Compatibility varies: extensions that need their own app may not fully work in Saker. Firefox extensions from addons.mozilla.org install straight into Saker: on an extension’s page, choose Add to Saker.")
                .font(.caption).foregroundStyle(.secondary)
        }
    }

    /// Suggestions under their headings, in catalogue order.
    private static func grouped(_ items: [SetupCatalog]) -> [(title: String, items: [SetupCatalog])] {
        var groups: [(title: String, items: [SetupCatalog])] = []
        for item in items {
            if let index = groups.firstIndex(where: { $0.title == item.group }) { groups[index].items.append(item) }
            else { groups.append((item.group, [item])) }
        }
        return groups
    }

    private var summary: some View {
        let settings = ProfileStore.shared.settings
        let turnedOn = manager.available.filter { manager.context(for: $0) != nil }.map(\.displayName)
        return VStack(alignment: .leading, spacing: 8) {
            row("Profile", ActiveProfile.shared.name)
            row("Search", settings.searchName ?? "Addresses only")
            row("Startup", settings.restoreSession ? "Restore previous tabs" : "Start with a new window")
            row("Extensions", turnedOn.isEmpty ? "None turned on" : turnedOn.joined(separator: ", "))
            if !importStatus.isEmpty { row("Imported", importStatus) }
        }
    }

    private func row(_ label: String, _ value: String) -> some View {
        HStack(alignment: .firstTextBaseline) {
            Text(label).bold().frame(width: 90, alignment: .leading)
            Text(value).foregroundStyle(.secondary)
        }
    }

    // MARK: Moving between steps

    private func proceed() {
        var settings = ProfileStore.shared.settings
        problem = ""
        switch step {
        case .profile:
            do {
                if profileName != ActiveProfile.shared.name { try ActiveProfile.shared.rename(ActiveProfile.shared.id, to: profileName) }
            } catch {
                problem = error.localizedDescription
                return
            }
        case .search:
            // A custom engine chosen in Settings stays chosen unless a different provider is picked here.
            if provider != settings.searchProvider || settings.customSearchEngineID == nil {
                settings.searchProvider = provider
                settings.customSearchEngineID = nil
            }
        case .startup: settings.restoreSession = restore
        case .ready:
            settings.setupDone = true
            settings.setupStep = 0
            ProfileStore.shared.settings = settings
            done()
            return
        default: break
        }
        ProfileStore.shared.settings = settings
        move(by: 1)
    }

    private func move(by offset: Int) {
        guard let next = Step(rawValue: step.rawValue + offset) else { return }
        step = next
    }

    /// Closes setup and remembers the step; it does not open again by itself.
    private func finishLater() {
        var settings = ProfileStore.shared.settings
        settings.setupDone = true
        settings.setupStep = step.rawValue
        ProfileStore.shared.settings = settings
        done()
    }
}

/// Which setup step an installed extension belongs to, by its name (Safari extensions carry no category).
enum ExtensionKind {
    case passwordManager, adBlocker, other

    private static let passwordManagers = ["1password", "bitwarden", "proton pass", "keeper", "dashlane", "lastpass",
                                           "nordpass", "enpass", "roboform", "strongbox", "keepassxc"]
    private static let adBlockers = ["ublock", "adguard", "adblock", "ghostery", "wipr", "1blocker", "magic lasso"]

    init(of item: AvailableExtension) {
        let name = (item.displayName + " " + item.appName).lowercased()
        if Self.passwordManagers.contains(where: name.contains) { self = .passwordManager }
        else if Self.adBlockers.contains(where: name.contains) { self = .adBlocker }
        else { self = .other }
    }
}

/// Well-known Safari web extensions to suggest, as Windows' first-launch catalogue does. Fixed App Store pages only
/// (IDs checked with Apple's lookup service on 2026-11-30 and 2026-12-05); Saker never installs anything itself.
/// Safari content blockers (AdGuard, 1Blocker, Wipr, Hush) are left out: Saker runs Safari web extensions only.
struct SetupCatalog: Identifiable {
    let name: String
    let summary: String
    let kind: ExtensionKind
    /// Lower-case text found in the installed app's or extension's name.
    let match: String
    let appID: Int
    /// Sold on the App Store rather than free to download.
    var paid = false
    /// A heading for the everyday-extensions step.
    var group = ""

    var id: Int { appID }
    var storeURL: URL { URL(string: "macappstore://apps.apple.com/app/id\(appID)")! }

    /// Apple's own App Store page of Safari extensions, for finding more than the catalogue lists.
    static let storeGallery = URL(string: "macappstore://apps.apple.com/story/id1377753262")!
    /// Extensions on addons.mozilla.org, where an extension's page offers Add to Saker.
    static let firefoxAddOns = URL(string: "https://addons.mozilla.org/firefox/extensions/")!

    static let all: [SetupCatalog] = [
        // Password managers
        .init(name: "1Password for Safari", summary: "Use your 1Password account. Works best with the 1Password app.",
              kind: .passwordManager, match: "1password", appID: 1569813296),
        .init(name: "Bitwarden", summary: "An open-source password manager for your devices.",
              kind: .passwordManager, match: "bitwarden", appID: 1352778147),
        .init(name: "Proton Pass for Safari", summary: "Passwords and email aliases with your Proton account.",
              kind: .passwordManager, match: "proton pass", appID: 6502835663),
        .init(name: "Dashlane", summary: "Passwords, passkeys and secure notes with your Dashlane account.",
              kind: .passwordManager, match: "dashlane", appID: 517914548),
        .init(name: "LastPass for Safari", summary: "Fill and save passwords with your LastPass account.",
              kind: .passwordManager, match: "lastpass", appID: 6504626762),
        .init(name: "Keeper", summary: "Passwords and passkeys in Keeper's encrypted vault.",
              kind: .passwordManager, match: "keeper", appID: 414781829),
        .init(name: "NordPass", summary: "Passwords, passkeys and cards with your NordPass account.",
              kind: .passwordManager, match: "nordpass", appID: 6443917910),
        .init(name: "RoboForm", summary: "Fill passwords and forms with your RoboForm account.",
              kind: .passwordManager, match: "roboform", appID: 1464513335),
        // Ad blockers
        .init(name: "uBlock Origin Lite", summary: "Block ads and trackers with filter lists.",
              kind: .adBlocker, match: "ublock", appID: 6745342698),
        .init(name: "Ghostery", summary: "Block ads and trackers, with privacy statistics.",
              kind: .adBlocker, match: "ghostery", appID: 6504861501),
        // Everyday extensions
        .init(name: "Super Agent", summary: "Answer cookie banners automatically with the choices you set.",
              kind: .other, match: "super agent", appID: 1568262835, group: "Privacy and annoyances"),
        .init(name: "Consent-O-Matic", summary: "Fill in cookie consent pop-ups for you, from Aarhus University.",
              kind: .other, match: "consent-o-matic", appID: 1606897889, group: "Privacy and annoyances"),
        .init(name: "StopTheMadness Pro", summary: "Stop websites interfering with copy, paste, right-click and more.",
              kind: .other, match: "stopthemadness", appID: 6471380298, paid: true, group: "Privacy and annoyances"),
        .init(name: "SponsorBlock for Safari", summary: "Skip community-marked sponsor segments in YouTube videos.",
              kind: .other, match: "sponsorblock", appID: 1573461917, paid: true, group: "Video and social"),
        .init(name: "Vinegar", summary: "Play YouTube in the standard video player, without its ads.",
              kind: .other, match: "vinegar", appID: 1591303229, paid: true, group: "Video and social"),
        .init(name: "Sink It for Reddit", summary: "A cleaner, customisable Reddit.",
              kind: .other, match: "sink it", appID: 6449873635, group: "Video and social"),
        .init(name: "Grammarly", summary: "Spelling, grammar and tone suggestions as you write.",
              kind: .other, match: "grammarly", appID: 1462114288, group: "Writing and language"),
        .init(name: "Immersive Translate", summary: "Show translations beside the original text of a page.",
              kind: .other, match: "immersive translate", appID: 6447957425, group: "Writing and language"),
        .init(name: "Save to Raindrop.io", summary: "Save pages to your Raindrop.io bookmarks.",
              kind: .other, match: "raindrop", appID: 1549370672, group: "Reading and saving"),
        .init(name: "Save to Reader", summary: "Save pages to Readwise Reader to read later.",
              kind: .other, match: "save to reader", appID: 1640236961, group: "Reading and saving"),
        .init(name: "Obsidian Web Clipper", summary: "Clip pages into your Obsidian notes.",
              kind: .other, match: "obsidian", appID: 6720708363, group: "Reading and saving"),
        .init(name: "Wayback Machine", summary: "Find archived copies of pages, and save new ones, from the Internet Archive.",
              kind: .other, match: "wayback", appID: 1472432422, group: "Reading and saving"),
        .init(name: "Dark Reader for Safari", summary: "Choose adjustable dark colours for websites.",
              kind: .other, match: "dark reader", appID: 1438243180, paid: true, group: "Customising websites"),
        .init(name: "Noir", summary: "Dark mode for every website, following your Mac's appearance.",
              kind: .other, match: "noir", appID: 1592917505, paid: true, group: "Customising websites"),
        .init(name: "Userscripts", summary: "Run your own scripts and styles on websites. Open source.",
              kind: .other, match: "userscripts", appID: 1463298887, group: "Customising websites"),
        .init(name: "Tampermonkey", summary: "Install and manage user scripts.",
              kind: .other, match: "tampermonkey", appID: 6738342400, paid: true, group: "Customising websites"),
    ]

    static func items(_ kind: ExtensionKind) -> [SetupCatalog] { all.filter { $0.kind == kind } }
}
