import CryptoKit
import Darwin
import Foundation
import Security
import os

// Saker's updater helper, outside the App Sandbox (approved by the user on 2026-12-03) so it can replace
// /Applications/Saker.app. To keep that small:
// - only Saker itself can connect (checked by code signature);
// - it replaces only the app bundle it lives in, never a path it is given;
// - it installs only a newer version (or an explicit Development→Release return), checked again by the installer
//   against the signed manifest, and removes staged copies that aren't installed;
// - it trusts only a manifest it verifies itself against that app's trust file, a disk image whose SHA-256 the manifest
//   signs, and an app inside it signed by the same Developer ID team as the installed app, notarised, with the same
//   identifier and the signed version.

let updaterLog = Logger(subsystem: "io.github.nebyular.saker.Updater", category: "updates")

enum Installed {
    /// The app this helper belongs to: …/Saker.app/Contents/XPCServices/SakerUpdater.xpc → …/Saker.app.
    static var app: URL {
        Bundle.main.bundleURL.deletingLastPathComponent().deletingLastPathComponent().deletingLastPathComponent().standardizedFileURL
    }

    static func version(of app: URL) throws -> UpdateProtocol.Version {
        guard let info = NSDictionary(contentsOf: app.appendingPathComponent("Contents/Info.plist")),
              let text = info["CFBundleShortVersionString"] as? String else { throw UpdateProtocol.Failure("The app's version is missing.") }
        return try UpdateProtocol.Version(parsing: text)
    }

    static func staticCode(_ url: URL) throws -> SecStaticCode {
        var code: SecStaticCode?
        guard SecStaticCodeCreateWithPath(url as CFURL, [], &code) == errSecSuccess, let code else { throw UpdateProtocol.Failure("The app's signature cannot be read.") }
        return code
    }

    /// The Developer ID team that signed the installed app; updates come only from it.
    static func team(of app: URL) throws -> String {
        var information: CFDictionary?
        guard SecCodeCopySigningInformation(try staticCode(app), SecCSFlags(rawValue: kSecCSSigningInformation), &information) == errSecSuccess,
              let team = (information as? [String: Any])?[kSecCodeInfoTeamIdentifier as String] as? String, !team.isEmpty else {
            throw UpdateProtocol.Failure("This copy of Saker is not signed for distribution, so it cannot install updates.")
        }
        return team
    }

    /// Developer ID Application from `team`, Saker's identifier, intact including nested code, and notarised.
    static func check(_ app: URL, team: String) throws {
        let text = "anchor apple generic and identifier \"io.github.nebyular.saker\" and certificate leaf[subject.OU] = \"\(team)\""
            + " and certificate 1[field.1.2.840.113635.100.6.2.6] and certificate leaf[field.1.2.840.113635.100.6.1.13] and notarized"
        var requirement: SecRequirement?
        guard SecRequirementCreateWithString(text as CFString, [], &requirement) == errSecSuccess, let requirement else {
            throw UpdateProtocol.Failure("The update requirement could not be built.")
        }
        let flags = SecCSFlags(rawValue: kSecCSCheckAllArchitectures | kSecCSStrictValidate | kSecCSCheckNestedCode)
        let status = SecStaticCodeCheckValidity(try staticCode(app), flags, requirement)
        try UpdateProtocol.need(status == errSecSuccess, "The update is not a notarised Saker signed by the same developer (\(status)).")
    }

    /// The signed manifest kept beside a staged copy: `.Saker-update-<id>.app` → `.Saker-update-<id>.json`.
    static func manifest(for staged: URL) -> URL {
        staged.deletingPathExtension().appendingPathExtension("json")
    }

    static func removeStaged(_ staged: URL) {
        try? FileManager.default.removeItem(at: staged)
        try? FileManager.default.removeItem(at: manifest(for: staged))
    }

    /// Removes staged copies, their manifests and backups that earlier updates left beside `app`.
    static func removeLeftovers(beside app: URL) {
        let folder = app.deletingLastPathComponent()
        let names = (try? FileManager.default.contentsOfDirectory(atPath: folder.path)) ?? []
        for name in names where name.hasPrefix(".Saker-update-") || name.hasPrefix(".Saker-previous-") {
            try? FileManager.default.removeItem(at: folder.appendingPathComponent(name))
        }
    }

    static func isSymbolicLink(_ url: URL) -> Bool {
        (try? FileManager.default.attributesOfItem(atPath: url.path)[.type] as? FileAttributeType) == .typeSymbolicLink
    }
}

/// Runs a system tool and returns its standard output.
@discardableResult
func run(_ tool: String, _ arguments: [String]) throws -> Data {
    let process = Process()
    process.executableURL = URL(fileURLWithPath: tool)
    process.arguments = arguments
    let output = Pipe()
    process.standardOutput = output
    process.standardError = FileHandle.nullDevice
    try process.run()
    let data = output.fileHandleForReading.readDataToEndOfFile()
    process.waitUntilExit()
    try UpdateProtocol.need(process.terminationStatus == 0, "\((tool as NSString).lastPathComponent) failed (\(process.terminationStatus)).")
    return data
}

final class UpdaterConnection: NSObject, UpdaterService, @unchecked Sendable {
    private let queue = DispatchQueue(label: "io.github.nebyular.saker.Updater")
    private var staged: (app: URL, version: UpdateProtocol.Version)?
    private let clientPID: pid_t

    init(clientPID: pid_t) {
        self.clientPID = clientPID
    }

    func prepare(envelope: Data, channel: String, tag: String, explicitReturn: Bool, reply: @escaping @Sendable (String?, String?) -> Void) {
        let semaphore = DispatchSemaphore(value: 0)
        queue.async { [self] in
            Task {
                do {
                    let version = try await stage(envelope: envelope, channel: channel, tag: tag, explicitReturn: explicitReturn)
                    reply(version.description, nil)
                } catch {
                    updaterLog.error("Prepare failed: \(error.localizedDescription, privacy: .public)")
                    reply(nil, error.localizedDescription)
                }
                semaphore.signal()
            }
            semaphore.wait()
        }
    }

    func stage(envelope: Data, channel: String, tag: String, explicitReturn: Bool, localImage: URL? = nil) async throws -> UpdateProtocol.Version {
        let target = Installed.app
        let trust = try UpdateClient.trust(inApp: target)
        let release = try UpdateProtocol.verify(trust, envelope: envelope, channel: channel, tag: tag)
        let current = try Installed.version(of: target)
        try UpdateProtocol.isExplicitRevert(trust, target: release, current: current, requested: explicitReturn)
        let system = ProcessInfo.processInfo.operatingSystemVersion
        let minimum = release.minimumSystemVersion.split(separator: ".").compactMap { Int($0) } + [0, 0, 0]
        try UpdateProtocol.need((system.majorVersion, system.minorVersion, system.patchVersion) >= (minimum[0], minimum[1], minimum[2]),
                                "This update needs macOS \(release.minimumSystemVersion) or later.")
        let team = try Installed.team(of: target)
        if let staged, staged.version == release.version, FileManager.default.fileExists(atPath: staged.app.path) { return staged.version }

        let work = FileManager.default.temporaryDirectory.appendingPathComponent("saker-update-\(UUID().uuidString)", isDirectory: true)
        try FileManager.default.createDirectory(at: work, withIntermediateDirectories: false, attributes: [.posixPermissions: 0o700])
        defer { try? FileManager.default.removeItem(at: work) }
        let image = work.appendingPathComponent(release.diskImage.assetName)
        if let localImage {
            // Debug builds' test mode only (see the end of this file): a local copy, checked like a download.
            try FileManager.default.copyItem(at: localImage, to: image)
            let data = try Data(contentsOf: image)
            try UpdateProtocol.need(data.count == release.diskImage.bytes && UpdateProtocol.hex(SHA256.hash(data: data)) == release.diskImage.sha256,
                                    "Update digest or size differs.")
        } else {
            try await UpdateClient(trust: trust).download(release, to: image) { _ in }
        }
        updaterLog.notice("Downloaded and checked \(release.tag, privacy: .public)")

        let mount = work.appendingPathComponent("mount", isDirectory: true)
        try FileManager.default.createDirectory(at: mount, withIntermediateDirectories: false)
        try run("/usr/bin/hdiutil", ["attach", "-nobrowse", "-readonly", "-noautoopen", "-mountpoint", mount.path, image.path])
        defer { _ = try? run("/usr/bin/hdiutil", ["detach", "-force", mount.path]) }
        let source = mount.appendingPathComponent("Saker.app", isDirectory: true)
        try Installed.check(source, team: team)
        try UpdateProtocol.need(try Installed.version(of: source) == release.version, "The app in the update is not the signed version.")

        // Beside the installed app, so putting it in place is a rename on the same volume. Copies left by earlier
        // attempts go first.
        if let previous = staged?.app { Installed.removeStaged(previous) }
        staged = nil
        Installed.removeLeftovers(beside: target)
        let destination = target.deletingLastPathComponent().appendingPathComponent(".Saker-update-\(UUID().uuidString).app", isDirectory: true)
        do {
            try run("/usr/bin/ditto", [source.path, destination.path])
            try Installed.check(destination, team: team)
            // The installer checks the version again against this signed manifest.
            try release.envelope.write(to: Installed.manifest(for: destination), options: .withoutOverwriting)
        } catch {
            Installed.removeStaged(destination)
            throw error
        }
        staged = (destination, release.version)
        updaterLog.notice("Staged \(release.version.description, privacy: .public)")
        return release.version
    }

    var stagedApp: URL? { staged?.app }

    func install(relaunch: Bool, reply: @escaping @Sendable (String?) -> Void) {
        queue.async { [self] in
            guard let staged, FileManager.default.fileExists(atPath: staged.app.path) else { reply("No update is ready."); return }
            // A detached copy of this helper, in its own session so it outlives Saker and this service.
            var attributes: posix_spawnattr_t?
            posix_spawnattr_init(&attributes)
            posix_spawnattr_setflags(&attributes, Int16(POSIX_SPAWN_SETSID))
            defer { posix_spawnattr_destroy(&attributes) }
            let executable = Bundle.main.executablePath ?? CommandLine.arguments[0]
            let arguments = [executable, "--install", staged.app.path, String(clientPID), relaunch ? "relaunch" : "stay"]
            var argv = arguments.map { strdup($0) } + [nil]
            defer { argv.forEach { free($0) } }
            var child: pid_t = 0
            let status = posix_spawn(&child, executable, nil, &attributes, &argv, environ)
            if status == 0 {
                updaterLog.notice("Installer started for \(staged.version.description, privacy: .public)")
                self.staged = nil
                reply(nil)
            } else {
                reply("The installer could not start (\(status)).")
            }
        }
    }
}

/// `--install <staged app> <Saker's pid> relaunch|stay`: waits for Saker to quit, then swaps the apps.
func installStaged(_ arguments: [String]) -> Int32 {
    guard arguments.count == 5, let pid = pid_t(arguments[3]) else { return 2 }
    let staged = URL(fileURLWithPath: arguments[2]).standardizedFileURL
    let target = Installed.app
    // Only a staged copy this helper made, beside its own app.
    guard staged.deletingLastPathComponent() == target.deletingLastPathComponent(), staged.lastPathComponent.hasPrefix(".Saker-update-"),
          staged.pathExtension == "app" else { return 2 }
    let deadline = Date().addingTimeInterval(600)
    while kill(pid, 0) == 0 || errno == EPERM {
        if Date() > deadline { updaterLog.error("Saker did not quit; the update waits."); return 1 }
        usleep(200_000)
    }
    // The staged copy goes whatever happens: installed, or refused.
    defer { Installed.removeStaged(staged) }
    do {
        try UpdateProtocol.need(!Installed.isSymbolicLink(staged) && !Installed.isSymbolicLink(target)
                                && !Installed.isSymbolicLink(Installed.manifest(for: staged)), "The update is a link.")
        try Installed.check(staged, team: try Installed.team(of: target))
        // Never an older or equal Saker, except a Development→Release return under a manifest this Saker trusts.
        let envelope = try Data(contentsOf: Installed.manifest(for: staged))
        try UpdateProtocol.checkInstall(try UpdateClient.trust(inApp: target), envelope: envelope,
                                        staged: try Installed.version(of: staged), current: try Installed.version(of: target))
        let backup = target.deletingLastPathComponent().appendingPathComponent(".Saker-previous-\(UUID().uuidString).app", isDirectory: true)
        try FileManager.default.moveItem(at: target, to: backup)
        do {
            try FileManager.default.moveItem(at: staged, to: target)
        } catch {
            try? FileManager.default.moveItem(at: backup, to: target)
            throw error
        }
        try? FileManager.default.removeItem(at: backup)
        updaterLog.notice("Installed \(((try? Installed.version(of: target))?.description ?? "?"), privacy: .public)")
        if arguments[4] == "relaunch" { _ = try? run("/usr/bin/open", [target.path]) }
        return 0
    } catch {
        updaterLog.error("Install failed: \(error.localizedDescription, privacy: .public)")
        if arguments[4] == "relaunch" { _ = try? run("/usr/bin/open", [target.path]) }
        return 1
    }
}

final class UpdaterDelegate: NSObject, NSXPCListenerDelegate {
    /// Saker itself: the same team when signed for distribution, otherwise the same identifier (development builds).
    static let clientRequirement: String = {
        if let team = try? Installed.team(of: Installed.app) {
            return "anchor apple generic and certificate leaf[subject.OU] = \"\(team)\" and identifier \"io.github.nebyular.saker\""
        }
        return "identifier \"io.github.nebyular.saker\""
    }()

    func listener(_ listener: NSXPCListener, shouldAcceptNewConnection connection: NSXPCConnection) -> Bool {
        connection.setCodeSigningRequirement(Self.clientRequirement)
        connection.exportedInterface = NSXPCInterface(with: UpdaterService.self)
        connection.exportedObject = UpdaterConnection(clientPID: connection.processIdentifier)
        connection.resume()
        return true
    }
}

if CommandLine.arguments.count > 1, CommandLine.arguments[1] == "--install" {
    exit(installStaged(CommandLine.arguments))
}
#if DEBUG
// Test mode, compiled into Debug builds only: `--test-stage <envelope> <disk image> <channel> <tag>` runs the whole
// preparation with a local disk image instead of a GitHub download, then prints the staged app's path.
if CommandLine.arguments.count == 6, CommandLine.arguments[1] == "--test-stage" {
    let arguments = CommandLine.arguments
    let connection = UpdaterConnection(clientPID: getpid())
    let done = DispatchSemaphore(value: 0)
    nonisolated(unsafe) var code: Int32 = 1
    // Detached: top-level code runs on the main actor, which `done.wait()` blocks.
    Task.detached {
        do {
            let version = try await connection.stage(envelope: Data(contentsOf: URL(fileURLWithPath: arguments[2])), channel: arguments[4],
                                                     tag: arguments[5], explicitReturn: false, localImage: URL(fileURLWithPath: arguments[3]))
            print("staged \(version) at \(connection.stagedApp?.path ?? "?")")
            code = 0
        } catch {
            print("refused: \(error.localizedDescription)")
        }
        done.signal()
    }
    done.wait()
    exit(code)
}
#endif
let delegate = UpdaterDelegate()
let listener = NSXPCListener.service()
listener.delegate = delegate
listener.resume()
