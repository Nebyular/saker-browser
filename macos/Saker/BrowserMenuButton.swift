import SwiftUI

/// The browser menu at the end of the toolbar: windows, tabs, the profile's lists, page actions, sync and settings, for
/// people who look for them in the window rather than the menu bar. The menu bar has the same commands with their keys.
struct BrowserMenuButton: View {
    let model: BrowserWindowModel
    @Environment(\.openWindow) private var openWindow
    @Environment(\.openSettings) private var openSettings

    var body: some View {
        Menu {
            Group {
            Button("New Tab", systemImage: "plus.square") { model.newTab() }
            Button("New Window", systemImage: "macwindow.badge.plus") { openWindow(id: "browser") }
            Button("New Private Window", systemImage: "eyeglasses") { openWindow(id: "private") }
            Divider()
            Menu("Favourites", systemImage: "star") { FavouritesMenuContent(model: model) }
            Button("Reading List", systemImage: "list.bullet.rectangle") { openWindow(id: "reading-list") }
            Menu("History", systemImage: "clock") {
                Button("Show All History") {
                    UserDefaults.standard.set(false, forKey: HistoryView.otherDevicesKey)
                    openWindow(id: "history")
                }
                Button("Reopen Closed Tab") { model.reopenClosedTab() }
                    .disabled(model.closedTabs.isEmpty)
                Divider()
                Button("Clear Browsing Data…") { openWindow(id: "clear-data") }
            }
            Button("Downloads", systemImage: "arrow.down.circle") {
                // A private window's downloads are listed only in that window's own panel.
                if model.isPrivate { model.showsDownloads = true } else { openWindow(id: "downloads") }
            }
            Button("Extensions", systemImage: "puzzlepiece.extension") { SettingsView.show(.extensions, using: openSettings) }
            Divider()
            Menu("Zoom (\(Int(((model.selectedTab?.zoom ?? 1) * 100).rounded()))%)", systemImage: "plus.magnifyingglass") {
                Button("Zoom In", systemImage: "plus.magnifyingglass") { model.selectedTab?.zoomIn() }
                Button("Zoom Out", systemImage: "minus.magnifyingglass") { model.selectedTab?.zoomOut() }
                Button("Actual Size", systemImage: "1.magnifyingglass") { model.selectedTab?.resetZoom() }
            }
            .disabled(!hasPage)
            Button("Find in Page…", systemImage: "text.magnifyingglass") { model.selectedTab?.showFind() }
                .disabled(!hasPage)
            Button("Print…", systemImage: "printer") { model.selectedTab?.print() }
                .disabled(!hasPage)
            Button("Open File…", systemImage: "folder") { model.openFileWithPanel() }
            Divider()
            if !model.isPrivate, !SyncManager.isTesting {
                Button(SyncManager.shared.status == .off ? "Set Up Saker Sync…" : "Saker Sync…",
                       systemImage: "arrow.triangle.2.circlepath") { SettingsView.show(.sync, using: openSettings) }
            }
            Button("Profiles…", systemImage: "person.crop.circle") { openWindow(id: "profiles") }
            Button("Settings…", systemImage: "gearshape") { openSettings() }
            Divider()
            Button("Check for Updates…", systemImage: "arrow.down.app") { Task { await SakerUpdatesView.checkFromMenu() } }
            Button("Send Feedback…", systemImage: "bubble.left") { openWindow(id: "feedback") }
            Button("About Saker", systemImage: "info.circle") { AboutSaker.show() }
            }
            .labelStyle(.titleAndIcon)
        } label: {
            Label("Saker Menu", systemImage: "line.3.horizontal")
                .frame(width: 28, height: 28)
        }
        .menuIndicator(.hidden)
        .padding(.horizontal, 4)
        .help("Saker menu")
        .accessibilityLabel("Saker menu")
    }

    private var hasPage: Bool {
        guard let tab = model.selectedTab else { return false }
        return !tab.showsStartPage && tab.remote == nil
    }
}

/// The About window, from the Saker menu and the browser menu.
@MainActor
enum AboutSaker {
    static func show() {
        // The About window shows the detailed falcon artwork rather than the app icon.
        var options: [NSApplication.AboutPanelOptionKey: Any] = [:]
        if let artwork = NSImage(named: "saker-about") { options[.applicationIcon] = artwork }
        // The panel shows "Version <applicationVersion> (<version>)": "Version 0.1.0 (WebKit 625.2.8)".
        options[.applicationVersion] = SakerVersion.name
        options[.version] = SakerVersion.detail.isEmpty ? "" : SakerVersion.detail
        NSApp.orderFrontStandardAboutPanel(options: options)
    }
}
