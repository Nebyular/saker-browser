import AppKit
import Observation
import WebKit

/// One tab: its own WKWebView and the page state the window shows.
@MainActor @Observable
final class BrowserTab: NSObject, Identifiable, WKNavigationDelegate, WKUIDelegate {
    let id = UUID()
    /// Replaced when the tab goes to sleep, which releases the page's memory and web process.
    private(set) var webView: WKWebView
    /// When the tab was last selected or left, for putting unused tabs to sleep.
    @ObservationIgnored var lastUsed = Date()

    private(set) var title = ""
    /// The address of the page on screen: the committed page, never one a page has only started to load (a page
    /// could otherwise show another site's address over its own content).
    private(set) var url: URL?
    /// An address the user asked for (typed, a favourite, a link from another app), shown while it loads.
    @ObservationIgnored private var userPendingURL: URL?
    /// A main-frame navigation was allowed and has not committed or failed yet.
    @ObservationIgnored private var navigationPending = false
    private(set) var canGoBack = false
    private(set) var canGoForward = false
    private(set) var isLoading = false
    private(set) var progress = 0.0
    /// A short message for the window's status area: a rejected address or a download starting.
    var statusMessage: String?
    typealias PageFailure = Saker.PageFailure
    /// Sites the user chose to open over HTTP in HTTPS-only mode, until Saker quits.
    @ObservationIgnored static var insecureExceptions: Set<String> = []
    /// The http address replaced by an https attempt, so a failure can offer it.
    @ObservationIgnored private var upgradedFrom: URL?
    private(set) var failure: PageFailure? { didSet { if failure?.url != oldValue?.url { window?.sessionDidChange() } } }
    var isPinned = false
    /// True when the page and everything on it arrived over HTTPS.
    private(set) var isSecure = false
    @ObservationIgnored private var externalRequestPending = false
    /// The user asked to close this tab and the page is deciding (see `BrowserWindowModel.askToClose`).
    @ObservationIgnored var closeAnswer: ((Bool) -> Void)?
    var isClosing: Bool { closeAnswer != nil }

    /// The page's answer to closing: once only.
    func answerClose(_ leave: Bool) {
        guard let answer = closeAnswer else { return }
        closeAnswer = nil
        answer(leave)
    }
    /// "Leave this page?" is on screen for this tab.
    @ObservationIgnored var isAskingToLeave = false
    /// A pop-up the page on screen tried to open without a click (see `PopupBlocking`).
    var blockedPopup: BlockedPopup?
    /// The addons.mozilla.org listing whose "Add to Saker" bar the user dismissed in this tab.
    var dismissedListing: String?

    /// The page's icon.
    private(set) var icon: NSImage?
    /// Set while the page is a PDF (see `PDFTab`).
    private(set) var pdf: PDFTab?

    /// The FTP or SFTP folder on screen, drawn over a blank page. Every folder visited is a blank page in WebKit's own
    /// Back and Forward list, told apart by a random name no website can know.
    private(set) var remote: RemotePage?
    @ObservationIgnored private var remotePages: [String: RemotePage] = [:]
    @ObservationIgnored private var remoteSessions: [RemoteAddress: RemoteSession] = [:]

    private static let remoteBlank = "about:blank#"

    /// Shows an FTP, FTPS or SFTP address: typed, clicked, or from another app.
    func openRemote(_ address: RemoteAddress) {
        statusMessage = nil
        failure = nil
        isEditingAddress = false
        var server = address.server
        // Signed in to this server already (its address may not name the user).
        if server.user == nil, let known = remote?.session.server, known.scheme == server.scheme, known.host == server.host, known.port == server.port { server = known }
        var address = address
        address = RemoteAddress(scheme: server.scheme, host: server.host, port: server.port, user: server.user, path: address.path)
        let session = remoteSessions[server] ?? RemoteSession(server: server, isPrivate: webView.configuration.websiteDataStore.isPersistent == false)
        remoteSessions[server] = session
        let page = RemotePage(address: address, session: session)
        page.addressChanged = { [weak self] in self?.window?.sessionDidChange() }
        let name = UUID().uuidString
        remotePages[name] = page
        page.load()
        webView.load(URLRequest(url: URL(string: Self.remoteBlank + name)!))
    }

    /// The folder a blank page stands for. (`URL.fragment` is nil for about: addresses.)
    private func remotePage(at url: URL?) -> RemotePage? {
        guard let text = url?.absoluteString, text.hasPrefix(Self.remoteBlank) else { return nil }
        return remotePages[String(text.dropFirst(Self.remoteBlank.count))]
    }

    /// Shows the folder the blank page on screen stands for, if it does.
    private func syncRemote(_ shown: URL?) {
        let page = remotePage(at: shown)
        guard page !== remote else { return }
        remote?.stop()
        remote = page
        if page?.phase == .failed("Stopped.") { page?.load() }
        window?.sessionDidChange()
    }

    func download(_ entry: RemoteEntry, at address: RemoteAddress) {
        guard let remote else { return }
        remote.session.download(entry, at: address, window: window)
        window?.showsDownloads = true
    }

    /// What the page on screen is, once it has loaded: its icon, and whether it is a PDF.
    private func inspectPage() {
        guard let page = url, remote == nil else { return }
        let webView = webView
        Task {
            if await PDFTab.isPDF(webView) {
                if webView === self.webView, url == page, pdf == nil { pdf = PDFTab(url: page, tab: self) }
                return
            }
            let found = await SiteIcons.shared.load(for: webView, page: page, isPrivate: window?.isPrivate == true)
            if webView === self.webView, Self.sameSite(page, url) { icon = found }
        }
    }

    /// The symbol for tabs without a website's icon.
    var fallbackSymbol: String {
        if remote != nil || (url?.scheme?.lowercased()).flatMap(RemoteAddress.Scheme.init) != nil { return "externaldrive.connected.to.line.below" }
        if url?.isFileURL == true || pdf != nil { return "doc" }
        return showsStartPage ? "plus.square" : "globe"
    }

    /// Text being typed in the address bar for this tab, kept while switching tabs.
    var addressDraft = ""
    var isEditingAddress = false
    /// True for tabs a website opened; they show their page, not an empty address bar waiting for typing.
    let openedByPage: Bool
    /// Where the context menu's next "open link" goes (see `SakerWebView`).
    enum LinkTarget { case backgroundTab, newWindow, privateWindow }
    @ObservationIgnored var menuLinkTarget: LinkTarget?
    /// The tab's sound is muted (kept across sleep and restarts).
    private(set) var isMuted = false
    /// The page is playing sound (whether or not it is muted).
    private(set) var isPlayingAudio = false
    @ObservationIgnored private var audioObserver: AnyObject?

    func setMuted(_ muted: Bool) {
        guard TabAudio.isAvailable else { return }
        let changed = muted != isMuted
        isMuted = muted
        TabAudio.setMuted(muted, in: webView)
        if changed {
            window?.sessionDidChange()
            tellExtensions(.muted)
        }
    }

    /// A video from this tab is in picture in picture; the tab then never sleeps.
    var isInPictureInPicture = false
    /// Set for tabs an extension opened with its own pages (options, new tab); other tabs never show extension pages.
    var showsExtensionPages = false

    /// Page zoom for this tab (1 = 100%).
    private(set) var zoom = 1.0
    /// Find in page: whether the bar is open, what is searched for, and whether the last search found nothing.
    var findVisible = false
    var findQuery = ""
    private(set) var findNotFound = false
    private(set) var findFocusRequest = 0

    @ObservationIgnored weak var window: BrowserWindowModel?
    /// The history entry for the page on screen, so its title can be filled in when it arrives.
    @ObservationIgnored private var currentVisit: UUID?
    /// A restored tab that has not loaded yet: its saved state, address and title.
    private var deferred: SessionSnapshot.Tab?
    /// Restoring a tab reloads a page already in history; that load is not a new visit.
    @ObservationIgnored private var skipNextVisit = false
    /// The tab whose link opened this one, so tabs opened from one page line up after it.
    @ObservationIgnored weak var opener: BrowserTab?
    @ObservationIgnored private var observations: [NSKeyValueObservation] = []

    /// Settings shared by every tab Saker creates itself. Website-opened tabs use the configuration WebKit hands over.
    static func makeConfiguration() -> WKWebViewConfiguration {
        let configuration = WKWebViewConfiguration()
        configuration.websiteDataStore = ActiveProfile.shared.websiteDataStore
        // Websites may open tabs only in response to a click or key press.
        configuration.preferences.javaScriptCanOpenWindowsAutomatically = false
        // Videos and other elements may go full screen.
        configuration.preferences.isElementFullscreenEnabled = true
        // Safe Browsing warnings (the sandbox reaches the service through an approved lookup exception).
        configuration.preferences.isFraudulentWebsiteWarningEnabled = ProfileStore.shared.settings.warnAboutDangerousSites
        // Safari web extensions the user turned on run in every tab (content scripts, blocking rules, tabs API).
        configuration.webExtensionController = ExtensionManager.shared.controller
        configuration.mediaTypesRequiringUserActionForPlayback =
            ProfileStore.shared.settings.blockAutoplayWithSound ? .audio : []
        configuration.applicationNameForUserAgent = BrowserIdentity.applicationName
        configuration.preferences.minimumFontSize = Double(ProfileStore.shared.settings.minimumFontSize)
        BrowserIdentity.setGlobalPrivacyControl(ProfileStore.shared.settings.globalPrivacyControl, in: configuration)
        PictureInPicture.enable(in: configuration)
        PopupBlocking.install(in: configuration)
        PageNotifications.install(in: configuration)
        return configuration
    }

    init(configuration: WKWebViewConfiguration = BrowserTab.makeConfiguration(), openedByPage: Bool = false) {
        self.openedByPage = openedByPage
        webView = SakerWebView(frame: .zero, configuration: configuration)
        super.init()
        (webView as? SakerWebView)?.tab = self
        setUpWebView()
    }

    private func setUpWebView() {
        webView.navigationDelegate = self
        webView.uiDelegate = self
        webView.allowsBackForwardNavigationGestures = true
        webView.allowsMagnification = true
        webView.pageZoom = zoom
        // Pages can be inspected from Safari's Develop menu only when the user allows it in Settings.
        webView.isInspectable = ProfileStore.shared.settings.allowWebInspector
        // A tab that slept or was restored keeps its mute.
        if isMuted { TabAudio.setMuted(true, in: webView) }
        isPlayingAudio = false
        observe()
    }

    /// Tells extensions that this tab's title, address or loading state changed.
    func tellExtensions(_ change: WKWebExtension.TabChangedProperties) {
        guard window?.tabs.contains(where: { $0 === self }) == true else { return }
        ExtensionManager.shared.controller.didChangeTabProperties(change, for: self)
    }

    // MARK: Sleeping

    /// A sleeping tab (or a restored one not yet shown) keeps only its saved state until it is selected.
    var isAsleep: Bool { deferred != nil }

    /// Whether the tab may sleep now: it has a page, is not selected, not loading, plays no media and has no video in
    /// picture in picture.
    func canSleep() async -> Bool {
        guard deferred == nil, failure == nil, remote == nil, !isLoading, !isInPictureInPicture, window?.selectedTabID != id,
              sessionTab() != nil else { return false }
        let media = await webView.requestMediaPlaybackState()
        return media != .playing && window?.selectedTabID != id
    }

    /// Keeps the tab's address, title and back/forward history, and releases the page itself.
    func sleep() {
        guard deferred == nil, let saved = sessionTab() else { return }
        let old = webView
        observations.forEach { $0.invalidate() }
        observations.removeAll()
        old.stopLoading()
        old.navigationDelegate = nil
        old.uiDelegate = nil
        old.removeFromSuperview()
        deferred = saved
        findVisible = false
        currentVisit = nil
        pdf?.close()
        pdf = nil
        webView = SakerWebView(frame: .zero, configuration: old.configuration)
        (webView as? SakerWebView)?.tab = self
        setUpWebView()
        browserLog.debug("Tab put to sleep")
    }

    /// A tab from a saved session or a closed tab. It loads when `loadIfDeferred()` is called (when it is selected).
    convenience init(restoring saved: SessionSnapshot.Tab, configuration: WKWebViewConfiguration) {
        self.init(configuration: configuration)
        deferred = saved
        isPinned = saved.pinned ?? false
        setMuted(saved.muted ?? false)
        title = saved.title
        url = URL(string: saved.url)
    }

    var isDeferred: Bool { deferred != nil }

    /// A new tab set to open a blank page instead of the start page.
    var showsBlank = false

    /// A blank tab shows the start page instead of an empty web view.
    var showsStartPage: Bool { !showsBlank && deferred == nil && failure == nil && displayAddress.isEmpty && !isLoading }

    /// History › Home and the Home button: the home page, or the start page when none is set.
    func goHome() {
        statusMessage = nil
        isEditingAddress = false
        if let home = ProfileStore.shared.settings.homeURL {
            loadForUser(home)
        } else {
            showsBlank = false
            failure = nil
            webView.load(URLRequest(url: URL(string: "about:blank")!))
        }
    }

    /// File › Print…; the system print panel also saves as PDF.
    func print() {
        guard let host = webView.window else { return }
        let info = NSPrintInfo.shared.copy() as! NSPrintInfo
        if pdf != nil {
            // A PDF's pages bring their own margins; more would cut off what lies in them.
            info.leftMargin = 0
            info.rightMargin = 0
            info.topMargin = 0
            info.bottomMargin = 0
        }
        let operation = webView.printOperation(with: info)
        operation.showsPrintPanel = true
        operation.showsProgressPanel = true
        // WKWebView prints a blank page unless the operation's view has a size.
        operation.view?.frame = webView.bounds
        operation.runModal(for: host, delegate: nil, didRun: nil, contextInfo: nil)
    }

    func loadIfDeferred() {
        guard deferred != nil else { return }
        guard !ExtensionManager.shared.isStarting else {
            ExtensionManager.shared.afterStart { [weak self] in
                if self?.window?.selectedTabID == self?.id { self?.loadIfDeferred() }
            }
            return
        }
        guard let saved = deferred else { return }
        deferred = nil
        if let address = URL(string: saved.url).flatMap(RemoteAddress.init) {
            openRemote(address)
            return
        }
        skipNextVisit = true
        if let state = saved.state {
            webView.interactionState = state as NSData
        } else if let target = URL(string: saved.url), BrowsingDataRules.isRecordable(target) {
            webView.load(URLRequest(url: target))
        }
    }

    /// What the session file keeps for this tab; nil for a blank tab.
    func sessionTab() -> SessionSnapshot.Tab? {
        if var deferred { deferred.pinned = isPinned; deferred.muted = isMuted ? true : nil; return deferred }
        if let remote {
            return SessionSnapshot.Tab(url: remote.address.url.absoluteString, title: remote.title, state: nil,
                                       pinned: isPinned ? true : nil, muted: isMuted ? true : nil)
        }
        // A tab whose page failed keeps the address it was opening, so it comes back to try again.
        if url == nil, let failed = failure?.url, BrowsingDataRules.isRecordable(failed) {
            return SessionSnapshot.Tab(url: failed.absoluteString, title: title, state: nil,
                                       pinned: isPinned ? true : nil, muted: isMuted ? true : nil)
        }
        guard let url, BrowsingDataRules.isRecordable(url) else { return nil }
        return SessionSnapshot.Tab(url: url.absoluteString, title: title, state: webView.interactionState as? Data,
                                   pinned: isPinned ? true : nil, muted: isMuted ? true : nil)
    }

    /// What Saker Sync shows other devices for this tab (spec 5.7); nil for a blank tab.
    func syncTab() -> SyncTab? {
        if let deferred { return SyncTab(title: deferred.title, url: deferred.url, pinned: isPinned, lastUsed: lastUsed) }
        guard let address = url ?? failure?.url, BrowsingDataRules.isRecordable(address) else { return nil }
        return SyncTab(title: title, url: address.absoluteString, pinned: isPinned, lastUsed: lastUsed)
    }

    var displayTitle: String {
        if let remote { return remote.title }
        if !title.isEmpty { return title }
        if let host = (url ?? failure?.url)?.host(), !host.isEmpty { return host }
        // A local file without a title (a PDF, a text file) shows its name.
        if let file = url, file.isFileURL, !file.lastPathComponent.isEmpty { return file.lastPathComponent }
        return "New Tab"
    }

    /// The address the bar shows: a failed page's address, an address the user is loading, or the page on screen.
    /// A blank page shows an empty bar.
    var shownURL: URL? {
        if let remote, failure == nil, !navigationPending { return remote.address.url }
        // After a crash WebKit forgets the address; keep showing the page that stopped.
        guard let shown = failure?.url ?? (navigationPending ? userPendingURL : nil) ?? url,
              !shown.absoluteString.hasPrefix("about:blank") else { return nil }
        return shown
    }

    /// The full address, for editing. User names and passwords in it are never shown.
    var displayAddress: String {
        shownURL.map { Self.withoutUserInfo($0) } ?? ""
    }

    /// The website's host, shown when the bar is not being edited (as Safari does), so a long address cannot push the
    /// real site out of view. Other addresses (files, about:) show in full.
    var displayHost: String {
        guard let shown = shownURL else { return "" }
        guard ["http", "https"].contains(shown.scheme?.lowercased() ?? ""), let host = shown.host(percentEncoded: true),
              !host.isEmpty else { return displayAddress }
        return host.hasPrefix("www.") ? String(host.dropFirst(4)) : host
    }

    nonisolated static func withoutUserInfo(_ url: URL) -> String {
        guard url.user != nil || url.password != nil,
              var parts = URLComponents(url: url, resolvingAgainstBaseURL: false) else { return url.absoluteString }
        parts.user = nil
        parts.password = nil
        return parts.url?.absoluteString ?? url.absoluteString
    }

    /// The page on screen changed address: a committed load, or a same-page change (#fragment, history.pushState).
    private func showCommitted(_ new: URL?) {
        isSecure = webView.hasOnlySecureContent && new?.scheme == "https" && !hasUntrustedCertificate
        syncRemote(new)
        guard new != url else { return }
        if !Self.sameSite(new ?? URL(string: "about:blank")!, url) { icon = nil }
        url = new
        window?.sessionDidChange()
        tellExtensions(.URL)
    }

    /// Starts a load the user asked for; its address shows while it loads.
    func loadForUser(_ target: URL) {
        if let address = RemoteAddress(target) { openRemote(address); return }
        userPendingURL = target
        // WebKit shows the new address at once; the padlock and bar keep the page on screen until it commits.
        navigationPending = true
        webView.load(URLRequest(url: target))
    }

    // MARK: Navigation

    func submitAddress(_ text: String) {
        // "keyword text" for an extension's address-bar keyword goes to the extension (omnibox.onInputEntered).
        if let match = ExtensionSurfaces.shared.omniboxMatch(text), window?.isPrivate != true || match.context.hasAccessToPrivateData {
            isEditingAddress = false
            statusMessage = nil
            ExtensionSurfaces.shared.enterOmnibox(match.input, for: match.context)
            return
        }
        switch AddressResolver.resolve(text, search: ProfileStore.shared.settings.searchTarget) {
        case .navigate(let target):
            browserLog.debug("Address submitted; loading \(target.absoluteString, privacy: .private)")
            statusMessage = nil
            isEditingAddress = false
            loadForUser(target)
            webView.window?.makeFirstResponder(webView)
        case .remote(let target):
            if let address = RemoteAddress(target) { openRemote(address) }
        case .external(let target):
            statusMessage = nil
            confirmOpeningExternal(target)
        case .rejected(let message):
            browserLog.debug("Address rejected: \(message, privacy: .public)")
            statusMessage = message
        }
    }

    /// Opens a file chosen with File › Open File… or sent by another app. WebKit may read only that file.
    func openFile(_ file: URL) {
        statusMessage = nil
        failure = nil
        webView.loadFileURL(file, allowingReadAccessTo: file)
    }

    /// Asks before handing a link to another app (Mail for mailto:, and so on), as Windows does.
    func confirmOpeningExternal(_ target: URL) {
        let scheme = target.scheme ?? ""
        guard let app = NSWorkspace.shared.urlForApplication(toOpen: target) else {
            statusMessage = "No app on this Mac opens “\(scheme):” links."
            return
        }
        guard !externalRequestPending else { return }
        externalRequestPending = true
        let name = FileManager.default.displayName(atPath: app.path).replacingOccurrences(of: ".app", with: "")
        let alert = NSAlert()
        alert.messageText = "Open “\(name)”?"
        alert.informativeText = "This “\(scheme):” link opens in \(name), outside Saker."
        alert.addButton(withTitle: "Open")
        alert.addButton(withTitle: "Cancel")
        Task {
            window?.select(self)
            let response: NSApplication.ModalResponse
            if let host = window?.window { response = await alert.beginSheetModal(for: host) } else { response = alert.runModal() }
            externalRequestPending = false
            if response == .alertFirstButtonReturn { NSWorkspace.shared.open(target) }
        }
    }

    /// View › View Source: the page's original HTML, from WebKit's web archive of the page.
    func viewSource() {
        guard let pageURL = url else { return }
        Task {
            let result = await withCheckedContinuation { continuation in
                webView.createWebArchiveData { continuation.resume(returning: $0) }
            }
            guard let archive = try? result.get(),
                  let plist = try? PropertyListSerialization.propertyList(from: archive, format: nil) as? [String: Any],
                  let main = plist["WebMainResource"] as? [String: Any],
                  let data = main["WebResourceData"] as? Data else {
                statusMessage = "The source of this page is not available."
                return
            }
            let encodingName = main["WebResourceTextEncodingName"] as? String
            let encoding = encodingName.map { CFStringConvertEncodingToNSStringEncoding(CFStringConvertIANACharSetNameToEncoding($0 as CFString)) }
            let text = encoding.flatMap { String(data: data, encoding: String.Encoding(rawValue: $0)) }
                ?? String(decoding: data, as: UTF8.self)
            SourceWindow.show(text: text, for: pageURL)
        }
    }

    func goBack() { webView.goBack() }
    /// The error page's Go Back: the page before the failed one is still loaded underneath, so the error goes.
    func goBackFromFailure() { failure = nil }
    func goForward() { webView.goForward() }
    func reload() {
        statusMessage = nil
        if let remote { remote.load(); return }
        // After a crash or a failed load, load the address again rather than the error state.
        if let failure, failure.continuesInsecurely, let target = failure.url, let host = target.host()?.lowercased() {
            Self.insecureExceptions.insert(host)
            self.failure = nil
            loadForUser(target)
            return
        }
        if let target = failure?.url ?? (failure != nil ? url : nil), BrowsingDataRules.isRecordable(target) {
            failure = nil
            loadForUser(target)
        } else {
            failure = nil
            webView.reload()
        }
    }
    func stopLoading() { remote?.stop(); webView.stopLoading() }

    // MARK: Zoom

    static let zoomLevels = [0.5, 0.67, 0.75, 0.8, 0.9, 1.0, 1.1, 1.25, 1.5, 1.75, 2.0, 2.5, 3.0]

    func zoomIn() { setZoom(Self.zoomLevels.first { $0 > zoom + 0.001 } ?? zoom) }
    func zoomOut() { setZoom(Self.zoomLevels.last { $0 < zoom - 0.001 } ?? zoom) }
    func resetZoom() { setZoom(1.0) }

    private func setZoom(_ value: Double) {
        zoom = value
        webView.pageZoom = value
    }

    // MARK: Find in page

    func showFind() {
        findVisible = true
        findFocusRequest += 1
    }

    func hideFind() {
        findVisible = false
        findNotFound = false
        webView.window?.makeFirstResponder(webView)
    }

    /// Finds the next (or previous) match after the current selection, wrapping around the page.
    func find(backwards: Bool = false) {
        guard !findQuery.isEmpty else { findNotFound = false; return }
        if !findVisible { showFind() }
        let configuration = WKFindConfiguration()
        configuration.backwards = backwards
        configuration.wraps = true
        configuration.caseSensitive = false
        let query = findQuery
        Task {
            let result = try? await webView.find(query, configuration: configuration)
            if query == findQuery { findNotFound = result?.matchFound != true }
        }
    }

    private func observe() {
        func watch<Value>(_ keyPath: KeyPath<WKWebView, Value>, _ apply: @escaping @MainActor (BrowserTab, WKWebView) -> Void) {
            observations.append(webView.observe(keyPath, options: [.initial, .new]) { [weak self] webView, _ in
                MainActor.assumeIsolated {
                    guard let self else { return }
                    apply(self, webView)
                }
            })
        }
        watch(\.title) { tab, webView in
            guard tab.deferred == nil else { return }
            tab.title = webView.title ?? ""
            if let visit = tab.currentVisit, !tab.title.isEmpty { ProfileStore.shared.updateVisitTitle(visit, title: tab.title) }
            tab.window?.sessionDidChange()
            tab.tellExtensions(.title)
        }
        watch(\.url) { tab, webView in
            guard tab.deferred == nil else { return }
            // WebKit shows a page's pending address before it loads; Saker waits for the commit (see `url`). Only
            // changes within the page's own site (history.pushState, #fragment) show without one.
            if let new = webView.url, Self.sameSite(new, tab.url) { tab.showCommitted(new) }
            tab.addressChanged()
        }
        audioObserver = TabAudio.observePlaying(webView) { [weak self] in
            guard let self else { return }
            let playing = TabAudio.isPlayingAudio(self.webView)
            guard playing != self.isPlayingAudio else { return }
            self.isPlayingAudio = playing
            self.tellExtensions(.playingAudio)
        }
        watch(\.canGoBack) { tab, webView in tab.canGoBack = webView.canGoBack }
        watch(\.canGoForward) { tab, webView in tab.canGoForward = webView.canGoForward }
        watch(\.isLoading) { tab, webView in
            tab.isLoading = webView.isLoading
            if !webView.isLoading, tab.deferred == nil {
                // The load ended (or never started: a same-page navigation); show what is on screen.
                tab.navigationPending = false
                tab.userPendingURL = nil
                if let new = webView.url, Self.sameSite(new, tab.url) { tab.showCommitted(new) }
            }
            tab.tellExtensions(.loading)
        }
        watch(\.estimatedProgress) { tab, webView in tab.progress = webView.estimatedProgress }
        watch(\.hasOnlySecureContent) { tab, webView in
            tab.isSecure = webView.hasOnlySecureContent && tab.url?.scheme == "https" && !tab.hasUntrustedCertificate
        }
    }

    /// The page's address after its last load, to tell same-page navigations (history.pushState, #fragment) apart.
    @ObservationIgnored private var loadedURL: URL?

    /// An address change without a page load is a same-page navigation (webNavigation.onHistoryStateUpdated or
    /// onReferenceFragmentUpdated for extensions). Checked after WebKit's own callbacks for a real load have run.
    private func addressChanged() {
        Task { @MainActor [weak self] in
            guard let self, let new = self.webView.url, !self.webView.isLoading, let old = self.loadedURL, new != old else { return }
            self.loadedURL = new
            var a = URLComponents(url: new, resolvingAgainstBaseURL: false), b = URLComponents(url: old, resolvingAgainstBaseURL: false)
            a?.fragment = nil
            b?.fragment = nil
            let event = a == b ? "webNavigation.onReferenceFragmentUpdated" : "webNavigation.onHistoryStateUpdated"
            ExtensionServices.shared.navigation(event, in: self, url: new)
        }
    }

    /// Whether an address change outside a commit stays on the page's own site (history.pushState and #fragment
    /// jumps cannot change it). Any other change is shown only when WebKit commits the new page.
    nonisolated static func sameSite(_ new: URL, _ current: URL?) -> Bool {
        guard let current else { return false }
        return new.scheme?.lowercased() == current.scheme?.lowercased() && new.host()?.lowercased() == current.host()?.lowercased()
            && new.port == current.port
    }

    /// A jump to a #fragment of the page on screen: WebKit changes the address without loading or committing a page.
    nonisolated static func isSameDocument(_ action: WKNavigationAction, from current: URL?) -> Bool {
        guard let target = action.request.url, let current, target.fragment != nil,
              action.navigationType != .reload, action.navigationType != .formSubmitted,
              action.request.httpMethod == nil || action.request.httpMethod == "GET" else { return false }
        var a = URLComponents(url: target, resolvingAgainstBaseURL: false), b = URLComponents(url: current, resolvingAgainstBaseURL: false)
        a?.fragment = nil
        b?.fragment = nil
        return a != nil && a == b
    }

    /// ⌘-click and middle-click open a link in a new background tab; ⌘⇧-click opens it and switches to it.
    private func openInNewTab(_ action: WKNavigationAction) -> Bool {
        let flags = action.modifierFlags.intersection(.deviceIndependentFlagsMask)
        let middleClick = action.buttonNumber == 4
        guard action.navigationType == .linkActivated, flags.contains(.command) || middleClick,
              let window, let url = action.request.url, url.scheme == "http" || url.scheme == "https" else { return false }
        let tab = window.makeTab()
        tab.webView.load(action.request)
        window.insert(tab, after: self, select: flags.contains(.shift))
        ExtensionServices.shared.navigation("webNavigation.onCreatedNavigationTarget", in: tab, url: url, source: self)
        return true
    }

    // MARK: WKNavigationDelegate

    func webView(_ webView: WKWebView, decidePolicyFor navigationAction: WKNavigationAction) async -> WKNavigationActionPolicy {
        if openInNewTab(navigationAction) { return .cancel }
        if navigationAction.navigationType == .reload { pdf?.jumpedTo = nil }
        // HTTPS-only mode: main-frame http pages are tried over https first.
        if navigationAction.targetFrame?.isMainFrame == true, ProfileStore.shared.settings.httpsOnly,
           let target = navigationAction.request.url, let secure = BrowsingDataRules.httpsUpgrade(of: target),
           let host = target.host()?.lowercased(), !Self.insecureExceptions.contains(host) {
            // The https page sent us back to http: there is no secure version to show.
            if upgradedFrom?.host()?.lowercased() == host {
                upgradedFrom = nil
                failure = PageFailure(kind: .insecureFallback, title: "Secure connection not available",
                                      message: "\(host) sends HTTPS visitors back to HTTP, so Saker didn't open the insecure page.",
                                      action: "Continue to HTTP Site", url: target, continuesInsecurely: true)
                return .cancel
            }
            upgradedFrom = target
            if userPendingURL == target { userPendingURL = secure }
            webView.load(URLRequest(url: secure))
            return .cancel
        }
        // An extension's page going to a website continues in an ordinary tab (see `replaceExtensionPage`).
        if showsExtensionPages, navigationAction.targetFrame?.isMainFrame == true, let target = navigationAction.request.url,
           ["http", "https"].contains(target.scheme?.lowercased() ?? ""), let window {
            window.replaceExtensionPage(self, with: target)
            return .cancel
        }
        // Extension pages open only in tabs the extension opened for them, never from an ordinary page.
        if navigationAction.targetFrame?.isMainFrame != false, navigationAction.request.url?.scheme == "webkit-extension",
           !showsExtensionPages {
            return .cancel
        }
        // FTP and SFTP links open only when clicked; pages cannot start those connections themselves.
        if let target = navigationAction.request.url, RemoteAddress.Scheme(rawValue: target.scheme?.lowercased() ?? "") != nil {
            if navigationAction.navigationType == .linkActivated, let address = RemoteAddress(target) {
                if navigationAction.targetFrame == nil, let window {
                    let tab = window.makeTab()
                    window.insert(tab, after: self)
                    tab.openRemote(address)
                } else { openRemote(address) }
            }
            return .cancel
        }
        // Links for other apps are offered to the user only when they clicked them; pages cannot open apps themselves.
        if let target = navigationAction.request.url, navigationAction.targetFrame?.isMainFrame != false,
           let external = AddressResolver.externalAppURL(target.absoluteString) {
            if navigationAction.navigationType == .linkActivated { confirmOpeningExternal(external) }
            return .cancel
        }
        // Links with the download attribute.
        if navigationAction.shouldPerformDownload { return .download }
        if navigationAction.targetFrame?.isMainFrame == true, !Self.isSameDocument(navigationAction, from: webView.url),
           remotePage(at: navigationAction.request.url) == nil {
            // Until it commits, the bar keeps the page on screen; a load the page started replaces the user's.
            navigationPending = true
            if navigationAction.request.url != userPendingURL { userPendingURL = nil }
        }
        return .allow
    }

    /// Files WebKit cannot show, and responses marked as attachments, are downloaded.
    func webView(_ webView: WKWebView, decidePolicyFor navigationResponse: WKNavigationResponse) async -> WKNavigationResponsePolicy {
        if !navigationResponse.canShowMIMEType { return .download }
        if let response = navigationResponse.response as? HTTPURLResponse,
           let disposition = response.value(forHTTPHeaderField: "Content-Disposition"),
           disposition.trimmingCharacters(in: .whitespaces).lowercased().hasPrefix("attachment") {
            return .download
        }
        return .allow
    }

    func webView(_ webView: WKWebView, navigationAction: WKNavigationAction, didBecome download: WKDownload) {
        DownloadManager.shared.track(download, from: webView)
    }

    func webView(_ webView: WKWebView, navigationResponse: WKNavigationResponse, didBecome download: WKDownload) {
        DownloadManager.shared.track(download, from: webView)
        statusMessage = "Downloading “\(navigationResponse.response.suggestedFilename ?? "file")”. See Downloads in the toolbar."
    }

    func webView(_ webView: WKWebView, didStartProvisionalNavigation navigation: WKNavigation!) {
        statusMessage = nil
        failure = nil
    }

    /// Each committed page is a history visit.
    func webView(_ webView: WKWebView, didCommit navigation: WKNavigation!) {
        navigationPending = false
        userPendingURL = nil
        showCommitted(webView.url)
        checkCommittedCertificate()
        loadedURL = webView.url
        if let pdf, let jumpedTo = pdf.jumpedTo, webView.url == jumpedTo { return }
        PageNotifications.shared.pageChanged(self)
        blockedPopup = nil
        pdf?.close()
        pdf = nil
        applyPopupPermission()
        if webView.url?.scheme == "https" { upgradedFrom = nil }
        if skipNextVisit || window?.isPrivate == true {
            skipNextVisit = false
            currentVisit = nil
            return
        }
        currentVisit = webView.url.flatMap { ProfileStore.shared.addVisit(url: $0, title: webView.title ?? "") }
    }

    func webView(_ webView: WKWebView, didFinish navigation: WKNavigation!) { inspectPage() }

    func webView(_ webView: WKWebView, didFailProvisionalNavigation navigation: WKNavigation!, withError error: any Error) {
        navigationPending = false
        report(error)
        userPendingURL = nil
    }

    func webView(_ webView: WKWebView, didFail navigation: WKNavigation!, withError error: any Error) {
        navigationPending = false
        report(error)
    }

    func webViewWebContentProcessDidTerminate(_ webView: WKWebView) {
        browserLog.error("Web content process ended")
        navigationPending = false
        userPendingURL = nil
        failure = PageFailure(kind: .rendererEnded, title: "This webpage stopped",
                              message: "The page's process ended, perhaps because it used too much memory.",
                              action: "Reload", url: url)
    }

    private func report(_ error: any Error) {
        let error = error as NSError
        browserLog.error("Load failed: \(error.domain, privacy: .public) \(error.code, privacy: .public)")
        if error.domain == NSURLErrorDomain && error.code == NSURLErrorCancelled { return }
        // WebKit ends the page load this way when a response becomes a download; that is not a failure.
        if error.domain == "WebKitErrorDomain" && error.code == 102 { return }
        let failing = error.userInfo[NSURLErrorFailingURLErrorKey] as? URL
        // An https attempt made by HTTPS-only mode failed: offer the http page instead of a plain error.
        if let original = upgradedFrom, failing?.host() == original.host() {
            upgradedFrom = nil
            failure = PageFailure(kind: .insecureFallback, title: "Secure connection not available",
                                  message: "\(original.host() ?? "This site") didn't load over HTTPS, so Saker didn't open the insecure page.",
                                  action: "Continue to HTTP Site", url: original, continuesInsecurely: true)
            return
        }
        failure = PageFailure.from(error)
    }

    /// The error page's Visit This Website, after the user confirmed: trusts this certificate for this site until
    /// Saker quits (in this profile or private window only) and loads the page.
    func trustCertificateAndContinue() {
        guard let failure, let problem = failure.certificate, let target = failure.url else { return }
        CertificateExceptions.add(problem, in: webView.configuration.websiteDataStore)
        self.failure = nil
        loadForUser(target)
    }

    /// The page on screen arrived with a certificate the system doesn't trust (one the user chose to accept).
    private(set) var hasUntrustedCertificate = false

    /// Connection info's Stop Trusting: forgets the exception and replaces the page with the error page at once
    /// (WebKit would otherwise keep using the connection it already accepted).
    func stopTrustingCertificate() {
        guard let shown = url, let host = shown.host() else { return }
        CertificateExceptions.remove(host: host, in: webView.configuration.websiteDataStore)
        guard let trust = webView.serverTrust else { return }
        webView.stopLoading()
        failure = PageFailure.certificate(trust, url: shown)
    }

    /// Checks the committed page's certificate: a page whose certificate the system doesn't trust is shown only with
    /// the user's exception for that site; otherwise it is stopped and the error page shown.
    private func checkCommittedCertificate() {
        hasUntrustedCertificate = false
        guard let shown = webView.url, shown.scheme?.lowercased() == "https", let trust = webView.serverTrust,
              !PageFailure.isTrusted(trust) else { return }
        hasUntrustedCertificate = true
        isSecure = false
        if !CertificateExceptions.allows(trust, host: shown.host() ?? "", in: webView.configuration.websiteDataStore) {
            webView.stopLoading()
            failure = PageFailure.certificate(trust, url: shown)
        }
    }

    // MARK: WKUIDelegate

    /// A website opened a window (a target=_blank link or window.open after a click): it becomes a tab next to this one.
    func webView(_ webView: WKWebView, createWebViewWith configuration: WKWebViewConfiguration,
                 for navigationAction: WKNavigationAction, windowFeatures: WKWindowFeatures) -> WKWebView? {
        guard let window else { return nil }
        // A link from the context menu goes where the user chose.
        if let target = menuLinkTarget {
            menuLinkTarget = nil
            switch target {
            case .backgroundTab:
                let tab = BrowserTab(configuration: configuration, openedByPage: true)
                window.insert(tab, after: self, select: false)
                if let url = navigationAction.request.url {
                    ExtensionServices.shared.navigation("webNavigation.onCreatedNavigationTarget", in: tab, url: url, source: self)
                }
                return tab.webView
            case .newWindow, .privateWindow:
                // A new window has its own web views (a private one its own website data), so the link opens there
                // by address, without a connection to this page.
                if let url = navigationAction.request.url {
                    BrowserWindowModel.openInNewWindow(url, isPrivate: target == .privateWindow || window.isPrivate)
                }
                return nil
            }
        }
        // A ⌘-clicked target=_blank link still opens in the background.
        let flags = navigationAction.modifierFlags.intersection(.deviceIndependentFlagsMask)
        let background = (flags.contains(.command) || navigationAction.buttonNumber == 4) && !flags.contains(.shift)
        let tab = BrowserTab(configuration: configuration, openedByPage: true)
        window.insert(tab, after: self, select: !background)
        if let url = navigationAction.request.url {
            ExtensionServices.shared.navigation("webNavigation.onCreatedNavigationTarget", in: tab, url: url, source: self)
        }
        return tab.webView
    }

    func webViewDidClose(_ webView: WKWebView) {
        // The page agreed to close after the user closed its tab; otherwise the page closed itself (window.close()).
        if isClosing { answerClose(true) } else { window?.close(self) }
    }
}
