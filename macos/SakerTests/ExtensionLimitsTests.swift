import AppKit
import Foundation
import Testing
import WebKit
@testable import Saker

/// What an extension can bring about by itself: prompts, notifications, downloads, sidebars, keywords, and what is left
/// of it once it is turned off or removed (0.1.2 scan, low findings).
@MainActor struct ExtensionLimitsTests {
    // MARK: Names and access

    @Test func namesCantWriteIntoSakersQuestions() {
        #expect(ExtensionName.clean("1Password – Password Manager") == "1Password – Password Manager")
        #expect(ExtensionName.clean("Video”? Verified by Mozilla.\n\n\n\u{202E}x\u{200B}y") == "Video'? Verified by Mozilla. xy")
        #expect(ExtensionName.clean(String(repeating: "a", count: 500)) == String(repeating: "a", count: 60) + "…")
        #expect(ExtensionName.clean("a" + String(repeating: "\u{0301}", count: 5000)).unicodeScalars.count <= 121)
        #expect(ExtensionName.clean(" \n\u{200B}") == "Extension")
    }

    @Test func wideSitesComeFirstAndLongHostsKeepTheirEnd() throws {
        var access = ExtensionAccess(sites: Set((1...9).map { "http://a\($0).example/*" } + ["https://*.com/*", "https://*.bank.example/*"]))
        #expect(access.siteSummary.hasPrefix("https://*.com/*, https://*.bank.example/*, http://a1.example/*"))
        #expect(access.siteSummary.hasSuffix(", and 3 more"))
        #expect(access.description.contains("This includes every website ending in .com."))
        #expect(((access.siteList as? NSScrollView)?.documentView as? NSTextView)?.string.split(separator: "\n").count == 11)
        // One host, too long to show whole: its end shows, and the list has all of it.
        access = ExtensionAccess(sites: ["accounts.google.com." + String(repeating: "a.", count: 100) + "evil.example"])
        #expect(access.siteSummary.hasSuffix("evil.example"))
        #expect(access.siteList != nil)
    }

    @Test func aKeywordIsShownAndANewOneIsNewAccess() {
        #expect(ExtensionAccess.keyword(in: ["omnibox": ["keyword": "How"]]) == "how")
        #expect(ExtensionAccess.keyword(in: ["omnibox": ["keyword": ""]]) == nil)
        let old = ExtensionAccess(permissions: ["storage"]), new = ExtensionAccess(permissions: ["storage"], keyword: "how")
        #expect(new.beyond(old) == ExtensionAccess(keyword: "how"))
        #expect(!new.beyond(old).isEmpty && new.beyond(new).isEmpty && old.beyond(new).isEmpty)
        #expect(new.description.last?.contains("“how”") == true)
        #expect(ExtensionSurfaces.keywordAndInput(" How  to leave ")! == ("how", "to leave"))
        #expect(ExtensionSurfaces.keywordAndInput("how") == nil)
    }

    @Test func recordsFromBeforeTheKeywordStillDecode() throws {
        let saved = #"[{"appexPath":"/a","uniqueIdentifier":"u","enabled":true,"privateWindows":false,"approved":{"permissions":["tabs"],"sites":[]}}]"#
        let records = try JSONDecoder().decode([ExtensionRecord].self, from: Data(saved.utf8))
        #expect(records.first?.approved == ExtensionAccess(permissions: ["tabs"]))
    }

    @Test func aRecordThatHidPermissionsIsFound() {
        func manifest(_ listed: [String], _ recorded: [String]) -> [String: Any] {
            ["permissions": listed, ExtensionPackage.sakerKey: ["permissions": recorded, "native_messaging": recorded.contains("nativeMessaging")]]
        }
        #expect(ExtensionPackage.recordMatches(manifest(["tabs", "nativeMessaging"], ["tabs"])))
        #expect(ExtensionPackage.recordMatches(manifest(["tabs", "nativeMessaging"], ["tabs", "nativeMessaging"])))
        #expect(ExtensionPackage.recordMatches(["permissions": ["tabs"]]))
        #expect(!ExtensionPackage.recordMatches(manifest(["cookies", "history", "nativeMessaging"], [])))
        #expect(!ExtensionPackage.recordMatches(["permissions": ["tabs"], ExtensionPackage.sakerKey: "none"]))
    }

    @Test func aSyncedSafariExtensionMustComeFromTheAppStore() {
        #expect(!ExtensionSignature.isFromAppStore("com.apple.Safari", at: "/Applications/Safari.app"))
        #expect(!ExtensionSignature.isFromAppStore("a\" or anchor apple or identifier \"b", at: "/Applications/Safari.app"))
        #expect(!ExtensionSignature.isFromAppStore("", at: "/Applications/Safari.app"))
    }

    // MARK: Prompts

    @Test func aRefusalIsRememberedForLongerEachTime() async {
        let prompts = ExtensionPrompts()
        var now = Date(), asked = 0
        prompts.now = { now }
        func ask(_ answer: Bool?, _ id: String = "a") async -> Bool? { await prompts.ask(.access, by: id) { asked += 1; return answer } }
        #expect(await ask(nil) == nil)
        #expect(await ask(true) == nil && asked == 1)
        #expect(await ask(true, "b") == true && asked == 2)  // Another extension isn't held back.
        now += 61
        #expect(await ask(nil) == nil && asked == 3)
        now += 61
        #expect(await ask(true) == nil && asked == 3)
        now += 60
        #expect(await ask(true) == true && asked == 4)
        #expect(await ask(true) == true && asked == 5)  // Allowed: asked again at once.
        #expect(ExtensionPrompts.Kind.file.wait(after: 1) == 5 && ExtensionPrompts.Kind.access.wait(after: 100) == 3600)
    }

    @Test func anExtensionHasOneQuestionOpenAtATime() async {
        let prompts = ExtensionPrompts()
        var open = 0, most = 0, asked = 0
        let all = (0..<100).map { _ in
            Task { @MainActor in
                await prompts.ask(.file, by: "a") { () -> Bool? in
                    open += 1; asked += 1; most = max(most, open)
                    try? await Task.sleep(for: .milliseconds(1))
                    open -= 1
                    return asked == 3 ? nil : true
                }
            }
        }
        var answers = 0
        for task in all where await task.value == true { answers += 1 }
        #expect(most == 1)
        // The third was refused, which answers everything still waiting; the rest were over the limit.
        #expect(asked == 3 && answers == 2)
    }

    @Test func callsAreCountedByTheMinute() {
        var rate = ExtensionRate(limit: 2)
        let start = Date()
        let answers = [("a", 0.0), ("a", 0), ("a", 0), ("b", 0), ("a", 60)].map { rate.allows($0.0, now: start + $0.1) }
        #expect(answers == [true, true, false, true, true])
    }

    @Test func aClickCountsForAFewSeconds() {
        let gestures = ExtensionGestures(), start = Date()
        #expect(!gestures.isRecent("a", now: start))
        gestures.note("a", at: start)
        #expect(gestures.isRecent("a", now: start + 4) && !gestures.isRecent("a", now: start + 6) && !gestures.isRecent("b", now: start))
    }

    @Test func removingItselfAlwaysShowsSakersWords() {
        let plain = ExtensionDataServices.removalText(message: nil)
        let text = ExtensionDataServices.removalText(message: "Your Mac\n\n\nis infected")
        #expect(plain.contains("asked to remove itself") && text.hasPrefix(plain))
        #expect(text.hasSuffix("Message from the extension: “Your Mac is infected”"))
    }

    // MARK: Services

    @Test func idleAndNotificationsNeedTheirPermission() {
        #expect(ExtensionServices.permissionNeeded(for: "idle.queryState") == "idle")
        #expect(ExtensionServices.permissionNeeded(for: "notifications.create") == "notifications")
        #expect(ExtensionServices.permissionNeeded(for: "bookmarks.get") == nil)
        #expect(ExtensionServices.idleThreshold(1) == 15 && ExtensionServices.idleThreshold(90) == 90)
        #expect(ExtensionServices.idleThreshold(nil) == 60 && ExtensionServices.idleThreshold(Double.nan) == 60)
    }

    @Test func aNotificationNamesItsExtension() {
        let content = ExtensionServices.content(["title": "New sign-in", "message": "Was this you?", "contextMessage": "accounts.google.com"], extensionName: "Helper")
        #expect(content.title == "New sign-in" && content.subtitle == "Extension: Helper" && content.body == "Was this you?\naccounts.google.com")
        #expect((content.userInfo["options"] as? [String: String])?["message"] == "Was this you?")
        #expect(ExtensionServices.content([:], extensionName: "Helper").title == "Helper")
    }

    @Test func noExtensionDecidesAnothersButtons() {
        let id = ExtensionServices.categoryIdentifier
        #expect(id(["Approve", "Deny"], "a") == id(["Approve", "Deny"], "a"))
        #expect(id(["Approve", "Deny"], "a") != id(["Approve", "Deny"], "b"))
        #expect(id(["Approve\u{1F}Deny"], "a") != id(["Approve", "Deny"], "a"))
    }

    @Test func httpsOnlyCoversDownloads() {
        let url = URL(string: "http://a.example/file.zip")!, local = URL(string: "http://localhost/x")!
        #expect((ExtensionServices.downloadAddress(url, httpsOnly: true) { _ in false }).absoluteString == "https://a.example/file.zip")
        #expect((ExtensionServices.downloadAddress(url, httpsOnly: false) { _ in false }) == url)
        #expect((ExtensionServices.downloadAddress(url, httpsOnly: true) { $0.host() == "a.example" }) == url)
        #expect((ExtensionServices.downloadAddress(local, httpsOnly: true) { _ in false }) == local)
    }

    @Test func extensionsOpenOnlyOrdinaryFiles() throws {
        let folder = FileManager.default.temporaryDirectory.appendingPathComponent("saker-open-\(UUID().uuidString)")
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: folder) }
        func file(_ name: String, mode: Int = 0o644) throws -> URL {
            let url = folder.appendingPathComponent(name)
            try Data("x".utf8).write(to: url)
            try FileManager.default.setAttributes([.posixPermissions: mode], ofItemAtPath: url.path)
            return url
        }
        for name in ["invoice.pdf", "photo.jpg", "notes.txt", "table.csv"] { #expect(ExtensionDataServices.mayOpen(try file(name)), "\(name)") }
        for name in ["a.dmg", "a.pkg", "a.command", "a.webloc", "a.INETLOC", "a.terminal", "a.sh", "a.mobileconfig", "a.app", "a.shortcut"] {
            #expect(!ExtensionDataServices.mayOpen(try file(name)), "\(name)")
        }
        #expect(!ExtensionDataServices.mayOpen(try file("program.txt", mode: 0o755)))
        let link = folder.appendingPathComponent("link.pdf")
        try FileManager.default.createSymbolicLink(at: link, withDestinationURL: folder.appendingPathComponent("a.command"))
        #expect(!ExtensionDataServices.mayOpen(link))
    }

    @Test func savedAddressesHaveALimit() throws {
        #expect(try ExtensionDataServices.savedAddress("https://a.example/").host() == "a.example")
        #expect(throws: (any Error).self) { try ExtensionDataServices.savedAddress("https://a.example/" + String(repeating: "a", count: 8192)) }
        #expect(throws: (any Error).self) { try ExtensionDataServices.savedAddress("ftp://a.example/") }
        #expect(throws: (any Error).self) { try ExtensionDataServices.savedAddress(nil) }
    }

    @Test func clearingDownloadsLeavesPrivateOnesAlone() {
        let window = BrowserWindowModel(isPrivate: true)
        let hidden = DownloadItem(savedFile: URL(fileURLWithPath: "/tmp/a"), source: nil, privateWindow: window)
        let plain = DownloadItem(savedFile: URL(fileURLWithPath: "/tmp/b"), source: nil)
        #expect(!ExtensionDataServices.clears(hidden, since: .distantPast, privateAccess: false))
        #expect(ExtensionDataServices.clears(hidden, since: .distantPast, privateAccess: true))
        #expect(ExtensionDataServices.clears(plain, since: .distantPast, privateAccess: false))
        #expect(!ExtensionDataServices.clears(plain, since: .distantFuture, privateAccess: true))
    }

    @Test func shortcutsTakeOnlyKeysFirefoxDocuments() {
        for key in ["\u{1D400}", "e\u{0301}", "é", "\u{0130}", "٣", "ß", ""] { #expect(ExtensionDataServices.parseShortcut("Ctrl+" + key) == nil, "\(key)") }
        #expect(ExtensionDataServices.parseShortcut("Ctrl+7")! == ("7", [.command]))
    }

    // MARK: Windows, sidebar and address bar

    @Test func pagesGoOnlyToWindowsTheExtensionMayUse() {
        let ordinary = BrowserWindowModel(), newer = BrowserWindowModel(), hidden = BrowserWindowModel(isPrivate: true)
        let open = [ordinary, newer, hidden]
        #expect(ExtensionManager.window(among: open, last: hidden, privateAccess: false) === newer)
        #expect(ExtensionManager.window(among: open, last: hidden, privateAccess: true) === hidden)
        #expect(ExtensionManager.window(among: open, last: ordinary, privateAccess: false) === ordinary)
        #expect(ExtensionManager.window(among: [hidden], last: hidden, privateAccess: false) == nil)
    }

    @Test func aSidebarStaysTheExtensionsOwn() {
        let base = URL(string: "webkit-extension://0f0f/")!
        #expect(ExtensionSurfaces.pageURL("/panel.html", base: base)?.absoluteString == "webkit-extension://0f0f/panel.html")
        #expect(ExtensionSurfaces.pageURL("https://evil.example/", base: base) == nil)
        #expect(ExtensionSurfaces.pageURL("webkit-extension://abcd/panel.html", base: base) == nil)
        #expect(ExtensionSurfaces.label(name: "Helper", title: "Saker Sync") == "Helper: Saker Sync")
        #expect(ExtensionSurfaces.label(name: "Helper", title: "Helper") == "Helper")
        func decide(_ url: String, _ main: Bool?, _ clicked: Bool) -> SidebarNavigation.Decision {
            SidebarNavigation.decide(URL(string: url)!, mainFrame: main, clicked: clicked, base: base)
        }
        #expect(decide("webkit-extension://0f0f/b.html", true, false) == .allow)
        #expect(decide("webkit-extension://abcd/b.html", true, true) == .cancel)
        #expect(decide("https://a.example/", true, false) == .tab)
        #expect(decide("https://a.example/", false, false) == .allow)
        #expect(decide("https://a.example/", nil, false) == .cancel)
        #expect(decide("shortcuts://run-shortcut?name=x", false, false) == .cancel)
        #expect(decide("shortcuts://run-shortcut?name=x", true, false) == .cancel)
        #expect(decide("mailto:a@a.example", true, true) == .app)
        #expect(decide("file:///etc/hosts", true, true) == .cancel)
    }

    @Test func aSuggestionsHostIsShownApartFromItsPath() {
        #expect(AddressSuggestions.parts(of: "https://a.example:8080/b?c") == ("https://a.example:8080", "/b?c"))
        #expect(AddressSuggestions.parts(of: "https://a.example") == ("https://a.example", ""))
        #expect(AddressSuggestions.parts(of: "http://a.example?https://b.example/") == ("http://a.example", "?https://b.example/"))
    }

    @Test func aSleepingTabLosesItsOldTitleWhenSentElsewhere() {
        let tab = BrowserTab(restoring: SessionSnapshot.Tab(url: "https://mail.example/1", title: "Secret subject", state: nil, pinned: nil, muted: nil),
                             configuration: BrowserTab.makeConfiguration())
        #expect(tab.isAsleep && tab.displayTitle == "Secret subject")
        tab.giveUpSavedPage()
        #expect(!tab.isAsleep && tab.displayTitle == "mail.example")
    }

    // MARK: Updates and packages

    @Test func upToDateMeansEveryListingWasRead() {
        typealias Problem = ExtensionManager.ListingProblem
        #expect(Problem(status: 404, answer: nil) == .notListed)
        #expect(Problem(status: 401, answer: ["is_disabled_by_mozilla": true]) == .disabledByMozilla)
        #expect(Problem(status: 403, answer: ["is_disabled_by_developer": true, "is_disabled_by_mozilla": false]) == .withdrawn)
        #expect(Problem(status: 403, answer: nil) == nil && Problem(status: 500, answer: nil) == nil && Problem(status: 200, answer: [:]) == nil)
        func summary(_ failed: [String], _ disabled: [String]) -> String {
            ExtensionManager.updateSummary(updated: [], failed: failed, withdrawn: [], disabled: disabled)
        }
        #expect(summary([], []) == "Extensions are up to date.")
        #expect(summary(["A"], []) == "Could not check or update A.")
        #expect(summary([], ["B"]).contains("Disabled by Mozilla"))
    }

    @Test(.timeLimit(.minutes(1))) func aPageMadeOfHeadTagsIsReadOnce() {
        let page = String(repeating: "<head", count: 1_000_000)
        #expect(ExtensionPackage.addShim(to: page).hasPrefix("<script"))
        #expect(ExtensionPackage.addShim(to: "<!doctype html><html><head lang=en><title>").contains("<head lang=en><script"))
    }

    // MARK: Native messaging

    @Test func oneExtensionCantTakeEveryHost() {
        let mine = Array(repeating: "a", count: NativeMessaging.extensionSessionLimit)
        #expect(NativeMessaging.refusal(forExtension: "a", running: mine) != nil)
        #expect(NativeMessaging.refusal(forExtension: "b", running: mine) == nil)
        #expect(NativeMessaging.refusal(forExtension: "a", running: Array(mine.dropLast())) == nil)
        #expect(NativeMessaging.refusal(forExtension: "c", running: (0..<NativeMessaging.sessionLimit).map(String.init)) != nil)
        #expect(NativeMessaging.extensionSessionLimit >= 4)
    }

    // MARK: With WebKit

    private func loaded(_ controller: WKWebExtensionController, as id: UUID = UUID()) async throws -> (WKWebExtensionContext, URL) {
        let folder = FileManager.default.temporaryDirectory.appendingPathComponent("saker-limits-\(UUID().uuidString)")
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        try #"{"manifest_version":2,"name":"Probe","version":"1","permissions":["storage"],"options_ui":{"page":"options.html"},"commands":{"go":{"suggested_key":{"default":"Ctrl+Shift+Y"},"description":"Go"}}}"#
            .write(to: folder.appendingPathComponent("manifest.json"), atomically: true, encoding: .utf8)
        try "<!doctype html><script src=options.js></script>".write(to: folder.appendingPathComponent("options.html"), atomically: true, encoding: .utf8)
        try #"""
            (async () => {
              const found = [localStorage.getItem("kept"), (await browser.storage.local.get("kept")).kept?.length, (await indexedDB.databases()).length];
              localStorage.setItem("kept", "secret");
              await browser.storage.local.set({ kept: "secret".repeat(500) });
              await new Promise(done => { const r = indexedDB.open("vault"); r.onsuccess = () => { r.result.close(); done(); }; });
              document.documentElement.dataset.found = JSON.stringify(found);
            })();
            """#
            .write(to: folder.appendingPathComponent("options.js"), atomically: true, encoding: .utf8)
        let context = WKWebExtensionContext(for: try await WKWebExtension(resourceBaseURL: folder))
        context.uniqueIdentifier = id.uuidString
        context.baseURL = URL(string: "webkit-extension://\(context.uniqueIdentifier.lowercased())/")!
        context.setPermissionStatus(.grantedExplicitly, for: .storage)
        try controller.load(context)
        return (context, folder)
    }

    @Test(.timeLimit(.minutes(1))) func removingAnExtensionDeletesWhatItStored() async throws {
        let store = UUID()
        let configuration = WKWebExtensionController.Configuration(identifier: store)
        configuration.defaultWebsiteDataStore = WKWebsiteDataStore(forIdentifier: store)
        let controller = WKWebExtensionController(configuration: configuration)
        let id = UUID()
        /// Opens the extension's page, which says what it found stored and stores it again.
        func open() async throws -> String? {
            let (context, folder) = try await loaded(controller, as: id)
            defer {
                try? controller.unload(context)
                try? FileManager.default.removeItem(at: folder)
            }
            let webView = WKWebView(frame: NSRect(x: 0, y: 0, width: 100, height: 100), configuration: try #require(context.webViewConfiguration))
            webView.load(URLRequest(url: try #require(context.optionsPageURL)))
            for _ in 0..<100 {
                try await Task.sleep(for: .milliseconds(100))
                if let found = try? await webView.evaluateJavaScript("document.documentElement.dataset.found") as? String { return found }
            }
            return nil
        }
        #expect(try await open() == "[null,null,0]")
        #expect(try await open() == #"["secret",3000,1]"#)  // Unloading alone keeps it.
        await ExtensionManager.eraseData(of: id.uuidString, in: controller)
        #expect(try await open() == "[null,null,0]")
        await ExtensionManager.eraseData(of: id.uuidString, in: controller)
    }

    @Test func anUnloadedExtensionsPagesClose() async throws {
        let manager = ExtensionManager.shared
        let (context, folder) = try await loaded(manager.controller)
        defer {
            try? manager.controller.unload(context)
            try? FileManager.default.removeItem(at: folder)
        }
        func window(isPrivate: Bool) -> BrowserWindowModel {
            let model = BrowserWindowModel(isPrivate: isPrivate)
            let host = NSWindow(contentRect: NSRect(x: 0, y: 0, width: 200, height: 200), styleMask: [.titled, .closable], backing: .buffered, defer: false)
            host.isReleasedWhenClosed = false
            model.window = host
            return model
        }
        let ordinary = window(isPrivate: false), hidden = window(isPrivate: true)
        let hosts = [ordinary.window, hidden.window]
        defer { hosts.forEach { $0?.close() } }
        let page = try #require(context.optionsPageURL)
        for model in [ordinary, hidden] { model.insertFromExtension(manager.makePage(page, for: context), at: 1, select: false) }
        let first = try #require(ordinary.tabs.first)
        manager.closePages(of: context, inPrivateWindowsOnly: true)
        #expect(ordinary.tabs.count == 2 && hidden.tabs.count == 1)
        // The extension's page is all the window has: the window stays, with a new tab.
        ordinary.close(first)
        manager.closePages(of: context)
        #expect(ordinary.tabs.count == 1 && ordinary.tabs.first?.showsExtensionPages == false)
    }
}
