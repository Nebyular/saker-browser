import AppKit
import CryptoKit
import SwiftUI
import WebKit

/// Websites' icons (favicons) for tabs, favourites, history and the website data list.
///
/// WebKit reads a page's icon for the page, like anything else on it, so content blockers and WebKit's own limits apply.
/// Saker requests nothing itself, so an icon on another server appears only if that server lets other sites read it. Saker never decodes an icon in its own process: a separate web view with no network
/// access turns it into plain 64 × 64 pixels, so a malicious image reaches only WebKit's sandboxed process.
/// Icons are kept per profile for sites in history, favourites or the Reading List; private windows keep none.
@MainActor @Observable
final class SiteIcons {
    static let world = WKContentWorld.world(name: "SakerSiteIcons")
    static let shared = SiteIcons(directory: SyncManager.isTesting ? nil
                                  : ProfileStore.shared.directory.appendingPathComponent("site-icons", isDirectory: true))

    /// Raised when an icon arrives or goes, so the views showing icons look again.
    private(set) var version = 0
    @ObservationIgnored private var images: [String: NSImage?] = [:]
    @ObservationIgnored private let directory: URL?
    @ObservationIgnored private let decoder = SiteIconDecoder()
    /// Whether the profile still has a reason to keep a site's icon.
    @ObservationIgnored private let isKept: @MainActor (String) -> Bool

    nonisolated static let side = 64
    nonisolated static let sizeLimit = 1 << 20
    private static let refreshAfter: TimeInterval = 7 * 86_400

    init(directory: URL?, isKept: @escaping @MainActor (String) -> Bool = SiteIcons.isInProfile) {
        self.directory = directory
        self.isKept = isKept
        guard let directory else { return }
        try? FileManager.default.createDirectory(at: directory, withIntermediateDirectories: true)
    }

    /// "host" or "host:port", which an icon is kept for; nil for addresses that are not websites.
    nonisolated static func key(for url: URL?) -> String? {
        guard let url, ["http", "https"].contains(url.scheme?.lowercased() ?? ""), let host = url.host()?.lowercased(), !host.isEmpty else { return nil }
        return host + (url.port.map { ":\($0)" } ?? "")
    }

    /// What an address's icon is stored under. Pages without encryption have their own: anyone on the network can change
    /// their icons, which must not appear on the real site.
    nonisolated static func storageKey(for url: URL?) -> String? {
        key(for: url).map { url?.scheme?.lowercased() == "http" ? "http://" + $0 : $0 }
    }

    func image(for url: URL?) -> NSImage? {
        _ = version
        guard let url, let key = Self.storageKey(for: url) else { return nil }
        if let image = stored(key) { return image }
        // The website data list names sites without "www.".
        var www = URLComponents(url: url, resolvingAgainstBaseURL: false)
        www?.host = "www." + (url.host() ?? "")
        return Self.storageKey(for: www?.url).flatMap(stored)
    }

    private func stored(_ key: String) -> NSImage? {
        if let known = images[key] { return known }
        let image = file(for: key).flatMap { try? Data(contentsOf: $0) }.flatMap(Self.image(fromPixels:))
        images[key] = .some(image)
        return image
    }

    private func file(for key: String) -> URL? {
        let name = SHA256.hash(data: Data(key.utf8)).map { String(format: "%02x", $0) }.joined()
        return directory?.appendingPathComponent(name + ".rgba")
    }

    /// Finds, reads and decodes the icon of the page in `webView`. Icons of ordinary pages are kept; a private page's
    /// icon is only returned.
    func load(for webView: WKWebView, page: URL, isPrivate: Bool) async -> NSImage? {
        guard let key = Self.storageKey(for: page) else { return nil }
        if !isPrivate, let known = stored(key), let file = file(for: key),
           let modified = (try? file.resourceValues(forKeys: [.contentModificationDateKey]))?.contentModificationDate,
           -modified.timeIntervalSinceNow < Self.refreshAfter { return known }
        guard let found = await SiteIconFinder.find(in: webView, page: page),
              let pixels = await decoder.pixels(of: found.data, type: found.type),
              let image = Self.image(fromPixels: pixels) else { return isPrivate ? nil : stored(key) }
        guard !isPrivate, webView.configuration.websiteDataStore.isPersistent else { return image }
        return keep(image, pixels: pixels, for: key)
    }

    /// Stores an icon, unless history was cleared meanwhile or the tab was only restored: it would outlive the visit.
    func keep(_ image: NSImage, pixels: Data, for key: String) -> NSImage {
        guard isKept(key) else { return image }
        images[key] = .some(image)
        if let file = file(for: key) { try? pixels.write(to: file, options: .atomic) }
        version += 1
        return image
    }

    nonisolated static func image(fromPixels pixels: Data) -> NSImage? {
        guard pixels.count == side * side * 4, let provider = CGDataProvider(data: pixels as CFData),
              let image = CGImage(width: side, height: side, bitsPerComponent: 8, bitsPerPixel: 32, bytesPerRow: side * 4,
                                  space: CGColorSpace(name: CGColorSpace.sRGB)!,
                                  bitmapInfo: CGBitmapInfo(rawValue: CGImageAlphaInfo.last.rawValue),
                                  provider: provider, decode: nil, shouldInterpolate: true, intent: .defaultIntent) else { return nil }
        return NSImage(cgImage: image, size: NSSize(width: 16, height: 16))
    }

    /// Deletes icons stored since a time, with cookies and website data: a site can tell whether Saker already has its icon.
    func clear(since date: Date) {
        images.removeAll()
        version += 1
        guard let directory else { return }
        for file in (try? FileManager.default.contentsOfDirectory(at: directory, includingPropertiesForKeys: [.contentModificationDateKey])) ?? [] {
            if let stored = (try? file.resourceValues(forKeys: [.contentModificationDateKey]))?.contentModificationDate, stored < date { continue }
            try? FileManager.default.removeItem(at: file)
        }
    }

    /// Deletes the icons of sites no longer in `kept`, so icons don't outlive cleared history.
    func prune(keeping kept: Set<String>) {
        images.removeAll()
        version += 1
        guard let directory else { return }
        let names = Set(kept.compactMap { file(for: $0)?.lastPathComponent })
        for file in (try? FileManager.default.contentsOfDirectory(at: directory, includingPropertiesForKeys: nil)) ?? []
        where !names.contains(file.lastPathComponent) {
            try? FileManager.default.removeItem(at: file)
        }
    }

    /// Keeps only icons of sites in the profile's history, favourites and Reading List.
    func pruneToProfile() {
        let store = ProfileStore.shared
        var kept = Set<String>()
        for address in store.history.lazy.map(\.url) + store.bookmarks.map(\.url) + store.readingList.map(\.url) {
            if let key = Self.storageKey(for: URL(string: address)) { kept.insert(key) }
        }
        prune(keeping: kept)
    }

    static func isInProfile(_ key: String) -> Bool {
        let store = ProfileStore.shared
        // The newest first: a page just visited is found at once.
        return store.history.reversed().contains { storageKey(for: URL(string: $0.url)) == key }
            || store.bookmarks.contains { storageKey(for: URL(string: $0.url)) == key }
            || store.readingList.contains { storageKey(for: URL(string: $0.url)) == key }
    }
}

/// Finds a page's best icon and reads its bytes.
@MainActor
private enum SiteIconFinder {
    static let world = SiteIcons.world

    /// Lists the page's icons, best first: the smallest that is at least 32 pixels, scalable ones, then the rest.
    private static let list = """
        const found = [];
        for (const link of document.querySelectorAll("link[rel][href]")) {
            const icon = link.relList.contains("icon"), touch = link.relList.contains("apple-touch-icon");
            if (!icon && !touch) continue;
            if (link.media && !matchMedia(link.media).matches) continue;
            const size = Math.max(0, ...Array.from(link.sizes, s => parseInt(s) || 0));
            const scalable = link.type === "image/svg+xml" || link.sizes.contains("any");
            const score = touch ? 300 + Math.abs(size - 64) / 1000 : scalable ? 50 : size >= 32 ? size : 200 - size;
            found.push({ href: link.href, type: link.type || "", score });
        }
        found.sort((a, b) => a.score - b.score);
        return found.slice(0, 4).map(i => [i.href, i.type]);
        """

    /// Reads one icon as the page would, with cookies only for its own site.
    private static let read = """
        const stop = new AbortController();
        const timer = setTimeout(() => stop.abort(), 10000);
        try {
            const answer = await fetch(href, { credentials: "same-origin", signal: stop.signal });
            if (!answer.ok) return null;
            const bytes = new Uint8Array(await answer.arrayBuffer());
            if (!bytes.length || bytes.length > limit) return null;
            let text = "";
            for (let i = 0; i < bytes.length; i += 8192) text += String.fromCharCode(...bytes.subarray(i, i + 8192));
            return [btoa(text), (answer.headers.get("Content-Type") || "").split(";")[0].trim()];
        } catch { return null; } finally { clearTimeout(timer); }
        """

    static func find(in webView: WKWebView, page: URL) async -> (data: Data, type: String)? {
        let listed = try? await webView.callAsyncJavaScript(list, arguments: [:], in: nil, contentWorld: world) as? [[String]]
        var candidates = (listed ?? []).compactMap { $0.count == 2 ? (URL(string: $0[0]), $0[1]) : nil }
        candidates.append((URL(string: "/favicon.ico", relativeTo: page)?.absoluteURL, ""))
        for case (let url?, let type) in candidates where !Task.isCancelled && webView.url.map({ BrowserTab.sameSite($0, page) }) == true {
            guard ["data", "https"].contains(url.scheme?.lowercased() ?? "") || BrowserTab.sameSite(url, page) else { continue }
            let answer = try? await webView.callAsyncJavaScript(read, arguments: ["href": url.absoluteString, "limit": SiteIcons.sizeLimit],
                                                                in: nil, contentWorld: world) as? [String]
            if let answer, answer.count == 2, let data = Data(base64Encoded: answer[0]) {
                return (data, answer[1].isEmpty ? type : answer[1])
            }
        }
        return nil
    }
}

/// Turns icon files into pixels in a web view that can load nothing from the network and keeps nothing.
@MainActor
final class SiteIconDecoder: NSObject, WKNavigationDelegate {
    private var webView: WKWebView?
    private var waiting: [CheckedContinuation<Void, Never>] = []
    private var ready = false
    var timeLimit: Duration

    init(timeLimit: Duration = .seconds(5)) { self.timeLimit = timeLimit }

    private static let page = """
        <!doctype html><meta http-equiv="Content-Security-Policy" content="default-src 'none'; img-src blob:">
        """

    /// Draws the icon at `side` pixels, keeping its shape.
    private static let draw = """
        const bytes = Uint8Array.from(atob(data), c => c.charCodeAt(0));
        const address = URL.createObjectURL(new Blob([bytes], { type }));
        try {
            const image = new Image();
            image.src = address;
            await image.decode();
            const canvas = document.createElement("canvas");
            canvas.width = canvas.height = side;
            const context = canvas.getContext("2d");
            context.imageSmoothingQuality = "high";
            const w = image.naturalWidth || side, h = image.naturalHeight || side, scale = side / Math.max(w, h);
            context.drawImage(image, (side - w * scale) / 2, (side - h * scale) / 2, w * scale, h * scale);
            const pixels = context.getImageData(0, 0, side, side).data;
            let text = "";
            for (let i = 0; i < pixels.length; i += 8192) text += String.fromCharCode(...pixels.subarray(i, i + 8192));
            return btoa(text);
        } finally { URL.revokeObjectURL(address); }
        """

    func pixels(of data: Data, type: String) async -> Data? {
        guard data.count <= SiteIcons.sizeLimit else { return nil }
        // All tabs share the decoder, so an icon that takes too long is given up, with the web view that is busy with it.
        let used = webView ?? start()
        let answer: String? = await withCheckedContinuation { continuation in
            let once = Once(continuation)
            let draw = Task { [weak self] in once.resume(await self?.drawn(data, type: type, in: used)) }
            Task { [weak self, timeLimit] in
                if timeLimit > .zero { try? await Task.sleep(for: timeLimit) }
                guard once.resume(nil) else { return }
                draw.cancel()
                self?.discard(used)
            }
        }
        guard let answer, let pixels = Data(base64Encoded: answer), pixels.count == SiteIcons.side * SiteIcons.side * 4 else { return nil }
        // A fully transparent picture is no icon.
        guard stride(from: 3, to: pixels.count, by: 4).contains(where: { pixels[$0] > 8 }) else { return nil }
        return pixels
    }

    private func drawn(_ data: Data, type: String, in webView: WKWebView) async -> String? {
        if !ready { await withCheckedContinuation { waiting.append($0) } }
        guard !Task.isCancelled, ready, webView === self.webView else { return nil }
        // WebKit recognises bitmaps itself; only SVG needs its type.
        let text = String(decoding: data.prefix(512), as: UTF8.self).lowercased()
        let kind = type == "image/svg+xml" || text.contains("<svg") ? "image/svg+xml" : ""
        // The callback form, so that nothing waiting for a stuck answer keeps the web view alive.
        return await withCheckedContinuation { continuation in
            webView.callAsyncJavaScript(Self.draw, arguments: ["data": data.base64EncodedString(), "type": kind, "side": SiteIcons.side],
                                        in: nil, in: .world(name: "SakerSiteIcons")) { continuation.resume(returning: (try? $0.get()) as? String) }
        }
    }

    private func start() -> WKWebView {
        let configuration = WKWebViewConfiguration()
        configuration.websiteDataStore = .nonPersistent()
        let made = WKWebView(frame: NSRect(x: 0, y: 0, width: 64, height: 64), configuration: configuration)
        made.navigationDelegate = self
        webView = made
        made.loadHTMLString(Self.page, baseURL: nil)
        return made
    }

    /// Ends a web view; the next icon starts a new one.
    private func discard(_ used: WKWebView) {
        guard webView === used else { return }
        webView = nil
        ready = false
        release()
        used.navigationDelegate = nil
        used.stopLoading()
    }

    private func release() {
        let released = waiting
        waiting = []
        released.forEach { $0.resume() }
    }

    func webView(_ webView: WKWebView, didFinish navigation: WKNavigation!) { if webView === self.webView { ready = true; release() } }
    func webView(_ webView: WKWebView, didFail navigation: WKNavigation!, withError error: any Error) { release() }
    func webView(_ webView: WKWebView, didFailProvisionalNavigation navigation: WKNavigation!, withError error: any Error) { release() }
    /// An icon that crashes the decoder costs only that icon; the next one starts a new process.
    func webViewWebContentProcessDidTerminate(_ webView: WKWebView) { discard(webView) }
}

/// A site's icon, or a globe until there is one.
struct SiteIcon: View {
    let url: URL?
    /// The icon the tab itself found, for private windows, which keep none.
    var image: NSImage?
    var fallback = "globe"

    var body: some View {
        Group {
            if let icon = image ?? SiteIcons.shared.image(for: url) {
                Image(nsImage: icon).resizable().interpolation(.high).clipShape(RoundedRectangle(cornerRadius: 3))
            } else {
                Image(systemName: fallback).resizable().scaledToFit().foregroundStyle(.secondary).padding(1)
            }
        }
        .frame(width: 16, height: 16)
        .accessibilityHidden(true)
    }
}
