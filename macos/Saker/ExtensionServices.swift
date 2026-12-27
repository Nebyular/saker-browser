import AppKit
import CoreGraphics
import CryptoKit
import UserNotifications
import WebKit

/// Extension APIs the system WebKit lacks, provided by Saker itself: `idle`, `notifications` and `downloads`. Saker's
/// stand-in script (see `ExtensionPackage.shim`) reaches them through a native messaging port named `channel`, which
/// Saker answers itself; nothing goes to the native messaging helper. Requests are `{id, call, args}`, answers
/// `{reply: id, result}` or `{reply: id, error}`, and events `{event, args}`.
@MainActor
final class ExtensionServices: NSObject, UNUserNotificationCenterDelegate {
    static let shared = ExtensionServices()
    static let channel = ExtensionPackage.servicesChannel

    private final class Client {
        let port: WKWebExtension.MessagePort
        let contextID: String
        /// Has the idle permission, so it hears when the user goes away.
        let watchesIdle: Bool
        var idleInterval: TimeInterval = 60
        var idleState = "active"
        init(port: WKWebExtension.MessagePort, contextID: String, watchesIdle: Bool) {
            self.port = port
            self.contextID = contextID
            self.watchesIdle = watchesIdle
        }
    }

    private var clients: [Client] = []
    private var idleTimer: Timer?
    private var screenLocked = false

    override init() {
        super.init()
        UNUserNotificationCenter.current().delegate = self
        let distributed = DistributedNotificationCenter.default()
        distributed.addObserver(self, selector: #selector(screenLockChanged(_:)), name: .init("com.apple.screenIsLocked"), object: nil)
        distributed.addObserver(self, selector: #selector(screenLockChanged(_:)), name: .init("com.apple.screenIsUnlocked"), object: nil)
        let workspace = NSWorkspace.shared.notificationCenter
        workspace.addObserver(self, selector: #selector(screenLockChanged(_:)), name: NSWorkspace.screensDidSleepNotification, object: nil)
        workspace.addObserver(self, selector: #selector(screenLockChanged(_:)), name: NSWorkspace.screensDidWakeNotification, object: nil)
    }

    /// Called synchronously from WebKit's delegate call, so the handler is in place before the first message.
    func attach(_ port: WKWebExtension.MessagePort, for context: WKWebExtensionContext) {
        let client = Client(port: port, contextID: context.uniqueIdentifier,
                            watchesIdle: ExtensionDataServices.permissions(of: context).contains("idle"))
        clients.append(client)
        port.messageHandler = { [weak self, weak client] message, _ in
            MainActor.assumeIsolated {
                // A page left over from an extension that was turned off gets no more answers.
                guard let self, let client, self.clients.contains(where: { $0 === client }), let request = message as? [String: Any] else { return }
                self.handle(request, from: client, context: context)
            }
        }
        port.disconnectHandler = { [weak self, weak client] _ in
            MainActor.assumeIsolated { self?.clients.removeAll { $0 === client } }
        }
        startIdleTimer()
    }

    /// The extension was turned off or removed: its connections end.
    func disconnect(_ contextID: String) {
        let ended = clients.filter { $0.contextID == contextID }
        clients.removeAll { $0.contextID == contextID }
        ended.forEach { $0.port.disconnect() }
    }

    private func handle(_ request: [String: Any], from client: Client, context: WKWebExtensionContext) {
        guard let id = request["id"] as? NSNumber, let call = request["call"] as? String else { return }
        let args = request["args"] as? [Any] ?? []
        browserLog.notice("Extension service: \(call, privacy: .public)")
        Task { @MainActor in
            do {
                let result = try await perform(call, args, client: client, context: context)
                client.port.sendMessage(["reply": id, "result": result ?? NSNull()], completionHandler: nil)
            } catch {
                client.port.sendMessage(["reply": id, "error": error.localizedDescription], completionHandler: nil)
            }
        }
    }

    struct ServiceError: LocalizedError {
        let message: String
        var errorDescription: String? { message }
    }

    private func perform(_ call: String, _ args: [Any], client: Client, context: WKWebExtensionContext) async throws -> Any? {
        if let needed = Self.permissionNeeded(for: call), !ExtensionDataServices.permissions(of: context).contains(needed) {
            throw ServiceError(message: "\(call) needs the “\(needed)” permission")
        }
        switch call {
        case "idle.queryState":
            return idleState(threshold: Self.idleThreshold(args.first))
        case "idle.setDetectionInterval":
            client.idleInterval = Self.idleThreshold(args.first)
            client.idleState = idleState(threshold: client.idleInterval)
            return nil
        case "notifications.create":
            return try await createNotification(args, context: context)
        case "notifications.update":
            return try await updateNotification(args, context: context)
        case "notifications.clear":
            return await clearNotification(args, context: context)
        case "notifications.getAll":
            return await allNotifications(context: context)
        case "downloads.download":
            try requireDownloads(context)
            return try await download(args.first as? [String: Any] ?? [:], context: context)
        default:
            if let answer = try await ExtensionDataServices.perform(call, args, context: context) { return answer }
            throw ServiceError(message: "\(call) is not supported in Saker")
        }
    }

    /// The permission Firefox requires for the calls answered here; the other services check their own.
    static func permissionNeeded(for call: String) -> String? {
        ["idle", "notifications"].first { call.hasPrefix($0 + ".") }
    }

    /// Chromium and Firefox count at least 15 seconds as idle, so an extension can't follow each key press.
    static func idleThreshold(_ value: Any?) -> TimeInterval {
        guard let seconds = (value as? NSNumber)?.doubleValue, seconds.isFinite else { return 60 }
        return max(15, seconds)
    }

    /// downloads.download needs the downloads permission, as in Firefox (add-ons asking only for native messaging,
    /// as before, keep it).
    private func requireDownloads(_ context: WKWebExtensionContext) throws {
        let permissions = ExtensionDataServices.permissions(of: context)
        guard permissions.contains("downloads") || ExtensionPackage.asksForNativeMessaging(context.webExtension.manifest) else {
            throw ServiceError(message: "downloads.download needs the “downloads” permission")
        }
    }

    /// Private downloads go only to add-ons allowed in private windows.
    func downloadCreated(_ item: DownloadItem) {
        broadcast("downloads.onCreated", [ExtensionDataServices.downloadItem(item)], permission: "downloads",
                  accepts: { ExtensionDataServices.canSee(item, $0) })
    }

    func downloadChanged(_ item: DownloadItem, from previous: DownloadItem.State) {
        let current = ExtensionDataServices.downloadItem(item)
        let before = ExtensionDataServices.downloadItem(state: previous)
        var delta: [String: Any] = ["id": item.extensionID, "state": ["previous": before, "current": current["state"]!]]
        if let error = current["error"] { delta["error"] = ["current": error] }
        broadcast("downloads.onChanged", [delta], permission: "downloads", accepts: { ExtensionDataServices.canSee(item, $0) })
    }

    /// webNavigation events WebKit does not send. A tab is named by its window's and its own position as WebKit lists
    /// them for each add-on (private windows only for add-ons allowed in them); the add-on script turns that into a tab ID.
    func navigation(_ event: String, in tab: BrowserTab, url: URL, source: BrowserTab? = nil) {
        guard !clients.isEmpty else { return }
        for context in ExtensionManager.shared.contexts where clients.contains(where: { $0.contextID == context.uniqueIdentifier }) {
            guard context.currentPermissions.contains(.webNavigation), context.permissionStatus(for: url).isGranted else { continue }
            let windows = BrowserWindowModel.orderedOpenWindows().filter { !$0.isPrivate || context.hasAccessToPrivateData }
            func position(_ tab: BrowserTab) -> [String: Int]? {
                guard let model = tab.window, let window = windows.firstIndex(where: { $0 === model }),
                      let index = model.tabs.firstIndex(where: { $0 === tab }) else { return nil }
                return ["window": window, "tab": index]
            }
            guard let here = position(tab) else { continue }
            var details: [String: Any] = ["url": url.absoluteString, "position": here, "transitionType": "link", "transitionQualifiers": []]
            if let source { details["source"] = position(source) ?? NSNull() }
            send(event: event, args: [details], toContext: context.uniqueIdentifier)
        }
    }

    /// Sends an event to one extension, if it is connected.
    func deliver(_ event: String, _ args: [Any], to context: WKWebExtensionContext) {
        send(event: event, args: args, toContext: context.uniqueIdentifier)
    }

    /// Sends an event to every connected add-on that asked for `permission` itself (`nil`: any), and passes `accepts`.
    func broadcast(_ event: String, _ args: [Any], permission: String?, accepts: (WKWebExtensionContext) -> Bool = { _ in true }) {
        for context in ExtensionManager.shared.contexts where clients.contains(where: { $0.contextID == context.uniqueIdentifier }) {
            if let permission, !ExtensionDataServices.permissions(of: context).contains(permission) { continue }
            guard accepts(context) else { continue }
            send(event: event, args: args, toContext: context.uniqueIdentifier)
        }
    }

    private func send(event: String, args: [Any], toContext contextID: String) {
        for client in clients where client.contextID == contextID {
            client.port.sendMessage(["event": event, "args": args], completionHandler: nil)
        }
    }

    // MARK: Idle

    @objc private func screenLockChanged(_ notification: Notification) {
        switch notification.name.rawValue {
        case "com.apple.screenIsLocked", NSWorkspace.screensDidSleepNotification.rawValue: screenLocked = true
        default: screenLocked = false
        }
        checkIdle()
    }

    /// "locked" while the screen is locked or asleep, "idle" after `threshold` seconds without input, else "active".
    private func idleState(threshold: TimeInterval) -> String {
        if screenLocked { return "locked" }
        let anyInput = CGEventType(rawValue: ~0)!
        let quiet = CGEventSource.secondsSinceLastEventType(.combinedSessionState, eventType: anyInput)
        return quiet >= threshold ? "idle" : "active"
    }

    /// Polls input every 5 seconds (with a second's slack, so macOS can group wake-ups) while an extension listens
    /// and the screen is on. Locking and unlocking arrive as notifications, so the timer stops while locked.
    private func startIdleTimer() {
        guard idleTimer == nil, !screenLocked, clients.contains(where: \.watchesIdle) else { return }
        idleTimer = Timer.scheduledTimer(withTimeInterval: 5, repeats: true) { _ in
            MainActor.assumeIsolated { ExtensionServices.shared.checkIdle() }
        }
        idleTimer?.tolerance = 1
    }

    private func checkIdle() {
        if !clients.contains(where: \.watchesIdle) || screenLocked {
            idleTimer?.invalidate()
            idleTimer = nil
        } else {
            startIdleTimer()
        }
        for client in clients where client.watchesIdle {
            let state = idleState(threshold: client.idleInterval)
            guard state != client.idleState else { continue }
            client.idleState = state
            browserLog.notice("Extension idle state: \(state, privacy: .public)")
            client.port.sendMessage(["event": "idle.onStateChanged", "args": [state]], completionHandler: nil)
        }
    }

    // MARK: Notifications

    private static let separator = "|"

    private func notificationIdentifier(_ id: String, _ context: WKWebExtensionContext) -> String {
        context.uniqueIdentifier + Self.separator + id
    }

    /// `notifications.create([id], options)`: shown as a macOS notification; Saker asks for permission the first time.
    private func createNotification(_ args: [Any], context: WKWebExtensionContext) async throws -> String {
        let id = (args.count > 1 ? args.first as? String : nil).flatMap { $0.isEmpty ? nil : $0 } ?? UUID().uuidString
        guard let options = args.last as? [String: Any] else { throw ServiceError(message: "Notification options are missing.") }
        try await post(id: id, options: options, context: context)
        return id
    }

    private func updateNotification(_ args: [Any], context: WKWebExtensionContext) async throws -> Bool {
        guard let id = args.first as? String, let options = args.last as? [String: Any] else { return false }
        let delivered = await UNUserNotificationCenter.current().deliveredNotifications()
        guard let existing = delivered.first(where: { $0.request.identifier == notificationIdentifier(id, context) }) else { return false }
        // What the extension gave, not the text shown, which has Saker's additions.
        var merged = existing.request.content.userInfo["options"] as? [String: Any] ?? [:]
        merged.merge(options) { $1 }
        try await post(id: id, options: merged, context: context)
        return true
    }

    private var posted = ExtensionRate(limit: 60)

    private func post(id: String, options: [String: Any], context: WKWebExtensionContext) async throws {
        guard posted.allows(context.uniqueIdentifier) else { throw ServiceError(message: "Too many notifications at once") }
        let center = UNUserNotificationCenter.current()
        let granted = try await center.requestAuthorization(options: [.alert, .sound])
        guard granted else { throw ServiceError(message: "Notifications are turned off for Saker in System Settings.") }
        let content = Self.content(options, extensionName: context.webExtension.shownName)
        let buttons = (options["buttons"] as? [[String: Any]] ?? []).prefix(2).compactMap { $0["title"] as? String }
        content.categoryIdentifier = await category(for: buttons, contextID: context.uniqueIdentifier)
        let request = UNNotificationRequest(identifier: notificationIdentifier(id, context), content: content, trigger: nil)
        try await center.add(request)
    }

    /// The notification as shown. Its subtitle, where a website's has the site, always names the extension; the
    /// extension's own second line (contextMessage) joins the message.
    static func content(_ options: [String: Any], extensionName: String) -> UNMutableNotificationContent {
        func text(_ key: String, _ limit: Int) -> String { String((options[key] as? String ?? "").prefix(limit)) }
        let content = UNMutableNotificationContent()
        let title = text("title", 200)
        content.title = title.isEmpty ? extensionName : title
        content.subtitle = "Extension: " + extensionName
        content.body = [text("message", 1000), text("contextMessage", 200)].filter { !$0.isEmpty }.joined(separator: "\n")
        content.userInfo = ["options": ["title": title, "message": text("message", 1000), "contextMessage": text("contextMessage", 200)]]
        return content
    }

    /// One category for each extension and list of titles, so no extension decides another's buttons.
    static func categoryIdentifier(for buttons: [String], contextID: String) -> String {
        let named = (try? JSONEncoder().encode([contextID] + buttons)) ?? Data(contextID.utf8)
        return "saker.extension." + SHA256.hash(data: named).map { String(format: "%02x", $0) }.joined()
    }

    /// A category whose actions are the notification's buttons ("button0", "button1"), and which reports dismissals.
    private func category(for buttons: [String], contextID: String) async -> String {
        let identifier = Self.categoryIdentifier(for: buttons, contextID: contextID)
        let center = UNUserNotificationCenter.current()
        var categories = await center.notificationCategories()
        if !categories.contains(where: { $0.identifier == identifier }) {
            let actions = buttons.enumerated().map { UNNotificationAction(identifier: "button\($0.offset)", title: String($0.element.prefix(60))) }
            categories.insert(UNNotificationCategory(identifier: identifier, actions: actions, intentIdentifiers: [], options: [.customDismissAction]))
            center.setNotificationCategories(categories)
        }
        return identifier
    }

    private func clearNotification(_ args: [Any], context: WKWebExtensionContext) async -> Bool {
        guard let id = args.first as? String else { return false }
        let identifier = notificationIdentifier(id, context)
        let center = UNUserNotificationCenter.current()
        let existed = await center.deliveredNotifications().contains { $0.request.identifier == identifier }
        center.removeDeliveredNotifications(withIdentifiers: [identifier])
        center.removePendingNotificationRequests(withIdentifiers: [identifier])
        return existed
    }

    private func allNotifications(context: WKWebExtensionContext) async -> [String: Bool] {
        let prefix = context.uniqueIdentifier + Self.separator
        var all: [String: Bool] = [:]
        for notification in await UNUserNotificationCenter.current().deliveredNotifications()
        where notification.request.identifier.hasPrefix(prefix) {
            all[String(notification.request.identifier.dropFirst(prefix.count))] = true
        }
        return all
    }

    nonisolated func userNotificationCenter(_ center: UNUserNotificationCenter, willPresent notification: UNNotification) async -> UNNotificationPresentationOptions {
        [.banner, .list, .sound]
    }

    nonisolated func userNotificationCenter(_ center: UNUserNotificationCenter, didReceive response: UNNotificationResponse) async {
        let identifier = response.notification.request.identifier
        let action = response.actionIdentifier
        await MainActor.run {
            if identifier.hasPrefix(PageNotifications.prefix) { return PageNotifications.shared.responded(identifier, action: action) }
            guard let split = identifier.range(of: Self.separator) else { return }
            let contextID = String(identifier[..<split.lowerBound]), id = String(identifier[split.upperBound...])
            switch action {
            case UNNotificationDefaultActionIdentifier:
                send(event: "notifications.onClicked", args: [id], toContext: contextID)
            case UNNotificationDismissActionIdentifier:
                send(event: "notifications.onClosed", args: [id, true], toContext: contextID)
            case let button where button.hasPrefix("button"):
                send(event: "notifications.onButtonClicked", args: [id, Int(button.dropFirst(6)) ?? 0], toContext: contextID)
            default:
                break
            }
        }
    }

    // MARK: Downloads

    static let downloadLimit = 256 << 20

    /// `downloads.download`. The stand-in script reads `blob:` and `data:` addresses itself and sends the bytes, since
    /// only the extension's page can read them; other addresses download in the current tab's web view.
    private func download(_ options: [String: Any], context: WKWebExtensionContext) async throws -> Int {
        let window = try downloadWindow(incognito: options["incognito"] as? Bool, for: context)
        let suggested = (options["filename"] as? String).map { ($0 as NSString).lastPathComponent }
        if let base64 = options["data"] as? String {
            guard base64.utf8.count <= Self.downloadLimit / 3 * 4 + 4, let data = Data(base64Encoded: base64) else {
                throw ServiceError(message: "The download is too large or damaged.")
            }
            let name = DownloadNaming.safeFilename(suggested ?? "download")
            guard let folder = FileManager.default.urls(for: .downloadsDirectory, in: .userDomainMask).first else {
                throw ServiceError(message: "Downloads are unavailable.")
            }
            let privateWindow = window?.isPrivate == true ? window : nil
            let destination: URL
            // The extension may ask for the panel; the user's own setting (Ask where to save each file) counts always.
            if options["saveAs"] as? Bool == true || ProfileStore.shared.settings.askWhereToSave {
                guard let host = window?.window else { throw ServiceError(message: "Download cancelled.") }
                let chosen = await ExtensionPrompts.shared.ask(.file, by: context.uniqueIdentifier) { () -> URL? in
                    let panel = NSSavePanel()
                    panel.directoryURL = folder
                    panel.nameFieldStringValue = DownloadNaming.uniqueDestination(in: folder, for: name).lastPathComponent
                    panel.canCreateDirectories = true
                    panel.message = "The extension “\(context.webExtension.shownName)” wants to save this file."
                    return await ExtensionPrompts.whileOpen(host, cancel: { panel.cancel(nil) }) {
                        await panel.beginSheetModal(for: host) == .OK ? panel.url : nil
                    }
                }
                guard let chosen else { throw ServiceError(message: "Download cancelled.") }
                destination = chosen
                // The panel already asked about replacing an existing file.
                try data.write(to: destination)
            } else {
                destination = DownloadNaming.uniqueDestination(in: folder, for: name)
                try data.write(to: destination, options: .withoutOverwriting)
            }
            // From the extension itself, whatever page it says the file came from.
            let item = DownloadManager.shared.addSaved(destination, from: context.baseURL.absoluteString, privateWindow: privateWindow)
            send(event: "downloads.onChanged", args: [["id": item.extensionID, "state": ["previous": "in_progress", "current": "complete"]]],
                 toContext: context.uniqueIdentifier)
            return item.extensionID
        }
        guard let address = options["url"] as? String, let url = URL(string: address), ["http", "https"].contains(url.scheme?.lowercased() ?? ""),
              let webView = window?.selectedTab?.webView else {
            throw ServiceError(message: "This download address is not supported.")
        }
        let store = webView.configuration.websiteDataStore
        let target = Self.downloadAddress(url, httpsOnly: ProfileStore.shared.settings.httpsOnly) { BrowserTab.allowsInsecure($0, in: store) }
        return await withCheckedContinuation { continuation in
            webView.startDownload(using: URLRequest(url: target)) {
                continuation.resume(returning: DownloadManager.shared.track($0, from: webView).extensionID)
            }
        }
    }

    /// The window a download belongs to: a private one when the extension says so (`incognito`) or, when it doesn't say,
    /// when the user is in one it is allowed in, so a private page's file is never listed as an ordinary download.
    private func downloadWindow(incognito: Bool?, for context: WKWebExtensionContext) throws -> BrowserWindowModel? {
        guard incognito != true || context.hasAccessToPrivateData else {
            throw ServiceError(message: "This extension is not allowed in private windows.")
        }
        let open = BrowserWindowModel.orderedOpenWindows().filter { incognito == nil || $0.isPrivate == incognito }
        let window = ExtensionManager.window(among: open, last: BrowserWindowModel.lastActive, privateAccess: context.hasAccessToPrivateData)
        guard window != nil || incognito != true else { throw ServiceError(message: "No private window is open.") }
        return window
    }

    /// HTTPS-only mode covers what extensions download, as it does a click on a link.
    static func downloadAddress(_ url: URL, httpsOnly: Bool, allowed: (URL) -> Bool) -> URL {
        guard httpsOnly, !allowed(url) else { return url }
        return BrowsingDataRules.httpsUpgrade(of: url) ?? url
    }
}

extension WKWebExtensionContext.PermissionStatus {
    var isGranted: Bool { self == .grantedExplicitly || self == .grantedImplicitly }
}
