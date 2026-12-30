import AppKit
import Observation
import UniformTypeIdentifiers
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
    @ObservationIgnored private(set) var userPendingURL: URL?
    /// A main-frame navigation was allowed and has not committed or failed yet.
    @ObservationIgnored private var navigationPending = false {
        didSet { if !navigationPending { pendingMainURL = nil; if isCovered { isCovered = false } } }
    }
    /// The address of that navigation.
    @ObservationIgnored private(set) var pendingMainURL: URL?
    /// The main frame's last allowed response: the page about to be committed.
    @ObservationIgnored private var respondedURL: URL?
    /// The page on screen is hidden while the bar shows another site's address: a second try of a failed page, or a
    /// server's sign-in prompt. The old page could otherwise pose as the new site.
    private(set) var isCovered = false
    func coverPage(showing address: URL?) {
        isCovered = true
        if let address { userPendingURL = address }
    }
    /// Dialogs waiting for the user to come to this tab, and how many this page has shown (see `PageDialogs`).
    @ObservationIgnored var dialogsWaiting: [CheckedContinuation<Bool, Never>] = []
    var wantsAttention = false
    @ObservationIgnored var dialogsShown = 0
    @ObservationIgnored var dialogsStopped = false
    /// Private by its website data, so it stays true after the tab has left its window.
    var isPrivate: Bool { !webView.configuration.websiteDataStore.isPersistent }
    @ObservationIgnored private var inspection: Task<Void, Never>?
    @ObservationIgnored private var fullScreenNotice: FullScreenNotice?
    private(set) var canGoBack = false
    private(set) var canGoForward = false
    private(set) var isLoading = false
    private(set) var progress = 0.0
    /// A short message for the window's status area: a rejected address or a download starting.
    var statusMessage: String?
    typealias PageFailure = Saker.PageFailure
    /// Sites the user chose to open over HTTP in HTTPS-only mode, until Saker quits; a private window's are its own.
    private static var insecureExceptions: [UUID: Set<String>] = [:]
    static func allowsInsecure(_ address: URL, in store: WKWebsiteDataStore) -> Bool {
        insecureExceptions[store.sakerID]?.contains(server(of: address)) == true
    }
    static func allowInsecure(_ address: URL, in store: WKWebsiteDataStore) {
        insecureExceptions[store.sakerID, default: []].insert(server(of: address))
    }
    /// With the port, so a dead port a page picks can't open the whole site to HTTP.
    private static func server(of address: URL) -> String { "\(address.host()?.lowercased() ?? ""):\(address.port ?? 80)" }
    /// The http address WebKit is opening over https for HTTPS-only mode, so a failure can offer it.
    @ObservationIgnored private var upgradedFrom: URL?
    private(set) var failure: PageFailure? { didSet { if failure?.url != oldValue?.url { window?.sessionDidChange() } } }
    var isPinned = false
    /// The tab's group in its window, and the user's colour for a pinned tab (nil is the default look).
    var groupID: UUID?
    var pinColour: String?
    /// The tab's id in Saker Sync, while it is pinned or grouped, and the address last shared from here or taken from there.
    @ObservationIgnored var sharedID: UUID?
    @ObservationIgnored var collectedURL: String?
    /// True when the page and everything on it arrived over HTTPS.
    private(set) var isSecure = false
    @ObservationIgnored private var externalRequestPending = false
    @ObservationIgnored private var externalRefused = false
    /// The user cancelled a website's sign-in prompt here.
    @ObservationIgnored var signInRefused = false
    /// The user chose Open Pop-up for the one opening now.
    @ObservationIgnored var opensPopupForUser = false
    /// Files saved since the user last did something here, and the site's answer about saving several (see `mayDownload`).
    @ObservationIgnored private var downloadsSinceAction = 0
    @ObservationIgnored private var countedAction = Date.distantPast
    @ObservationIgnored private var manyDownloads: Bool?
    @ObservationIgnored private var downloadQuestion: Task<Bool, Never>?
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
        let webView = webView, isPrivate = isPrivate
        inspection?.cancel()
        inspection = Task { [weak self] in
            if await PDFTab.isPDF(webView) {
                if let self, webView === self.webView, self.url == page, self.pdf == nil { self.pdf = PDFTab(url: page, tab: self) }
                return
            }
            guard !Task.isCancelled else { return }
            let found = await SiteIcons.shared.load(for: webView, page: page, isPrivate: isPrivate)
            if let self, !Task.isCancelled, webView === self.webView, Self.sameSite(page, self.url) { self.icon = found }
        }
    }

    /// The tab closed: its page stops at once, even while something still holds the web view, and its dialogs end.
    func endPage() {
        inspection?.cancel()
        answerWaitingDialogs(onScreen: false)
        guard deferred == nil else { return }
        pdf?.close()
        PageNotifications.shared.tabEnded(self)
        remotePages.values.forEach { $0.stop() }
        remoteSessions.values.forEach { $0.close() }
        observations.forEach { $0.invalidate() }
        observations.removeAll()
        Self.end(webView)
    }

    /// Stops a page that is no longer shown: an empty page takes its place.
    private static func end(_ webView: WKWebView) {
        webView.stopLoading()
        webView.navigationDelegate = nil
        webView.uiDelegate = nil
        webView.loadHTMLString("", baseURL: nil)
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
    @ObservationIgnored var openerHost: String?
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
    /// The page's frames with a video that can be in picture in picture, the latest last.
    private var pictureInPictureFrames: [WKFrameInfo] = []
    var pictureInPictureFrame: WKFrameInfo? { pictureInPictureFrames.last }

    func offerPictureInPicture(_ frame: WKFrameInfo) {
        forgetPictureInPicture(frame)
        // A page can have any number of frames.
        pictureInPictureFrames = pictureInPictureFrames.suffix(15) + [frame]
    }

    func forgetPictureInPicture(_ frame: WKFrameInfo) {
        pictureInPictureFrames.removeAll { $0.isMainFrame == frame.isMainFrame && $0.request.url == frame.request.url }
    }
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
    /// Addresses put in history since the user last did something here: a page that reloads itself, or goes back and
    /// forth between two addresses, counts once and can't climb the address suggestions.
    @ObservationIgnored private var visitedAlone: Set<String> = []
    /// A restored tab that has not loaded yet: its saved state, address and title.
    private(set) var deferred: SessionSnapshot.Tab?
    /// Restoring a tab reloads a page already in history; that load is not a new visit.
    @ObservationIgnored private var skipNextVisit = false
    /// The tab whose link opened this one, so tabs opened from one page line up after it.
    @ObservationIgnored weak var opener: BrowserTab?
    /// The tab the user was on when this one opened, where Back leads from its first page (see `TabReturn.swift`).
    @ObservationIgnored weak var cameFrom: BrowserTab?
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
        FrameInput.install(in: configuration)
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
        fullScreenNotice = FullScreenNotice(self)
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

    /// The user typed in a frame of the page since it loaded (`FrameInput`).
    @ObservationIgnored var typedInFrame = false

    /// Whether the tab may be closed for another device: it may sleep, and nothing typed in its page is lost.
    func canCloseQuietly() async -> Bool {
        if deferred != nil { return window?.selectedTabID != id }
        guard await canSleep() else { return false }
        guard !typedInFrame else { return false }
        let typed = try? await webView.callAsyncJavaScript(FrameInput.unsaved, contentWorld: .defaultClient) as? Bool
        return typed == false && !typedInFrame && window?.selectedTabID != id
    }

    /// Keeps the tab's address, title and back/forward history, and releases the page itself.
    func sleep() {
        guard deferred == nil, let saved = sessionTab() else { return }
        let old = webView
        observations.forEach { $0.invalidate() }
        observations.removeAll()
        inspection?.cancel()
        Self.end(old)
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
        groupID = saved.group
        pinColour = TabColour.valid(saved.colour)
        sharedID = saved.shared
        collectedURL = saved.url
        setMuted(saved.muted ?? false)
        title = saved.title
        url = URL(string: saved.url)
    }

    var isDeferred: Bool { deferred != nil }

    /// A sleeping tab gets another device's address, loaded when the user selects it.
    func replaceSleeping(url address: String, title: String) {
        guard deferred != nil else { return }
        deferred = SessionSnapshot.Tab(url: address, title: title, muted: isMuted ? true : nil)
        self.title = title
        url = URL(string: address)
        icon = nil
        collectedURL = address
    }

    /// A new tab set to open a blank page instead of the start page.
    var showsBlank = false

    /// A blank tab shows the start page instead of an empty web view.
    /// A blank window a website opened belongs to that site, which can read what is typed there: never the start page.
    var showsStartPage: Bool { !openedByPage && !showsBlank && deferred == nil && failure == nil && displayAddress.isEmpty && !isLoading }

    /// History › Home and the Home button: the home page, or the start page when none is set.
    func goHome() {
        statusMessage = nil
        isEditingAddress = false
        if let home = ProfileStore.shared.settings.homeURL {
            loadForUser(home)
        } else {
            // A tab a website opened can still be reached by that site: the start page gets a tab of its own.
            if openedByPage, let window { window.replaceWithStartPage(self); return }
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

    /// An extension is sending a sleeping tab to another page. The saved page and its title go, so the tab is awake and
    /// never shows one site's title with another's address.
    func giveUpSavedPage() {
        guard deferred != nil else { return }
        deferred = nil
        title = ""
    }

    /// False once history was cleared: the tab's Back list still names the pages from before.
    @ObservationIgnored var savesBackList = true

    private static let savedStateLimit = 1 << 20

    /// What the session file keeps for this tab; nil for a blank tab.
    func sessionTab() -> SessionSnapshot.Tab? {
        guard var saved = pageForSession() else { return nil }
        saved.group = groupID
        saved.colour = isPinned ? pinColour : nil
        saved.shared = sharedID
        return saved
    }

    private func pageForSession() -> SessionSnapshot.Tab? {
        if var deferred { if !savesBackList { deferred.state = nil }; deferred.pinned = isPinned; deferred.muted = isMuted ? true : nil; return deferred }
        if let remote {
            return SessionSnapshot.Tab(url: remote.address.url.absoluteString, title: remote.title, state: nil,
                                       pinned: isPinned ? true : nil, muted: isMuted ? true : nil)
        }
        // A tab whose page failed keeps the address it was opening, so it comes back to try again.
        if url == nil, let failed = (failure?.url).flatMap(BrowsingDataRules.storable) {
            return SessionSnapshot.Tab(url: failed, title: title, state: nil,
                                       pinned: isPinned ? true : nil, muted: isMuted ? true : nil)
        }
        guard let address = url.flatMap(BrowsingDataRules.storable) else { return nil }
        // A page can make its Back list as large as it likes, and this is saved after every change.
        let state = savesBackList ? (webView.interactionState as? Data).flatMap { $0.count <= Self.savedStateLimit ? $0 : nil } : nil
        return SessionSnapshot.Tab(url: address, title: BrowsingDataRules.title(title), state: state,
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
        _ = isCovered  // Covering a page may change the address (see `coverPage`).
        if let remote, failure == nil, !navigationPending { return remote.address.url }
        // After a crash WebKit forgets the address; keep showing the page that stopped.
        guard let shown = failure?.url ?? (navigationPending ? userPendingURL : nil) ?? url,
              !shown.absoluteString.hasPrefix("about:blank") else { return nil }
        return shown
    }

    /// The site that opened this blank window: what it shows is that site's.
    private var blankOpener: String? {
        guard openedByPage, remote == nil, !isAsleep, url == nil || url?.scheme == "about" else { return nil }
        return openerHost ?? "a website"
    }

    /// The full address, for editing. User names and passwords in it are never shown.
    var displayAddress: String {
        shownURL.map { Self.withoutUserInfo($0) } ?? ""
    }

    /// The website's host, shown when the bar is not being edited (as Safari does), so a long address cannot push the
    /// real site out of view. Other addresses (files, about:) show in full.
    var displayHost: String {
        guard let shown = shownURL else { return blankOpener.map { "Blank page from \($0)" } ?? "" }
        guard ["http", "https"].contains(shown.scheme?.lowercased() ?? ""), let host = shown.host(percentEncoded: true),
              !host.isEmpty else { return Self.shortAddress(shown) }
        return host.hasPrefix("www.") ? String(host.dropFirst(4)) : host
    }

    /// A page without a website host, as the bar shows it. A blob page belongs to the site that made it; elsewhere the
    /// #fragment and query go, because a page can put any text there, such as another site's address.
    nonisolated static func shortAddress(_ url: URL) -> String {
        if url.scheme?.lowercased() == "blob" {
            let inner = URL(string: String(url.absoluteString.dropFirst(5)))
            return inner?.host(percentEncoded: true).flatMap { $0.isEmpty ? nil : $0 } ?? "blob:"
        }
        if url.scheme?.lowercased() == "data" { return "data:" }
        return String(withoutUserInfo(url).prefix { $0 != "#" && $0 != "?" })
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

    /// The user clicked or typed in this page in the last few seconds. Scripts can click links themselves, and WebKit
    /// reports those like real clicks. VoiceOver presses links without either, so it counts as the user.
    var userActed: Bool {
        guard let last = (webView as? SakerWebView)?.lastUserAction else { return false }
        return Date().timeIntervalSince(last) < 3 || NSWorkspace.shared.isVoiceOverEnabled
    }

    /// Whether the page may save a file: one for each thing the user does; for more, the user is asked once for the site.
    /// A frame from another site gets none by itself.
    private func mayDownload(from frame: WKSecurityOrigin?) async -> Bool {
        if let frame, frame.host.lowercased() != url?.host()?.lowercased(), !userActed {
            statusMessage = "A download from \(frame.host.isEmpty ? "part of this page" : frame.host) was stopped."
            return false
        }
        countUserAction()
        downloadsSinceAction += 1
        if downloadsSinceAction == 1 { return true }
        return await userAllowsDownloads()
    }

    /// The same for a page that turns out to be a file. A frame from another site may be answering a click from a while
    /// ago (a server making a ZIP), so without a recent one the user is asked.
    private func mayDownload(_ response: WKNavigationResponse) async -> Bool {
        if !response.isForMainFrame, response.response.url?.host()?.lowercased() != url?.host()?.lowercased(), !userActed {
            return await userAllowsDownloads()
        }
        return await mayDownload(from: nil)
    }

    private func countUserAction() {
        let last = (webView as? SakerWebView)?.lastUserAction ?? .distantPast
        if last > countedAction { downloadsSinceAction = 0; countedAction = last }
    }

    private func userAllowsDownloads() async -> Bool {
        if let manyDownloads { return manyDownloads }
        // Files that ask while the question is up share it and its answer.
        if let downloadQuestion { return await downloadQuestion.value }
        let question = Task { await askAboutManyDownloads() }
        downloadQuestion = question
        let allowed = await question.value
        downloadQuestion = nil
        manyDownloads = allowed
        return allowed
    }

    private func askAboutManyDownloads() async -> Bool {
        let alert = NSAlert()
        alert.messageText = "Allow \(url?.host() ?? "this page") to download files by itself?"
        alert.informativeText = "It is trying to save files to your Mac without a click for each. Allow this only if you expected it."
        alert.addButton(withTitle: "Allow")
        alert.addButton(withTitle: "Don’t Allow")
        alert.buttons[0].keyEquivalent = ""
        alert.buttons[1].keyEquivalent = "\r"
        alert.holdBack(alert.buttons[0])
        return await presentSheet(alert) == .alertFirstButtonReturn
    }

    /// Text from a page or server for one of Saker's own messages: no line breaks, control or text-direction characters.
    nonisolated static func plainText(_ text: String, limit: Int) -> String {
        let kept = text.unicodeScalars.map { scalar -> Character in
            switch scalar.properties.generalCategory {
            case .control, .format, .lineSeparator, .paragraphSeparator, .surrogate, .privateUse, .unassigned: " "
            default: Character(scalar)
            }
        }
        let line = String(kept).split(separator: " ").joined(separator: " ")
        return line.count > limit ? line.prefix(limit) + "…" : line
    }

    /// Starts a load the user asked for; its address shows while it loads.
    func loadForUser(_ target: URL) {
        if let address = RemoteAddress(target) { openRemote(address); return }
        downloadsSinceAction = 0
        userPendingURL = target
        // WebKit shows the new address at once; the padlock and bar keep the page on screen until it commits.
        navigationPending = true
        pendingMainURL = target
        webView.load(URLRequest(url: target))
    }

    // MARK: Navigation

    func submitAddress(_ text: String) {
        // "keyword text" for an extension's address-bar keyword goes to the extension (omnibox.onInputEntered).
        if let match = ExtensionSurfaces.shared.omniboxMatch(text, inPrivateWindow: window?.isPrivate == true) {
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
        guard !Self.isWebArchive(file) else { statusMessage = Self.webArchiveRefusal; return }
        statusMessage = nil
        failure = nil
        webView.loadFileURL(file, allowingReadAccessTo: file)
    }

    /// A web archive's scripts would run as whichever site the file names, with the user's sign-ins there.
    static let webArchiveRefusal = "Saker doesn't open web archives, because they can act as any website you are signed in to."
    nonisolated static func isWebArchive(_ file: URL) -> Bool {
        let file = file.resolvingSymlinksInPath()
        let type = (try? file.resourceValues(forKeys: [.contentTypeKey]))?.contentType
        return file.pathExtension.lowercased() == "webarchive" || type?.conforms(to: .webArchive) == true
    }

    /// Asks before handing a link to another app (Mail for mailto:, and so on), as Windows does.
    func confirmOpeningExternal(_ target: URL, from site: String? = nil) {
        let scheme = target.scheme ?? ""
        guard let app = NSWorkspace.shared.urlForApplication(toOpen: target) else {
            statusMessage = "No app on this Mac opens “\(scheme):” links."
            return
        }
        // After a Cancel, the page doesn't get to ask again.
        guard !externalRequestPending, site == nil || !externalRefused else { return }
        externalRequestPending = true
        let name = FileManager.default.displayName(atPath: app.path).replacingOccurrences(of: ".app", with: "")
        let alert = NSAlert()
        alert.messageText = "Open “\(name)”?"
        alert.informativeText = (site.map { "\($0) wants to open this" } ?? "This") + " “\(scheme):” link in \(name), outside Saker:\n\n"
            + Self.plainText(target.absoluteString, limit: 200)
        alert.addButton(withTitle: "Open")
        alert.addButton(withTitle: "Cancel")
        // Return cancels: another app opens only on a deliberate click.
        alert.buttons[0].keyEquivalent = ""
        alert.buttons[1].keyEquivalent = "\r"
        Task {
            alert.holdBack(alert.buttons[0])
            let response = await presentSheet(alert)
            externalRequestPending = false
            if response == .alertFirstButtonReturn { NSWorkspace.shared.open(target) } else if site != nil { externalRefused = true }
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
            SourceWindow.show(text: text, for: pageURL, from: self)
        }
    }

    func goBack() { webView.goBack() }
    /// The error page's Go Back: the page before the failed one is still loaded underneath, so the error goes.
    func goBackFromFailure() { failure = nil }
    func goForward() { webView.goForward() }
    func reload() {
        statusMessage = nil
        dialogsShown = 0
        dialogsStopped = false
        signInRefused = false
        if let remote { remote.load(); return }
        // After a crash or a failed load, load the address again rather than the error state.
        if let target = failure?.url ?? (failure != nil ? url : nil), BrowsingDataRules.isRecordable(target) {
            // The page from before the failure is still there: it stays covered until this try ends.
            failure = nil
            loadForUser(target)
            coverPage(showing: nil)
        } else {
            failure = nil
            webView.reload()
        }
    }
    /// The error page's Continue to HTTP Site: only this button accepts the insecure page, never Reload.
    func continueInsecurely() {
        guard let failure, failure.continuesInsecurely, let target = failure.url else { return }
        Self.allowInsecure(target, in: webView.configuration.websiteDataStore)
        self.failure = nil
        loadForUser(target)
        coverPage(showing: nil)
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
            tab.window?.forgetReturn()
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
                // After a load that came to nothing, the page still here has its permission back.
                tab.applyPopupPermission()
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

    func webView(_ webView: WKWebView, decidePolicyFor navigationAction: WKNavigationAction,
                 preferences: WKWebpagePreferences) async -> (WKNavigationActionPolicy, WKWebpagePreferences) {
        let policy = await decide(navigationAction)
        if navigationAction.targetFrame?.isMainFrame == true, policy == .allow {
            // HTTPS-only mode: WebKit itself opens http pages over https, so the request keeps the site it came from.
            let target = navigationAction.request.url
            let upgrades = ProfileStore.shared.settings.httpsOnly && target.flatMap(BrowsingDataRules.httpsUpgrade) != nil
                && target.map { Self.allowsInsecure($0, in: webView.configuration.websiteDataStore) } != true
            upgradedFrom = upgrades ? target : nil
            preferences.preferredHTTPSNavigationPolicy = upgrades ? .errorOnFailure : .keepAsRequested
        }
        return (policy, preferences)
    }

    private func decide(_ navigationAction: WKNavigationAction) async -> WKNavigationActionPolicy {
        if openInNewTab(navigationAction) { return .cancel }
        if navigationAction.navigationType == .reload { pdf?.jumpedTo = nil }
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
            if navigationAction.navigationType == .linkActivated, userActed, let address = RemoteAddress(target) {
                // A link in a frame never replaces the whole page.
                if navigationAction.targetFrame == nil || !navigationAction.sourceFrame.isMainFrame, let window {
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
            if navigationAction.navigationType == .linkActivated, userActed {
                confirmOpeningExternal(external, from: Self.siteName(navigationAction.sourceFrame, in: self))
            }
            return .cancel
        }
        // Links with the download attribute.
        if navigationAction.shouldPerformDownload {
            let source = navigationAction.sourceFrame
            return await mayDownload(from: source.isMainFrame ? nil : source.securityOrigin) ? .download : .cancel
        }
        if navigationAction.targetFrame?.isMainFrame == true, !Self.isSameDocument(navigationAction, from: webView.url),
           remotePage(at: navigationAction.request.url) == nil {
            // Until it commits, the bar keeps the page on screen; a load the page started replaces the user's.
            navigationPending = true
            pendingMainURL = navigationAction.request.url
            // The next site doesn't start with this one's permission; its own is set when it commits.
            if let target = navigationAction.request.url, !Self.sameSite(target, url) {
                webView.configuration.preferences.javaScriptCanOpenWindowsAutomatically = false
            }
            if navigationAction.request.url != userPendingURL { userPendingURL = nil }
        }
        return .allow
    }

    /// Files WebKit cannot show, and responses marked as attachments, are downloaded.
    func webView(_ webView: WKWebView, decidePolicyFor navigationResponse: WKNavigationResponse) async -> WKNavigationResponsePolicy {
        if !navigationResponse.canShowMIMEType { return await mayDownload(navigationResponse) ? .download : .cancel }
        // A web archive's scripts run as whichever site it names: saved, never opened (see `webArchiveRefusal`).
        if ["application/x-webarchive", "application/x-apple-webarchive"].contains(navigationResponse.response.mimeType?.lowercased() ?? "") {
            if navigationResponse.response.url?.isFileURL != true { return await mayDownload(navigationResponse) ? .download : .cancel }
            statusMessage = Self.webArchiveRefusal
            return .cancel
        }
        if let response = navigationResponse.response as? HTTPURLResponse,
           let disposition = response.value(forHTTPHeaderField: "Content-Disposition"),
           disposition.trimmingCharacters(in: .whitespaces).lowercased().hasPrefix("attachment") {
            return await mayDownload(navigationResponse) ? .download : .cancel
        }
        if navigationResponse.isForMainFrame { respondedURL = navigationResponse.response.url }
        return .allow
    }

    func webView(_ webView: WKWebView, navigationAction: WKNavigationAction, didBecome download: WKDownload) {
        DownloadManager.shared.track(download, from: webView)
    }

    func webView(_ webView: WKWebView, navigationResponse: WKNavigationResponse, didBecome download: WKDownload) {
        DownloadManager.shared.track(download, from: webView)
        statusMessage = "Downloading “\(DownloadNaming.safeFilename(navigationResponse.response.suggestedFilename ?? "file"))”. See Downloads in the toolbar."
    }

    func webView(_ webView: WKWebView, didStartProvisionalNavigation navigation: WKNavigation!) {
        statusMessage = nil
        failure = nil
    }

    /// Each committed page is a history visit.
    func webView(_ webView: WKWebView, didCommit navigation: WKNavigation!) {
        typedInFrame = false
        // The old page's videos are gone, and a floating one with them.
        pictureInPictureFrames = []
        isInPictureInPicture = false
        let committed = Self.committedAddress(webView.url, responded: respondedURL)
        respondedURL = nil
        navigationPending = false
        let byUser = userActed || userPendingURL != nil
        if byUser { visitedAlone = [] }
        userPendingURL = nil
        // The click that opened this page isn't one on it. It still counts for a file the page starts by itself.
        countUserAction()
        (webView as? SakerWebView)?.forgetUserAction()
        if !Self.sameSite(committed ?? URL(string: "about:blank")!, url) {
            // Two sites sending the tab to each other don't start over each time.
            if byUser {
                dialogsShown = 0
                dialogsStopped = false
                externalRefused = false
            }
            manyDownloads = nil
        }
        showCommitted(committed)
        checkCommittedCertificate()
        confirmAddress()
        loadedURL = committed
        if let pdf, let jumpedTo = pdf.jumpedTo, committed == jumpedTo { return }
        blockedPopup = nil
        pdf?.close()
        pdf = nil
        applyPopupPermission()
        // WebKit doesn't always report that there is no secure version: it can open an empty page instead.
        if let original = upgradedFrom, committed?.scheme?.lowercased() != "https" {
            webView.stopLoading()
            currentVisit = nil
            offerInsecure(original)
            return
        }
        upgradedFrom = nil
        if skipNextVisit || isPrivate {
            skipNextVisit = false
            currentVisit = nil
            return
        }
        guard let committed, let address = BrowsingDataRules.storable(committed), visitedAlone.count < ProfileStore.siteVisitLimit,
              visitedAlone.insert(address).inserted else { currentVisit = nil; return }
        currentVisit = ProfileStore.shared.addVisit(url: committed, title: webView.title ?? "")
    }

    /// The address of the page just committed. WebKit's `url` may already be the next load's, so when the two are
    /// different sites the page's own response decides.
    nonisolated static func committedAddress(_ current: URL?, responded: URL?) -> URL? {
        guard let responded, let current, !sameSite(current, responded) else { return current ?? responded }
        return responded
    }

    /// Asks the page itself where it is, for loads without a response (Back, a blank page) that raced another one.
    private func confirmAddress() {
        let webView = webView, shown = url
        Task { [weak self] in
            guard let answer = try? await webView.callAsyncJavaScript("return location.href", arguments: [:], in: nil,
                                                                      contentWorld: SiteIcons.world) as? String,
                  let actual = URL(string: answer), let self, webView === self.webView, self.url == shown,
                  ["http", "https"].contains(actual.scheme?.lowercased() ?? ""), !Self.sameSite(actual, shown) else { return }
            self.showCommitted(actual)
            self.checkCommittedCertificate()
        }
    }

    func webView(_ webView: WKWebView, didFinish navigation: WKNavigation!) { inspectPage() }

    func webView(_ webView: WKWebView, didFailProvisionalNavigation navigation: WKNavigation!, withError error: any Error) {
        navigationPending = false
        respondedURL = nil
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
        // HTTPS-only mode found no secure version: offer the http page instead of a plain error.
        if let original = upgradedFrom, failing == nil || failing?.host() == original.host() {
            offerInsecure(original)
            return
        }
        failure = PageFailure.from(error)
    }

    private func offerInsecure(_ original: URL) {
        upgradedFrom = nil
        failure = PageFailure(kind: .insecureFallback, title: "Secure connection not available",
                              message: "\(original.host() ?? "This site")\(original.port.map { " (port \($0))" } ?? "") didn't load over HTTPS, so Saker didn't open the insecure page.",
                              action: "Continue to HTTP Site", url: original, continuesInsecurely: true)
    }

    /// The error page's Visit This Website, after the user confirmed: trusts this certificate for this site until
    /// Saker quits (in this profile or private window only) and loads the page.
    /// `shown` is the failure the user was asked about: another one that replaced it meanwhile is not trusted.
    func trustCertificateAndContinue(from shown: PageFailure) {
        guard let failure, failure == shown, let problem = failure.certificate, let target = failure.url else { return }
        CertificateExceptions.add(problem, in: webView.configuration.websiteDataStore)
        self.failure = nil
        loadForUser(target)
        coverPage(showing: nil)
    }

    /// The page on screen arrived with a certificate the system doesn't trust (one the user chose to accept).
    private(set) var hasUntrustedCertificate = false

    /// Connection info's Stop Trusting: forgets the exception and replaces the page with the error page at once
    /// (WebKit would otherwise keep using the connection it already accepted).
    func stopTrustingCertificate() {
        guard let host = url?.host()?.lowercased() else { return }
        let store = webView.configuration.websiteDataStore
        CertificateExceptions.remove(host: host, in: store)
        let tabs = BrowserWindowModel.open.allObjects.flatMap(\.tabs)
        for tab in tabs where tab.hasUntrustedCertificate && tab.url?.host()?.lowercased() == host
            && tab.webView.configuration.websiteDataStore === store { tab.refuseCertificate() }
    }

    /// Replaces the page with the error page. Its scripts would otherwise keep running underneath, and could remove it.
    private func refuseCertificate() {
        guard let shown = url, let trust = webView.serverTrust else { return }
        let refused = PageFailure.certificate(trust, url: shown)
        inspection?.cancel()
        observations.forEach { $0.invalidate() }
        observations.removeAll()
        let old = webView
        pdf?.close()
        pdf = nil
        navigationPending = false
        userPendingURL = nil
        currentVisit = nil
        webView = SakerWebView(frame: .zero, configuration: old.configuration)
        (webView as? SakerWebView)?.tab = self
        setUpWebView()
        Self.end(old)
        url = nil
        title = ""
        isSecure = false
        hasUntrustedCertificate = false
        failure = refused
    }

    /// Checks the committed page's certificate: a page whose certificate the system doesn't trust is shown only with
    /// the user's exception for that site; otherwise it is stopped and the error page shown.
    private func checkCommittedCertificate() {
        hasUntrustedCertificate = false
        guard let shown = url, shown.scheme?.lowercased() == "https", let trust = webView.serverTrust,
              !PageFailure.isTrusted(trust) else { return }
        hasUntrustedCertificate = true
        isSecure = false
        if !CertificateExceptions.allows(trust, host: shown.host() ?? "", in: webView.configuration.websiteDataStore) { refuseCertificate() }
    }

    // MARK: WKUIDelegate

    /// A website opened a window (a target=_blank link or window.open after a click): it becomes a tab next to this one.
    func webView(_ webView: WKWebView, createWebViewWith configuration: WKWebViewConfiguration,
                 for navigationAction: WKNavigationAction, windowFeatures: WKWindowFeatures) -> WKWebView? {
        guard let window else { return nil }
        // Tabs one page opened share WebKit's setting for windows without a click, so another site's permission may be
        // the one that is on: this page's own is checked here.
        if configuration.preferences.javaScriptCanOpenWindowsAutomatically, menuLinkTarget == nil, !userActed, !opensPopupForUser,
           !PopupBlocking.allowed(PageNotifications.site(of: navigationAction.sourceFrame.securityOrigin), in: self) {
            popupWasBlocked(navigationAction.request.url, from: navigationAction.sourceFrame)
            return nil
        }
        // A link from the context menu goes where the user chose.
        if let target = menuLinkTarget {
            menuLinkTarget = nil
            switch target {
            case .backgroundTab:
                let tab = BrowserTab(configuration: configuration, openedByPage: true)
                tab.openerHost = url?.host()
                window.insert(tab, after: self, select: false)
                if let url = navigationAction.request.url {
                    ExtensionServices.shared.navigation("webNavigation.onCreatedNavigationTarget", in: tab, url: url, source: self)
                }
                return tab.webView
            case .newWindow where !window.isPrivate:
                // WebKit loads the link, so the site it goes to knows it came from another one.
                let tab = BrowserTab(configuration: configuration, openedByPage: true)
                tab.openerHost = url?.host()
                BrowserWindowModel.openInNewWindow(tab)
                return tab.webView
            case .newWindow, .privateWindow:
                // A private window has its own website data, so the link opens there by address, without a connection
                // to this page.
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
        tab.openerHost = url?.host()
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
