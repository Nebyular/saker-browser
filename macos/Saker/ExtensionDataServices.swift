import AppKit
import AuthenticationServices
import CryptoKit
import UniformTypeIdentifiers
import WebKit

/// Firefox extension APIs the system WebKit lacks, answered from Saker's own data and features: bookmarks, history,
/// sessions, topSites, downloads, management, browsingData, dns, identity and commands. Reached through Saker's
/// services port (`ExtensionServices`). Each call needs the permission Firefox requires, which the add-on must have
/// asked for itself in its manifest (the review showed it); optional permissions are not granted.
@MainActor
enum ExtensionDataServices {
    typealias ServiceError = ExtensionServices.ServiceError

    static func permissions(of context: WKWebExtensionContext) -> Set<String> {
        let asked = ExtensionPackage.addonPermissions(context.webExtension.manifest)
        return ExtensionManager.shared.approvedAccess(for: context).map { asked.intersection($0.permissions) } ?? asked
    }

    private static func require(_ permission: String, _ call: String, _ context: WKWebExtensionContext) throws {
        guard permissions(of: context).contains(permission) else {
            throw ServiceError(message: "\(call) needs the “\(permission)” permission")
        }
    }

    /// Answers `call`, or returns nil if it is not one of these services.
    static func perform(_ call: String, _ args: [Any], context: WKWebExtensionContext) async throws -> Any?? {
        let namespace = String(call.prefix { $0 != "." })
        switch namespace {
        case "bookmarks":
            try require("bookmarks", call, context)
            return .some(try bookmarks(call, args, context: context))
        case "history":
            try require("history", call, context)
            return .some(try history(call, args, context: context))
        case "sessions":
            try require("sessions", call, context)
            return .some(try sessions(call, args, context: context))
        case "topSites":
            try require("topSites", call, context)
            return .some(topSites())
        case "downloads" where call != "downloads.download":
            try require("downloads", call, context)
            if call == "downloads.open" {
                try require("downloads.open", call, context)
                return .some(try await openDownload(args.first, context: context))
            }
            return .some(try downloads(call, args, privateAccess: context.hasAccessToPrivateData))
        case "management":
            return .some(try await management(call, args, context: context))
        case "browsingData":
            try require("browsingData", call, context)
            return .some(try await browsingData(call, args, privateAccess: context.hasAccessToPrivateData))
        case "dns":
            try require("dns", call, context)
            return .some(try await resolve(args.first as? String ?? ""))
        case "identity":
            try require("identity", call, context)
            return .some(try await launchWebAuthFlow(args.first as? [String: Any] ?? [:], context: context))
        case "commands":
            return .some(try commands(call, args, context: context))
        case "sidebarAction":
            // As in Firefox, only for an extension that says it has a sidebar.
            guard context.webExtension.manifest["sidebar_action"] is [String: Any] else {
                throw ServiceError(message: "\(call) needs a “sidebar_action” in the manifest")
            }
            return .some(try ExtensionSurfaces.shared.sidebarCall(call, args, context: context))
        case "sidePanel":
            try require("sidePanel", call, context)
            return .some(try ExtensionSurfaces.shared.sidebarCall(call, args, context: context))
        case "omnibox":
            return .some(try ExtensionSurfaces.shared.omniboxCall(call, args, context: context))
        case "theme":
            if call != "theme.getCurrent" { try require("theme", call, context) }
            return .some(try ExtensionSurfaces.shared.themeCall(call, args, context: context))
        default:
            return nil
        }
    }

    static func number(_ value: Any?) -> Double? { (value as? NSNumber)?.doubleValue }
    /// How many results a call asks for: at least one. Any number an extension sends is safe, infinity included.
    static func count(_ value: Any?, default fallback: Int) -> Int {
        guard let value = number(value), !value.isNaN else { return fallback }
        return Int(min(max(value, 1), 1_000_000))
    }
    /// The longest address an extension may save, as in Saker Sync.
    static let addressLimit = 8192
    private static var savedBookmarks = ExtensionRate(limit: 3000), addedVisits = ExtensionRate(limit: 3000)

    /// An address an extension wants saved in bookmarks or history.
    static func savedAddress(_ text: String?) throws -> URL {
        guard let text, text.utf8.count <= addressLimit, let url = URL(string: text), url.absoluteString.utf8.count <= addressLimit,
              BrowsingDataRules.isRecordable(url) else {
            throw ServiceError(message: "Saker saves only http and https addresses, up to \(addressLimit) characters")
        }
        return url
    }

    static func milliseconds(_ date: Date) -> Double { (date.timeIntervalSince1970 * 1000).rounded() }
    static func date(_ value: Any?) -> Date? { number(value).map { Date(timeIntervalSince1970: $0 / 1000) } }

    // MARK: Bookmarks

    /// Saker keeps bookmarks with a folder name; extensions see one root, one "Bookmarks" folder for those without a
    /// folder, and a folder for each name. Folders exist while they hold bookmarks.
    static let rootID = "root________", unfiledID = "unfiled_____"
    static func folderID(_ name: String) -> String { name.isEmpty ? unfiledID : "folder:" + name }
    static func folderName(_ id: String) throws -> String {
        if id == unfiledID || id == rootID { return "" }
        guard id.hasPrefix("folder:") else { throw ServiceError(message: "No bookmark folder with id \(id)") }
        return String(id.dropFirst(7))
    }

    static func node(_ bookmark: BookmarkRecord, index: Int) -> [String: Any] {
        ["id": bookmark.id.uuidString, "parentId": folderID(bookmark.folder), "index": index, "title": bookmark.title,
         "url": bookmark.url, "type": "bookmark", "dateAdded": 0]
    }

    static func folderNode(_ name: String, index: Int, children: Bool) -> [String: Any] {
        let store = ProfileStore.shared
        var folder: [String: Any] = ["id": folderID(name), "parentId": name.isEmpty ? rootID : unfiledID, "index": index,
                                     "title": name.isEmpty ? "Bookmarks" : name, "type": "folder", "dateAdded": 0]
        if children {
            var items: [[String: Any]] = []
            if name.isEmpty {
                items += store.folders.enumerated().map { folderNode($1, index: $0, children: true) }
            }
            let offset = items.count
            items += store.bookmarks.filter { $0.folder == name }.enumerated().map { node($1, index: offset + $0) }
            folder["children"] = items
        }
        return folder
    }

    static func rootNode() -> [String: Any] {
        ["id": rootID, "title": "", "type": "folder", "index": 0, "dateAdded": 0,
         "children": [folderNode("", index: 0, children: true)]]
    }

    static func lookup(_ id: String) throws -> [String: Any] {
        let store = ProfileStore.shared
        if id == rootID { return rootNode() }
        if id == unfiledID || id.hasPrefix("folder:") {
            let name = try folderName(id)
            guard name.isEmpty || store.folders.contains(name) else { throw ServiceError(message: "No bookmark folder with id \(id)") }
            return folderNode(name, index: 0, children: true)
        }
        guard let bookmark = store.bookmarks.first(where: { $0.id.uuidString == id }) else {
            throw ServiceError(message: "No bookmark with id \(id)")
        }
        let index = store.bookmarks.filter { $0.folder == bookmark.folder }.firstIndex { $0.id == bookmark.id } ?? 0
        return node(bookmark, index: index)
    }

    static func ids(_ value: Any?) -> [String] {
        if let one = value as? String { return [one] }
        return (value as? [Any] ?? []).compactMap { $0 as? String }
    }

    static func bookmarks(_ call: String, _ args: [Any], context: WKWebExtensionContext) throws -> Any {
        let store = ProfileStore.shared
        func flat(_ node: [String: Any]) -> [String: Any] { var copy = node; copy["children"] = nil; return copy }
        switch call {
        case "bookmarks.getTree":
            return [rootNode()]
        case "bookmarks.getSubTree":
            return [try lookup(args.first as? String ?? rootID)]
        case "bookmarks.getChildren":
            return try lookup(args.first as? String ?? rootID)["children"] ?? []
        case "bookmarks.get":
            return try ids(args.first).map { flat(try lookup($0)) }
        case "bookmarks.getRecent":
            let count = count(args.first, default: 10)
            return store.bookmarks.suffix(count).reversed().map { flat(try! lookup($0.id.uuidString)) }
        case "bookmarks.search":
            var text = args.first as? String ?? "", url: String?, title: String?
            if let query = args.first as? [String: Any] {
                text = query["query"] as? String ?? ""
                url = query["url"] as? String
                title = query["title"] as? String
            }
            return store.bookmarks.filter { bookmark in
                (url == nil || bookmark.url == url) && (title == nil || bookmark.title == title)
                    && (text.isEmpty || BrowsingDataRules.matches(text, title: bookmark.title, url: bookmark.url))
            }.map { flat(try! lookup($0.id.uuidString)) }
        case "bookmarks.create":
            let details = args.first as? [String: Any] ?? [:]
            let folder = try folderName(details["parentId"] as? String ?? unfiledID)
            let title = details["title"] as? String ?? ""
            guard let address = details["url"] as? String else {
                // A folder: it appears once a bookmark is added to it.
                let name = title.trimmingCharacters(in: .whitespacesAndNewlines)
                guard !name.isEmpty else { throw ServiceError(message: "A bookmark folder needs a title") }
                return folderNode(name, index: store.folders.count, children: false)
            }
            let url = try savedAddress(address)
            guard savedBookmarks.allows(context.uniqueIdentifier) else { throw ServiceError(message: "Too many bookmarks at once") }
            let id = store.saveBookmark(title: title, url: url, folder: folder)
            let created = flat(try lookup(id.uuidString))
            ExtensionServices.shared.broadcast("bookmarks.onCreated", [created["id"]!, created], permission: "bookmarks")
            return created
        case "bookmarks.update":
            let id = args.first as? String ?? "", changes = args.dropFirst().first as? [String: Any] ?? [:]
            if id == unfiledID || id.hasPrefix("folder:") {
                let old = try folderName(id)
                guard !old.isEmpty, let name = (changes["title"] as? String)?.trimmingCharacters(in: .whitespacesAndNewlines), !name.isEmpty else {
                    throw ServiceError(message: "This folder cannot be changed")
                }
                for bookmark in store.bookmarks where bookmark.folder == old {
                    store.saveBookmark(id: bookmark.id, title: bookmark.title, url: URL(string: bookmark.url)!, folder: name)
                }
                return flat(folderNode(name, index: 0, children: false))
            }
            guard let bookmark = store.bookmarks.first(where: { $0.id.uuidString == id }) else { throw ServiceError(message: "No bookmark with id \(id)") }
            let address = changes["url"] as? String ?? bookmark.url
            // A bookmark saved before the limit can still be renamed.
            let url = address == bookmark.url ? URL(string: address) : try savedAddress(address)
            guard let url else { throw ServiceError(message: "This bookmark cannot be changed") }
            store.saveBookmark(id: bookmark.id, title: changes["title"] as? String ?? bookmark.title, url: url, folder: bookmark.folder)
            let updated = flat(try lookup(id))
            ExtensionServices.shared.broadcast("bookmarks.onChanged", [id, ["title": updated["title"]!, "url": updated["url"]!]], permission: "bookmarks")
            return updated
        case "bookmarks.move":
            let id = args.first as? String ?? "", destination = args.dropFirst().first as? [String: Any] ?? [:]
            guard let bookmark = store.bookmarks.first(where: { $0.id.uuidString == id }) else { throw ServiceError(message: "Only bookmarks can be moved in Saker") }
            let folder = try folderName(destination["parentId"] as? String ?? folderID(bookmark.folder))
            store.saveBookmark(id: bookmark.id, title: bookmark.title, url: URL(string: bookmark.url)!, folder: folder)
            let moved = flat(try lookup(id))
            ExtensionServices.shared.broadcast("bookmarks.onMoved", [id, ["parentId": moved["parentId"]!, "index": moved["index"]!,
                                                                        "oldParentId": folderID(bookmark.folder), "oldIndex": 0]], permission: "bookmarks")
            return moved
        case "bookmarks.remove", "bookmarks.removeTree":
            let id = args.first as? String ?? ""
            let removed: [BookmarkRecord]
            if id == unfiledID || id.hasPrefix("folder:") {
                guard call == "bookmarks.removeTree" else { throw ServiceError(message: "Use removeTree to remove a folder") }
                let name = try folderName(id)
                guard !name.isEmpty else { throw ServiceError(message: "The Bookmarks folder cannot be removed") }
                removed = store.bookmarks.filter { $0.folder == name }
            } else {
                removed = store.bookmarks.filter { $0.id.uuidString == id }
                if removed.isEmpty { throw ServiceError(message: "No bookmark with id \(id)") }
            }
            store.removeBookmarks(Set(removed.map(\.id)))
            for bookmark in removed {
                ExtensionServices.shared.broadcast("bookmarks.onRemoved", [bookmark.id.uuidString, ["parentId": folderID(bookmark.folder), "index": 0,
                                                                                                  "node": node(bookmark, index: 0)]], permission: "bookmarks")
            }
            return NSNull()
        default:
            throw ServiceError(message: "\(call) is not supported in Saker")
        }
    }

    // MARK: History

    static func visit(_ record: HistoryRecord) -> [String: Any] {
        ["id": record.id.uuidString, "visitId": record.id.uuidString, "visitTime": milliseconds(record.visited),
         "referringVisitId": "-1", "transition": "link"]
    }

    static func historyItem(url: String, visits: [HistoryRecord]) -> [String: Any] {
        let last = visits.max { $0.visited < $1.visited }
        return ["id": url, "url": url, "title": last?.title ?? "", "lastVisitTime": last.map { milliseconds($0.visited) } ?? 0,
                "visitCount": visits.count, "typedCount": 0]
    }

    static func history(_ call: String, _ args: [Any], context: WKWebExtensionContext) throws -> Any {
        let store = ProfileStore.shared
        let details = args.first as? [String: Any] ?? [:]
        switch call {
        case "history.search":
            let text = details["text"] as? String ?? ""
            let start = date(details["startTime"]) ?? Date().addingTimeInterval(-86_400)
            let end = date(details["endTime"]) ?? .distantFuture
            let limit = count(details["maxResults"], default: 100)
            let matching = store.history.filter { $0.visited >= start && $0.visited <= end
                && (text.isEmpty || BrowsingDataRules.matches(text, title: $0.title, url: $0.url)) }
            let byURL = Dictionary(grouping: matching, by: \.url)
            return byURL.map { historyItem(url: $0.key, visits: $0.value) }
                .sorted { (number($0["lastVisitTime"]) ?? 0) > (number($1["lastVisitTime"]) ?? 0) }
                .prefix(limit).map { $0 }
        case "history.getVisits":
            let url = details["url"] as? String ?? ""
            return store.history.filter { $0.url == url }.sorted { $0.visited > $1.visited }.map(visit)
        case "history.addUrl":
            let url = try savedAddress(details["url"] as? String)
            guard addedVisits.allows(context.uniqueIdentifier) else { throw ServiceError(message: "Too many visits at once") }
            store.addVisit(url: url, title: details["title"] as? String ?? "")
            return NSNull()
        case "history.deleteUrl":
            let url = details["url"] as? String ?? ""
            store.deleteVisits(Set(store.history.filter { $0.url == url }.map(\.id)))
            ExtensionServices.shared.broadcast("history.onVisitRemoved", [["allHistory": false, "urls": [url]]], permission: "history")
            return NSNull()
        case "history.deleteRange":
            let start = date(details["startTime"]) ?? .distantPast, end = date(details["endTime"]) ?? .distantFuture
            let removed = store.history.filter { $0.visited >= start && $0.visited <= end }
            store.deleteVisits(Set(removed.map(\.id)))
            ExtensionServices.shared.broadcast("history.onVisitRemoved", [["allHistory": false, "urls": Array(Set(removed.map(\.url)))]], permission: "history")
            return NSNull()
        case "history.deleteAll":
            store.clearHistory()
            ExtensionServices.shared.broadcast("history.onVisitRemoved", [["allHistory": true, "urls": []]], permission: "history")
            return NSNull()
        default:
            throw ServiceError(message: "\(call) is not supported in Saker")
        }
    }

    /// history.onVisited, for a page added to history (never from private windows, which record none).
    static func visited(_ record: HistoryRecord) {
        let visits = ProfileStore.shared.history.filter { $0.url == record.url }
        ExtensionServices.shared.broadcast("history.onVisited", [historyItem(url: record.url, visits: visits)], permission: "history")
    }

    // MARK: Sessions and top sites

    /// Values extensions keep on tabs and windows, by the extension, tab or window ID it gave, while Saker runs.
    static var tabValues: [String: Any] = [:]

    static func sessions(_ call: String, _ args: [Any], context: WKWebExtensionContext) throws -> Any {
        let windows = BrowserWindowModel.orderedOpenWindows().filter { !$0.isPrivate || context.hasAccessToPrivateData }
        func key(_ kind: String) -> String {
            "\(context.uniqueIdentifier)|\(kind)|\(args.first.map { "\($0)" } ?? "")|\(args.dropFirst().first as? String ?? "")"
        }
        switch call {
        case "sessions.getRecentlyClosed":
            let limit = count((args.first as? [String: Any])?["maxResults"], default: 25)
            // Addresses and titles only with the tabs permission or access to that site, as in Firefox.
            let seesTabs = permissions(of: context).contains("tabs")
            var sessions: [[String: Any]] = []
            for (windowIndex, model) in windows.enumerated() {
                for (index, closed) in model.closedTabs.enumerated().reversed() {
                    var tab: [String: Any] = ["sessionId": "\(windowIndex):\(index)", "index": closed.index, "active": false,
                                              "pinned": closed.tab.pinned ?? false, "incognito": model.isPrivate]
                    if seesTabs || URL(string: closed.tab.url).map({ [.grantedExplicitly, .grantedImplicitly].contains(context.permissionStatus(for: $0)) }) == true {
                        tab["url"] = closed.tab.url
                        tab["title"] = closed.tab.title
                    }
                    sessions.append(["lastModified": 0, "tab": tab])
                }
            }
            return Array(sessions.prefix(limit))
        case "sessions.restore", "sessions.forgetClosedTab":
            let id = (call == "sessions.restore" ? args.first : args.dropFirst().first) as? String ?? ""
            let parts = id.split(separator: ":").compactMap { Int($0) }
            guard parts.count == 2, windows.indices.contains(parts[0]), windows[parts[0]].closedTabs.indices.contains(parts[1]) else {
                throw ServiceError(message: "No closed tab with session ID \(id)")
            }
            if call == "sessions.forgetClosedTab" { windows[parts[0]].forgetClosedTab(at: parts[1]); return NSNull() }
            windows[parts[0]].reopenClosedTab(at: parts[1])
            return ["lastModified": 0]
        case "sessions.setTabValue", "sessions.setWindowValue":
            tabValues[key(call == "sessions.setTabValue" ? "tab" : "window")] = args.dropFirst(2).first ?? NSNull()
            return NSNull()
        case "sessions.getTabValue", "sessions.getWindowValue":
            return tabValues[key(call == "sessions.getTabValue" ? "tab" : "window")] ?? NSNull()
        case "sessions.removeTabValue", "sessions.removeWindowValue":
            tabValues[key(call == "sessions.removeTabValue" ? "tab" : "window")] = nil
            return NSNull()
        default:
            throw ServiceError(message: "\(call) is not supported in Saker")
        }
    }

    /// The most visited pages, as Firefox's topSites.get lists them.
    static func topSites() -> [[String: Any]] {
        let byURL = Dictionary(grouping: ProfileStore.shared.history, by: \.url)
        return byURL.sorted { $0.value.count > $1.value.count }.prefix(12).map { url, visits in
            ["url": url, "title": visits.last?.title ?? "", "type": "url"]
        }
    }

    // MARK: Downloads

    static func downloadItem(state: DownloadItem.State) -> String {
        switch state {
        case .downloading, .paused: "in_progress"
        case .completed: "complete"
        case .cancelled, .failed: "interrupted"
        }
    }

    static func downloadItem(_ item: DownloadItem) -> [String: Any] {
        let state = downloadItem(state: item.state)
        var result: [String: Any] = [
            "id": item.extensionID, "url": item.sourceURL?.absoluteString ?? "", "filename": item.destination?.path ?? item.filename,
            "incognito": item.isPrivate, "danger": "safe", "mime": "", "startTime": ISO8601DateFormatter().string(from: item.started),
            "state": state, "paused": item.state == .paused, "canResume": item.state != .downloading && item.state != .completed,
            "bytesReceived": item.receivedBytes, "totalBytes": item.expectedBytes, "fileSize": item.expectedBytes,
            "exists": item.file != nil,
        ]
        if item.state == .cancelled { result["error"] = "USER_CANCELED" }
        if case .failed = item.state { result["error"] = "NETWORK_FAILED" }
        return result
    }

    /// Whether an add-on may know of `item`: private downloads only for add-ons allowed in private windows.
    static func canSee(_ item: DownloadItem, _ context: WKWebExtensionContext) -> Bool {
        canSee(item, privateAccess: context.hasAccessToPrivateData)
    }

    static func canSee(_ item: DownloadItem, privateAccess: Bool) -> Bool { !item.isPrivate || privateAccess }

    /// The downloads API over `items` (Saker's list), showing private downloads only with `privateAccess`.
    static func downloads(_ call: String, _ args: [Any], privateAccess: Bool,
                          items all: [DownloadItem] = DownloadManager.shared.items) throws -> Any {
        let manager = DownloadManager.shared
        let visible = all.filter { canSee($0, privateAccess: privateAccess) }
        func find(_ value: Any?) throws -> DownloadItem {
            guard let id = number(value), let item = visible.first(where: { Double($0.extensionID) == id }) else {
                throw ServiceError(message: "No download with that id")
            }
            return item
        }
        switch call {
        case "downloads.search":
            let query = args.first as? [String: Any] ?? [:]
            var items = visible
            if let id = number(query["id"]) { items = items.filter { Double($0.extensionID) == id } }
            if let url = query["url"] as? String { items = items.filter { $0.sourceURL?.absoluteString == url } }
            if let state = query["state"] as? String { items = items.filter { downloadItem($0)["state"] as? String == state } }
            if let text = query["query"] as? [String] {
                items = items.filter { item in text.allSatisfy { (item.sourceURL?.absoluteString ?? "").contains($0) || item.filename.contains($0) } }
            }
            if let limit = number(query["limit"]), limit > 0 { items = Array(items.prefix(count(limit, default: items.count))) }
            return items.map(downloadItem)
        case "downloads.cancel":
            manager.cancel(try find(args.first))
            return NSNull()
        case "downloads.pause":
            let item = try find(args.first)
            guard item.state == .downloading, item.canPause else { throw ServiceError(message: "This download can't be paused") }
            manager.pause(item)
            return NSNull()
        case "downloads.erase":
            let query = args.first as? [String: Any] ?? [:]
            let erased = try downloads("downloads.search", [query], privateAccess: privateAccess, items: all) as? [[String: Any]] ?? []
            let ids = Set(erased.compactMap { ($0["id"] as? Int) })
            let privateIDs = Set(visible.filter { $0.isPrivate && ids.contains($0.extensionID) }.map(\.extensionID))
            manager.forget { ids.contains($0.extensionID) }
            for id in ids {
                ExtensionServices.shared.broadcast("downloads.onErased", [id], permission: "downloads",
                                                   accepts: { !privateIDs.contains(id) || $0.hasAccessToPrivateData })
            }
            return Array(ids)
        case "downloads.show":
            manager.showInFinder(try find(args.first))
            return true
        case "downloads.showDefaultFolder":
            if let folder = FileManager.default.urls(for: .downloadsDirectory, in: .userDomainMask).first { NSWorkspace.shared.open(folder) }
            return NSNull()
        case "downloads.resume":
            manager.retry(try find(args.first))
            return NSNull()
        case "downloads.removeFile":
            // Firefox deletes the file; Saker moves it to the Bin, where it can be put back.
            let item = try find(args.first)
            guard item.state == .completed, let file = item.file?.url else { throw ServiceError(message: "Download is not complete") }
            try FileManager.default.trashItem(at: file, resultingItemURL: nil)
            return NSNull()
        default:
            throw ServiceError(message: "\(call) is not supported in Saker")
        }
    }

    /// Files an extension may never open: programs, installers, disk images, settings and links to other places. The
    /// user can still open them from the Downloads list.
    static func mayOpen(_ file: URL) -> Bool {
        let file = file.resolvingSymlinksInPath()
        let refused = ["command", "terminal", "tool", "webloc", "inetloc", "fileloc", "url", "ftploc", "afploc", "mailloc", "savedsearch", "workflow",
                       "action", "shortcut", "mobileconfig", "configprofile", "provisionprofile", "jar", "jnlp", "webarchive", "scpt", "scptd", "applescript",
                       "pkg", "mpkg", "dmg", "iso", "prefpane", "qlgenerator", "saver", "wflow", "app", "xip", "exe", "msi", "bat", "scr", "vncloc", "ssh"]
        guard !refused.contains(file.pathExtension.lowercased()), !FileManager.default.isExecutableFile(atPath: file.path) else { return false }
        guard let type = (try? file.resourceValues(forKeys: [.contentTypeKey]))?.contentType ?? UTType(filenameExtension: file.pathExtension) else { return false }
        let types: [UTType] = [.executable, .application, .bundle, .script, .diskImage, .internetLocation, .symbolicLink, .aliasFile, .folder]
        return !types.contains { type.conforms(to: $0) }
    }

    /// downloads.open: straight away when the user just used the extension (Firefox needs a click for this), otherwise
    /// after asking.
    private static func openDownload(_ id: Any?, context: WKWebExtensionContext) async throws -> Any {
        guard let id = number(id), let item = DownloadManager.shared.items.first(where: { Double($0.extensionID) == id && canSee($0, context) }) else {
            throw ServiceError(message: "No download with that id")
        }
        guard let file = item.openableFile else { throw ServiceError(message: "Download is not complete") }
        guard mayOpen(file) else { throw ServiceError(message: "Extensions can’t open this kind of file") }
        let extensionID = context.uniqueIdentifier
        if !ExtensionGestures.shared.isRecent(extensionID) {
            guard let host = ExtensionManager.shared.window(for: context)?.window else { throw ServiceError(message: "downloads.open needs a click") }
            let app = NSWorkspace.shared.urlForApplication(toOpen: file).map { FileManager.default.displayName(atPath: $0.path) } ?? "its app"
            let allowed = await ExtensionPrompts.shared.ask(.file, by: extensionID) {
                let alert = NSAlert()
                alert.messageText = "Open “\(ExtensionName.clean(file.lastPathComponent, limit: 100))”?"
                alert.informativeText = "The extension “\(context.webExtension.shownName)” wants to open this file in \(app)."
                alert.addButton(withTitle: "Open")
                alert.addButton(withTitle: "Cancel")
                return await ExtensionPrompts.confirm(alert, on: host) ? true : nil
            }
            guard allowed == true, item.openableFile == file, mayOpen(file) else { throw ServiceError(message: "The file was not opened") }
        }
        NSWorkspace.shared.open(file)
        return NSNull()
    }

    // MARK: Management

    static func info(for record: ExtensionRecord, manifest: [String: Any]?) -> [String: Any] {
        let permissions = manifest.map(ExtensionPackage.addonPermissions) ?? []
        return ["id": record.firefoxID ?? record.uniqueIdentifier, "name": record.name ?? manifest?["name"] as? String ?? "Extension",
                "shortName": manifest?["short_name"] as? String ?? record.name ?? "", "description": manifest?["description"] as? String ?? "",
                "version": manifest?["version"] as? String ?? "", "enabled": record.enabled, "type": "extension",
                "installType": "normal", "mayDisable": true, "permissions": permissions.sorted(), "hostPermissions": []]
    }

    /// Saker's own words first; the extension's message is marked as its own.
    static func removalText(message: String?) -> String {
        let text = "The extension asked to remove itself. Its files and the data it stored in Saker are deleted."
        guard let message, !message.isEmpty else { return text }
        return text + "\n\nMessage from the extension: “\(ExtensionName.clean(message, limit: 300))”"
    }

    static func management(_ call: String, _ args: [Any], context: WKWebExtensionContext) async throws -> Any {
        let manager = ExtensionManager.shared
        switch call {
        case "management.getAll", "management.get":
            try require("management", call, context)
            let all = manager.records.map { record in
                info(for: record, manifest: manager.contexts.first { $0.uniqueIdentifier == record.uniqueIdentifier }?.webExtension.manifest)
            }
            if call == "management.getAll" { return all }
            let id = args.first as? String ?? ""
            guard let found = all.first(where: { $0["id"] as? String == id }) else { throw ServiceError(message: "No extension with id \(id)") }
            return found
        case "management.uninstallSelf":
            let options = args.first as? [String: Any] ?? [:]
            guard let item = manager.available.first(where: { manager.context(for: $0) === context }) else {
                throw ServiceError(message: "The extension could not be found")
            }
            if options["showConfirmDialog"] as? Bool == true {
                guard let host = manager.window(for: context)?.window ?? BrowserWindowModel.lastActive?.window else {
                    throw ServiceError(message: "User cancelled uninstall")
                }
                let agreed = await ExtensionPrompts.shared.ask(.removal, by: context.uniqueIdentifier) {
                    let alert = NSAlert()
                    alert.messageText = "Remove “\(item.displayName)”?"
                    alert.informativeText = removalText(message: options["dialogMessage"] as? String)
                    alert.addButton(withTitle: "Remove")
                    alert.addButton(withTitle: "Cancel")
                    return await ExtensionPrompts.confirm(alert, on: host) ? true : nil
                }
                guard agreed == true else { throw ServiceError(message: "User cancelled uninstall") }
            }
            manager.remove(item)
            return NSNull()
        default:
            throw ServiceError(message: "\(call) is not supported in Saker")
        }
    }

    // MARK: Browsing data

    static func browsingData(_ call: String, _ args: [Any], privateAccess: Bool) async throws -> Any {
        if call == "browsingData.settings" {
            let types = ["cache", "cookies", "downloads", "history", "indexedDB", "localStorage", "serviceWorkers"]
            return ["options": ["since": 0], "dataToRemove": Dictionary(uniqueKeysWithValues: types.map { ($0, false) }),
                    "dataRemovalPermitted": Dictionary(uniqueKeysWithValues: types.map { ($0, true) })]
        }
        let options = args.first as? [String: Any] ?? [:]
        let since = date(options["since"]) ?? .distantPast
        let hostnames = (options["hostnames"] as? [Any])?.compactMap { $0 as? String }
        var kinds: Set<String>
        switch call {
        case "browsingData.remove":
            kinds = Set((args.dropFirst().first as? [String: Any] ?? [:]).filter { $0.value as? Bool == true }.keys)
        default:
            // removeCookies → "cookies", removeIndexedDB → "indexedDB".
            let name = call.dropFirst("browsingData.remove".count)
            kinds = [name.prefix(1).lowercased() + name.dropFirst()]
        }
        var types = Set<String>()
        if kinds.contains("cache") { types.formUnion([WKWebsiteDataTypeDiskCache, WKWebsiteDataTypeMemoryCache, WKWebsiteDataTypeFetchCache]) }
        if kinds.contains("cookies") { types.insert(WKWebsiteDataTypeCookies) }
        if kinds.contains("localStorage") { types.insert(WKWebsiteDataTypeLocalStorage) }
        if kinds.contains("indexedDB") { types.insert(WKWebsiteDataTypeIndexedDBDatabases) }
        if kinds.contains("serviceWorkers") { types.insert(WKWebsiteDataTypeServiceWorkerRegistrations) }
        let store = ActiveProfile.shared.websiteDataStore
        if !types.isEmpty {
            if let hostnames {
                let records = await store.dataRecords(ofTypes: types)
                let matching = records.filter { record in hostnames.contains { record.displayName == $0 || $0.hasSuffix("." + record.displayName) } }
                await store.removeData(ofTypes: types, for: matching)
                // Both are kept by server, not by these names, so all of them go.
                if kinds.contains("cookies") { HTTPSignIns.clear(in: store) }
                SiteIcons.shared.clear(since: .distantPast)
            } else {
                await store.removeData(ofTypes: types, modifiedSince: since)
                if kinds.contains("cookies") { HTTPSignIns.clear(in: store) }
                SiteIcons.shared.clear(since: since)
            }
        }
        if kinds.contains("history") {
            if let hostnames {
                let ids = ProfileStore.shared.history.filter { record in
                    record.visited >= since && hostnames.contains { URL(string: record.url)?.host() == $0 }
                }.map(\.id)
                ProfileStore.shared.deleteVisits(Set(ids))
            } else {
                ProfileStore.shared.clearHistory(since: since)
            }
        }
        if kinds.contains("downloads") { DownloadManager.shared.forget { clears($0, since: since, privateAccess: privateAccess) } }
        return NSNull()
    }

    /// Whether browsingData takes `item` off the list: a private window's downloads only for extensions allowed there.
    static func clears(_ item: DownloadItem, since: Date, privateAccess: Bool) -> Bool {
        item.state != .downloading && item.started >= since && canSee(item, privateAccess: privateAccess)
    }

    // MARK: DNS and identity

    static func resolve(_ hostname: String) async throws -> [String: Any] {
        guard !hostname.isEmpty, hostname.count <= 253 else { throw ServiceError(message: "Invalid hostname") }
        let addresses = try await Task.detached { () throws -> [String] in
            var hints = addrinfo(ai_flags: AI_DEFAULT, ai_family: AF_UNSPEC, ai_socktype: SOCK_STREAM, ai_protocol: 0,
                                 ai_addrlen: 0, ai_canonname: nil, ai_addr: nil, ai_next: nil)
            var list: UnsafeMutablePointer<addrinfo>?
            guard getaddrinfo(hostname, nil, &hints, &list) == 0, let first = list else {
                throw ExtensionServices.ServiceError(message: "NS_ERROR_UNKNOWN_HOST")
            }
            defer { freeaddrinfo(first) }
            var found: [String] = []
            for entry in sequence(first: first, next: { $0.pointee.ai_next }) {
                var buffer = [CChar](repeating: 0, count: Int(NI_MAXHOST))
                if getnameinfo(entry.pointee.ai_addr, entry.pointee.ai_addrlen, &buffer, socklen_t(buffer.count), nil, 0, NI_NUMERICHOST) == 0 {
                    let address = String(decoding: buffer.prefix { $0 != 0 }.map { UInt8(bitPattern: $0) }, as: UTF8.self)
                    if !found.contains(address) { found.append(address) }
                }
            }
            return found
        }.value
        return ["addresses": addresses, "isTRR": false]
    }

    private final class AuthAnchor: NSObject, ASWebAuthenticationPresentationContextProviding {
        func presentationAnchor(for session: ASWebAuthenticationSession) -> ASPresentationAnchor {
            MainActor.assumeIsolated { NSApp.keyWindow ?? NSApp.windows.first { $0.isVisible } ?? NSWindow() }
        }
    }
    private static var authSessions: [ASWebAuthenticationSession] = []
    private static let authAnchor = AuthAnchor()

    /// identity.launchWebAuthFlow, in macOS's web sign-in sheet. Only the add-on's own redirect address
    /// (https://<SHA-1 of its ID>.extensions.allizom.org/, as identity.getRedirectURL gives it) ends the sign-in.
    static func launchWebAuthFlow(_ details: [String: Any], context: WKWebExtensionContext) async throws -> String {
        guard let address = details["url"] as? String, let url = URL(string: address), url.scheme?.lowercased() == "https" else {
            throw ServiceError(message: "launchWebAuthFlow needs an https address")
        }
        guard details["interactive"] as? Bool == true else { throw ServiceError(message: "User interaction required") }
        // Only an identifier Saker vouches for (addons.mozilla.org); a file's manifest could claim another add-on's.
        guard let id = ExtensionManager.shared.trustedFirefoxID(for: context) else {
            throw ServiceError(message: "The add-on has no verified Firefox identifier")
        }
        let host = Insecure.SHA1.hash(data: Data(id.utf8)).map { String(format: "%02x", $0) }.joined() + ".extensions.allizom.org"
        let redirect = URLComponents(url: url, resolvingAgainstBaseURL: false)?.queryItems?.first { $0.name == "redirect_uri" }?.value
            .flatMap(URL.init(string:))
        let path = redirect?.host() == host ? (redirect?.path().isEmpty == false ? redirect!.path() : "/") : "/"
        return try await withCheckedThrowingContinuation { continuation in
            var session: ASWebAuthenticationSession!
            session = ASWebAuthenticationSession(url: url, callback: .https(host: host, path: path)) { callback, error in
                MainActor.assumeIsolated {
                    authSessions.removeAll { $0 === session }
                    if let callback { continuation.resume(returning: callback.absoluteString) }
                    else { continuation.resume(throwing: ServiceError(message: error?.localizedDescription ?? "The sign-in was cancelled")) }
                }
            }
            session.presentationContextProvider = authAnchor
            authSessions.append(session)
            if !session.start() {
                authSessions.removeAll { $0 === session }
                continuation.resume(throwing: ServiceError(message: "The sign-in could not start"))
            }
        }
    }

    // MARK: Commands

    /// "Ctrl+Shift+Y": on a Mac "Ctrl" and "Command" mean ⌘ and "MacCtrl" means ⌃, as in Firefox and Chrome.
    static func parseShortcut(_ text: String) -> (key: String, flags: NSEvent.ModifierFlags)? {
        let parts = text.split(separator: "+").map { $0.trimmingCharacters(in: .whitespaces) }
        guard let last = parts.last, !last.isEmpty else { return nil }
        var flags: NSEvent.ModifierFlags = []
        for part in parts.dropLast() {
            switch part.lowercased() {
            case "ctrl", "command": flags.insert(.command)
            case "macctrl": flags.insert(.control)
            case "alt": flags.insert(.option)
            case "shift": flags.insert(.shift)
            default: return nil
            }
        }
        let names = ["space": " ", "comma": ",", "period": ".", "home": "\u{F729}", "end": "\u{F72B}", "pageup": "\u{F72C}",
                     "pagedown": "\u{F72D}", "insert": "\u{F727}", "delete": "\u{F728}", "up": "\u{F700}", "down": "\u{F701}",
                     "left": "\u{F702}", "right": "\u{F703}"]
        if let named = names[last.lowercased()] { return (named, flags) }
        // Only A–Z and 0–9, as Firefox documents: WebKit may stop the app on a key it does not support.
        guard last.utf8.count == 1, let key = last.utf8.first,
              (0x41...0x5A).contains(key) || (0x61...0x7A).contains(key) || (0x30...0x39).contains(key) else { return nil }
        return (last.lowercased(), flags)
    }

    static func commands(_ call: String, _ args: [Any], context: WKWebExtensionContext) throws -> Any {
        let details = args.first as? [String: Any]
        let name = (details?["name"] ?? args.first) as? String ?? ""
        guard let command = context.commands.first(where: { $0.id == name }) else { throw ServiceError(message: "No command named \(name)") }
        let shortcut: String
        switch call {
        case "commands.update":
            guard let given = details?["shortcut"] as? String else { return NSNull() }
            shortcut = given
        case "commands.reset":
            let declared = (context.webExtension.manifest["commands"] as? [String: Any])?[name] as? [String: Any]
            let suggested = declared?["suggested_key"] as? [String: Any]
            shortcut = suggested?["mac"] as? String ?? suggested?["default"] as? String ?? ""
        default:
            throw ServiceError(message: "\(call) is not supported in Saker")
        }
        if shortcut.isEmpty {
            command.activationKey = nil
            command.modifierFlags = []
            return NSNull()
        }
        guard let parsed = parseShortcut(shortcut) else { throw ServiceError(message: "Unsupported shortcut \(shortcut)") }
        command.activationKey = parsed.key
        command.modifierFlags = parsed.flags
        return NSNull()
    }
}
