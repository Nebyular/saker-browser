import AppKit
import CryptoKit
import SwiftUI
import WebKit

/// Websites' icons (favicons) for tabs, favourites, history and the website data list.
///
/// A page's own icon is read by the page itself, like any other image on it. An icon kept on another server is fetched
/// over HTTPS without cookies. Saker never decodes an icon in its own process: a separate web view with no network
/// access turns it into plain 64 × 64 pixels, so a malicious image reaches only WebKit's sandboxed process.
/// Icons are kept per profile for sites in history, favourites or the Reading List; private windows keep none.
@MainActor @Observable
final class SiteIcons {
    static let shared = SiteIcons(directory: SyncManager.isTesting ? nil
                                  : ProfileStore.shared.directory.appendingPathComponent("site-icons", isDirectory: true))

    /// Raised when an icon arrives or goes, so the views showing icons look again.
    private(set) var version = 0
    @ObservationIgnored private var images: [String: NSImage?] = [:]
    @ObservationIgnored private let directory: URL?
    @ObservationIgnored private let decoder = SiteIconDecoder()

    nonisolated static let side = 64
    nonisolated static let sizeLimit = 1 << 20
    private static let refreshAfter: TimeInterval = 7 * 86_400

    init(directory: URL?) {
        self.directory = directory
        guard let directory else { return }
        try? FileManager.default.createDirectory(at: directory, withIntermediateDirectories: true)
    }

    /// "host" or "host:port", which an icon is kept for; nil for addresses that are not websites.
    nonisolated static func key(for url: URL?) -> String? {
        guard let url, ["http", "https"].contains(url.scheme?.lowercased() ?? ""), let host = url.host()?.lowercased(), !host.isEmpty else { return nil }
        return host + (url.port.map { ":\($0)" } ?? "")
    }

    func image(for url: URL?) -> NSImage? {
        _ = version
        guard let key = Self.key(for: url) else { return nil }
        // The website data list names sites without "www.".
        return stored(key) ?? stored("www." + key)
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
        guard let key = Self.key(for: page) else { return nil }
        if !isPrivate, let known = stored(key), let file = file(for: key),
           let modified = (try? file.resourceValues(forKeys: [.contentModificationDateKey]))?.contentModificationDate,
           -modified.timeIntervalSinceNow < Self.refreshAfter { return known }
        guard let found = await SiteIconFinder.find(in: webView, page: page),
              let pixels = await decoder.pixels(of: found.data, type: found.type),
              let image = Self.image(fromPixels: pixels) else { return isPrivate ? nil : stored(key) }
        guard !isPrivate, webView.configuration.websiteDataStore.isPersistent else { return image }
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
            if let key = Self.key(for: URL(string: address)) { kept.insert(key) }
        }
        prune(keeping: kept)
    }
}

/// Finds a page's best icon and reads its bytes.
@MainActor
private enum SiteIconFinder {
    static let world = WKContentWorld.world(name: "SakerSiteIcons")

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

    /// Reads one icon from the page's own site, as the page would.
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
        for case (let url?, let type) in candidates where webView.url.map({ BrowserTab.sameSite($0, page) }) == true {
            let isInline = url.scheme?.lowercased() == "data"
            if isInline || BrowserTab.sameSite(url, page) {
                let answer = try? await webView.callAsyncJavaScript(read, arguments: ["href": url.absoluteString, "limit": SiteIcons.sizeLimit],
                                                                    in: nil, contentWorld: world) as? [String]
                if let answer, answer.count == 2, let data = Data(base64Encoded: answer[0]) {
                    return (data, answer[1].isEmpty ? type : answer[1])
                }
            } else if url.scheme?.lowercased() == "https", let answer = await fetch(url) {
                return (answer.data, answer.type.isEmpty ? type : answer.type)
            }
        }
        return nil
    }

    /// An icon on another server: HTTPS only, no cookies, nothing cached.
    private static func fetch(_ url: URL) async -> (data: Data, type: String)? {
        let configuration = URLSessionConfiguration.ephemeral
        configuration.httpCookieStorage = nil
        configuration.httpShouldSetCookies = false
        configuration.urlCredentialStorage = nil
        configuration.urlCache = nil
        configuration.timeoutIntervalForRequest = 10
        configuration.timeoutIntervalForResource = 15
        let session = URLSession(configuration: configuration)
        defer { session.finishTasksAndInvalidate() }
        guard let (bytes, response) = try? await session.bytes(from: url), let http = response as? HTTPURLResponse,
              http.statusCode == 200, response.expectedContentLength <= Int64(SiteIcons.sizeLimit) else { return nil }
        var data = Data()
        do {
            for try await byte in bytes {
                data.append(byte)
                if data.count > SiteIcons.sizeLimit { return nil }
            }
        } catch { return nil }
        return data.isEmpty ? nil : (data, response.mimeType ?? "")
    }
}

/// Turns icon files into pixels in a web view that can load nothing from the network and keeps nothing.
@MainActor
final class SiteIconDecoder: NSObject, WKNavigationDelegate {
    private var webView: WKWebView?
    private var waiting: [CheckedContinuation<Void, Never>] = []
    private var ready = false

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
        let webView = await prepared()
        // WebKit recognises bitmaps itself; only SVG needs its type.
        let text = String(decoding: data.prefix(512), as: UTF8.self).lowercased()
        let kind = type == "image/svg+xml" || text.contains("<svg") ? "image/svg+xml" : ""
        guard let answer = try? await webView.callAsyncJavaScript(Self.draw, arguments: ["data": data.base64EncodedString(), "type": kind, "side": SiteIcons.side],
                                                                  in: nil, contentWorld: .world(name: "SakerSiteIcons")) as? String,
              let pixels = Data(base64Encoded: answer), pixels.count == SiteIcons.side * SiteIcons.side * 4 else { return nil }
        // A fully transparent picture is no icon.
        guard stride(from: 3, to: pixels.count, by: 4).contains(where: { pixels[$0] > 8 }) else { return nil }
        return pixels
    }

    private func prepared() async -> WKWebView {
        if let webView, ready { return webView }
        if webView == nil {
            let configuration = WKWebViewConfiguration()
            configuration.websiteDataStore = .nonPersistent()
            let made = WKWebView(frame: NSRect(x: 0, y: 0, width: 64, height: 64), configuration: configuration)
            made.navigationDelegate = self
            webView = made
            made.loadHTMLString(Self.page, baseURL: nil)
        }
        await withCheckedContinuation { waiting.append($0) }
        return webView ?? WKWebView()
    }

    private func release() {
        let released = waiting
        waiting = []
        released.forEach { $0.resume() }
    }

    func webView(_ webView: WKWebView, didFinish navigation: WKNavigation!) { ready = true; release() }
    func webView(_ webView: WKWebView, didFail navigation: WKNavigation!, withError error: any Error) { release() }
    func webView(_ webView: WKWebView, didFailProvisionalNavigation navigation: WKNavigation!, withError error: any Error) { release() }
    /// An icon that crashes the decoder costs only that icon; the next one starts a new process.
    func webViewWebContentProcessDidTerminate(_ webView: WKWebView) { self.webView = nil; ready = false; release() }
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
