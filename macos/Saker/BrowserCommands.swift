import AppKit
import SwiftUI

/// Menu commands with the usual browser shortcuts. They act on the focused window's tabs.
struct BrowserCommands: Commands {
    @FocusedValue(BrowserWindowModel.self) private var model
    @Environment(\.openWindow) private var openWindow

    var body: some Commands {
        CommandGroup(replacing: .appInfo) {
            Button("About Saker") { AboutSaker.show() }
            Button("Check for Updates…") { Task { await SakerUpdatesView.checkFromMenu() } }
            Button("Set Up Saker…") { model?.showsSetup = true }
                .disabled(model == nil || model?.isPrivate == true)
            Divider()
            Button("Profiles…") { openWindow(id: "profiles") }
            Menu("Switch to Profile") {
                ForEach(ActiveProfile.shared.catalog.entries) { entry in
                    Button(entry.name) { try? ActiveProfile.shared.switchTo(entry.id) }
                        .disabled(entry.id == ActiveProfile.shared.id)
                }
            }
            .disabled(!ActiveProfile.shared.showsName)
        }
        CommandGroup(replacing: .newItem) {
            Button("New Window") { openWindow(id: "browser") }
                .keyboardShortcut("n")
            Button("New Tab") { model?.newTab() }
                .keyboardShortcut("t")
                .disabled(model == nil)
            Button("New Private Window") { openWindow(id: "private") }
                .keyboardShortcut("n", modifiers: [.command, .shift])
            Button("Open File…") { model?.openFileWithPanel() }
                .keyboardShortcut("o")
                .disabled(model == nil)
            Button("Open Location…") { model?.focusAddressBar() }
                .keyboardShortcut("l")
                .disabled(model == nil)
            Divider()
            Button("Import Browsing Data…") { importBrowsingDataWithAlert() }
            Button("Import from Chrome or Edge…") { importFromChromiumWithAlert() }
        }
        CommandGroup(replacing: .saveItem) {
            // In the History and Bookmarks windows ⌘W closes the window.
            Button(model == nil ? "Close" : "Close Tab") {
                if let model { model.closeSelectedTab() } else { NSApp.keyWindow?.performClose(nil) }
            }
            .keyboardShortcut("w")
            Button("Close Window") { NSApp.keyWindow?.performClose(nil) }
                .keyboardShortcut("w", modifiers: [.command, .shift])
        }
        CommandGroup(replacing: .printItem) {
            Button("Print…") { model?.selectedTab?.print() }
                .keyboardShortcut("p")
                .disabled(model?.selectedTab?.showsStartPage != false)
        }
        CommandGroup(after: .help) {
            Button("Send Feedback…") { openWindow(id: "feedback") }
        }
        CommandGroup(after: .pasteboard) {
            Divider()
            Menu("Fill Address") {
                if !AddressBook.shared.isOpen && AddressBook.shared.hasSavedFile {
                    // Opening them reads the key from the keychain, so it waits for the user.
                    Button("Show Saved Addresses") { AddressBook.shared.open() }
                } else {
                    ForEach(AddressBook.shared.cards) { card in
                        Button(card.label) { model?.selectedTab?.fillAddress(card) }
                    }
                    if AddressBook.shared.cards.isEmpty { Text("No saved addresses") }
                }
                Divider()
                SettingsLink { Text("Edit Addresses…") }
            }
            .disabled(model?.selectedTab?.url == nil)
            Menu("Spelling and Grammar") {
                Button("Show Spelling and Grammar") { NSApp.sendAction(#selector(NSText.showGuessPanel(_:)), to: nil, from: nil) }
                    .keyboardShortcut(":", modifiers: .command)
                Button("Check Document Now") { NSApp.sendAction(#selector(NSText.checkSpelling(_:)), to: nil, from: nil) }
                    .keyboardShortcut(";", modifiers: .command)
                Divider()
                Button("Check Spelling While Typing") {
                    NSApp.sendAction(#selector(NSTextView.toggleContinuousSpellChecking(_:)), to: nil, from: nil)
                }
            }
            Button("Find…") { model?.selectedTab?.showFind() }
                .keyboardShortcut("f")
                .disabled(model?.selectedTab == nil)
            Button("Find Next") { model?.selectedTab?.find() }
                .keyboardShortcut("g")
                .disabled(model?.selectedTab?.findQuery.isEmpty != false)
            Button("Find Previous") { model?.selectedTab?.find(backwards: true) }
                .keyboardShortcut("g", modifiers: [.command, .shift])
                .disabled(model?.selectedTab?.findQuery.isEmpty != false)
        }
        CommandGroup(after: .toolbar) {
            // Every toolbar control is also here, for keyboard and VoiceOver users.
            Button("Show Downloads") {
                // With its toolbar button off there is nothing to open the panel from.
                if let model, model.isPrivate || ProfileStore.shared.settings.showDownloadsButton { model.showsDownloads.toggle() } else { openWindow(id: "downloads") }
            }
            .keyboardShortcut("l", modifiers: [.command, .option])
            Button(model?.selectedTab?.isInPictureInPicture == true ? "Close Picture in Picture" : "Open Video in Picture in Picture") {
                if let tab = model?.selectedTab { PictureInPicture.toggle(in: tab) }
            }
            .keyboardShortcut("p", modifiers: [.command, .option])
            .disabled(model?.selectedTab?.pictureInPictureFrame == nil)
            Button("Connection Information") { model?.showsConnectionInfo.toggle() }
                .disabled(model?.selectedTab?.url == nil)
            Button("Search Tabs…") { model?.searchingTabs.toggle() }
                .keyboardShortcut("a", modifiers: [.command, .shift])
                .disabled(model == nil)
            Menu("Extensions") {
                ForEach(ExtensionManager.shared.contexts.filter { model?.isPrivate != true || $0.hasAccessToPrivateData },
                        id: \.uniqueIdentifier) { context in
                    Button(context.webExtension.shownName) { ExtensionManager.shared.performAction(context) }
                }
            }
            .disabled(ExtensionManager.shared.contexts.isEmpty)
            Menu("Sidebar") {
                ForEach(ExtensionSurfaces.shared.sidebarContexts.filter { model?.isPrivate != true || $0.hasAccessToPrivateData },
                        id: \.uniqueIdentifier) { context in
                    Button(ExtensionSurfaces.shared.label(for: context)) { ExtensionSurfaces.shared.toggle(context, in: model) }
                }
                if model?.sidebar != nil {
                    Divider()
                    Button("Close Sidebar") { model?.sidebar = nil }
                }
            }
            .disabled(ExtensionSurfaces.shared.sidebarContexts.isEmpty)
            Divider()
        }
        CommandGroup(before: .toolbar) {
            Button("Actual Size") { model?.selectedTab?.resetZoom() }
                .keyboardShortcut("0")
                .disabled(model?.selectedTab == nil)
            Button("Zoom In") { model?.selectedTab?.zoomIn() }
                .keyboardShortcut("+")
                .disabled(model?.selectedTab == nil)
            Button("Zoom Out") { model?.selectedTab?.zoomOut() }
                .keyboardShortcut("-")
                .disabled(model?.selectedTab == nil)
            Divider()
            Button("Reload Page") { model?.selectedTab?.reload() }
                .keyboardShortcut("r")
                .disabled(model?.selectedTab == nil)
            Button("Stop") { model?.selectedTab?.stopLoading() }
                .keyboardShortcut(".")
                .disabled(model?.selectedTab?.isLoading != true)
            Button("View Source") { model?.selectedTab?.viewSource() }
                .keyboardShortcut("u", modifiers: [.command, .option])
                .disabled(model?.selectedTab?.url == nil || model?.selectedTab?.showsStartPage == true)
            Divider()
        }
        CommandMenu("History") {
            Button("Home") { model?.selectedTab?.goHome() }
                .keyboardShortcut("h", modifiers: [.command, .shift])
                .disabled(model?.selectedTab == nil)
            Button("Back") { model?.goBack() }
                .keyboardShortcut("[")
                .disabled(model?.canGoBack != true)
            Button("Forward") { model?.goForward() }
                .keyboardShortcut("]")
                .disabled(model?.canGoForward != true)
            Divider()
            Button("Reopen Closed Tab") { model?.reopenClosedTab() }
                .keyboardShortcut("t", modifiers: [.command, .shift])
                .disabled(model?.closedTabs.isEmpty != false)
            Divider()
            Button("Show All History") {
                UserDefaults.standard.set(false, forKey: HistoryView.otherDevicesKey)
                openWindow(id: "history")
            }
                .keyboardShortcut("y")
            if !SyncManager.isTesting, SyncManager.shared.status != .off {
                Menu("Tabs on Other Devices") { OtherDevicesMenuItems() }
            }
            Button("Clear Browsing Data…") { openWindow(id: "clear-data") }
                .keyboardShortcut(.delete, modifiers: [.command, .shift])
        }
        CommandMenu("Favourites") {
            Button(ProfileStore.shared.bookmark(for: model?.selectedTab?.url) == nil ? "Add to Favourites" : "Edit Favourite…") {
                model?.bookmarkCurrentPage()
            }
            .keyboardShortcut("d")
            .disabled(model?.canBookmark != true)
            Button("Show All Favourites") { openWindow(id: "bookmarks") }
                .keyboardShortcut("b", modifiers: [.command, .option])
            Button(ProfileStore.shared.settings.showFavouritesBar ? "Hide Favourites Bar" : "Show Favourites Bar") {
                ProfileStore.shared.settings.showFavouritesBar.toggle()
            }
            .keyboardShortcut("b", modifiers: [.command, .shift])
            Divider()
            Button("Add to Reading List") { model?.addCurrentPageToReadingList() }
                .keyboardShortcut("d", modifiers: [.command, .shift])
                .disabled(model?.canBookmark != true)
            Button("Show Reading List") { openWindow(id: "reading-list") }
            // The favourites themselves, as Safari's Bookmarks menu lists them.
            if !ProfileStore.shared.bookmarks.isEmpty {
                Divider()
                FavouritesMenuItems { model?.selectedTab?.loadForUser($0) }
            }
        }
        CommandGroup(before: .windowList) {
            Button("Show Previous Tab") { model?.selectPreviousTab() }
                .keyboardShortcut("[", modifiers: [.command, .shift])
                .disabled((model?.tabs.count ?? 0) < 2)
            Button("Show Next Tab") { model?.selectNextTab() }
                .keyboardShortcut("]", modifiers: [.command, .shift])
                .disabled((model?.tabs.count ?? 0) < 2)
            Button(model?.selectedTab?.isPinned == true ? "Unpin Tab" : "Pin Tab") {
                if let model, let tab = model.selectedTab { model.setPinned(tab, !tab.isPinned) }
            }
            .disabled(model?.selectedTab == nil)
            Button(model?.selectedTab?.groupID == nil ? "Add Tab to New Group" : "Remove Tab from Group") {
                guard let model, let tab = model.selectedTab else { return }
                if tab.groupID == nil { model.newGroup(with: tab) } else { model.removeFromGroup(tab) }
            }
            .disabled(model?.selectedTab == nil)
            Button("Duplicate Tab") { if let model, let tab = model.selectedTab { model.duplicate(tab) } }
                .disabled(model?.selectedTab?.sessionTab() == nil)
            Button(model?.selectedTab?.isMuted == true ? "Unmute Tab" : "Mute Tab") {
                if let tab = model?.selectedTab { tab.setMuted(!tab.isMuted) }
            }
            .keyboardShortcut("m", modifiers: [.command, .control])
            .disabled(model?.selectedTab == nil || !TabAudio.isAvailable)
            ForEach(1..<10) { number in
                Button(number == 9 ? "Show Last Tab" : "Show Tab \(number)") { model?.selectTab(number: number) }
                    .keyboardShortcut(KeyEquivalent(Character(String(number))))
                    .disabled(model == nil)
            }
            Divider()
        }
    }
}

/// Control-Tab and Control-Shift-Tab switch tabs. They are not menu shortcuts on macOS, so a key monitor handles them
/// before the web page sees them.
@MainActor
final class AppDelegate: NSObject, NSApplicationDelegate {
    private var keyMonitor: Any?

    func applicationWillFinishLaunching(_ notification: Notification) {
        // Underline misspellings in web page text fields, as Safari does; the user can turn it off in
        // Edit › Spelling and Grammar, and WebKit remembers the choice under this key.
        UserDefaults.standard.register(defaults: ["WebContinuousSpellCheckingEnabled": true])
        // Saker has its own tab strip; macOS window tabs (View › Show Tab Bar) would be a second, conflicting kind.
        NSWindow.allowsAutomaticWindowTabbing = false
    }

    /// The Dock icon's menu: New Window and New Private Window (macOS adds the open windows itself).
    func applicationDockMenu(_ sender: NSApplication) -> NSMenu? {
        let menu = NSMenu()
        menu.addItem(withTitle: "New Window", action: #selector(newWindow), keyEquivalent: "").target = self
        menu.addItem(withTitle: "New Private Window", action: #selector(newPrivateWindow), keyEquivalent: "").target = self
        return menu
    }

    @objc private func newWindow() {
        BrowserWindowModel.openBrowserWindow?()
        NSApp.activate()
    }

    @objc private func newPrivateWindow() {
        BrowserWindowModel.openPrivateWindow?()
        NSApp.activate()
    }

    func applicationShouldTerminate(_ sender: NSApplication) -> NSApplication.TerminateReply {
        let downloads = DownloadManager.shared
        guard downloads.hasActive else {
            downloads.saveForQuit()
            finishQuitting()
            return .terminateNow
        }
        let lost = downloads.lostByQuitting
        if lost > 0 {
            let alert = NSAlert()
            alert.messageText = lost == 1 ? "A download is still in progress" : "\(lost) downloads are still in progress"
            alert.informativeText = "Quitting now stops \(lost == 1 ? "it, and it" : "them, and they") can't go on later. Other downloads pause, and you can resume them from Downloads."
            alert.addButton(withTitle: "Keep Downloading")
            alert.addButton(withTitle: "Quit")
            if alert.runModal() == .alertFirstButtonReturn { return .terminateCancel }
        }
        Task {
            await downloads.pauseForQuit()
            finishQuitting()
            NSApp.reply(toApplicationShouldTerminate: true)
        }
        return .terminateLater
    }

    private func finishQuitting() {
        ProfileStore.shared.prepareForQuit()
        if !ActiveProfile.shared.isRestarting { SakerUpdates.shared.installOnQuitIfReady() }
        ActiveProfile.shared.openNext()
    }

    func applicationDidFinishLaunching(_ notification: Notification) {
        ProfileStore.shared.sessionProvider = { BrowserWindowModel.currentSession() }
        ExtensionManager.shared.start()
        if !SyncManager.isTesting { PrivateTemporaryFiles.removeLeftovers() }
        Task { await CertificateExceptions.forgetEnded(in: ActiveProfile.shared.websiteDataStore) }
        SakerUpdates.shared.start()
        if !SyncManager.isTesting { Task { await ActiveProfile.shared.finishRemovals() } }
        // Only a profile with sync turned on touches the Keychain, and tests never do.
        if !SyncManager.isTesting { SyncManager.shared.start() }
        // Extensions installed from the App Store while Saker runs appear when Saker comes back to the front.
        NotificationCenter.default.addObserver(forName: NSApplication.didBecomeActiveNotification, object: nil, queue: .main) { _ in
            MainActor.assumeIsolated { ExtensionManager.shared.refreshAvailable() }
        }
        keyMonitor = NSEvent.addLocalMonitorForEvents(matching: .keyDown) { event in
            let keyCode = event.keyCode, flags = event.modifierFlags
            let handled = MainActor.assumeIsolated { AppDelegate.handle(keyCode: keyCode, flags: flags) }
            return handled ? nil : event
        }
    }

    private static func handle(keyCode: UInt16, flags: NSEvent.ModifierFlags) -> Bool {
        let flags = flags.intersection(.deviceIndependentFlagsMask)
        // ⌘W closes the tab and ⇧⌘W the window. On macOS 27 SwiftUI keeps its own File › Close (⌘W, which closes the
        // whole window) in place of the Close Tab command above, so browser windows handle these keys here.
        if keyCode == 13, flags == .command || flags == [.command, .shift], let model = BrowserWindowModel.forKeyWindow() {
            if flags.contains(.shift) { model.requestCloseWindow() } else { model.closeSelectedTab() }
            return true
        }
        guard keyCode == 48, flags.subtracting(.shift) == .control,
              let model = BrowserWindowModel.forKeyWindow() else { return false }
        if flags.contains(.shift) { model.selectPreviousTab() } else { model.selectNextTab() }
        return true
    }
}
