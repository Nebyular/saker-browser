import Foundation
import CryptoKit

/// Installs a Firefox extension package (.xpi, a ZIP archive) the user chose, as Windows installs Firefox packages, so
/// extensions that talk to their desktop app (such as 1Password's) can run through Saker's native messaging. The
/// package's own files are kept; Saker adds one script that stands in for extension APIs the system WebKit lacks.
enum ExtensionPackage {
    struct Installed: Equatable, Sendable {
        var folder: URL
        var name: String
        /// The Firefox identifier the manifest claims (`browser_specific_settings.gecko.id`). Unsigned, so only a claim:
        /// Saker trusts it (native messaging hosts, the identity redirect) only for packages from addons.mozilla.org.
        var firefoxID: String?
    }

    enum PackageError: LocalizedError, Equatable {
        case notAnExtension, unsafePath(String), unsupportedManifest

        var errorDescription: String? {
            switch self {
            case .notAnExtension: "The file is not an extension package (no manifest.json)."
            case .unsafePath(let path): "The package contains an unsafe file name: \(path)."
            case .unsupportedManifest: "The extension’s manifest is not supported."
            }
        }
    }

    static let shimName = "saker-shim.js"
    /// The native messaging name the stand-in script uses to reach Saker's own services (`ExtensionServices`).
    static let servicesChannel = "io.github.nebyular.saker.extension"

    /// Added by an earlier version of Saker and removed again when a package is prepared.
    static let retiredScripts = ["saker-background.js"]
    /// Bumped when the added script changes, so installed packages are prepared again when they load.
    static let scriptVersion = 13

    /// Unpacks `archive` into a new folder under `parent`, adds the stand-in script, and returns what was installed.
    /// `trustsFirefoxID` is true only for packages downloaded from addons.mozilla.org.
    static func install(_ archive: Data, into parent: URL, trustsFirefoxID: Bool) throws -> Installed {
        let bytes = [UInt8](archive)
        let entries = try ZipReader.entries(in: bytes, limits: .extensions)
        guard entries.contains(where: { $0.name == "manifest.json" }) else { throw PackageError.notAnExtension }
        let folder = parent.appendingPathComponent(UUID().uuidString, isDirectory: true)
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        do {
            for entry in entries {
                let parts = entry.name.split(separator: "/", omittingEmptySubsequences: false).map(String.init)
                guard isSafe(parts) else { throw PackageError.unsafePath(entry.name) }
                // Firefox's signature files are not used by WebKit.
                if parts.first == "META-INF" { continue }
                let destination = parts.reduce(folder) { $0.appendingPathComponent($1) }
                try FileManager.default.createDirectory(at: destination.deletingLastPathComponent(), withIntermediateDirectories: true)
                try ZipReader.contents(of: entry, in: bytes).write(to: destination)
            }
            return try prepare(folder, fresh: true, trustsFirefoxID: trustsFirefoxID)
        } catch {
            try? FileManager.default.removeItem(at: folder)
            throw error
        }
    }

    /// Each part of a path must be an ordinary name: nothing empty, hidden-relative or leaving the folder.
    static func isSafe(_ parts: [String]) -> Bool {
        !parts.isEmpty && parts.allSatisfy { part in
            !part.isEmpty && part != "." && part != ".." && !part.contains("\\") && !part.contains("\0") && part.utf8.count <= 255
        }
    }

    /// Reads the manifest and adds the stand-in script to the extension's pages and background scripts. `fresh` is for a
    /// package just unpacked: anything in it under Saker's own manifest keys is discarded and Saker's record is made
    /// from the package's manifest. Otherwise (a package Saker prepared before) Saker's earlier record is kept.
    /// `trustsFirefoxID` is false for packages added from a file: they get no identity redirect address.
    static func prepare(_ folder: URL, fresh: Bool = false, trustsFirefoxID: Bool = true) throws -> Installed {
        let manifestURL = folder.appendingPathComponent("manifest.json")
        guard var manifest = try JSONSerialization.jsonObject(with: Data(contentsOf: manifestURL)) as? [String: Any],
              let version = (manifest["manifest_version"] as? NSNumber)?.intValue, version == 2 || version == 3 else {
            throw PackageError.unsupportedManifest
        }
        let gecko = ((manifest["browser_specific_settings"] ?? manifest["applications"]) as? [String: Any])?["gecko"] as? [String: Any]
        let firefoxID = gecko?["id"] as? String
        let used = try usedAPIs(in: folder)
        try shim(used: used, firefoxID: trustsFirefoxID ? firefoxID : nil).write(to: folder.appendingPathComponent(shimName), atomically: true, encoding: .utf8)
        for retired in retiredScripts { try? FileManager.default.removeItem(at: folder.appendingPathComponent(retired)) }

        // What the add-on itself asked for, kept once (a package prepared again keeps the first record): only an add-on
        // that asked for native messaging reaches apps. A package never brings its own record (or any other key Saker
        // writes): Saker makes it from the manifest it read.
        if fresh {
            for key in manifest.keys where key.hasPrefix("saker_") { manifest[key] = nil }
        }
        if manifest[sakerKey] == nil {
            let permissions = (manifest["permissions"] as? [Any] ?? []).compactMap { $0 as? String }
            let optional = (manifest["optional_permissions"] as? [Any] ?? []).compactMap { $0 as? String }
            manifest[sakerKey] = ["permissions": permissions, "optional_permissions": optional,
                                  "native_messaging": permissions.contains("nativeMessaging")]
        }
        // Saker's own services (bookmarks, history, downloads…) answer over a native messaging port of Saker's.
        var permissions = manifest["permissions"] as? [Any] ?? []
        if !permissions.contains(where: { $0 as? String == "nativeMessaging" }) {
            permissions.append("nativeMessaging")
            manifest["permissions"] = permissions
        }
        if var background = manifest["background"] as? [String: Any], var scripts = background["scripts"] as? [String] {
            scripts.removeAll { $0 == shimName || retiredScripts.contains($0) }
            scripts.insert(shimName, at: 0)
            background["scripts"] = scripts
            manifest["background"] = background
        }
        try JSONSerialization.data(withJSONObject: manifest, options: [.prettyPrinted]).write(to: manifestURL)
        for page in try files(in: folder, withExtensions: ["html", "htm"]) {
            let text = try String(contentsOf: page, encoding: .utf8)
            try addShim(to: text).write(to: page, atomically: true, encoding: .utf8)
        }

        return Installed(folder: folder, name: manifest["name"] as? String ?? "Extension", firefoxID: firefoxID)
    }

    /// The manifest key where Saker keeps what a Firefox package asked for itself; WebKit ignores it.
    static let sakerKey = "saker_original"

    /// Everything the package requires, in its manifest's own words (Saker Sync, spec 5.10): permissions, sites, content
    /// scripts' sites, the address-bar keyword, the browser pages and settings it replaces, and the data it says it collects.
    static func required(_ manifest: [String: Any]) -> Set<String> {
        func strings(_ value: Any?) -> [String] { (value as? [Any] ?? []).compactMap { $0 as? String } }
        let original = (manifest[sakerKey] as? [String: Any]) ?? manifest
        var all = Set(strings(original["permissions"]) + strings(manifest["host_permissions"]))
        for script in manifest["content_scripts"] as? [Any] ?? [] { all.formUnion(strings((script as? [String: Any])?["matches"])) }
        if let keyword = (manifest["omnibox"] as? [String: Any])?["keyword"] as? String { all.insert("omnibox:" + keyword) }
        for key in ["devtools_page", "chrome_settings_overrides", "chrome_url_overrides"] where manifest[key] != nil { all.insert(key) }
        let gecko = ((manifest["browser_specific_settings"] ?? manifest["applications"]) as? [String: Any])?["gecko"] as? [String: Any]
        let data = strings((gecko?["data_collection_permissions"] as? [String: Any])?["required"])
        all.formUnion(data.filter { $0 != "none" }.map { "data:" + $0 })
        return all
    }

    static func manifest(in folder: URL) -> [String: Any]? {
        try? JSONSerialization.jsonObject(with: Data(contentsOf: folder.appendingPathComponent("manifest.json"))) as? [String: Any]
    }

    /// The permissions (not sites) the add-on asked for itself, including ones only Saker provides (bookmarks…).
    static func addonPermissions(_ manifest: [String: Any]) -> Set<String> {
        Set(ownPermissions(manifest).filter { !$0.contains("://") && $0 != "<all_urls>" })
    }

    /// The manifest's own permissions, as WebKit grants them, minus only the native messaging Saker adds for its
    /// services when the add-on did not ask for it. Never a list from Saker's record, so the review and the update
    /// check show what is granted.
    static func ownPermissions(_ manifest: [String: Any]) -> [String] {
        let listed = (manifest["permissions"] as? [Any] ?? []).compactMap { $0 as? String }
        return asksForNativeMessaging(manifest) ? listed : listed.filter { $0 != "nativeMessaging" }
    }

    /// Whether the add-on asked for native messaging itself (Saker adds the permission only for its own services).
    static func asksForNativeMessaging(_ manifest: [String: Any]) -> Bool {
        let listed = (manifest["permissions"] as? [Any] ?? []).compactMap { $0 as? String }
        guard listed.contains("nativeMessaging") else { return false }
        guard let original = manifest[sakerKey] as? [String: Any] else { return true }
        // Saker's record lists the manifest's permissions as they were before Saker added its own. An older Saker kept
        // a record a package brought with it; one that does not match the manifest is not believed.
        let recorded = (original["permissions"] as? [Any] ?? []).compactMap { $0 as? String }
        return original["native_messaging"] as? Bool == true && recorded.contains("nativeMessaging") && Set(recorded) == Set(listed)
    }

    /// Whether Saker's record lists the permissions the manifest has. One that doesn't came with the package: Saker 0.1.0
    /// kept it, and showed its list instead of the manifest's when the extension was added.
    static func recordMatches(_ manifest: [String: Any]) -> Bool {
        guard let original = manifest[sakerKey] as? [String: Any] else { return manifest[sakerKey] == nil }
        func names(_ value: Any?) -> Set<String> { Set((value as? [Any] ?? []).compactMap { $0 as? String }).union(["nativeMessaging"]) }
        let recorded = (original["permissions"] as? [Any] ?? []).contains { $0 as? String == "nativeMessaging" }
        return names(original["permissions"]) == names(manifest["permissions"]) && recorded == (original["native_messaging"] as? Bool == true)
    }

    // MARK: Updates

    /// Firefox-style versions ("8.12.46.29"): dot-separated parts compared as numbers, a missing part counting as 0;
    /// a part that is not a number compares by its leading digits, then as text.
    static func isNewer(_ candidate: String, than installed: String) -> Bool {
        func parts(_ version: String) -> [(Int, String)] {
            version.split(separator: ".").map { part in
                let digits = part.prefix { $0.isNumber }
                return (Int(digits) ?? 0, String(part.dropFirst(digits.count)))
            }
        }
        let a = parts(candidate), b = parts(installed)
        for index in 0..<max(a.count, b.count) {
            let x = index < a.count ? a[index] : (0, ""), y = index < b.count ? b[index] : (0, "")
            if x.0 != y.0 { return x.0 > y.0 }
            // "1.0" is newer than "1.0b1": a suffix marks a pre-release.
            if x.1 != y.1 { return x.1.isEmpty ? true : (y.1.isEmpty ? false : x.1 > y.1) }
        }
        return false
    }

    /// True when a package installed by an older Saker needs its added scripts prepared again.
    static func needsPreparing(_ folder: URL) -> Bool {
        guard let text = try? String(contentsOf: folder.appendingPathComponent(shimName), encoding: .utf8) else { return true }
        return !text.hasPrefix("// Added by Saker (version \(scriptVersion))")
    }

    /// Puts the stand-in script first in a page, before any of the page's own scripts.
    static func addShim(to html: String) -> String {
        var html = html
        for retired in retiredScripts { html = html.replacingOccurrences(of: "<script src=\"/\(retired)\"></script>", with: "") }
        let tag = "<script src=\"/\(shimName)\"></script>"
        if html.contains(tag) { return html }
        // A tag ends before the next "<", so a page made of "<head" is read once, not again from each one.
        if let head = html.range(of: "<head[^<>]*>", options: [.regularExpression, .caseInsensitive]) {
            return html.replacingCharacters(in: head, with: html[head] + tag)
        }
        if let doctype = html.range(of: "<!doctype[^<>]*>", options: [.regularExpression, .caseInsensitive]) {
            return html.replacingCharacters(in: doctype, with: html[doctype] + tag)
        }
        return tag + html
    }

    /// Every `chrome.<namespace>.<member>` and `browser.<namespace>.<member>` the extension's scripts mention.
    static func usedAPIs(in folder: URL) throws -> [String: [String]] {
        let pattern = try NSRegularExpression(pattern: #"\b(?:chrome|browser)\.([A-Za-z]+)\.([A-Za-z]+)"#)
        var used: [String: Set<String>] = [:]
        for file in try files(in: folder, withExtensions: ["js", "mjs"]) {
            guard let text = try? String(contentsOf: file, encoding: .utf8) else { continue }
            let range = NSRange(text.startIndex..., in: text)
            for match in pattern.matches(in: text, range: range) {
                guard let namespace = Range(match.range(at: 1), in: text), let member = Range(match.range(at: 2), in: text) else { continue }
                used[String(text[namespace]), default: []].insert(String(text[member]))
            }
        }
        return used.mapValues { $0.sorted() }
    }

    private static func files(in folder: URL, withExtensions extensions: Set<String>) throws -> [URL] {
        guard let walker = FileManager.default.enumerator(at: folder, includingPropertiesForKeys: [.isRegularFileKey]) else { return [] }
        return walker.compactMap { $0 as? URL }.filter { extensions.contains($0.pathExtension.lowercased()) }
    }

    /// The stand-in script. Older WebKit handed out a fresh API object on every access, so it wraps `chrome` rather than
    /// relying on added members, and adds Saker's own answers to `browser`'s namespaces where they stay. A member WebKit
    /// lacks, and the extension uses, is Saker's answer (`fills`, `services`) or a stand-in (events that never fire,
    /// settings that read as off, calls that fail with "not supported"). Everything WebKit has is its own.
    static func shim(used: [String: [String]], firefoxID: String? = nil) -> String {
        let list = (try? String(decoding: JSONSerialization.data(withJSONObject: used, options: [.sortedKeys]), as: UTF8.self)) ?? "{}"
        // runtime.getBrowserInfo names Saker itself, as Saker for Windows names itself; never a Firefox version.
        let info = Bundle.main.infoDictionary
        let browserInfo: [String: String] = ["name": "Saker", "vendor": "Saker",
                                             "version": info?["CFBundleShortVersionString"] as? String ?? "0.0",
                                             "buildID": info?["CFBundleVersion"] as? String ?? "0"]
        let infoJSON = (try? String(decoding: JSONSerialization.data(withJSONObject: browserInfo, options: [.sortedKeys]), as: UTF8.self)) ?? "{}"
        // identity.getRedirectURL: Firefox's address for the add-on, https://<SHA-1 of its ID>.extensions.allizom.org/.
        let redirectHost = firefoxID.map { Insecure.SHA1.hash(data: Data($0.utf8)).map { String(format: "%02x", $0) }.joined() + ".extensions.allizom.org" } ?? ""
        return """
        // Added by Saker (version \(scriptVersion)): stand-ins for extension APIs the system WebKit does not provide.
        (() => {
            const used = \(list);
            const event = () => { const listeners = new Set(); return {
                addListener: f => { listeners.add(f); }, removeListener: f => { listeners.delete(f); }, hasListener: f => listeners.has(f) }; };
            const unsupported = name => () => Promise.reject(new Error(`${name} is not supported in Saker`));
            const setting = () => ({ get: async () => ({ value: false, levelOfControl: "not_controllable" }),
                set: async () => {}, clear: async () => {}, onChange: event() });
            const special = { "privacy.services": () => new Proxy({}, { get: () => setting() }),
                              "privacy.network": () => new Proxy({}, { get: () => setting() }),
                              "privacy.websites": () => new Proxy({}, { get: () => setting() }) };
            const standIns = new Set(["notifications", "idle", "management", "privacy", "downloads", "contentScripts", "bookmarks",
                                      "history", "sessions", "topSites", "browsingData", "dns", "identity",
                                      "sidebarAction", "sidePanel", "omnibox", "theme"]);
            // Saker provides idle, notifications and downloads itself, over a native messaging port it answers (see
            // ExtensionServices). It needs the extension's nativeMessaging permission; without it these stay unsupported.
            const api = globalThis.browser ?? globalThis.chrome;
            let port = null, nextID = 1;
            const waiting = new Map(), listeners = new Map();
            const connect = () => {
                if (port) return port;
                try { port = api?.runtime?.connectNative?.("\(servicesChannel)") ?? null; } catch { port = null; }
                if (!port) return null;
                globalThis.__sakerServicesPort = port;  // WebKit closes a port its page no longer refers to.
                port.onMessage.addListener(message => {
                    if (message?.reply != null) {
                        const call = waiting.get(message.reply);
                        waiting.delete(message.reply);
                        if (call) message.error != null ? call.reject(new Error(message.error)) : call.resolve(message.result);
                    } else if (message?.event) {
                        for (const listener of listeners.get(message.event) ?? []) {
                            try { listener(...(message.args ?? [])); } catch (error) { console.error(error); }
                        }
                    }
                });
                port.onDisconnect.addListener(() => {
                    port = null;
                    for (const call of waiting.values()) call.reject(new Error("Saker's extension services are unavailable"));
                    waiting.clear();
                });
                return port;
            };
            const callSaker = (name, args) => new Promise((resolve, reject) => {
                const p = connect();
                if (!p) { reject(new Error(`${name} is not supported in Saker`)); return; }
                const id = nextID++;
                waiting.set(id, { resolve, reject });
                p.postMessage({ id, call: name, args });
            });
            // Promise style, and Chrome's callback style when the last argument is a function.
            const method = name => (...args) => {
                const callback = typeof args[args.length - 1] === "function" ? args.pop() : null;
                const result = callSaker(name, args);
                if (!callback) return result;
                result.then(value => callback(value), error => { console.error(error); callback(undefined); });
            };
            const sakerEvent = name => ({
                addListener: f => { if (!listeners.has(name)) listeners.set(name, new Set()); listeners.get(name).add(f); connect(); },
                removeListener: f => { listeners.get(name)?.delete(f); },
                hasListener: f => listeners.get(name)?.has(f) ?? false,
            });
            const toBase64 = async buffer => {
                const bytes = new Uint8Array(buffer);
                let text = "";
                for (let i = 0; i < bytes.length; i += 0x8000) text += String.fromCharCode(...bytes.subarray(i, i + 0x8000));
                return btoa(text);
            };
            const services = {
                "idle.queryState": method("idle.queryState"),
                "idle.setDetectionInterval": (...args) => { callSaker("idle.setDetectionInterval", args).catch(() => {}); },
                "idle.onStateChanged": sakerEvent("idle.onStateChanged"),
                "notifications.create": method("notifications.create"),
                "notifications.update": method("notifications.update"),
                "notifications.clear": method("notifications.clear"),
                "notifications.getAll": method("notifications.getAll"),
                "notifications.onClicked": sakerEvent("notifications.onClicked"),
                "notifications.onButtonClicked": sakerEvent("notifications.onButtonClicked"),
                "notifications.onClosed": sakerEvent("notifications.onClosed"),
                "downloads.onChanged": sakerEvent("downloads.onChanged"),
                "downloads.onCreated": sakerEvent("downloads.onCreated"),
                "downloads.onErased": sakerEvent("downloads.onErased"),
                // blob: and data: addresses are readable only here, so their bytes go to Saker.
                "downloads.download": async (options = {}) => {
                    const { url, filename, saveAs, incognito } = options;
                    if (typeof url === "string" && (url.startsWith("blob:") || url.startsWith("data:"))) {
                        const response = await fetch(url);
                        const data = await toBase64(await response.arrayBuffer());
                        return callSaker("downloads.download", [{ data, filename, saveAs, incognito }]);
                    }
                    return callSaker("downloads.download", [{ url, filename, saveAs, incognito }]);
                },
            };
            // Members Saker answers itself, without its services port, as Saker for Windows does.
            const browserInfo = \(infoJSON);
            let registrations = 0;
            const files = (list, kind) => (list ?? []).map(entry => {
                if (typeof entry?.file === "string") return entry.file;
                throw new Error(`contentScripts.register with ${kind} code is not supported in Saker`);
            });
            const fills = {
                "runtime.getBrowserInfo": async () => ({ ...browserInfo }),
                "management.getSelf": async () => {
                    const manifest = api.runtime.getManifest();
                    const access = manifest.permissions ?? [];
                    const pattern = value => value === "<all_urls>" || value.includes("://");
                    return { id: api.runtime.id, name: manifest.name, shortName: manifest.short_name ?? manifest.name,
                             description: manifest.description ?? "", version: manifest.version, enabled: true,
                             type: manifest.theme ? "theme" : "extension", installType: "other", mayDisable: true,
                             permissions: access.filter(value => !pattern(value)),
                             hostPermissions: [...access.filter(pattern), ...(manifest.host_permissions ?? [])],
                             offlineEnabled: manifest.offline_enabled === true };
                },
                // No managed storage (no administrator policy): an empty area, as Chrome answers.
                "storage.managed": { get: async () => ({}), getBytesInUse: async () => 0, onChanged: event() },
                "browserAction.setBadgeTextColor": async () => {},
                "action.setBadgeTextColor": async () => {},
                // Firefox's contentScripts.register, through WebKit's scripting.registerContentScripts (which needs the
                // extension's scripting permission); script files only.
                "contentScripts.register": async (options = {}) => {
                    if (!api.scripting?.registerContentScripts) throw new Error("contentScripts.register needs the scripting permission in Saker");
                    const id = `saker-content-${Date.now().toString(36)}-${++registrations}`;
                    const script = { id, matches: options.matches ?? [], allFrames: options.allFrames === true,
                                     runAt: options.runAt ?? "document_idle" };
                    const js = files(options.js, "JavaScript"), css = files(options.css, "CSS");
                    if (js.length) script.js = js;
                    if (css.length) script.css = css;
                    if (options.excludeMatches?.length) script.excludeMatches = options.excludeMatches;
                    await api.scripting.registerContentScripts([script]);
                    return { unregister: () => api.scripting.unregisterContentScripts({ ids: [id] }) };
                },
            };
            // Calls Saker answers over the services port (ExtensionServices), each checked against the add-on's own
            // permissions there.
            for (const name of [
                "downloads.search", "downloads.cancel", "downloads.erase", "downloads.show", "downloads.open",
                "downloads.showDefaultFolder", "downloads.pause", "downloads.resume", "downloads.removeFile",
                "management.getAll", "management.get", "management.uninstallSelf", "management.setEnabled",
                "bookmarks.getTree", "bookmarks.getSubTree", "bookmarks.getChildren", "bookmarks.get", "bookmarks.getRecent",
                "bookmarks.search", "bookmarks.create", "bookmarks.update", "bookmarks.move", "bookmarks.remove",
                "bookmarks.removeTree",
                "history.search", "history.getVisits", "history.addUrl", "history.deleteUrl", "history.deleteRange",
                "history.deleteAll",
                "sessions.getRecentlyClosed", "sessions.restore", "sessions.forgetClosedTab", "sessions.setTabValue",
                "sessions.getTabValue", "sessions.removeTabValue", "sessions.setWindowValue", "sessions.getWindowValue",
                "sessions.removeWindowValue",
                "topSites.get",
                "browsingData.remove", "browsingData.removeCache", "browsingData.removeCookies", "browsingData.removeDownloads",
                "browsingData.removeHistory", "browsingData.removeLocalStorage", "browsingData.removeIndexedDB",
                "browsingData.removeServiceWorkers", "browsingData.removeFormData", "browsingData.removePasswords",
                "browsingData.removePluginData", "browsingData.settings",
                "dns.resolve", "identity.launchWebAuthFlow", "commands.update", "commands.reset",
                "sidebarAction.open", "sidebarAction.close", "sidebarAction.toggle", "sidebarAction.isOpen",
                "sidebarAction.setPanel", "sidebarAction.getPanel", "sidebarAction.setTitle", "sidebarAction.getTitle",
                "sidebarAction.setIcon", "sidePanel.open", "sidePanel.setOptions", "sidePanel.getOptions",
                "sidePanel.setPanelBehavior", "sidePanel.getPanelBehavior", "omnibox.setDefaultSuggestion",
                "theme.update", "theme.reset", "theme.getCurrent",
            ]) services[name] = method(name);
            for (const name of ["management.onInstalled", "management.onUninstalled", "management.onEnabled",
                                "management.onDisabled", "bookmarks.onCreated", "bookmarks.onRemoved", "bookmarks.onChanged",
                                "bookmarks.onMoved", "history.onVisited", "history.onVisitRemoved", "history.onTitleChanged",
                                "sessions.onChanged", "omnibox.onInputStarted", "omnibox.onInputEntered",
                                "omnibox.onInputCancelled", "omnibox.onDeleteSuggestion", "theme.onUpdated"]) services[name] = sakerEvent(name);
            // omnibox.onInputChanged listeners get a suggest function; its suggestions show under the address bar.
            {
                const wrapped = new Map();
                services["omnibox.onInputChanged"] = {
                    addListener: f => {
                        // suggest(list) goes back to Saker with the request it answers.
                        const g = (text, request) => f(text, list => {
                            const items = Array.isArray(list) ? list.slice(0, 6).map(s => ({ content: String(s?.content ?? ""), description: String(s?.description ?? "") })) : [];
                            callSaker("omnibox.suggest", [request, items]).catch(() => {});
                        });
                        wrapped.set(f, g);
                        sakerEvent("omnibox.onInputChanged").addListener(g);
                    },
                    removeListener: f => { const g = wrapped.get(f); if (g) { sakerEvent("omnibox.onInputChanged").removeListener(g); wrapped.delete(f); } },
                    hasListener: f => wrapped.has(f),
                };
            }
            // Saker names a tab by its window's and its own position, as WebKit lists them for the add-on.
            const tabAt = async position => {
                if (!position) return -1;
                try {
                    const windows = await api.windows.getAll({ populate: true });
                    return windows[position.window]?.tabs?.[position.tab]?.id ?? -1;
                } catch { return -1; }
            };
            const navigationEvent = name => {
                const wrapped = new Map();
                return {
                    addListener: f => {
                        const g = async details => {
                            const { position, source, ...rest } = details ?? {};
                            const result = { ...rest, tabId: await tabAt(position), frameId: 0, timeStamp: Date.now() };
                            if (source) { result.sourceTabId = await tabAt(source); result.sourceFrameId = 0; }
                            f(result);
                        };
                        wrapped.set(f, g);
                        sakerEvent(name).addListener(g);
                    },
                    removeListener: f => { const g = wrapped.get(f); if (g) { sakerEvent(name).removeListener(g); wrapped.delete(f); } },
                    hasListener: f => wrapped.has(f),
                };
            };
            for (const name of ["webNavigation.onHistoryStateUpdated", "webNavigation.onReferenceFragmentUpdated",
                                "webNavigation.onCreatedNavigationTarget"]) fills[name] = navigationEvent(name);
            Object.assign(fills, {
                "identity.getRedirectURL": (path = "") => `https://\(redirectHost)/${String(path).replace(/^[/]+/, "")}`,
                "runtime.requestUpdateCheck": async () => ({ status: "no_update" }),
                // Firefox's tabs.captureTab: the visible part of a tab, which must be the one shown in its window.
                "tabs.captureTab": async (tabId, options) => {
                    const tab = tabId == null ? (await api.tabs.query({ active: true, currentWindow: true }))[0] : await api.tabs.get(tabId);
                    if (!tab?.active) throw new Error("Saker can capture only the tab shown in its window");
                    return api.tabs.captureVisibleTab(tab.windowId, options);
                },
                "pageAction.show": async () => {},
                "pageAction.hide": async () => {},
                "action.getUserSettings": async () => ({ isOnToolbar: true }),
                "browserAction.getUserSettings": async () => ({ isOnToolbar: true }),
                // Saker keeps no cache of webRequest listener results.
                "webRequest.handlerBehaviorChanged": async () => {},
                // Chrome's runtime.getContexts, from the extension's own pages.
                "runtime.getContexts": async (filter = {}) => {
                    const background = api.extension.getBackgroundPage?.();
                    const contexts = (api.extension.getViews?.() ?? []).map(view => {
                        const type = view === background ? "BACKGROUND" : view.location.pathname.includes("popup") ? "POPUP" : "TAB";
                        return { contextType: type, contextId: view.location.href, tabId: -1, windowId: -1, frameId: 0,
                                 documentUrl: view.location.href, documentOrigin: view.location.origin, incognito: false };
                    });
                    return contexts.filter(c => (!filter.contextTypes || filter.contextTypes.includes(c.contextType))
                        && (!filter.documentUrls || filter.documentUrls.includes(c.documentUrl)));
                },
            });
            const made = new Map();
            const stand = (ns, member) => {
                const key = ns + "." + member;
                if (!made.has(key)) {
                    made.set(key, services[key] ?? fills[key] ?? (special[key] ? special[key]() : member.startsWith("on") ? event() : unsupported(key)));
                }
                return made.get(key);
            };
            const wrap = (ns, real) => new Proxy(real ?? {}, {
                get: (target, member) => {
                    const value = Reflect.get(target, member);
                    if (value != null || typeof member !== "string" || member === "lastError" || !(used[ns] ?? []).includes(member)) {
                        return typeof value === "function" ? value.bind(target) : value;
                    }
                    return stand(ns, member);
                },
            });
            // `browser` is left as WebKit's own object (replacing it stops runtime messages reaching listeners, and
            // WebKit's `chrome` is the same object); it only gains the whole namespaces Saker stands in for.
            const real = globalThis.browser;
            if (real) for (const ns of standIns) {
                if (real[ns] == null && ns in used) try { Object.defineProperty(real, ns, { value: wrap(ns, undefined), configurable: true }); } catch {}
            }
            // Fills for namespaces WebKit has: added to WebKit's own namespace object (never to a prototype).
            // WebKit's namespace objects are wrappers it may discard and make again when nothing refers to them, losing
            // added members; the page keeps each one it extends.
            const kept = [];
            Object.defineProperty(globalThis, "__sakerNamespaces", { value: kept });
            // Saker's answers and services for members of namespaces WebKit has (commands.update, runtime.getBrowserInfo…).
            const extras = { ...services, ...fills };
            if (real) for (const key of Object.keys(extras)) {
                const [ns, member] = key.split(".");
                if (!(used[ns] ?? []).includes(member) || standIns.has(ns)) continue;
                const target = real[ns];
                if (!target || target[member] != null) continue;
                try { Object.defineProperty(target, member, { value: extras[key], configurable: true }); kept.push(target); } catch {}
                if (real[ns]?.[member] == null) try { Object.defineProperty(real, ns, { value: wrap(ns, target), configurable: true }); } catch {}
            }
            for (const name of ["chrome"]) {
                const root = globalThis[name];
                if (!root) continue;
                const wrapped = new Proxy(root, {
                    get: (target, ns) => {
                        const value = Reflect.get(target, ns);
                        if (typeof ns !== "string" || !(ns in used)) return value;
                        // A whole namespace WebKit lacks is made up only where Saker stands in for it on purpose, so
                        // checks such as `if (browser.action)` still see what WebKit really has.
                        return value != null || standIns.has(ns) ? wrap(ns, value) : value;
                    },
                    has: (target, ns) => Reflect.has(target, ns) || (standIns.has(ns) && ns in used),
                });
                try { Object.defineProperty(globalThis, name, { value: wrapped, configurable: true, writable: true }); } catch {}
            }
        })();

        """
    }
}
