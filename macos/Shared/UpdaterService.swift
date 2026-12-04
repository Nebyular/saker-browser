import Foundation

// Saker ↔ its updater helper (`SakerUpdater.xpc`, inside Saker.app, outside the App Sandbox because replacing
// /Applications/Saker.app is not possible from inside it). Saker passes only the signed manifest it found; the helper
// verifies it again against the trust file in its own app bundle, downloads and checks the disk image itself, checks
// the new app's signature, notarisation and version, and replaces the app bundle it lives in, never another path.

enum Updater {
    static let serviceName = "io.github.nebyular.saker.Updater"
}

@objc protocol UpdaterService {
    /// Verifies `envelope`, downloads the disk image, checks the app in it and stages it beside the installed app.
    /// Replies with the staged version, or nil and the reason.
    func prepare(envelope: Data, channel: String, tag: String, explicitReturn: Bool, reply: @escaping @Sendable (String?, String?) -> Void)
    /// Starts a detached installer that waits for Saker to quit, puts the staged app in place and, if asked, opens it.
    /// Replies with nil, or the reason it could not start.
    func install(relaunch: Bool, reply: @escaping @Sendable (String?) -> Void)
}
