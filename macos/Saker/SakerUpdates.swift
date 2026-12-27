import AppKit
import SwiftUI
import Observation

/// Saker's own updates, with Windows' behaviour (windows/fluent/SakerUpdateUI.cs): a check at launch and hourly on the
/// chosen channel (Release or Development); either a notice and an update on request, or automatic preparation and
/// installation when Saker quits; and, on Development builds, an explicit Return to Release. The updater helper does
/// the downloading, checking and replacing; Saker only finds the signed manifest.
@MainActor @Observable
final class SakerUpdates {
    static let shared = SakerUpdates()

    private(set) var status = "Updates have not been checked yet."
    private(set) var available: UpdateProtocol.Release?
    private(set) var readyVersion: String?
    private(set) var busy = false
    private(set) var installedChannel = "release"

    var channel: String {
        get { defaults.string(forKey: "SakerUpdateChannel") ?? installedChannel }
        set {
            defaults.set(newValue, forKey: "SakerUpdateChannel")
            available = nil
            readyVersion = nil
            status = "Update channel changed to \(Self.label(newValue)). Check for updates to find its latest signed build."
        }
    }

    var automatic: Bool {
        get { defaults.bool(forKey: "SakerUpdatesAutomatic") }
        set { defaults.set(newValue, forKey: "SakerUpdatesAutomatic") }
    }

    /// Finds the newest signed release on a channel; nil when updates are unavailable.
    @ObservationIgnored private var find: (@Sendable (String) async throws -> UpdateProtocol.Release?)?
    /// Has the update downloaded, checked and staged: its version, or why not. The updater helper, except in tests.
    @ObservationIgnored private var stage: (@MainActor (UpdateProtocol.Release, Bool) async -> (String?, String?))?
    @ObservationIgnored private let defaults: UserDefaults
    @ObservationIgnored private var connection: NSXPCConnection?
    @ObservationIgnored private var started = false
    @ObservationIgnored private var explicitReturn = false

    init(defaults: UserDefaults = .standard, find: (@Sendable (String) async throws -> UpdateProtocol.Release?)? = nil,
         stage: (@MainActor (UpdateProtocol.Release, Bool) async -> (String?, String?))? = nil) {
        self.defaults = defaults
        self.find = find
        self.stage = stage
    }

    static func label(_ channel: String) -> String { channel == "development" ? "Development" : "Release" }

    var currentVersion: UpdateProtocol.Version? {
        (Bundle.main.object(forInfoDictionaryKey: "CFBundleShortVersionString") as? String).flatMap { try? UpdateProtocol.Version(parsing: $0) }
    }

    /// Checks shortly after launch, then hourly.
    func start() {
        guard !started else { return }
        started = true
        do {
            let trust = try UpdateClient.trust(inApp: Bundle.main.bundleURL)
            let client = UpdateClient(trust: trust)
            find = { try await client.check(channel: $0) }
            installedChannel = trust.installedChannel
        } catch {
            status = "Updates are unavailable: \(error.localizedDescription)"
            return
        }
        Task { @MainActor in
            try? await Task.sleep(for: .seconds(30), tolerance: .seconds(10))
            while !Task.isCancelled {
                await check()
                try? await Task.sleep(for: .seconds(3600), tolerance: .seconds(300))
            }
        }
    }

    /// Looks for an update and, with automatic updates on, has it downloaded and staged.
    func check() async {
        guard !busy else { return }
        await look()
        // Only once `look` has finished: `prepare` does nothing while another step is busy.
        if automatic, !explicitReturn, available != nil, readyVersion == nil { await prepare() }
    }

    private func look() async {
        guard let find, !busy else { return }
        busy = true
        status = "Checking for updates…"
        defer { busy = false }
        do {
            let channel = self.channel
            guard let release = try await find(channel) else {
                available = nil
                status = "No signed update has been published for the \(Self.label(channel)) channel on GitHub yet."
                return
            }
            guard let current = currentVersion, release.version > current else {
                available = nil
                status = installedChannel == "development" && channel == "release"
                    ? "No newer Release is available. Use Return to Release to choose an equal or older Release."
                    : "Saker is up to date on \(Self.label(channel))."
                return
            }
            if available?.tag != release.tag { readyVersion = nil }
            explicitReturn = false
            available = release
            status = "Saker \(release.version) (\(Self.label(release.channel))) is available."
        } catch {
            status = "Could not check GitHub for updates. Try again later."
            browserLog.error("Update check: \(error.localizedDescription, privacy: .public)")
        }
    }

    private func helper() -> UpdaterService? {
        if connection == nil {
            let connection = NSXPCConnection(serviceName: Updater.serviceName)
            connection.remoteObjectInterface = NSXPCInterface(with: UpdaterService.self)
            connection.invalidationHandler = { Task { @MainActor in SakerUpdates.shared.connection = nil } }
            connection.interruptionHandler = { Task { @MainActor in SakerUpdates.shared.readyVersion = nil } }
            connection.resume()
            self.connection = connection
        }
        return connection?.remoteObjectProxyWithErrorHandler { error in
            browserLog.error("Updater helper: \(error.localizedDescription, privacy: .public)")
        } as? UpdaterService
    }

    /// Has the helper download, check and stage the available update.
    func prepare() async {
        guard let release = available, !busy else { return }
        busy = true
        status = "Downloading and checking Saker \(release.version)…"
        defer { busy = false }
        let explicit = explicitReturn
        let result = if let stage { await stage(release, explicit) } else { await stageWithHelper(release, explicitReturn: explicit) }
        if let version = result.0 {
            readyVersion = version
            status = automatic && !explicit
                ? "Saker \(version) is ready. It installs when you quit Saker."
                : "Saker \(version) is ready. Restart Saker to install it."
        } else {
            status = "The update could not be prepared: \(result.1 ?? "unknown error")"
        }
    }

    private func stageWithHelper(_ release: UpdateProtocol.Release, explicitReturn: Bool) async -> (String?, String?) {
        guard let helper = helper() else { return (nil, "The updater is unavailable.") }
        return await withCheckedContinuation { continuation in
            helper.prepare(envelope: release.envelope, channel: release.channel, tag: release.tag, explicitReturn: explicitReturn) { version, error in
                continuation.resume(returning: (version, error))
            }
        }
    }

    /// Hands over to the helper, which installs once Saker has quit.
    private func handOver(relaunch: Bool) async -> Bool {
        guard readyVersion != nil, let helper = helper() else { return false }
        let error: String? = await withCheckedContinuation { continuation in
            helper.install(relaunch: relaunch) { continuation.resume(returning: $0) }
        }
        if let error { status = "The update could not start: \(error)" }
        return error == nil
    }

    func restartToUpdate() async {
        if await handOver(relaunch: true) { NSApp.terminate(nil) }
    }

    /// Called as Saker quits normally: an automatically prepared update installs then.
    func installOnQuitIfReady() {
        guard automatic, !explicitReturn, readyVersion != nil, let helper = helper() else { return }
        let done = DispatchSemaphore(value: 0)
        helper.install(relaunch: false) { _ in done.signal() }
        _ = done.wait(timeout: .now() + 5)
    }

    /// Development builds only: installs the latest signed Release even when it is not newer, after the user agrees.
    func returnToRelease() async {
        guard let find, installedChannel == "development", !busy else { return }
        busy = true
        status = "Finding the latest signed Release…"
        let target: UpdateProtocol.Release?
        do { target = try await find("release") } catch {
            busy = false
            status = "Could not find a signed Release. Try again later."
            return
        }
        busy = false
        guard let target else { status = "No signed update has been published for the Release channel on GitHub yet."; return }
        if let current = currentVersion, target.version > current {
            status = "A newer Release is available. Choose Release and check for updates."
            return
        }
        let alert = NSAlert()
        alert.messageText = "Return to Saker \(target.version) Release?"
        alert.informativeText = "Saker replaces this Development build with the latest signed Release and restarts. Your profile stays as it is; Release builds use the same profile format as this build."
        alert.addButton(withTitle: "Return to Release")
        alert.addButton(withTitle: "Cancel")
        guard alert.runModal() == .alertFirstButtonReturn else { return }
        available = target
        explicitReturn = true
        readyVersion = nil
        await prepare()
        if readyVersion != nil { await restartToUpdate() }
    }
}

/// Settings › Updates.
struct SakerUpdatesView: View {
    @State private var updates = SakerUpdates.shared

    var body: some View {
        Section("Saker updates") {
            Picker("Update channel", selection: Binding(get: { updates.channel }, set: { updates.channel = $0 })) {
                Text("Release").tag("release")
                Text("Development").tag("development")
            }
            Toggle("Download and install updates automatically", isOn: Binding(get: { updates.automatic }, set: { on in
                updates.automatic = on
                // Fetch what the last check found now, not at the next hourly check.
                if on { Task { await updates.check() } }
            }))
            Text("Saker checks GitHub at launch and every hour. Automatic updates install when you quit Saker. Development builds may change your data.")
                .font(.caption).foregroundStyle(.secondary)
            Text(updates.status).font(.callout).accessibilityAddTraits(.updatesFrequently)
            if let notes = updates.available?.notes, !notes.isEmpty {
                Text(notes).font(.caption).foregroundStyle(.secondary).lineLimit(8)
            }
            HStack {
                Button("Check for Updates") { Task { await updates.check() } }
                if updates.available != nil, updates.readyVersion == nil {
                    Button("Download Update") { Task { await updates.prepare() } }
                }
                if updates.readyVersion != nil {
                    Button("Restart to Update") { Task { await updates.restartToUpdate() } }
                }
                if updates.installedChannel == "development" {
                    Button("Return to Release…") { Task { await updates.returnToRelease() } }
                }
            }
            .disabled(updates.busy)
            Text("Update source: github.com/\(UpdateProtocol.repository)").font(.caption).foregroundStyle(.secondary)
        }
    }

    /// Saker › Check for Updates…: checks now and offers the update.
    @MainActor static func checkFromMenu() async {
        let updates = SakerUpdates.shared
        await updates.check()
        let alert = NSAlert()
        alert.messageText = updates.available.map { "Saker \($0.version) is available" } ?? "Saker updates"
        alert.informativeText = updates.status
        if updates.available != nil {
            alert.addButton(withTitle: updates.readyVersion == nil ? "Download and Restart" : "Restart to Update")
            alert.addButton(withTitle: "Later")
            guard alert.runModal() == .alertFirstButtonReturn else { return }
            if updates.readyVersion == nil { await updates.prepare() }
            if updates.readyVersion != nil { await updates.restartToUpdate() } else {
                let failed = NSAlert()
                failed.messageText = "The update could not be installed"
                failed.informativeText = updates.status
                failed.runModal()
            }
        } else {
            alert.runModal()
        }
    }
}
