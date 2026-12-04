import CryptoKit
import Foundation

/// Finds and downloads Saker updates on GitHub, as Windows' GitHubUpdateClient does: no cookies, credentials or proxy
/// credentials, an ephemeral session, every redirect checked against `UpdateProtocol.allowed`, bounded responses, and
/// GitHub treated as a locator only. The signed manifest decides everything.
final class UpdateClient: NSObject, URLSessionTaskDelegate, @unchecked Sendable {
    let trust: UpdateProtocol.Trust
    private var session: URLSession!

    init(trust: UpdateProtocol.Trust) {
        self.trust = trust
        super.init()
        let configuration = URLSessionConfiguration.ephemeral
        configuration.httpCookieStorage = nil
        configuration.urlCredentialStorage = nil
        configuration.httpShouldSetCookies = false
        configuration.requestCachePolicy = .reloadIgnoringLocalCacheData
        configuration.timeoutIntervalForRequest = 60
        configuration.timeoutIntervalForResource = 600
        session = URLSession(configuration: configuration, delegate: self, delegateQueue: nil)
    }

    /// The trust file inside a Saker app bundle (Contents/Resources/SakerUpdates.json).
    static func trust(inApp app: URL) throws -> UpdateProtocol.Trust {
        try UpdateProtocol.readTrust(Data(contentsOf: app.appendingPathComponent("Contents/Resources/SakerUpdates.json")))
    }

    func urlSession(_ session: URLSession, task: URLSessionTask, willPerformHTTPRedirection response: HTTPURLResponse,
                    newRequest request: URLRequest) async -> URLRequest? {
        // API listings never redirect; downloads may only move to GitHub's own hosts.
        guard let url = request.url, task.originalRequest?.url?.host() != "api.github.com", UpdateProtocol.allowed(url, api: false) else { return nil }
        return request
    }

    private func get(_ url: URL, api: Bool, limit: Int) async throws -> Data {
        try UpdateProtocol.need(UpdateProtocol.allowed(url, api: api), "Update destination refused.")
        var request = URLRequest(url: url)
        request.setValue("Saker-update-client/1", forHTTPHeaderField: "User-Agent")
        request.setValue(api ? "application/vnd.github+json" : "application/octet-stream", forHTTPHeaderField: "Accept")
        if api { request.setValue("2026-03-10", forHTTPHeaderField: "X-GitHub-Api-Version") }
        let (bytes, response) = try await session.bytes(for: request)
        guard let http = response as? HTTPURLResponse, http.statusCode == 200 else { throw UpdateProtocol.Failure("GitHub answered with an error.") }
        try UpdateProtocol.need(http.expectedContentLength <= Int64(limit), "Update response exceeds its limit.")
        var data = Data()
        for try await byte in bytes {
            data.append(byte)
            try UpdateProtocol.need(data.count <= limit, "Update response exceeds its limit.")
        }
        return data
    }

    /// The newest authentic release on `channel`, or nil when none has been published. A malformed or unauthenticated
    /// candidate is skipped; two authentic manifests for one version that disagree stop the check.
    func check(channel: String) async throws -> UpdateProtocol.Release? {
        _ = try UpdateProtocol.checkChannel(channel)
        let prefix = channel == "release" ? "macos-v" : "macos-dev-v"
        var selected: UpdateProtocol.Release?
        var authenticated: [UpdateProtocol.Version: UpdateProtocol.Release] = [:]
        var invalid = false
        for page in 1...3 {
            let listingURL = URL(string: "https://api.github.com/repos/\(UpdateProtocol.repository)/releases?per_page=100&page=\(page)")!
            let listing = try await get(listingURL, api: true, limit: 2 << 20)
            guard let releases = try? JSONSerialization.jsonObject(with: listing) as? [[String: Any]], releases.count <= 100 else {
                throw UpdateProtocol.Failure("Invalid release listing.")
            }
            for release in releases {
                guard release["draft"] as? Bool == false, let tag = release["tag_name"] as? String, tag.hasPrefix(prefix),
                      let assets = release["assets"] as? [[String: Any]], assets.count <= 100 else { continue }
                func uploaded(_ name: String) -> [[String: Any]] {
                    assets.filter { $0["name"] as? String == name && $0["state"] as? String == "uploaded" }
                }
                guard uploaded(UpdateProtocol.manifestAsset).count == 1 else { continue }
                do {
                    let manifest = try await get(try UpdateProtocol.assetURL(tag: tag, asset: UpdateProtocol.manifestAsset), api: false, limit: 131072)
                    let candidate = try UpdateProtocol.verify(trust, envelope: manifest, channel: channel, tag: tag)
                    let images = uploaded(candidate.diskImage.assetName)
                    try UpdateProtocol.need(images.count == 1 && (images[0]["size"] as? NSNumber)?.intValue == candidate.diskImage.bytes,
                                            "Signed release asset missing or size differs.")
                    if let digest = images[0]["digest"] as? String {
                        try UpdateProtocol.need(digest == "sha256:" + candidate.diskImage.sha256, "GitHub asset digest differs from signed metadata.")
                    }
                    if let prior = authenticated[candidate.version] {
                        try UpdateProtocol.need(prior.sameContent(as: candidate), "Conflicting authenticated release metadata.")
                    } else {
                        authenticated[candidate.version] = candidate
                    }
                    if selected == nil || candidate.version > selected!.version { selected = candidate }
                } catch let failure as UpdateProtocol.Failure where failure.message == "Conflicting authenticated release metadata." {
                    throw failure
                } catch is UpdateProtocol.Failure {
                    invalid = true
                }
            }
            if releases.count < 100 { break }
        }
        if selected == nil && invalid { throw UpdateProtocol.Failure("No authentic current release was found.") }
        return selected
    }

    /// Downloads the release's disk image to `destination`, stopping as soon as it exceeds the signed size, and checks
    /// the signed SHA-256.
    func download(_ release: UpdateProtocol.Release, to destination: URL, progress: @escaping @Sendable (Double) -> Void) async throws {
        try UpdateProtocol.need(release.expires > Date(), "Update selection expired.")
        let url = try UpdateProtocol.assetURL(tag: release.tag, asset: release.diskImage.assetName)
        var request = URLRequest(url: url)
        request.setValue("Saker-update-client/1", forHTTPHeaderField: "User-Agent")
        request.setValue("application/octet-stream", forHTTPHeaderField: "Accept")
        let (bytes, response) = try await session.bytes(for: request)
        guard let http = response as? HTTPURLResponse, http.statusCode == 200 else { throw UpdateProtocol.Failure("GitHub answered with an error.") }
        try UpdateProtocol.need(http.expectedContentLength < 0 || http.expectedContentLength == Int64(release.diskImage.bytes), "Update download length differs.")
        FileManager.default.createFile(atPath: destination.path, contents: nil)
        let output = try FileHandle(forWritingTo: destination)
        defer { try? output.close() }
        var hash = SHA256()
        var buffer = Data()
        var total = 0
        for try await byte in bytes {
            buffer.append(byte)
            if buffer.count >= 1 << 16 {
                total += buffer.count
                try UpdateProtocol.need(total <= release.diskImage.bytes, "Update exceeds signed size.")
                hash.update(data: buffer)
                try output.write(contentsOf: buffer)
                buffer.removeAll(keepingCapacity: true)
                progress(Double(total) / Double(release.diskImage.bytes))
            }
        }
        total += buffer.count
        try UpdateProtocol.need(total <= release.diskImage.bytes, "Update exceeds signed size.")
        hash.update(data: buffer)
        try output.write(contentsOf: buffer)
        try output.synchronize()
        try UpdateProtocol.need(total == release.diskImage.bytes && UpdateProtocol.hex(hash.finalize()) == release.diskImage.sha256,
                                "Update digest or size differs.")
    }
}
