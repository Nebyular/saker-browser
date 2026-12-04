import Foundation
import WebKit

/// How Saker names its version: "0.1.0 (WebKit 625.2.8)" on Release and
/// "0.1.1 Development (WebKit 625.2.8, a1b2c3d)" on Development. The number itself stays plain X.Y.Z, which is what tags,
/// update manifests and the updater use; the brackets are display only.
///
/// Saker uses the system WebKit, so the WebKit shown is the one running on this Mac, read when Saker starts.
enum SakerVersion {
    static let number = Bundle.main.object(forInfoDictionaryKey: "CFBundleShortVersionString") as? String ?? "0.0.0"
    static let build = Bundle.main.object(forInfoDictionaryKey: "CFBundleVersion") as? String ?? "0"
    /// The public repository's commit a Development build was made from, set by the release script; empty otherwise.
    static let commit: String = {
        let value = (Bundle.main.object(forInfoDictionaryKey: "SakerSourceCommit") as? String ?? "")
            .trimmingCharacters(in: .whitespaces)
        return value.count >= 7 && value.allSatisfy(\.isHexDigit) ? String(value.prefix(7)).lowercased() : ""
    }()

    /// The WebKit framework's own version, for example "22625.2.8.11.9".
    static let webKitBuild = Bundle(for: WKWebView.self).object(forInfoDictionaryKey: "CFBundleVersion") as? String ?? ""
    /// WebKit's version as WebKit numbers its releases, for example "625.2.8".
    static let webKit = shortWebKit(webKitBuild)

    /// Apple's framework versions put an operating-system prefix before WebKit's three-digit major version
    /// ("22625.2.8.11.9" is WebKit 625.2.8), and add two parts for its own builds.
    static func shortWebKit(_ build: String) -> String {
        let parts = build.split(separator: ".").map(String.init)
        guard let first = parts.first, !first.isEmpty, first.allSatisfy(\.isNumber),
              parts.allSatisfy({ !$0.isEmpty && $0.allSatisfy(\.isNumber) }) else { return "" }
        let major = first.count > 3 ? String(first.suffix(3)) : first
        return ([major] + parts.dropFirst().prefix(2)).joined(separator: ".")
    }

    @MainActor static var isDevelopment: Bool { SakerUpdates.shared.installedChannel == "development" }

    /// "0.1.0" or "0.1.1 Development".
    @MainActor static var name: String { isDevelopment ? "\(number) Development" : number }

    /// What goes in the brackets: "WebKit 625.2.8", with the commit on Development builds.
    @MainActor static var detail: String {
        var parts: [String] = []
        if !webKit.isEmpty { parts.append("WebKit \(webKit)") }
        if isDevelopment, !commit.isEmpty { parts.append(commit) }
        return parts.joined(separator: ", ")
    }

    /// "0.1.0 (WebKit 625.2.8)".
    @MainActor static var display: String { detail.isEmpty ? name : "\(name) (\(detail))" }
}
