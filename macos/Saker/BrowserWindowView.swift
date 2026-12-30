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
    @State private var width: CGFloat = 1200

    /// The address bar gives way before the buttons do: at a fixed width, a few extensions' buttons folded
    /// every button into the toolbar's overflow menu.
    private var addressWidth: CGFloat {
        let contexts = ExtensionToolbar.contexts(in: model)
        return ExtensionToolbar.addressWidth(window: width, extensions: contexts.count,
                                             pinned: contexts.filter(ExtensionToolbar.isPinned).count)
    }

    var body: some View {
        VStack(spacing: 0) {
            TabStrip(model: model)
            Divider()
            if ProfileStore.shared.settings.showFavouritesBar {
                FavouritesBar(model: model)
                Divider()
            }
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
                    VStack(spacing: 0) {
                        if let pdf = tab.pdf, tab.failure == nil {
                            PDFBar(pdf: pdf, tab: tab)
                            Divider()
                        }
                        HStack(spacing: 0) {
                            if let pdf = tab.pdf, pdf.showsPages, tab.failure == nil {
                                PDFPagesList(pdf: pdf)
                                Divider()
                            }
                            WebViewHost(webView: tab.webView,
                                        underneath: model.tabs.filter(\.isInPictureInPicture).map(\.webView))
                        }
                    }
                    if let remote = tab.remote {
                        RemoteSiteView(page: remote, tab: tab).id(ObjectIdentifier(remote))
                    } else if tab.showsStartPage {
                        StartPageView(tab: tab)
                    }
                    if tab.isCovered { Color(nsColor: .windowBackgroundColor) }
                    if let failure = tab.failure {
                        ErrorPageView(tab: tab, failure: failure).id(tab.id)
                    } else if let blocked = tab.blockedPopup {
                        PopupBar(blocked: blocked, tab: tab)
                    } else if !model.isPrivate, !SyncManager.isTesting, let addOn = SyncManager.shared.installedAddOns.first {
                        SyncedAddOnBar(addOn: addOn)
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
        .onGeometryChange(for: CGFloat.self) { $0.size.width } action: { width = $0 }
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
        .onChange(of: model.selectedTabID) {
            // A blank tab, or one whose address was being typed, gets the address bar; otherwise the page gets focus.
            guard let tab = model.selectedTab else { return }
            if tab.isEditingAddress || (tab.displayAddress.isEmpty && !tab.openedByPage) { model.focusAddressBar() }
            else { tab.webView.window?.makeFirstResponder(tab.webView) }
        }
    }

    @ToolbarContentBuilder
    private var toolbar: some ToolbarContent {
        // Back, Forward, Reload and Home together, as in Chrome, Edge and Firefox.
        ToolbarItemGroup(placement: .navigation) {
            Button("Back", systemImage: "chevron.left") { model.goBack() }
                .disabled(!model.canGoBack)
                .help(model.selectedTab.flatMap(model.returnTab) == nil ? "Back (⌘[)" : "Close this tab and go back (⌘[)")
            Button("Forward", systemImage: "chevron.right") { model.goForward() }
                .disabled(!model.canGoForward)
                .help(model.forwardReopensTab ? "Reopen the closed tab (⌘])" : "Forward (⌘])")
            if model.selectedTab?.isLoading == true {
                Button("Stop", systemImage: "xmark") { model.selectedTab?.stopLoading() }
                    .help("Stop loading (⌘.)")
            } else {
                Button("Reload", systemImage: "arrow.clockwise") { model.selectedTab?.reload() }
                    .disabled(model.selectedTab == nil)
                    .help("Reload this page (⌘R)")
            }
            if ProfileStore.shared.settings.showHomeButton {
                Button("Home", systemImage: "house") { model.selectedTab?.goHome() }
                    .disabled(model.selectedTab == nil)
                    .help("Home (⇧⌘H)")
            }
        }
        ToolbarItem(placement: .principal) {
            HStack(spacing: 4) {
                if let tab = model.selectedTab { ConnectionButton(tab: tab, model: model) }
                addressField
                    .frame(minWidth: 240, idealWidth: addressWidth, maxWidth: 800)
                    // The zoom level and the star sit inside the field's right end, as in Chrome and Edge.
                    .overlay(alignment: .trailing) {
                        HStack(spacing: 6) {
                            if let tab = model.selectedTab, abs(tab.zoom - 1) > 0.001 {
                                Button("\(Int((tab.zoom * 100).rounded()))%") { tab.resetZoom() }
                                    .buttonStyle(.borderless)
                                    .font(.callout)
                                    .help("Reset zoom (⌘0)")
                                    .accessibilityLabel("Zoom \(Int((tab.zoom * 100).rounded())) percent, reset")
                            }
                            if let tab = model.selectedTab, tab.pictureInPictureFrame != nil {
                                let floating = tab.isInPictureInPicture
                                Button(floating ? "Close Picture in Picture" : "Open Video in Picture in Picture",
                                       systemImage: floating ? "pip.exit" : "pip.enter") { PictureInPicture.toggle(in: tab) }
                                    .labelStyle(.iconOnly)
                                    .buttonStyle(.borderless)
                                    .help(floating ? "Put the video back in the page (⌥⌘P)" : "Picture in picture (⌥⌘P)")
                            }
                            FavouriteStar(model: model)
                        }
                        .padding(.trailing, 8)
                    }
            }
        }
        ToolbarItem(placement: .primaryAction) {
            ExtensionToolbar(model: model)
        }
        let settings = ProfileStore.shared.settings
        ToolbarItem(placement: .primaryAction) {
            // Sync belongs to the profile, never to a private window.
            if settings.showSyncButton, !model.isPrivate, !SyncManager.isTesting { SyncButton() }
        }
        ToolbarItem(placement: .primaryAction) {
            if settings.showFavouritesButton { FavouritesMenuButton(model: model) }
        }
        ToolbarItem(placement: .primaryAction) {
            if settings.showDownloadsButton || model.showsDownloads || DownloadManager.shared.activeCount(in: model) > 0 {
                DownloadsButton(model: model)
            }
        }
        ToolbarItem(placement: .primaryAction) {
            BrowserMenuButton(model: model)
        }
    }

    private var addressField: some View {
        AddressField(tab: model.selectedTab, focusRequest: model.addressFocusRequest,
                     trailingInset: (model.selectedTab.map { abs($0.zoom - 1) > 0.001 } == true ? 64 : 26)
                         + (model.selectedTab?.pictureInPictureFrame == nil ? 0 : 26))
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


/// Windows' pop-up notice: the page tried to open a window without a click.
private struct PopupBar: View {
    let blocked: BrowserTab.BlockedPopup
    let tab: BrowserTab
    /// Off at first: the page decides when the notice appears, perhaps right under a click meant for the page.
    @State private var isReady = false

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
        .disabled(!isReady)
        .task(id: blocked.count) {
            isReady = false
            try? await Task.sleep(for: .milliseconds(700))
            isReady = !Task.isCancelled
        }
        .padding(.horizontal, 12)
        .padding(.vertical, 8)
        .background(.regularMaterial)
        .accessibilityElement(children: .contain)
    }
}

/// Add-ons Saker Sync installed from the user's other devices, with a way to take each back.
private struct SyncedAddOnBar: View {
    let addOn: SyncManager.InstalledAddOn
    private var sync: SyncManager { .shared }

    var body: some View {
        HStack(spacing: 12) {
            Image(systemName: "puzzlepiece.extension").foregroundStyle(.secondary)
            Text("“\(addOn.name)” was installed from your other devices.").font(.callout)
            Spacer()
            Button("Remove") { sync.removeInstalled(addOn) }
            Button("Dismiss", systemImage: "xmark") { sync.dismissInstalled(addOn) }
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
    @State private var position = ScrollPosition(edge: .leading)
    @State private var overflow = TabStripOverflow()

    private func scroll(forward: Bool) {
        withAnimation(.snappy) { position.scrollTo(x: overflow.target(forward: forward)) }
    }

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
            } else {
                ProfileButton()
            }
            ScrollViewReader { scroller in
            ScrollView(.horizontal) {
                HStack(spacing: 4) {
                    ForEach(model.stripItems) { item in
                        switch item {
                        case .group(let group):
                            TabGroupChip(group: group, model: model)
                                .onDrop(of: [.text], delegate: TabDropDelegate(model: model) { _ in .into(group.id) })
                        case .tab(let tab):
                        TabButton(tab: tab, model: model, selected: tab.id == model.selectedTabID)
                            .onDrag { model.startDragging(tab) }
                            // The nearer side of the tab under the pointer.
                            .onDrop(of: [.text], delegate: TabDropDelegate(model: model) { .beside(tab.id, after: $0 > tab.stripWidth / 2) })
                        }
                    }
                }
                .padding(.horizontal, 6)
                .animation(.snappy(duration: 0.2), value: model.tabs.map(\.id))
            }
            .scrollIndicators(.never)
            .scrollPosition($position)
            .onScrollGeometryChange(for: TabStripOverflow.self) {
                TabStripOverflow(offset: $0.contentOffset.x + $0.contentInsets.leading, content: $0.contentSize.width,
                                 visible: $0.containerSize.width, arrows: $0.contentInsets.leading + $0.contentInsets.trailing)
            } action: { overflow = $1 }
            // Tabs fade out where more are hidden, beside an arrow that brings them in.
            .mask {
                HStack(spacing: 0) {
                    LinearGradient(colors: [.black.opacity(overflow.before ? 0 : 1), .black], startPoint: .leading, endPoint: .trailing).frame(width: 24)
                    Color.black
                    LinearGradient(colors: [.black, .black.opacity(overflow.after ? 0 : 1)], startPoint: .leading, endPoint: .trailing).frame(width: 24)
                }
            }
            .safeAreaInset(edge: .leading, spacing: 0) {
                if overflow.overflows { TabScrollButton(forward: false, enabled: overflow.before, model: model) { scroll(forward: false) } }
            }
            .safeAreaInset(edge: .trailing, spacing: 0) {
                if overflow.overflows { TabScrollButton(forward: true, enabled: overflow.after, model: model) { scroll(forward: true) } }
            }
            // Keep the selected tab in view when it changes (a new tab, a link from another app, ⌘9).
            .onChange(of: model.selectedTabID) { _, id in
                // A tab just added is laid out first.
                if let id { DispatchQueue.main.async { withAnimation { scroller.scrollTo(id) } } }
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
                .padding(.leading, 6)
                .padding(.trailing, 8)
                .popover(isPresented: Binding(get: { model.searchingTabs }, set: { model.searchingTabs = $0 }), arrowEdge: .bottom) {
                    TabSearch(model: model) { model.searchingTabs = false }
                }
            Button("New Tab", systemImage: "plus") { model.newTab() }
                .labelStyle(.iconOnly)
                .buttonStyle(.borderless)
                .padding(.trailing, 12)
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
                            HStack(spacing: 8) {
                                SiteIcon(url: tab.shownURL, image: tab.icon, fallback: tab.fallbackSymbol)
                                VStack(alignment: .leading, spacing: 1) {
                                    Text(tab.displayTitle).lineLimit(1)
                                    Text(tab.displayAddress).font(.caption).foregroundStyle(.secondary).lineLimit(1)
                                }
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
    @State private var choosingColour = false
    @Environment(\.colorSchemeContrast) private var contrast
    private var strong: Bool { contrast == .increased }

    private var pinTint: Color {
        guard tab.isPinned, let hex = tab.pinColour else { return .clear }
        return TabColour.color(hex).opacity(strong ? 0.4 : 0.22)
    }

    @ViewBuilder private var colourLine: some View {
        if let hex = tab.isPinned ? tab.pinColour : model.group(of: tab)?.colour {
            Capsule().fill(TabColour.color(hex)).frame(height: strong ? 3 : 2).padding(.horizontal, 6)
        }
    }

    /// The selected tab's fill and text, from an extension's theme when one is on (see `ExtensionSurfaces`).
    private var fill: Color {
        let theme = ExtensionSurfaces.shared.theme
        if selected { return theme?.tabSelected ?? Color.primary.opacity(strong ? 0.34 : 0.2) }
        // Every tab has a shape of its own, not only the selected one.
        return Color.primary.opacity(hovering ? (strong ? 0.2 : 0.11) : (strong ? 0.1 : 0.05))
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
            SiteIcon(url: tab.shownURL, image: tab.icon, fallback: tab.fallbackSymbol)
                .opacity(tab.isAsleep && !selected ? 0.6 : 1)
            if tab.wantsAttention {
                Image(systemName: "bubble.left.fill").font(.caption2).foregroundStyle(.orange)
                    .help("This page is waiting to ask you something")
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
        .frame(width: tab.stripWidth)
        .background(fill, in: RoundedRectangle(cornerRadius: 6))
        .background(pinTint, in: RoundedRectangle(cornerRadius: 6))
        .foregroundStyle(textStyle)
        .overlay { outline }
        .opacity(model.draggedTab == tab.id ? 0.45 : 1)
        // Where a dragged tab will land: a line in the gap beside this one.
        .overlay(alignment: .leading) { if model.tabDrop == .beside(tab.id, after: false) { TabDropLine(tab: tab, model: model).offset(x: -4) } }
        .overlay(alignment: .trailing) { if model.tabDrop == .beside(tab.id, after: true) { TabDropLine(tab: tab, model: model).offset(x: 4) } }
        // A grouped tab, and a pinned one with a colour, carry a line in it.
        .overlay(alignment: .bottom) { colourLine }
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
            if tab.isPinned {
                Menu("Pinned Tab Colour") {
                    Button("None") { model.setPinColour(tab, nil) }
                    ForEach(TabColour.presets, id: \.hex) { preset in
                        Button { model.setPinColour(tab, preset.hex) } label: {
                            Label(preset.name, systemImage: tab.pinColour == preset.hex ? "checkmark.circle.fill" : "circle.fill")
                                .foregroundStyle(TabColour.color(preset.hex))
                        }
                    }
                    Button("Other…") { choosingColour = true }
                }
            }
            Button("Add Tab to New Group") { model.newGroup(with: tab) }
            if model.groups.contains(where: { $0.id != tab.groupID }) {
                Menu("Add Tab to Group") {
                    ForEach(model.groups.filter { $0.id != tab.groupID }) { group in
                        Button(group.name.isEmpty ? "Group without a name" : group.name) { model.add(tab, to: group.id) }
                    }
                }
            }
            if tab.groupID != nil { Button("Remove from Group") { model.removeFromGroup(tab) } }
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
        .popover(isPresented: $choosingColour, arrowEdge: .bottom) {
            TabColourPicker(colour: tab.pinColour) { model.setPinColour(tab, $0) }.padding(14)
        }
        .accessibilityElement(children: .combine)
        .accessibilityAddTraits(selected ? [.isButton, .isSelected] : .isButton)
        .accessibilityLabel((tab.isPinned ? "Pinned: " : "") + (tab.wantsAttention ? "Waiting for you: " : "") + (tab.isAsleep && !selected ? "Sleeping: " : "")
                            + (tab.isMuted ? "Muted: " : tab.isPlayingAudio ? "Playing sound: " : "") + tab.displayTitle)
        .accessibilityAction(named: "Close Tab") { model.requestClose(tab) }
        .accessibilityAction(named: tab.isMuted ? "Unmute Tab" : "Mute Tab") { tab.setMuted(!tab.isMuted) }
        .accessibilityAction(.default) { model.select(tab) }
    }
}
