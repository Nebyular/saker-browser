import Foundation
import WebKit

/// What Saker tells websites about itself, and Global Privacy Control.
enum BrowserIdentity {
    /// Appended to WebKit's user agent: the system Safari's version (Saker uses the same WebKit) and Saker's own,
    /// as Windows does with its WebKit-family tokens and "Saker/<version>". Without it, sites see no browser version.
    static let applicationName: String = {
        let safari = (NSDictionary(contentsOfFile: "/Applications/Safari.app/Contents/Info.plist")?["CFBundleShortVersionString"] as? String)
            ?? {
                let os = ProcessInfo.processInfo.operatingSystemVersion
                return "\(os.majorVersion).\(os.minorVersion)"
            }()
        let saker = Bundle.main.object(forInfoDictionaryKey: "CFBundleShortVersionString") as? String ?? "0"
        return "Version/\(safari) Safari/605.1.15 Saker/\(saker)"
    }()

    /// Global Privacy Control (the Sec-GPC header and navigator.globalPrivacyControl). The system WebKit has it on
    /// WKWebpagePreferences; the macOS 26.4 SDK this is built with does not declare it yet, so it is set by name.
    static func setGlobalPrivacyControl(_ enabled: Bool, in configuration: WKWebViewConfiguration) {
        let preferences = configuration.defaultWebpagePreferences!
        guard preferences.responds(to: NSSelectorFromString("setGlobalPrivacyControlEnabled:")) else { return }
        preferences.setValue(enabled, forKey: "globalPrivacyControlEnabled")
    }
}
