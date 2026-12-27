import AppKit
import SwiftUI
import WebKit

/// Toolbar buttons for turned-on extensions: icon and badge; clicking runs the action or opens its popup.
struct ExtensionToolbar: View {
    let model: BrowserWindowModel
    private let manager = ExtensionManager.shared

    /// In a private window, only extensions the user allowed there.
    static func contexts(in model: BrowserWindowModel) -> [WKWebExtensionContext] {
        ExtensionManager.shared.contexts.filter { !model.isPrivate || $0.hasAccessToPrivateData }
    }

    static func isPinned(_ context: WKWebExtensionContext) -> Bool {
        !ProfileStore.shared.settings.unpinnedExtensions.contains(context.uniqueIdentifier)
    }

    /// The address bar's width in a window this wide. It sits in the middle, so the wider side counts twice.
    nonisolated static func addressWidth(window: CGFloat, extensions: Int, pinned: Int) -> CGFloat {
        let buttons: CGFloat = 200 + (extensions > 0 ? 48 + 38 * CGFloat(pinned) : 0)
        return min(640, max(240, window - 2 * max(buttons, 210) - 90))
    }

    static func setPinned(_ context: WKWebExtensionContext, _ pinned: Bool) {
        var unpinned = ProfileStore.shared.settings.unpinnedExtensions.filter { $0 != context.uniqueIdentifier }
        if !pinned { unpinned.append(context.uniqueIdentifier) }
        ProfileStore.shared.settings.unpinnedExtensions = unpinned
    }

    var body: some View {
        HStack(spacing: 10) {
            // Pinned extensions have their own buttons; all of them are in the Extensions menu.
            ForEach(Self.contexts(in: model).filter(Self.isPinned), id: \.uniqueIdentifier) { context in
                ExtensionButton(context: context, tab: model.selectedTab, revision: manager.actionRevision)
            }
            if !Self.contexts(in: model).isEmpty {
                ExtensionsMenuButton(model: model)
            }
        }
        .padding(.horizontal, 6)
    }
}

/// The puzzle piece: every extension, to run, pin or unpin, or open its options; and Manage Extensions.
private struct ExtensionsMenuButton: View {
    let model: BrowserWindowModel
    @State private var showing = false
    @Environment(\.openSettings) private var openSettings
    private let manager = ExtensionManager.shared

    private var unpinned: [WKWebExtensionContext] {
        ExtensionToolbar.contexts(in: model).filter { !ExtensionToolbar.isPinned($0) }
    }

    /// An unpinned extension asking for attention (a badge) shows a dot on the puzzle piece.
    private var hasBadge: Bool {
        _ = manager.actionRevision
        return unpinned.contains { !($0.action(for: model.selectedTab)?.badgeText ?? "").isEmpty }
    }

    var body: some View {
        Button { showing.toggle() } label: {
            ZStack(alignment: .topTrailing) {
                Image(systemName: "puzzlepiece.extension")
                if hasBadge { Circle().fill(.red).frame(width: 6, height: 6).offset(x: 3, y: -2) }
            }
            .frame(width: 28, height: 28)
        }
        .buttonStyle(.borderless)
        .help("Extensions")
        .accessibilityLabel(hasBadge ? "Extensions, one needs attention" : "Extensions")
        // Popups of unpinned extensions point at the puzzle piece.
        .background(MenuAnchors(contexts: unpinned))
        .popover(isPresented: $showing, arrowEdge: .bottom) { panel }
    }

    private var panel: some View {
        VStack(alignment: .leading, spacing: 0) {
            Text("Extensions").font(.headline).padding(12)
            Divider()
            ForEach(ExtensionToolbar.contexts(in: model), id: \.uniqueIdentifier) { context in
                row(context)
            }
            Divider()
            Button("Manage Extensions…") {
                showing = false
                SettingsView.show(.extensions, using: openSettings)
            }
            .buttonStyle(.borderless)
            .padding(12)
        }
        .frame(width: 300)
    }

    private func row(_ context: WKWebExtensionContext) -> some View {
        let name = context.webExtension.shownName
        let icon = context.webExtension.icon(for: CGSize(width: 16, height: 16))
        let pinned = ExtensionToolbar.isPinned(context)
        return HStack(spacing: 8) {
            Button {
                showing = false
                DispatchQueue.main.async { ExtensionManager.shared.performAction(context) }
            } label: {
                HStack(spacing: 8) {
                    if let icon { Image(nsImage: icon).resizable().frame(width: 16, height: 16) }
                    else { Image(systemName: "puzzlepiece.extension") }
                    Text(name).lineLimit(1)
                    Spacer()
                }
                .contentShape(Rectangle())
            }
            .buttonStyle(.plain)
            .help("Open \(name)")
            if context.optionsPageURL != nil {
                Button("Options", systemImage: "gearshape") {
                    showing = false
                    Task { try? await manager.webExtensionController(manager.controller, openOptionsPageFor: context) }
                }
                .labelStyle(.iconOnly).buttonStyle(.borderless)
                .help("\(name) options")
            }
            Button(pinned ? "Unpin from Toolbar" : "Pin to Toolbar", systemImage: pinned ? "pin.fill" : "pin") {
                ExtensionToolbar.setPinned(context, !pinned)
            }
            .labelStyle(.iconOnly).buttonStyle(.borderless)
            .help(pinned ? "Unpin \(name) from the toolbar" : "Pin \(name) to the toolbar")
        }
        .padding(.horizontal, 12).padding(.vertical, 6)
    }
}

private struct MenuAnchors: NSViewRepresentable {
    let contexts: [WKWebExtensionContext]

    func makeNSView(context: Context) -> NSView { NSView() }

    func updateNSView(_ view: NSView, context: Context) {
        let contexts = self.contexts
        DispatchQueue.main.async {
            for extensionContext in contexts {
                ExtensionManager.shared.registerAnchor(view, for: extensionContext, window: view.window)
            }
        }
    }
}

private struct ExtensionButton: View {
    let context: WKWebExtensionContext
    let tab: BrowserTab?
    /// Changes whenever WebKit updates an action (icon, badge, label), so the button redraws.
    let revision: Int

    var body: some View {
        let action = context.action(for: tab)
        let name = action?.label.isEmpty == false ? ExtensionName.clean(action!.label) : context.webExtension.shownName
        let icon = action?.icon(for: CGSize(width: 16, height: 16)) ?? context.webExtension.icon(for: CGSize(width: 16, height: 16))
        Button {
            ExtensionManager.shared.performAction(context)
        } label: {
            ZStack(alignment: .bottomTrailing) {
                if let icon {
                    Image(nsImage: icon).resizable().frame(width: 16, height: 16)
                } else {
                    Image(systemName: "puzzlepiece.extension")
                }
                if let badge = action?.badgeText, !badge.isEmpty {
                    Text(badge)
                        .font(.system(size: 8, weight: .bold))
                        .padding(.horizontal, 2)
                        .background(.red, in: Capsule())
                        .foregroundStyle(.white)
                        .offset(x: 6, y: 5)
                }
            }
            .frame(width: 28, height: 28)
        }
        .buttonStyle(.borderless)
        .disabled(action?.isEnabled == false)
        .help(name)
        .accessibilityLabel(name + ((action?.badgeText ?? "").isEmpty ? "" : ", " + (action?.badgeText ?? "")))
        .background(PopupAnchor(context: context))
    }
}

/// An invisible view under each extension button, so its popup can point at the button.
private struct PopupAnchor: NSViewRepresentable {
    let context: WKWebExtensionContext

    func makeNSView(context: Context) -> AnchorView {
        let view = AnchorView()
        view.extensionContext = self.context
        return view
    }

    func updateNSView(_ view: AnchorView, context: Context) {
        view.extensionContext = self.context
        view.register()
    }

    final class AnchorView: NSView {
        weak var extensionContext: WKWebExtensionContext?
        override func viewDidMoveToWindow() {
            super.viewDidMoveToWindow()
            register()
        }
        func register() {
            guard let extensionContext, let window else { return }
            ExtensionManager.shared.registerAnchor(self, for: extensionContext, window: window)
        }
    }
}

/// Settings › Extensions: Safari web extensions found in apps on this Mac, and extensions added from Firefox packages.
struct ExtensionsSettings: View {
    private let manager = ExtensionManager.shared
    @State private var busy: String?

    var body: some View {
        Form {
            if !SyncManager.isTesting, !SyncManager.shared.extensionSuggestions.isEmpty {
                SyncedExtensionSuggestions(busy: $busy)
            }
            Section {
                if manager.available.filter({ !$0.fromFile }).isEmpty {
                    Text("No Safari web extensions were found in Applications. Install one from the App Store and it appears here.")
                        .foregroundStyle(.secondary)
                }
                ForEach(manager.available.filter { !$0.fromFile }) { item in
                    ExtensionRow(item: item, busy: $busy)
                }
                Button("Find in the App Store") { NSWorkspace.shared.open(SetupCatalog.storeGallery) }
                    .help("Opens the App Store's Safari extensions page")
            } header: {
                Text("Safari web extensions on this Mac")
            } footer: {
                VStack(alignment: .leading, spacing: 4) {
                    if let error = manager.lastError { Text(error).foregroundStyle(.red) }
                    Text("Safari web extensions run in Saker through the system WebKit, but cannot reach their own app (only Safari can load it).")
                        .foregroundStyle(.secondary)
                }
                .font(.caption)
            }
            Section {
                ForEach(manager.available.filter(\.fromFile)) { item in
                    ExtensionRow(item: item, busy: $busy)
                }
                if !manager.hasOnePassword {
                    Button("Get 1Password…") {
                        busy = "listing"
                        Task { await manager.installFromListing(.onePassword); busy = nil }
                    }
                    .disabled(busy != nil)
                    .help("Downloads 1Password’s Firefox extension from addons.mozilla.org; it can unlock with the 1Password app")
                }
                if manager.available.contains(where: \.fromFile) {
                    HStack {
                        Button("Check for Updates") {
                            busy = "updates"
                            Task { await manager.checkForUpdates(interactive: true); busy = nil }
                        }
                        .disabled(busy != nil)
                        if let message = manager.updateMessage {
                            Text(message).font(.caption).foregroundStyle(.secondary)
                        }
                    }
                }
                HStack {
                    Button("Find on Firefox Add-ons") {
                        BrowserWindowModel.handleOpen([SetupCatalog.firefoxAddOns])
                    }
                    .help("Opens addons.mozilla.org in a tab; on an extension’s page, choose Add to Saker")
                    Button("Add from File…") {
                        busy = "file"
                        Task { await manager.installFromFile(); busy = nil }
                    }
                    .disabled(busy != nil)
                }
            } header: {
                Text("Firefox extensions")
            } footer: {
                Text("Add these from addons.mozilla.org or from a package file (.xpi). On an extension’s page on addons.mozilla.org, choose Add to Saker. Saker downloads the package from Mozilla, checks it and shows you its permissions before installing it. Extensions from addons.mozilla.org can talk to their desktop app, such as 1Password, and they update automatically. If an update asks for new access, Saker shows you first.")
                    .font(.caption).foregroundStyle(.secondary)
            }
        }
        .formStyle(.grouped)
        .frame(height: 480)
        .onAppear { manager.refreshAvailable() }
    }
}

/// Extensions the user has on other devices that this one didn't install by itself (Saker Sync, spec 5.10), and why.
/// Installing here goes through the usual download and permission review; Safari ones through Turn On or the App Store.
private struct SyncedExtensionSuggestions: View {
    @Binding var busy: String?
    private var sync = SyncManager.shared
    private let manager = ExtensionManager.shared

    init(busy: Binding<String?>) { _busy = busy }

    var body: some View {
        Section {
            ForEach(sync.extensionSuggestions) { suggestion in
                HStack {
                    VStack(alignment: .leading) {
                        Text(suggestion.name)
                        Text(suggestion.kind == .firefox ? "Firefox extension from addons.mozilla.org" : "Safari web extension")
                            .font(.caption).foregroundStyle(.secondary)
                        if let problem = sync.addOnProblem(suggestion) { Text(problem).font(.caption).foregroundStyle(.orange) }
                    }
                    Spacer()
                    action(for: suggestion)
                    Button {
                        sync.dismissSuggestion(suggestion)
                    } label: {
                        Image(systemName: "xmark.circle.fill").foregroundStyle(.secondary)
                    }
                    .buttonStyle(.plain)
                    .help("Don’t suggest this on this Mac")
                    .accessibilityLabel("Dismiss \(suggestion.name)")
                }
            }
        } header: {
            Text("From your other devices")
        } footer: {
            Text("These are on your other devices but not on this Mac. You review an extension's permissions before it is installed from here. Safari extensions come from the App Store.")
                .font(.caption).foregroundStyle(.secondary)
        }
    }

    @ViewBuilder private func action(for suggestion: SyncExtensionSuggestion) -> some View {
        switch suggestion.kind {
        case .firefox:
            Button("Install…") {
                busy = suggestion.id
                Task { await sync.act(on: suggestion); busy = nil }
            }
            .disabled(busy != nil)
            .accessibilityLabel("Install \(suggestion.name)")
        case .safari:
            if manager.availableSafariExtension(bundleID: suggestion.extensionID) != nil {
                Button("Turn On…") {
                    busy = suggestion.id
                    Task { await sync.act(on: suggestion); busy = nil }
                }
                .disabled(busy != nil)
                .accessibilityLabel("Turn on \(suggestion.name)")
            } else if suggestion.appStore != nil {
                Button("Get in the App Store") { Task { await sync.act(on: suggestion) } }
                    .accessibilityLabel("Get \(suggestion.name) in the App Store")
            } else {
                Text("Install its app from the App Store").font(.caption).foregroundStyle(.secondary)
            }
        }
    }
}

struct ExtensionRow: View {
    let item: AvailableExtension
    @Binding var busy: String?
    private let manager = ExtensionManager.shared

    private func confirmRemove() {
        let alert = NSAlert()
        alert.messageText = "Remove “\(item.displayName)”?"
        alert.informativeText = "Its files and the data it stored in Saker are deleted."
        alert.addButton(withTitle: "Remove")
        alert.addButton(withTitle: "Cancel")
        if alert.runModal() == .alertFirstButtonReturn { manager.remove(item) }
    }

    private func showSites(_ access: ExtensionAccess) {
        let alert = NSAlert()
        alert.messageText = "Websites “\(item.displayName)” can access"
        alert.accessoryView = access.siteList
        alert.runModal()
    }

    var body: some View {
        let context = manager.context(for: item)
        let record = manager.record(for: item)
        VStack(alignment: .leading, spacing: 6) {
            Toggle(isOn: Binding(get: { context != nil }, set: { on in
                if on {
                    busy = item.id
                    Task { await manager.turnOn(item); busy = nil }
                } else {
                    manager.turnOff(item)
                }
            })) {
                VStack(alignment: .leading) {
                    Text(item.displayName)
                    Text("From \(item.appName)").font(.caption).foregroundStyle(.secondary)
                }
            }
            .disabled(busy == item.id)
            if let context {
                Toggle("Allow in private windows", isOn: Binding(get: { record?.privateWindows == true },
                                                                  set: { manager.setPrivateWindows($0, for: item) }))
                    .font(.callout)
                    .accessibilityLabel("Allow \(item.displayName) in private windows")
                let access = ExtensionAccess(sites: Set(context.currentPermissionMatchPatterns.map(\.string)),
                                             keyword: manager.approvedAccess(for: context)?.keyword)
                Text("Website access: " + (access.sites.isEmpty ? "none" : access.siteSummary))
                    .font(.caption).foregroundStyle(.secondary)
                if access.shortensSites {
                    Button("Show All Websites…") { showSites(access) }
                        .accessibilityLabel("Show all websites \(item.displayName) can access")
                }
                if let keyword = access.keyword {
                    Text("Address-bar keyword: \(ExtensionName.clean(keyword))").font(.caption).foregroundStyle(.secondary)
                }
                if context.optionsPageURL != nil {
                    Button("Options…") {
                        Task { try? await manager.webExtensionController(manager.controller, openOptionsPageFor: context) }
                    }
                    .accessibilityLabel("\(item.displayName) options")
                }
            }
            if item.fromFile {
                Button("Remove…", role: .destructive) { confirmRemove() }
                    .accessibilityLabel("Remove \(item.displayName)")
            }
        }
    }
}
