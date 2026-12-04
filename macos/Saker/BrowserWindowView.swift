import SwiftUI

/// A browser window. Its model is made once, when the window first appears: the first window of a launch takes the
/// saved session and opens one more window for each other saved window.
struct BrowserWindowView: View {
    let restoreIndex: Int?
    var isPrivate = false
    @State private var model: BrowserWindowModel?
    @Environment(\.openWindow) private var openWindow

    @MainActor private static var restoredWindows: [SessionSnapshot.Window] = []

    var body: some View {
        if let model {
            BrowserWindowContent(model: model)
        } else {
            Color.clear
                .frame(minWidth: 480, minHeight: 320)
                .onAppear(perform: makeModel)
        }
    }

    private func makeModel() {
        BrowserWindowModel.openBrowserWindow = { [openWindow] in openWindow(id: "browser") }
        BrowserWindowModel.openPrivateWindow = { [openWindow] in openWindow(id: "private") }
        if isPrivate {
            model = BrowserWindowModel(isPrivate: true)
            return
        }
        if let restoreIndex {
            let saved = Self.restoredWindows.indices.contains(restoreIndex) ? Self.restoredWindows[restoreIndex] : nil
            model = BrowserWindowModel(restoring: saved)
            return
        }
        let saved = ProfileStore.shared.takeRestoredSession()
        guard let first = saved.first else {
            model = BrowserWindowModel()
            return
        }
        Self.restoredWindows = saved
        model = BrowserWindowModel(restoring: first)
        for index in saved.indices.dropFirst() { openWindow(id: "browser", value: index) }
    }
}

private struct BrowserWindowContent: View {
    let model: BrowserWindowModel

    var body: some View {
        VStack(spacing: 0) {
            TabStrip(model: model)
            Divider()
            if let tab = model.selectedTab, tab.findVisible {
                FindBar(tab: tab)
                Divider()
            }
            HStack(spacing: 0) {
            if let sidebar = model.sidebar {
                ExtensionSidebarView(sidebar: sidebar, model: model)
                    .frame(width: 320)
                Divider()
            }
            ZStack(alignment: .top) {
                if let tab = model.selectedTab {
                    WebViewHost(webView: tab.webView)
                    if tab.showsStartPage {
                        StartPageView(tab: tab)
                    }
                    if let failure = tab.failure {
                        FailureBar(failure: failure) { tab.reload() }
                    } else if let blocked = tab.blockedPopup {
                        PopupBar(blocked: blocked, tab: tab)
                    } else if !model.isPrivate, let slug = tab.url.flatMap(AMO.listingSlug), tab.dismissedListing != slug {
                        ExtensionListingBar(slug: slug, tab: tab)
                    }
                    if tab.isLoading {
                        ProgressView(value: tab.progress)
                            .progressViewStyle(.linear)
                            .frame(height: 2)
                            .accessibilityLabel("Loading")
                    }
                }
            }
            .overlay(alignment: .bottomLeading) { status }
            }
        }
        .frame(minWidth: 480, minHeight: 320)
        .background(WindowAccessor(model: model))
        .toolbar { toolbar }
        .toolbarBackground(ExtensionSurfaces.shared.theme?.toolbar ?? Color.clear, for: .windowToolbar)
        .toolbarBackgroundVisibility(ExtensionSurfaces.shared.theme?.toolbar == nil ? .automatic : .visible, for: .windowToolbar)
        .navigationTitle((model.isPrivate ? "Private — " : ActiveProfile.shared.showsName ? ActiveProfile.shared.name + " — " : "")
                         + (model.selectedTab?.displayTitle ?? "Saker"))
        .focusedSceneValue(model)
        // Links and files from other apps open as tabs in an existing ordinary window rather than a new one.
        .handlesExternalEvents(preferring: model.isPrivate ? [] : ["*"], allowing: ["*"])
        .onOpenURL { url in
            browserLog.debug("Open request delivered to a window")
            BrowserWindowModel.handleOpen([url], in: model)
        }
        .sheet(isPresented: Binding(get: { model.showsSetup || (model.isFirstWindow && !model.isPrivate && !ProfileStore.shared.settings.setupDone) },
                                    set: { if !$0 { model.showsSetup = false } })) {
            SetupWizard { model.showsSetup = false; model.focusAddressBar() }
        }
        .sheet(item: Binding(get: { model.bookmarkDraft }, set: { model.bookmarkDraft = $0 })) { draft in
            BookmarkEditor(draft: draft) { model.bookmarkDraft = nil }
        }
        .onChange(of: model.selectedTabID) {
            // A blank tab, or one whose address was being typed, gets the address bar; otherwise the page gets focus.
            guard let tab = model.selectedTab else { return }
            if tab.isEditingAddress || (tab.displayAddress.isEmpty && !tab.openedByPage) { model.focusAddressBar() }
            else { tab.webView.window?.makeFirstResponder(tab.webView) }
        }
    }

    @ToolbarContentBuilder
    private var toolbar: some ToolbarContent {
        ToolbarItemGroup(placement: .navigation) {
            Button("Back", systemImage: "chevron.left") { model.selectedTab?.goBack() }
                .disabled(model.selectedTab?.canGoBack != true)
            Button("Forward", systemImage: "chevron.right") { model.selectedTab?.goForward() }
                .disabled(model.selectedTab?.canGoForward != true)
        }
        ToolbarItem(placement: .principal) {
            HStack(spacing: 4) {
                if let tab = model.selectedTab { ConnectionButton(tab: tab, model: model) }
                addressField.frame(minWidth: 240, idealWidth: 640, maxWidth: 800)
            }
        }
        ToolbarItem(placement: .primaryAction) {
            if let tab = model.selectedTab, abs(tab.zoom - 1) > 0.001 {
                Button("\(Int((tab.zoom * 100).rounded()))%") { tab.resetZoom() }
                    .help("Reset zoom (⌘0)")
                    .accessibilityLabel("Zoom \(Int((tab.zoom * 100).rounded())) percent, reset")
            }
        }
        ToolbarItem(placement: .primaryAction) {
            ExtensionToolbar(model: model)
        }
        ToolbarItem(placement: .primaryAction) {
            let bookmarked = ProfileStore.shared.bookmark(for: model.selectedTab?.url) != nil
            Button(bookmarked ? "Edit Bookmark" : "Bookmark This Page", systemImage: bookmarked ? "star.fill" : "star") {
                model.bookmarkCurrentPage()
            }
            .help(bookmarked ? "Edit Bookmark (⌘D)" : "Bookmark This Page (⌘D)")
            .disabled(!model.canBookmark)
        }
        ToolbarItem(placement: .primaryAction) {
            DownloadsButton(model: model)
        }
        ToolbarItem(placement: .primaryAction) {
            if model.selectedTab?.isLoading == true {
                Button("Stop", systemImage: "xmark") { model.selectedTab?.stopLoading() }
            } else {
                Button("Reload", systemImage: "arrow.clockwise") { model.selectedTab?.reload() }
                    .disabled(model.selectedTab == nil)
            }
        }
    }

    private var addressField: some View {
        AddressField(tab: model.selectedTab, focusRequest: model.addressFocusRequest)
    }

    @ViewBuilder
    private var status: some View {
        if let message = model.selectedTab?.statusMessage {
            Text(message)
                .font(.callout)
                .padding(.horizontal, 10)
                .padding(.vertical, 6)
                .background(.regularMaterial, in: RoundedRectangle(cornerRadius: 6))
                .padding(8)
                .accessibilityAddTraits(.updatesFrequently)
        }
    }
}

/// Windows' error bar: what went wrong and a button to try again.
private struct FailureBar: View {
    let failure: BrowserTab.PageFailure
    let retry: () -> Void

    var body: some View {
        HStack(spacing: 12) {
            Image(systemName: "exclamationmark.triangle.fill").foregroundStyle(.orange)
            VStack(alignment: .leading, spacing: 2) {
                Text(failure.title).font(.headline)
                Text(failure.message).font(.callout).foregroundStyle(.secondary)
            }
            Spacer()
            Button(failure.action, action: retry)
                .help(failure.continuesInsecurely ? "Open this site over HTTP until Saker quits" : failure.action)
        }
        .padding(12)
        .background(.regularMaterial)
        .accessibilityElement(children: .contain)
    }
}

/// Windows' pop-up notice: the page tried to open a window without a click.
private struct PopupBar: View {
    let blocked: BrowserTab.BlockedPopup
    let tab: BrowserTab

    var body: some View {
        HStack(spacing: 12) {
            Image(systemName: "macwindow.badge.plus").foregroundStyle(.secondary)
            Text(blocked.count == 1 ? "Pop-up blocked. \(blocked.host) tried to open a window."
                 : "\(blocked.count) pop-ups blocked. \(blocked.host) tried to open windows.")
                .font(.callout)
            Spacer()
            if blocked.url != nil {
                Button("Open Pop-up") { tab.openBlockedPopup() }
                    .help(blocked.url?.absoluteString ?? "")
            }
            Button("Always Allow on This Site") { tab.allowPopups() }
            Button("Dismiss", systemImage: "xmark") { tab.blockedPopup = nil }
                .labelStyle(.iconOnly)
                .buttonStyle(.borderless)
        }
        .padding(.horizontal, 12)
        .padding(.vertical, 8)
        .background(.regularMaterial)
        .accessibilityElement(children: .contain)
    }
}

/// On an extension's page on addons.mozilla.org, which offers Firefox only: installing it in Saker instead.
private struct ExtensionListingBar: View {
    let slug: String
    let tab: BrowserTab
    @State private var busy = false

    var body: some View {
        HStack(spacing: 12) {
            Image(systemName: "puzzlepiece.extension").foregroundStyle(.secondary)
            Text("This Firefox extension can be added to Saker.").font(.callout)
            Spacer()
            if busy { ProgressView().controlSize(.small) }
            Button("Add to Saker…") {
                busy = true
                Task {
                    if let problem = await ExtensionManager.shared.installFromAMO(slug: slug) { tab.statusMessage = problem }
                    busy = false
                }
            }
            .disabled(busy)
            .help("Downloads the package from addons.mozilla.org, checks it, and shows its permissions before installing")
            Button("Dismiss", systemImage: "xmark") { tab.dismissedListing = slug }
                .labelStyle(.iconOnly)
                .buttonStyle(.borderless)
        }
        .padding(.horizontal, 12)
        .padding(.vertical, 8)
        .background(.regularMaterial)
        .accessibilityElement(children: .contain)
    }
}

private struct TabStrip: View {
    let model: BrowserWindowModel
    @Environment(\.openWindow) private var openWindow
    /// macOS › Accessibility › Display › Increase contrast: stronger tints and outlines.
    @Environment(\.colorSchemeContrast) private var contrast
    private var strong: Bool { contrast == .increased }

    var body: some View {
        HStack(spacing: 4) {
            if model.isPrivate {
                Label("Private", systemImage: "eyeglasses")
                    .font(.callout.weight(.semibold))
                    .padding(.horizontal, 8)
                    .padding(.vertical, 3)
                    .background(.purple.opacity(strong ? 0.6 : 0.35), in: Capsule())
                    .padding(.leading, 6)
                    .help("Private window: no history is saved, and cookies and website data are discarded when it closes.")
            } else if ActiveProfile.shared.showsName {
                Button {
                    openWindow(id: "profiles")
                } label: {
                    Label(ActiveProfile.shared.name, systemImage: "person.crop.circle")
                        .font(.callout.weight(.semibold))
                        .lineLimit(1)
                        .frame(maxWidth: 140)
                }
                .buttonStyle(.plain)
                .padding(.horizontal, 8)
                .padding(.vertical, 3)
                .background(Color.accentColor.opacity(strong ? 0.45 : 0.22), in: Capsule())
                .padding(.leading, 6)
                .help("Profile: \(ActiveProfile.shared.name). Click to manage or switch profiles.")
                .accessibilityLabel("Profile: \(ActiveProfile.shared.name)")
            }
            ScrollViewReader { scroller in
            ScrollView(.horizontal) {
                HStack(spacing: 4) {
                    ForEach(model.tabs) { tab in
                        TabButton(tab: tab, model: model, selected: tab.id == model.selectedTabID)
                            .draggable(tab.id.uuidString)
                            .dropDestination(for: String.self) { items, _ in
                                guard let first = items.first, let id = UUID(uuidString: first) else { return false }
                                model.move(id, to: tab)
                                return true
                            }
                    }
                }
                .padding(.horizontal, 6)
            }
            .scrollIndicators(.never)
            // Keep the selected tab in view when it changes (a new tab, a link from another app, ⌘9).
            .onChange(of: model.selectedTabID) { _, id in
                if let id { withAnimation { scroller.scrollTo(id) } }
            }
            // A restored window starts with its selected tab in view too.
            .onAppear {
                if let id = model.selectedTabID { DispatchQueue.main.async { scroller.scrollTo(id) } }
            }
            }
            Button("Search Tabs", systemImage: "magnifyingglass") { model.searchingTabs.toggle() }
                .labelStyle(.iconOnly)
                .buttonStyle(.borderless)
                .help("Search Tabs (⇧⌘A)")
                .popover(isPresented: Binding(get: { model.searchingTabs }, set: { model.searchingTabs = $0 }), arrowEdge: .bottom) {
                    TabSearch(model: model) { model.searchingTabs = false }
                }
            Button("New Tab", systemImage: "plus") { model.newTab() }
                .labelStyle(.iconOnly)
                .buttonStyle(.borderless)
                .padding(.trailing, 8)
                .help("New Tab (⌘T)")
        }
        .padding(.vertical, 4)
        .background(model.isPrivate ? Color.purple.opacity(strong ? 0.22 : 0.12) : (ExtensionSurfaces.shared.theme?.frame ?? .clear))
        .foregroundStyle(ExtensionSurfaces.shared.theme?.tabText.map { AnyShapeStyle($0) } ?? AnyShapeStyle(.primary))
    }
}

/// Windows' "Search tabs": filter this window's tabs by title or address and switch to one.
private struct TabSearch: View {
    let model: BrowserWindowModel
    let done: () -> Void
    @State private var query = ""

    private var matches: [BrowserTab] {
        model.tabs.filter { BrowsingDataRules.matches(query, title: $0.displayTitle, url: $0.displayAddress) }
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 8) {
            TextField("Search tabs", text: $query)
                .textFieldStyle(.roundedBorder)
                .accessibilityLabel("Search tabs")
                .onSubmit { if let first = matches.first { pick(first) } }
            ScrollView {
                VStack(alignment: .leading, spacing: 2) {
                    ForEach(matches) { tab in
                        Button { pick(tab) } label: {
                            VStack(alignment: .leading, spacing: 1) {
                                Text(tab.displayTitle).lineLimit(1)
                                Text(tab.displayAddress).font(.caption).foregroundStyle(.secondary).lineLimit(1)
                            }
                            .frame(maxWidth: .infinity, alignment: .leading)
                            .padding(6)
                            .contentShape(Rectangle())
                        }
                        .buttonStyle(.plain)
                    }
                    if matches.isEmpty { Text("No matching tabs.").foregroundStyle(.secondary).padding(6) }
                }
            }
            .frame(maxHeight: 320)
        }
        .padding(10)
        .frame(width: 340)
    }

    private func pick(_ tab: BrowserTab) {
        model.select(tab)
        done()
    }
}

private struct TabButton: View {
    let tab: BrowserTab
    let model: BrowserWindowModel
    let selected: Bool
    @State private var hovering = false
    @Environment(\.colorSchemeContrast) private var contrast
    private var strong: Bool { contrast == .increased }

    /// The selected tab's fill and text, from an extension's theme when one is on (see `ExtensionSurfaces`).
    private var fill: Color {
        let theme = ExtensionSurfaces.shared.theme
        if selected { return theme?.tabSelected ?? Color.primary.opacity(strong ? 0.3 : 0.16) }
        return Color.primary.opacity(hovering ? (strong ? 0.14 : 0.07) : 0)
    }

    private var textStyle: AnyShapeStyle {
        guard selected, let text = ExtensionSurfaces.shared.theme?.tabSelectedText else { return AnyShapeStyle(.primary) }
        return AnyShapeStyle(text)
    }

    @ViewBuilder private var outline: some View {
        if strong && selected { RoundedRectangle(cornerRadius: 6).strokeBorder(Color.primary.opacity(0.7), lineWidth: 1) }
        if selected, let accent = ExtensionSurfaces.shared.theme?.accent {
            RoundedRectangle(cornerRadius: 6).strokeBorder(accent, lineWidth: 1.5)
        }
    }

    var body: some View {
        HStack(spacing: 6) {
            if tab.isPinned {
                Image(systemName: "pin.fill").font(.caption2).foregroundStyle(.secondary)
            }
            if tab.isAsleep && !selected {
                Image(systemName: "moon.zzz").font(.caption2).foregroundStyle(.secondary)
                    .help("Sleeping: loads again when selected")
            }
            Text(tab.displayTitle)
                .lineLimit(1)
                .truncationMode(.tail)
                .frame(maxWidth: .infinity, alignment: .leading)
                .opacity(tab.isAsleep && !selected ? (strong ? 0.85 : 0.6) : 1)
            if tab.isPlayingAudio || tab.isMuted {
                Button(tab.isMuted ? "Unmute Tab" : "Mute Tab",
                       systemImage: tab.isMuted ? "speaker.slash.fill" : "speaker.wave.2.fill") { tab.setMuted(!tab.isMuted) }
                    .labelStyle(.iconOnly)
                    .buttonStyle(.borderless)
                    .font(.caption)
                    .foregroundStyle(tab.isMuted ? .secondary : .primary)
                    .help(tab.isMuted ? "Muted: click to unmute" : "Playing sound: click to mute")
            }
            if !tab.isPinned {
                Button("Close Tab", systemImage: "xmark") { model.requestClose(tab) }
                    .labelStyle(.iconOnly)
                    .buttonStyle(.borderless)
                    .font(.caption)
                    .opacity(selected || hovering ? 1 : 0)
                    .help("Close Tab (⌘W)")
            }
        }
        .padding(.horizontal, 10)
        .padding(.vertical, 5)
        .frame(width: tab.isPinned ? 110 : 200)
        .background(fill, in: RoundedRectangle(cornerRadius: 6))
        .foregroundStyle(textStyle)
        .overlay { outline }
        .contentShape(RoundedRectangle(cornerRadius: 6))
        .onTapGesture { model.select(tab) }
        // Keyboard navigation (Tab key) reaches tabs; Space or Return selects one.
        .focusable()
        .onKeyPress(keys: [.space, .return]) { _ in model.select(tab); return .handled }
        .accessibilityAddTraits(.isButton)
        .onHover { hovering = $0 }
        .contextMenu {
            Button("Reload") { tab.reload() }
            Button("Duplicate") { model.duplicate(tab) }
            Button("Sleep Tab") { model.sleepTab(tab) }
                .disabled(selected || tab.isAsleep)
            Button(tab.isPinned ? "Unpin Tab" : "Pin Tab") { model.setPinned(tab, !tab.isPinned) }
            Button(tab.isMuted ? "Unmute Tab" : "Mute Tab") { tab.setMuted(!tab.isMuted) }
                .disabled(!TabAudio.isAvailable)
            Divider()
            Button("Close Tab") { model.requestClose(tab) }
            Button("Close Other Tabs") { model.closeOtherTabs(than: tab) }
            Button("Close Tabs to the Right") { model.closeTabs(rightOf: tab) }
            Divider()
            Button("Reopen Closed Tab") { model.reopenClosedTab() }
                .disabled(model.closedTabs.isEmpty)
        }
        .accessibilityElement(children: .combine)
        .accessibilityAddTraits(selected ? [.isButton, .isSelected] : .isButton)
        .accessibilityLabel((tab.isPinned ? "Pinned: " : "") + (tab.isAsleep && !selected ? "Sleeping: " : "")
                            + (tab.isMuted ? "Muted: " : tab.isPlayingAudio ? "Playing sound: " : "") + tab.displayTitle)
        .accessibilityAction(named: "Close Tab") { model.requestClose(tab) }
        .accessibilityAction(named: tab.isMuted ? "Unmute Tab" : "Mute Tab") { tab.setMuted(!tab.isMuted) }
        .accessibilityAction(.default) { model.select(tab) }
    }
}
