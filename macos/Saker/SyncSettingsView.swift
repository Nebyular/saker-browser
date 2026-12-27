import SwiftUI

/// Settings › Sync: set up Saker Sync for the running profile, and manage it once it's on.
struct SyncSettingsPane: View {
    private var sync = SyncManager.shared

    var body: some View {
        Form {
            Section { ProfileHeader() }
            switch sync.status {
            case .off: SyncSetupSections()
            case .choosingSpace: SyncSpaceSections()
            case .confirmingFirstSync: SyncFirstSyncSections()
            case .idle, .syncing, .signedOut: SyncStatusSections()
            }
        }
        .formStyle(.grouped)
        .frame(height: 480)
    }
}

/// An error from the last action, if any.
private struct SyncErrorText: View {
    let text: String?

    var body: some View {
        if let text { Text(text).font(.caption).foregroundStyle(.red).textSelection(.enabled) }
    }
}

// MARK: Setting up

private struct SyncSetupSections: View {
    private var sync = SyncManager.shared
    @State private var address = ""
    /// The invite link last pasted. Its pin counts only for its own server.
    @State private var inviteLink: SyncInviteLink?
    @State private var checking = false
    /// The address being checked, and which check it is: one for an address changed since is ignored.
    @State private var checkedURL: URL?
    @State private var checkNumber = 0
    @State private var checkError: String?
    /// The certificate to confirm, when macOS doesn't trust it.
    @State private var certificate: SyncCertificate?
    @State private var server: SyncServerAddress?
    @State private var info: SyncAPI.Info?
    @State private var creating = true
    @State private var username = ""
    @State private var invite = ""
    @State private var passphrase = ""
    @State private var confirm = ""
    @State private var working = false

    var body: some View {
        Section {
            LabeledContent("Server address") {
                HStack {
                    TextField("Server address", text: $address, prompt: Text("https://nas.local:8443"))
                        .labelsHidden()
                        .onSubmit(check)
                        .onChange(of: address) {
                            server = nil; certificate = nil; info = nil; checkError = nil
                            if checking, (try? SyncServerAddress.parse(address)) != checkedURL { checkNumber += 1; checking = false }
                        }
                    Button("Check", action: check).disabled(address.trimmingCharacters(in: .whitespaces).isEmpty || checking)
                }
            }
            if checking { ProgressView().controlSize(.small) }
            SyncErrorText(text: checkError)
            if let certificate, server == nil {
                VStack(alignment: .leading, spacing: 6) {
                    Text("macOS doesn't trust this server's certificate. It may be the server's own self-signed one. Check that this fingerprint matches the one on the server's admin page or invite before trusting it:")
                        .font(.callout)
                    Text(certificate.grouped).font(.system(.body, design: .monospaced)).textSelection(.enabled)
                    CertificateSubjectText(certificate: certificate)
                    HStack {
                        Button("Trust This Certificate") { if let checkedURL { confirmCertificate(certificate, url: checkedURL) } }
                        Button("Cancel") { self.certificate = nil }
                    }
                }
            }
            if let server {
                LabeledContent("Server") {
                    VStack(alignment: .trailing) {
                        Text(server.url.absoluteString).textSelection(.enabled)
                        Text(server.pin == nil ? "Certificate trusted by macOS" : "Certificate pinned")
                        if let pin = server.pin {
                            Text(SyncCertificate(spkiSHA256: pin, subject: "", validUntil: nil).grouped)
                                .font(.caption.monospaced()).foregroundStyle(.secondary).textSelection(.enabled)
                        }
                    }
                }
            }
        } header: {
            Text("Saker Sync")
        } footer: {
            Text("Keeps this profile's favourites, Reading List, history, saved addresses, name and settings the same on your Macs and PCs, through a Saker Sync Server you run yourself. Pinned tabs and tab groups are the same on every device, and each device can list the tabs open on the others. Extensions from addons.mozilla.org are installed on your other devices too; their own settings aren't copied. Everything is encrypted on this Mac with your passphrase, so the server can't read it. It does see your username, your devices' names, and how much you sync and when. History and tabs from private windows never sync, but favourites and Reading List pages you save in one do.")
                .font(.caption).foregroundStyle(.secondary)
        }

        if let server {
            Section {
                Picker("Account", selection: $creating) {
                    Text("Create an account with an invite").tag(true)
                    Text("Sign in to my account").tag(false)
                }
                .pickerStyle(.radioGroup)
                .disabled(info?.registration == "closed")
                TextField("Username", text: $username)
                if creating {
                    TextField("Invite code", text: $invite, prompt: Text("From the server's admin page"))
                }
                SecureField("Passphrase", text: $passphrase)
                if creating {
                    SecureField("Confirm passphrase", text: $confirm)
                    PassphraseStrengthView(passphrase: $passphrase, confirm: $confirm, known: known)
                }
                HStack {
                    Button(creating ? "Create Account" : "Sign In") { submit(server) }
                        .keyboardShortcut(.defaultAction)
                        .disabled(!canSubmit || working)
                    if working { ProgressView().controlSize(.small) }
                }
                SyncErrorText(text: sync.lastError)
            } footer: {
                Text(creating
                     ? "Choose a passphrase of at least \(SyncCrypto.minimumPassphraseLength) characters that's hard to guess, and keep it in your password manager. If you lose it, nobody can recover it, not even the server's owner. The synced data can't be read without it, so you'd have to start again from a device that still has your data."
                     : "Use the passphrase you chose when you created the account. It never leaves this Mac. If you have accounts on two servers, give each its own passphrase: a dishonest server could otherwise use your sign-in on the other.")
                    .font(.caption).foregroundStyle(.secondary)
            }
        }
    }

    /// What someone guessing the passphrase already knows.
    private var known: [String] { PassphraseStrength.known(username: username, server: server?.url) }

    private var canSubmit: Bool {
        let name = username.trimmingCharacters(in: .whitespaces)
        guard name.range(of: #"^[A-Za-z0-9][A-Za-z0-9._@+-]{0,63}$"#, options: .regularExpression) != nil else { return false }
        if creating {
            return PassphraseStrength.cached(passphrase, known: known).acceptable && passphrase == confirm
                && (info?.registration != "invite" || !invite.trimmingCharacters(in: .whitespaces).isEmpty)
        }
        return !passphrase.isEmpty
    }

    private func check() {
        checkError = nil
        certificate = nil
        server = nil
        var text = address
        if let link = SyncInviteLink(text) {
            text = link.server.absoluteString
            address = text
            invite = link.invite
            inviteLink = link
            creating = true
        }
        let url: URL
        do { url = try SyncServerAddress.parse(text) } catch {
            checkError = error.localizedDescription
            return
        }
        checking = true
        checkedURL = url
        checkNumber += 1
        let number = checkNumber
        Task {
            defer { if number == checkNumber { checking = false } }
            do {
                let result = try await SyncClient.inspect(url)
                guard isCurrent(number, url) else { return }
                switch SyncServerAddress.check(url, presented: result.certificate, trusted: result.trusted, invite: inviteLink) {
                case .use(let address):
                    if let known = result.info { use(address, known) } else { confirmCertificate(result.certificate, url: url) }
                case .ask: certificate = result.certificate
                case .refuse:
                    checkError = "This isn't the server the invite is for: its certificate doesn't match the invite. Someone may be intercepting the connection. Ask whoever invited you for a new invite."
                }
            } catch {
                if isCurrent(number, url) { checkError = error.localizedDescription }
            }
        }
    }

    /// Whether an answer still belongs to the address in the field: a slow server mustn't be chosen after it changed.
    private func isCurrent(_ number: Int, _ url: URL) -> Bool {
        number == checkNumber && (try? SyncServerAddress.parse(address)) == url
    }

    private func use(_ address: SyncServerAddress, _ info: SyncAPI.Info) {
        server = address
        self.info = info
        certificate = nil
        if info.registration == "closed" { creating = false }
    }

    private func confirmCertificate(_ certificate: SyncCertificate, url: URL) {
        let pinned = SyncServerAddress(url: url, pin: certificate.spkiSHA256), number = checkNumber
        Task {
            do {
                let info = try await SyncClient(server: pinned).info()
                if isCurrent(number, url) { use(pinned, info) }
            } catch {
                if isCurrent(number, url) { checkError = error.localizedDescription }
            }
        }
    }

    private func submit(_ server: SyncServerAddress) {
        working = true
        let name = username.trimmingCharacters(in: .whitespaces)
        let secret = passphrase
        Task {
            if creating {
                await sync.createAccount(server: server, username: name, invite: invite.trimmingCharacters(in: .whitespaces), passphrase: secret)
            } else {
                await sync.signIn(server: server, username: name, passphrase: secret)
            }
            working = false
            if sync.status != .off { passphrase = ""; confirm = "" }
        }
    }
}

/// Whom a certificate says it is for: its maker's words, so in quotation marks.
private struct CertificateSubjectText: View {
    let certificate: SyncCertificate

    var body: some View {
        Text("The certificate says it's for “\(certificate.subject)”.").font(.caption).foregroundStyle(.secondary)
    }
}

/// How the estimate reads under a new passphrase field, and the Suggest a Passphrase button.
private struct PassphraseStrengthView: View {
    @Binding var passphrase: String
    @Binding var confirm: String
    let known: [String]
    @State private var suggested: String?

    var body: some View {
        VStack(alignment: .leading, spacing: 6) {
            if !passphrase.isEmpty {
                let strength = PassphraseStrength.cached(passphrase, known: known)
                Text(strength.label).font(.caption).foregroundStyle(strength.colour)
                    .fixedSize(horizontal: false, vertical: true)
            }
            Text("Anyone who gets a copy of the server's data can try passphrases on their own computers, so choose one that's hard to guess.")
                .font(.caption).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
            HStack {
                Button("Suggest a Passphrase") {
                    let suggestion = PassphraseStrength.suggestion()
                    suggested = suggestion
                    passphrase = suggestion
                    confirm = suggestion
                }
                if let suggested, suggested == passphrase {
                    Button("Copy") { Self.copy(suggested) }
                }
            }
            if let suggested, suggested == passphrase {
                Text(suggested).font(.body.monospaced()).textSelection(.enabled)
                Text("Save it in your password manager now. Saker doesn't keep it, and it can't be recovered.")
                    .font(.caption).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
            }
        }
        .task { PassphraseStrength.prepare() }
        .onChange(of: passphrase) { if passphrase.isEmpty { suggested = nil } }
    }

    /// Copies the passphrase marked as concealed, so clipboard managers that respect the mark don't keep it.
    private static func copy(_ text: String) {
        let concealed = NSPasteboard.PasteboardType("org.nspasteboard.ConcealedType")
        let board = NSPasteboard.general
        board.declareTypes([.string, concealed], owner: nil)
        board.setString(text, forType: .string)
        board.setString("", forType: concealed)
    }
}

extension PassphraseStrength {
    /// The words someone with the server's data tries first for this account: its username, the server's address, and
    /// this Mac's and profile's names.
    @MainActor static func known(username: String, server: URL?) -> [String] {
        [username.trimmingCharacters(in: .whitespaces), server?.host() ?? "", ActiveProfile.shared.name, SyncManager.serverDeviceName]
    }

    var label: String {
        if !longEnough { return "Too short: use at least \(SyncCrypto.minimumPassphraseLength) characters." }
        if !acceptable { return "Too easy to guess. " + (advice ?? "Add more words or characters.") }
        return strong ? "Strong." : "Good."
    }

    var colour: Color { !acceptable ? .red : (strong ? .green : .orange) }
}

// MARK: Choosing a space

private struct SyncSpaceSections: View {
    private var sync = SyncManager.shared
    @State private var spaces: [SyncSpaceSummary]?
    @State private var working = false

    var body: some View {
        Section {
            if let spaces {
                ForEach(spaces) { space in
                    HStack {
                        Text(space.name)
                        if space.linkedElsewhere { Text("Used by another profile").font(.caption).foregroundStyle(.secondary) }
                        Spacer()
                        Button("Use This Space") { link(space.id) }
                            .disabled(space.linkedElsewhere || working)
                            .accessibilityLabel("Use \(space.name)")
                    }
                }
                HStack {
                    Button("New Space for “\(ActiveProfile.shared.name)”") { link(nil) }.disabled(working)
                    if working { ProgressView().controlSize(.small) }
                }
            } else {
                ProgressView("Reading the account's spaces…").controlSize(.small)
            }
            SyncErrorText(text: sync.lastError)
            Button("Cancel Setup") { Task { await sync.turnOff() } }
        } header: {
            Text("Choose what this profile syncs with")
        } footer: {
            Text("A space is one synced profile, such as Personal or Work. Each profile on this Mac can use one space.")
                .font(.caption).foregroundStyle(.secondary)
        }
        .task { spaces = await sync.spaces() }
    }

    private func link(_ space: String?) {
        working = true
        Task {
            await sync.link(space: space)
            working = false
        }
    }
}

// MARK: First sync

private struct SyncFirstSyncSections: View {
    private var sync = SyncManager.shared

    var body: some View {
        Section {
            if sync.startedAgain {
                Text("Some of this profile's data was damaged or missing when Saker opened. Nothing was deleted from your other devices. Sync again to bring back what the server has.")
                    .fixedSize(horizontal: false, vertical: true)
            }
            if let plan = sync.firstSyncPlan {
                Text(Self.sentence(adds: plan.uploads, to: "the server")).fixedSize(horizontal: false, vertical: true)
                Text(Self.sentence(adds: plan.downloads, to: "this profile", from: true)).fixedSize(horizontal: false, vertical: true)
                if plan.removedVisits > 0 {
                    Text("Removes \(plan.removedVisits.formatted()) history visit\(plan.removedVisits == 1 ? "" : "s") from this profile: history in that time was deleted or cleared on another device.")
                        .fixedSize(horizontal: false, vertical: true)
                }
                if plan.prunedVisits > 0 {
                    Text("This space keeps history for \(plan.retentionDays ?? 0) days, so \(plan.prunedVisits.formatted()) older history visit\(plan.prunedVisits == 1 ? "" : "s") will be removed from this profile.")
                        .fixedSize(horizontal: false, vertical: true)
                }
                if plan.skipped > 0 {
                    Text("\(plan.skipped) item\(plan.skipped == 1 ? "" : "s") on the server couldn't be read and will be skipped.")
                        .font(.caption).foregroundStyle(.orange)
                }
                if let addOns = plan.addOns, !addOns.isEmpty {
                    Text("Installs from addons.mozilla.org, with the permissions you allowed on your other device: \(addOns.joined(separator: ", ")). Ones you add there later are installed automatically too.")
                        .fixedSize(horizontal: false, vertical: true)
                    InstallExtensionsToggle()
                }
                HStack {
                    Button("Sync") { Task { await sync.confirmFirstSync() } }.keyboardShortcut(.defaultAction)
                    Button("Cancel") { Task { await sync.turnOff() } }
                }
            } else if sync.lastError == nil {
                ProgressView("Comparing this profile with the server…").controlSize(.small)
                Button("Cancel") { Task { await sync.turnOff() } }
            } else {
                if sync.waitsForRotation { OnlyDeviceButton() }
                Button("Try Again") { Task { await sync.prepareFirstSync() } }
                Button("Cancel") { Task { await sync.turnOff() } }
            }
            SyncErrorText(text: sync.lastError)
        } header: {
            Text("First sync")
        } footer: {
            Text("A favourite or page saved on both is kept once. If they differ, or a setting does, the server's version is used. History from both is kept. Nothing is sent until you click Sync.")
                .font(.caption).foregroundStyle(.secondary)
        }
    }

    static func sentence(adds counts: [String: Int], to target: String, from: Bool = false) -> String {
        let parts = [(SyncEngine.favourites, "favourite", "favourites"), (SyncEngine.readingList, "Reading List item", "Reading List items"),
                     (SyncEngine.history, "history visit", "history visits"), (SyncEngine.addresses, "saved address", "saved addresses"),
                     (SyncEngine.sharedTabs, "pinned or grouped tab", "pinned or grouped tabs"),
                     (SyncEngine.extensions, "extension", "extensions"), (SyncEngine.settings, "setting", "settings")]
            .compactMap { key, one, many in counts[key].flatMap { $0 > 0 ? "\($0.formatted()) \($0 == 1 ? one : many)" : nil } }
        let list = parts.count > 1 ? parts.dropLast().joined(separator: ", ") + " and " + parts.last! : parts.first
        guard let list else { return from ? "Nothing new comes from the server." : "Nothing new goes to the server." }
        return from ? "Adds \(list) from the server to \(target)." : "Adds \(list) from this Mac to \(target)."
    }
}

// MARK: Signed in

private struct SyncStatusSections: View {
    private var sync = SyncManager.shared
    @State private var passphrase = ""
    @State private var working = false
    @State private var changingPassphrase = false
    @State private var confirmingTurnOff = false
    @State private var removing: SyncAPI.Device?
    /// The changed certificate the user is asked about: the one that is pinned, even if another arrives meanwhile.
    @State private var confirmingCertificate: SyncCertificate?

    var body: some View {
        if let link = sync.link {
            Section("Account") {
                LabeledContent("Server", value: link.server.url.host() ?? link.server.url.absoluteString)
                if link.server.pin != nil {
                    LabeledContent("Certificate", value: "Pinned (self-signed)")
                }
                LabeledContent("Account", value: link.username)
                LabeledContent("Space", value: ActiveProfile.shared.name)
                LabeledContent("This Mac", value: link.deviceName)
            }
        }
        if sync.needsUpgrade { SyncUpgradeSection() }
        Section {
            if sync.status == .signedOut, !sync.needsUpgrade {
                Text("This Mac was signed out, perhaps because the passphrase changed on another device or this Mac was removed. Sign in again to keep syncing.")
                    .fixedSize(horizontal: false, vertical: true)
                HStack {
                    SecureField("Passphrase", text: $passphrase)
                    Button("Sign In") { signInAgain() }
                    .disabled(passphrase.isEmpty || working)
                }
                if sync.askingPassphraseChanged {
                    Text("If you didn't change it, don't sign in: the server may be dishonest.")
                        .font(.callout).fixedSize(horizontal: false, vertical: true)
                    Button("I Changed the Passphrase: Sign In") { signInAgain(passphraseChanged: true) }
                        .disabled(passphrase.isEmpty || working)
                }
            } else if sync.status != .signedOut {
                LabeledContent("Last synced") {
                    if sync.status == .syncing {
                        HStack { ProgressView().controlSize(.small); Text("Syncing…") }
                    } else if let last = sync.lastSync {
                        Text(last, format: .relative(presentation: .named))
                    } else {
                        Text("Not yet")
                    }
                }
                LabeledContent("Changes from other devices", value: sync.eventsConnected ? "Arrive at once" : "Checked every 5 minutes")
                if sync.skipped > 0 {
                    Text("\(sync.skipped) item\(sync.skipped == 1 ? "" : "s") couldn't be read and \(sync.skipped == 1 ? "was" : "were") skipped.")
                        .font(.caption).foregroundStyle(.orange)
                }
                if sync.tooLarge > 0 {
                    Text("\(sync.tooLarge) item\(sync.tooLarge == 1 ? " is" : "s are") larger than the server accepts and \(sync.tooLarge == 1 ? "isn't" : "aren't") synced. Shorten \(sync.tooLarge == 1 ? "it" : "them") to sync.")
                        .font(.caption).foregroundStyle(.orange)
                }
                if sync.overLimit > 0 {
                    Text("\(sync.overLimit) item\(sync.overLimit == 1 ? "" : "s") from other devices \(sync.overLimit == 1 ? "isn't" : "aren't") shown here: this profile already has as many favourites, Reading List pages or addresses as sync can add. Nothing was deleted.")
                        .font(.caption).foregroundStyle(.orange)
                }
                Button("Sync Now") { sync.syncNow() }.disabled(sync.status == .syncing || sync.changedCertificate != nil || sync.lateRemoval != nil)
            }
            SyncErrorText(text: sync.lastError)
            if let removal = sync.lateRemoval {
                VStack(alignment: .leading, spacing: 6) {
                    Text("History was cleared on another device, or limited to fewer days, before this Mac started syncing. Saker has only just found out. Doing the same here would remove \(removal.visits.formatted()) history visit\(removal.visits == 1 ? "" : "s") from this Mac. Sync is paused until you choose.")
                        .font(.callout).fixedSize(horizontal: false, vertical: true)
                    HStack {
                        Button("Keep My History") { sync.answerLateRemoval(removal, keep: true) }.keyboardShortcut(.defaultAction)
                        Button("Remove", role: .destructive) { sync.answerLateRemoval(removal, keep: false) }
                    }
                }
            }
            if let certificate = sync.changedCertificate {
                VStack(alignment: .leading, spacing: 6) {
                    Text("The server now presents a different certificate. Saker won't connect until you confirm it. Check that its fingerprint matches the one on the server's admin page:")
                        .font(.callout).fixedSize(horizontal: false, vertical: true)
                    Text(certificate.grouped).font(.system(.body, design: .monospaced)).textSelection(.enabled)
                    CertificateSubjectText(certificate: certificate)
                    Button("Trust the New Certificate…") { confirmingCertificate = certificate }
                }
            }
        } header: {
            Text("Status")
        }
        if !sync.needsUpgrade {
            Section {
                InstallExtensionsToggle()
            } footer: {
                Text("Extensions you add on another device are installed here from addons.mozilla.org with the permissions you allowed there. If one asks for more, it waits in Settings › Extensions for you to review. Safari extensions, and extensions' own settings, don't sync.")
                    .font(.caption).foregroundStyle(.secondary)
            }
        }
        Section {
            ForEach(sync.devices) { device in
                HStack {
                    VStack(alignment: .leading) {
                        Text(device.name + (device.current ? " (this Mac)" : ""))
                        Text(Self.describe(device)).font(.caption).foregroundStyle(.secondary)
                    }
                    Spacer()
                    if !device.current {
                        Button("Remove…") { removing = device }.accessibilityLabel("Remove \(device.name)")
                    }
                }
            }
            Button("Refresh") { Task { await sync.refreshDevices() } }.disabled(sync.status == .signedOut)
        } header: {
            Text("Devices")
        } footer: {
            Text("Removing a device signs it out, and its open tabs disappear from your other devices. It keeps what it already synced.").font(.caption).foregroundStyle(.secondary)
        }
        Section {
            Button("Change Passphrase…") { changingPassphrase = true }.disabled(sync.status == .signedOut || sync.needsUpgrade)
            // Also while syncing, which it stops: a server could otherwise keep a sync going to keep it on.
            Button("Turn Off Sync for This Profile…", role: .destructive) { confirmingTurnOff = true }
        }
        // Not while a changed certificate waits to be compared: another connection could replace it under the user's eyes.
        .task { if sync.status != .signedOut, sync.changedCertificate == nil { await sync.refreshDevices() } }
        .sheet(isPresented: $changingPassphrase) { ChangePassphraseSheet() }
        .confirmationDialog("Trust the server's new certificate?", isPresented: Binding(get: { confirmingCertificate != nil }, set: { if !$0 { confirmingCertificate = nil } }),
                            presenting: confirmingCertificate) { certificate in
            Button("Trust This Certificate") { sync.trustChangedCertificate(certificate) }
        } message: { certificate in
            Text("Only if its fingerprint, \(certificate.grouped), matches the one on the server's admin page. A certificate you didn't expect can mean someone is intercepting the connection.")
        }
        .confirmationDialog("Turn off sync for this profile?", isPresented: $confirmingTurnOff) {
            Button("Turn Off Sync", role: .destructive) { Task { await sync.turnOff() } }
        } message: {
            Text("Favourites, the Reading List, history, saved addresses and settings stay on this Mac. Its open tabs disappear from your other devices. This Mac is signed out, and its sync keys are removed from the Keychain. Other devices and the server keep their copy.")
        }
        .confirmationDialog("Remove “\(removing?.name ?? "")”?", isPresented: Binding(get: { removing != nil }, set: { if !$0 { removing = nil } })) {
            Button("Remove and Change Passphrase…", role: .destructive) {
                // The sheet opens once the removal (and its key rotation) has finished, so the two never overlap.
                if let id = removing?.id { Task { await sync.removeDevice(id); changingPassphrase = true } }
                removing = nil
            }
            Button("Remove", role: .destructive) {
                if let id = removing?.id { Task { await sync.removeDevice(id) } }
                removing = nil
            }
        } message: {
            Text("It is signed out and must sign in again with the passphrase to sync. If it was lost or stolen, change the passphrase too, so it can't read anything synced from now on. It keeps what it already synced and, with a copy of the server's data, could still check whether a page it guesses is in your Reading List or an extension is in your list.")
        }
    }

    private func signInAgain(passphraseChanged: Bool = false) {
        working = true
        let secret = passphrase
        Task {
            await sync.signInAgain(passphrase: secret, passphraseChanged: passphraseChanged)
            working = false
            if sync.status != .signedOut { passphrase = "" }
        }
    }

    static func describe(_ device: SyncAPI.Device) -> String {
        let platform = device.platform == "macos" ? "Mac" : device.platform == "windows" ? "Windows" : device.platform
        guard let seen = try? Date(device.lastSeen, strategy: .iso8601) else { return platform }
        return "\(platform), last seen \(seen.formatted(.relative(presentation: .named)))"
    }
}

private struct InstallExtensionsToggle: View {
    var body: some View {
        @Bindable var sync = SyncManager.shared
        Toggle("Install extensions from my other devices", isOn: $sync.installsExtensions)
    }
}

/// The account is still on version 1 (Saker 0.1.2 and earlier).
private struct SyncUpgradeSection: View {
    private var sync = SyncManager.shared
    @State private var passphrase = ""
    @State private var working = false

    var body: some View {
        Section {
            Text("This account can also sync pinned tabs, tab groups and extensions, with stronger sign-in protection. Enter your passphrase to update it.")
                .fixedSize(horizontal: false, vertical: true)
            Text("Back up your sync server first. Your other devices will be signed out: update Saker on them, then sign in again.")
                .fixedSize(horizontal: false, vertical: true)
            HStack {
                SecureField("Passphrase", text: $passphrase)
                Button("Update Account") {
                    working = true
                    let secret = passphrase
                    Task {
                        await sync.upgradeAccount(passphrase: secret)
                        working = false
                        if !sync.needsUpgrade { passphrase = "" }
                    }
                }
                .disabled(passphrase.isEmpty || working)
                if working { ProgressView().controlSize(.small) }
            }
        } header: {
            Text("Update your account")
        }
    }
}

/// For a key change started on a device that no longer exists.
private struct OnlyDeviceButton: View {
    private var sync = SyncManager.shared
    @State private var confirming = false

    var body: some View {
        Button("That Device Is Gone…") { confirming = true }
            .confirmationDialog("Finish without the other device?", isPresented: $confirming) {
                Button("Finish on This Mac") { Task { await sync.finishAsOnlyDevice() } }
            } message: {
                Text("Do this only if no other device still syncs with this account. This Mac then accepts everything on the server as it is, including anything a device you removed may have changed.")
            }
    }
}

private struct ChangePassphraseSheet: View {
    @Environment(\.dismiss) private var dismiss
    private var sync = SyncManager.shared
    @State private var current = ""
    @State private var new = ""
    @State private var confirm = ""
    @State private var working = false

    private var known: [String] { PassphraseStrength.known(username: sync.link?.username ?? "", server: sync.link?.server.url) }

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            Text("Change Passphrase").font(.headline)
            Form {
                SecureField("Current passphrase", text: $current)
                SecureField("New passphrase", text: $new)
                SecureField("Confirm new passphrase", text: $confirm)
            }
            PassphraseStrengthView(passphrase: $new, confirm: $confirm, known: known)
            Text("Other devices are signed out and sign in again with the new passphrase. A lost passphrase can't be recovered.")
                .font(.caption).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
            SyncErrorText(text: sync.lastError)
            HStack {
                if working { ProgressView().controlSize(.small) }
                Spacer()
                Button("Cancel") { dismiss() }.keyboardShortcut(.cancelAction)
                Button("Change") {
                    working = true
                    Task {
                        let done = await sync.changePassphrase(current: current, new: new)
                        working = false
                        if done { dismiss() }
                    }
                }
                .keyboardShortcut(.defaultAction)
                .disabled(current.isEmpty || !PassphraseStrength.cached(new, known: known).acceptable || new != confirm || working)
            }
        }
        .padding(20)
        .frame(width: 420)
    }
}
