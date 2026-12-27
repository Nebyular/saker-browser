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
// - the installer runs only when this helper started it, never from a command line, and checks the app again once it is
//   in place;
// - it trusts only a manifest it verifies itself against that app's trust file, a disk image whose SHA-256 the manifest
//   signs, and an app inside it signed by the same Developer ID team as the installed app, notarised, with the same
//   identifier and the signed version.

let updaterLog = Logger(subsystem: "io.github.nebyular.saker.Updater", category: "updates")

enum Installed {
    /// The app this helper belongs to: …/Saker.app/Contents/XPCServices/SakerUpdater.xpc → …/Saker.app.
    /// From the code that is running, not the path it was started with, with every link resolved, and settled once:
    /// whoever starts this helper can't aim it at another copy.
    static let app: URL = {
        var code: SecCode?, still: SecStaticCode?, path: CFURL?
        if SecCodeCopySelf([], &code) == errSecSuccess, let code, SecCodeCopyStaticCode(code, [], &still) == errSecSuccess, let still {
            SecCodeCopyPath(still, [], &path)
        }
        let helper = (path as URL?) ?? Bundle.main.bundleURL
        let real = realpath(helper.path, nil).map { pointer in defer { free(pointer) }; return String(cString: pointer) } ?? helper.path
        return URL(fileURLWithPath: real).deletingLastPathComponent().deletingLastPathComponent().deletingLastPathComponent()
    }()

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

    /// The team that signed this running helper. The app around it must be that team's too (see `checkInstalled`).
    static func ownTeam() throws -> String {
        var code: SecCode?, still: SecStaticCode?, information: CFDictionary?
        guard SecCodeCopySelf([], &code) == errSecSuccess, let code, SecCodeCopyStaticCode(code, [], &still) == errSecSuccess, let still,
              SecCodeCopySigningInformation(still, SecCSFlags(rawValue: kSecCSSigningInformation), &information) == errSecSuccess,
              let team = (information as? [String: Any])?[kSecCodeInfoTeamIdentifier as String] as? String, !team.isEmpty else {
            throw UpdateProtocol.Failure("This copy of Saker is not signed for distribution, so it cannot install updates.")
        }
        return team
    }

    /// The installed app is intact and this helper's own team's, so its update keys, channel and version can be believed.
    static func checkInstalled(_ app: URL) throws -> String {
        let team = try ownTeam()
        var requirement: SecRequirement?
        let text = "anchor apple generic and identifier \"io.github.nebyular.saker\" and certificate leaf[subject.OU] = \"\(team)\""
        guard SecRequirementCreateWithString(text as CFString, [], &requirement) == errSecSuccess, let requirement else {
            throw UpdateProtocol.Failure("The update requirement could not be built.")
        }
        let status = SecStaticCodeCheckValidity(try staticCode(app), SecCSFlags(rawValue: kSecCSCheckAllArchitectures | kSecCSStrictValidate), requirement)
        try UpdateProtocol.need(status == errSecSuccess, "This copy of Saker has been changed, so it cannot install updates (\(status)).")
        try checkIsSaker(app)
        return team
    }

    /// Saker's helpers carry its identifier and version too, so the bundle must also be the app itself.
    static func checkIsSaker(_ app: URL) throws {
        let info = NSDictionary(contentsOf: app.appendingPathComponent("Contents/Info.plist"))
        try UpdateProtocol.need(info?["CFBundlePackageType"] as? String == "APPL" && info?["CFBundleExecutable"] as? String == "Saker"
                                && info?["CFBundleIdentifier"] as? String == "io.github.nebyular.saker", "The update is not the Saker app.")
        _ = try UpdateClient.trust(inApp: app)
    }

    /// Developer ID Application from `team`, Saker's identifier, intact including nested code, and notarised.
    static func check(_ app: URL, team: String) throws {
        let text = "anchor apple generic and identifier \"io.github.nebyular.saker\" and certificate leaf[subject.OU] = \"\(team)\""
            + " and certificate 1[field.1.2.840.113635.100.6.2.6] and certificate leaf[field.1.2.840.113635.100.6.1.13] and notarized"
        var requirement: SecRequirement?
        guard SecRequirementCreateWithString(text as CFString, [], &requirement) == errSecSuccess, let requirement else {
            throw UpdateProtocol.Failure("The update requirement could not be built.")
        }
        let flags = SecCSFlags(rawValue: kSecCSCheckAllArchitectures | kSecCSStrictValidate | kSecCSCheckNestedCode | kSecCSRestrictToAppLike)
        let status = SecStaticCodeCheckValidity(try staticCode(app), flags, requirement)
        try UpdateProtocol.need(status == errSecSuccess, "The update is not a notarised Saker signed by the same developer (\(status)).")
        try checkIsSaker(app)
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

    /// The signed manifest's bytes. A link, a pipe or anything else but a small ordinary file is refused, not waited for.
    static func readManifest(_ file: URL) throws -> Data {
        let descriptor = open(file.path, O_RDONLY | O_NOFOLLOW | O_NONBLOCK | O_CLOEXEC)
        try UpdateProtocol.need(descriptor >= 0, "The update's manifest cannot be read.")
        let handle = FileHandle(fileDescriptor: descriptor, closeOnDealloc: true)
        var info = stat()
        try UpdateProtocol.need(fstat(descriptor, &info) == 0 && info.st_mode & S_IFMT == S_IFREG && info.st_size <= 1 << 20,
                                "The update's manifest is not an ordinary file.")
        return try handle.readToEnd() ?? Data()
    }

    /// Whether the process that started this one is this same helper, signed by the installed app's team.
    static func startedByHelper() -> Bool {
        guard let identifier = Bundle.main.bundleIdentifier, let team = try? ownTeam() else { return false }
        let text = "anchor apple generic and identifier \"\(identifier)\" and certificate leaf[subject.OU] = \"\(team)\""
        var code: SecCode?
        var requirement: SecRequirement?
        guard SecCodeCopyGuestWithAttributes(nil, [kSecGuestAttributePid: getppid()] as CFDictionary, [], &code) == errSecSuccess, let code,
              SecRequirementCreateWithString(text as CFString, [], &requirement) == errSecSuccess, let requirement else { return false }
        return SecCodeCheckValidity(code, [], requirement) == errSecSuccess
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
        let team = try Installed.checkInstalled(target)
        let trust = try UpdateClient.trust(inApp: target)
        let release = try UpdateProtocol.verify(trust, envelope: envelope, channel: channel, tag: tag)
        let current = try Installed.version(of: target)
        try UpdateProtocol.isExplicitRevert(trust, target: release, current: current, requested: explicitReturn)
        let system = ProcessInfo.processInfo.operatingSystemVersion
        let minimum = release.minimumSystemVersion.split(separator: ".").compactMap { Int($0) } + [0, 0, 0]
        try UpdateProtocol.need((system.majorVersion, system.minorVersion, system.patchVersion) >= (minimum[0], minimum[1], minimum[2]),
                                "This update needs macOS \(release.minimumSystemVersion) or later.")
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
            posix_spawnattr_setflags(&attributes, Int16(POSIX_SPAWN_SETSID | POSIX_SPAWN_CLOEXEC_DEFAULT))
            // The installer checks who started it, then says so here; until then this helper must not end.
            let ready = Pipe()
            var files: posix_spawn_file_actions_t?
            posix_spawn_file_actions_init(&files)
            posix_spawn_file_actions_addopen(&files, 0, "/dev/null", O_RDONLY, 0)
            posix_spawn_file_actions_adddup2(&files, ready.fileHandleForWriting.fileDescriptor, 1)
            posix_spawn_file_actions_addopen(&files, 2, "/dev/null", O_WRONLY, 0)
            defer { posix_spawnattr_destroy(&attributes); posix_spawn_file_actions_destroy(&files) }
            let executable = Bundle.main.executablePath ?? CommandLine.arguments[0]
            let arguments = [executable, "--install", staged.app.path, String(clientPID), relaunch ? "relaunch" : "stay"]
            var argv = arguments.map { strdup($0) } + [nil]
            defer { argv.forEach { free($0) } }
            var child: pid_t = 0
            let status = posix_spawn(&child, executable, &files, &attributes, &argv, environ)
            try? ready.fileHandleForWriting.close()
            if status == 0 {
                var waiting = pollfd(fd: ready.fileHandleForReading.fileDescriptor, events: Int16(POLLIN), revents: 0)
                guard poll(&waiting, 1, 15_000) == 1, let answer = try? ready.fileHandleForReading.read(upToCount: 1), answer.count == 1 else {
                    reply("The installer could not start.")
                    return
                }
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
    guard Installed.startedByHelper() else { updaterLog.error("Refused an install that Saker didn't ask for"); return 2 }
    // Tell the helper that started this one that it may end; nothing more is written there.
    try? FileHandle.standardOutput.write(contentsOf: Data([1]))
    let null = open("/dev/null", O_WRONLY)
    if null >= 0 { dup2(null, 1); close(null) }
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
    // The folder both apps are in, held open: the swap happens there even if something else takes its path.
    let folder = open(target.deletingLastPathComponent().path, O_RDONLY | O_DIRECTORY | O_NOFOLLOW | O_CLOEXEC)
    guard folder >= 0 else { return 1 }
    defer { close(folder) }
    /// Swaps the two apps in one step, so there is always a Saker.app in place.
    func swap() throws {
        var held = stat(), named = stat()
        try UpdateProtocol.need(fstat(folder, &held) == 0 && lstat(target.deletingLastPathComponent().path, &named) == 0
                                && held.st_dev == named.st_dev && held.st_ino == named.st_ino, "Saker's folder was moved.")
        try UpdateProtocol.need(renameatx_np(folder, staged.lastPathComponent, folder, target.lastPathComponent, UInt32(RENAME_SWAP)) == 0,
                                "The update could not be put in place (\(errno)).")
    }
    // The staged copy goes whatever happens: installed, or refused. After the swap, that is the old app.
    defer { Installed.removeStaged(staged) }
    do {
        try UpdateProtocol.need(!Installed.isSymbolicLink(staged) && !Installed.isSymbolicLink(target)
                                && !Installed.isSymbolicLink(Installed.manifest(for: staged)), "The update is a link.")
        let team = try Installed.checkInstalled(target)
        try Installed.check(staged, team: team)
        // Never an older or equal Saker, except a Development→Release return under a manifest this Saker trusts.
        let envelope = try Installed.readManifest(Installed.manifest(for: staged))
        let trust = try UpdateClient.trust(inApp: target), current = try Installed.version(of: target)
        try UpdateProtocol.checkInstall(trust, envelope: envelope, staged: try Installed.version(of: staged), current: current)
        try swap()
        do {
            // What is in place now must be what was checked: the staged copy could have been changed in between.
            try UpdateProtocol.need(!Installed.isSymbolicLink(target), "The update is a link.")
            try Installed.check(target, team: team)
            try UpdateProtocol.checkInstall(trust, envelope: envelope, staged: try Installed.version(of: target), current: current)
        } catch {
            try swap()
            throw error
        }
        updaterLog.notice("Installed \(((try? Installed.version(of: target))?.description ?? "?"), privacy: .public)")
        if arguments[4] == "relaunch" { _ = try? run("/usr/bin/open", [target.path]) }
        return 0
    } catch {
        updaterLog.error("Install failed: \(error.localizedDescription, privacy: .public)")
        // Only a Saker that is intact: swapping back may have failed too.
        if arguments[4] == "relaunch", (try? Installed.checkInstalled(target)) != nil { _ = try? run("/usr/bin/open", [target.path]) }
        return 1
    }
}

final class UpdaterDelegate: NSObject, NSXPCListenerDelegate {
    /// Saker itself: the same team. A build without a team goes by the identifier, which anyone can claim, so only a
    /// Debug build may; otherwise nil, and nobody can connect.
    static let clientRequirement: String? = {
        // Saker's native messaging helper has the same identifier, but is not an app.
        let app = " and info [CFBundlePackageType] = \"APPL\""
        if let team = try? Installed.team(of: Installed.app) {
            return "anchor apple generic and certificate leaf[subject.OU] = \"\(team)\" and identifier \"io.github.nebyular.saker\"" + app
        }
        #if DEBUG
        return "identifier \"io.github.nebyular.saker\"" + app
        #else
        return nil
        #endif
    }()

    func listener(_ listener: NSXPCListener, shouldAcceptNewConnection connection: NSXPCConnection) -> Bool {
        guard let requirement = Self.clientRequirement else { return false }
        connection.setCodeSigningRequirement(requirement)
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
