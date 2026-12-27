import AppKit
import Foundation
import Security
import WebKit

/// What an extension may use, as WebKit reads it from the extension's files: its browser permissions and the sites it
/// reaches. Kept with the extension's record as what the user agreed to; nothing beyond it is granted without asking.
struct ExtensionAccess: Codable, Hashable, Sendable {
    var permissions: Set<String> = []
    var sites: Set<String> = []
    /// The address-bar keyword of a Firefox package: what is typed after it goes to the extension.
    var keyword: String?

    var isEmpty: Bool { permissions.isEmpty && sites.isEmpty && keyword == nil }

    /// Everything loading the extension would grant. From WebKit's own reading, not the manifest's text, so another
    /// manifest key, a translated name or a damaged list can't make the review differ from what is granted.
    @MainActor static func requested(by webExtension: WKWebExtension) -> ExtensionAccess {
        let manifest = webExtension.manifest
        var permissions = Set(webExtension.requestedPermissions.map(\.rawValue))
        var keyword: String?
        if manifest[ExtensionPackage.sakerKey] != nil {
            // Firefox packages: also the permissions only Saker provides (bookmarks, history…), but not the native
            // messaging Saker adds for its own services.
            permissions.formUnion(ExtensionPackage.addonPermissions(manifest))
            if !ExtensionPackage.asksForNativeMessaging(manifest) { permissions.remove("nativeMessaging") }
            keyword = Self.keyword(in: manifest)
        }
        return ExtensionAccess(permissions: permissions, sites: Set(webExtension.allRequestedMatchPatterns.map(\.string)), keyword: keyword)
    }

    static func keyword(in manifest: [String: Any]) -> String? {
        let keyword = ((manifest["omnibox"] as? [String: Any])?["keyword"] as? String)?.lowercased()
        return keyword?.isEmpty == false ? keyword : nil
    }

    /// What this asks for that `approved` doesn't already cover.
    @MainActor func beyond(_ approved: ExtensionAccess) -> ExtensionAccess {
        let patterns = approved.sites.compactMap { try? WKWebExtension.MatchPattern(string: $0) }
        return ExtensionAccess(permissions: permissions.subtracting(approved.permissions),
                               sites: sites.subtracting(approved.sites).filter { site in
            guard let pattern = try? WKWebExtension.MatchPattern(string: site) else { return true }
            return !patterns.contains { $0.matches(pattern) }
        }, keyword: keyword == approved.keyword ? nil : keyword)
    }

    @MainActor var reachesAllSites: Bool {
        sites.contains { (try? WKWebExtension.MatchPattern(string: $0))?.matchesAllHosts ?? false }
    }

    /// The access in words, websites first, then every permission. Named sites are shortened here; `siteList` has every one.
    @MainActor var description: [String] {
        var lines: [String] = []
        if reachesAllSites {
            lines.append("Website access: all websites.")
        } else if !sites.isEmpty {
            lines.append("Website access: " + siteSummary + (shortensSites ? ", listed below." : "."))
            let endings = sites.compactMap(Self.wholeEnding).sorted()
            if !endings.isEmpty { lines.append("This includes every website ending in " + endings.prefix(Self.sitesShown).joined(separator: ", ") + ".") }
        }
        // Anything that isn't a real permission is an extension's own text, so it is only counted.
        let known = permissions.intersection(Self.permissionNames).sorted()
        let strange = permissions.count - known.count
        if !known.isEmpty { lines.append("Browser permissions: " + known.joined(separator: ", ") + ".") }
        if strange > 0 { lines.append("It also lists \(strange) permission\(strange == 1 ? "" : "s") Saker does not recognise.") }
        if let keyword { lines.append("Address bar: what you type after “\(ExtensionName.clean(keyword))” goes to this extension.") }
        return lines
    }

    static let sitesShown = 8

    /// The sites in a line: the widest first, so an extension can't push them past the ones shown.
    @MainActor var siteSummary: String {
        if reachesAllSites { return "all websites" }
        let shown = sortedSites.prefix(Self.sitesShown).map(Self.short).joined(separator: ", ")
        return shown + (sites.count > Self.sitesShown ? ", and \(sites.count - Self.sitesShown) more" : "")
    }

    private var sortedSites: [String] {
        sites.sorted { (Self.breadth($0), $0) < (Self.breadth($1), $1) }
    }

    private static func host(_ site: String) -> Substring {
        let rest = site.range(of: "://").map { site[$0.upperBound...] } ?? site[...]
        return rest.prefix { $0 != "/" }
    }

    /// ".com" for a pattern such as `https://*.com/*`, which covers everything with that ending.
    private static func wholeEnding(_ site: String) -> String? {
        let host = host(site)
        return host.hasPrefix("*.") && !host.dropFirst(2).contains(".") ? short(String(host.dropFirst())) : nil
    }

    private static func breadth(_ site: String) -> Int { wholeEnding(site) != nil ? 0 : host(site).hasPrefix("*.") ? 1 : 2 }

    /// Cut in the middle, so the end of a long host, which says whose it is, stays.
    private static func short(_ site: String) -> String {
        site.count <= 100 ? site : site.prefix(40) + "…" + site.suffix(59)
    }

    /// The permissions of Firefox, Chrome and Safari extensions.
    static let permissionNames: Set<String> = [
        "accessibilityFeatures.modify", "accessibilityFeatures.read", "activeTab", "alarms", "audio", "background", "bookmarks",
        "browserSettings", "browsingData", "captivePortal", "certificateProvider", "clipboardRead", "clipboardWrite", "contentSettings",
        "contextMenus", "contextualIdentities", "cookies", "debugger", "declarativeContent", "declarativeNetRequest",
        "declarativeNetRequestFeedback", "declarativeNetRequestWithHostAccess", "desktopCapture", "devtools", "displayCapture", "dns",
        "downloads", "downloads.open", "downloads.shelf", "downloads.ui", "favicon", "fontSettings", "gcm", "geckoProfiler",
        "geolocation", "history", "identity", "identity.email", "idle", "management", "menus", "menus.overrideContext", "nativeMessaging",
        "notifications", "offscreen", "pageCapture", "pkcs11", "power", "printerProvider", "privacy", "processes", "proxy",
        "readingList", "scripting", "search", "sessions", "sidePanel", "storage", "system.cpu", "system.display", "system.memory",
        "system.storage", "tabCapture", "tabGroups", "tabHide", "tabs", "theme", "topSites", "tts", "ttsEngine", "unlimitedStorage",
        "userScripts", "wallpaper", "webAuthenticationProxy", "webNavigation", "webRequest", "webRequestAuthProvider",
        "webRequestBlocking", "webRequestFilterResponse", "webRequestFilterResponse.serviceWorkerScript",
    ]

    @MainActor var shortensSites: Bool {
        !reachesAllSites && (sites.count > Self.sitesShown || sites.contains { $0.count > 100 })
    }

    /// A scrolling list of every site, for an alert whose text names only some; nil when it names them all.
    @MainActor var siteList: NSView? {
        guard shortensSites else { return nil }
        let scroll = NSTextView.scrollableTextView()
        scroll.frame = NSRect(x: 0, y: 0, width: 300, height: 120)
        scroll.borderType = .bezelBorder
        if let text = scroll.documentView as? NSTextView {
            text.isEditable = false
            text.string = sortedSites.joined(separator: "\n")
        }
        return scroll
    }
}

/// Who signed a Safari extension, so another app put at the same place isn't taken for the one the user turned on.
enum ExtensionSignature {
    private static func code(at path: String) -> SecStaticCode? {
        var code: SecStaticCode?
        return SecStaticCodeCreateWithPath(URL(fileURLWithPath: path) as CFURL, [], &code) == errSecSuccess ? code : nil
    }

    /// The signature's designated requirement (the same identifier from the same developer), or nil if it isn't signed.
    static func requirement(at path: String) -> String? {
        guard let code = code(at: path) else { return nil }
        var requirement: SecRequirement?, text: CFString?
        guard SecCodeCopyDesignatedRequirement(code, [], &requirement) == errSecSuccess, let requirement,
              SecRequirementCopyString(requirement, [], &text) == errSecSuccess else { return nil }
        return text as String?
    }

    /// Whether the extension at `path` still meets a requirement recorded earlier.
    static func matches(_ text: String, at path: String) -> Bool {
        var requirement: SecRequirement?
        guard let code = code(at: path), SecRequirementCreateWithString(text as CFString, [], &requirement) == errSecSuccess, let requirement
        else { return false }
        return SecStaticCodeCheckValidity(code, SecCSFlags(rawValue: kSecCSDoNotValidateResources), requirement) == errSecSuccess
    }

    /// Whether the extension at `path` came from the Mac App Store under this bundle identifier. The App Store gives an
    /// identifier to one developer only; anyone can write one in an Info.plist.
    static func isFromAppStore(_ bundleID: String, at path: String) -> Bool {
        guard !bundleID.isEmpty, bundleID.utf8.allSatisfy({
            (0x41...0x5A).contains($0) || (0x61...0x7A).contains($0) || (0x30...0x39).contains($0) || $0 == 0x2E || $0 == 0x2D
        }) else { return false }
        return matches("anchor apple generic and certificate leaf[field.1.2.840.113635.100.6.1.9] exists and identifier \"\(bundleID)\"", at: path)
    }
}
