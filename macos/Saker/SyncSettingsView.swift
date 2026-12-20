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
    @State private var invitePin: String?
    @State private var checking = false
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
                        .onChange(of: address) { server = nil; certificate = nil; info = nil; checkError = nil }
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
                    Text("Certificate for \(certificate.subject)").font(.caption).foregroundStyle(.secondary)
                    HStack {
                        Button("Trust This Certificate") { confirmCertificate(certificate) }
                        Button("Cancel") { self.certificate = nil }
                    }
                }
            }
            if let server {
                LabeledContent("Server") {
                    VStack(alignment: .trailing) {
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
            Text("Keeps this profile's favourites, Reading List, history, saved addresses, name and settings the same on your Macs and PCs, through a Saker Sync Server you run yourself. Your other devices also see the tabs open here, and suggest the extensions you use, which they install only if you choose. Everything is encrypted on this Mac with your passphrase; the server can't read it. Private windows' history and tabs never sync; favourites and Reading List pages you save from one do.")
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
                    PassphraseStrengthView(passphrase: $passphrase, confirm: $confirm)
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
                     ? "Choose a passphrase of at least \(SyncCrypto.minimumPassphraseLength) characters that's hard to guess, and keep it in your password manager. If it's lost, nobody can recover it, not even the server's owner: the synced data can't be read, and you start again from a device that still has it."
                     : "Use the passphrase you chose when you created the account. It never leaves this Mac.")
                    .font(.caption).foregroundStyle(.secondary)
            }
        }
    }

    private var canSubmit: Bool {
        let name = username.trimmingCharacters(in: .whitespaces)
        guard name.range(of: #"^[A-Za-z0-9][A-Za-z0-9._@+-]{0,63}$"#, options: .regularExpression) != nil else { return false }
        if creating {
            return PassphraseStrength.cached(passphrase).acceptable && passphrase == confirm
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
            invitePin = link.pin
            creating = true
        }
        let url: URL
        do { url = try SyncServerAddress.parse(text) } catch {
            checkError = error.localizedDescription
            return
        }
        checking = true
        Task {
            defer { checking = false }
            do {
                let result = try await SyncClient.inspect(url)
                if result.trusted {
                    server = SyncServerAddress(url: url, pin: nil)
                    info = result.info
                } else if let invitePin, invitePin == result.certificate.spkiSHA256 {
                    // The invite carried the pin: nothing to ask.
                    confirmCertificate(result.certificate, url: url)
                } else {
                    certificate = result.certificate
                }
            } catch {
                checkError = error.localizedDescription
            }
        }
    }

    private func confirmCertificate(_ certificate: SyncCertificate, url: URL? = nil) {
        guard let url = url ?? (try? SyncServerAddress.parse(address)) else { return }
        let pinned = SyncServerAddress(url: url, pin: certificate.spkiSHA256)
        Task {
            do {
                info = try await SyncClient(server: pinned).info()
                server = pinned
                self.certificate = nil
                if info?.registration == "closed" { creating = false }
            } catch {
                checkError = error.localizedDescription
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

/// How the estimate reads under a new passphrase field, and the Suggest a Passphrase button.
private struct PassphraseStrengthView: View {
    @Binding var passphrase: String
    @Binding var confirm: String
    @State private var suggested: String?

    var body: some View {
        VStack(alignment: .leading, spacing: 6) {
            if !passphrase.isEmpty {
                let strength = PassphraseStrength.cached(passphrase)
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
                HStack {
                    Button("Sync") { Task { await sync.confirmFirstSync() } }.keyboardShortcut(.defaultAction)
                    Button("Cancel") { Task { await sync.turnOff() } }
                }
            } else if sync.lastError == nil {
                ProgressView("Comparing this profile with the server…").controlSize(.small)
            } else {
                Button("Try Again") { Task { await sync.prepareFirstSync() } }
                Button("Cancel") { Task { await sync.turnOff() } }
            }
            SyncErrorText(text: sync.lastError)
        } header: {
            Text("First sync")
        } footer: {
            Text("The same favourite or page saved on both is kept once. Where both have a setting or page, the server's wins. History from both is kept. Extensions are only suggested, never installed. Nothing is sent until you click Sync.")
                .font(.caption).foregroundStyle(.secondary)
        }
    }

    static func sentence(adds counts: [String: Int], to target: String, from: Bool = false) -> String {
        let parts = [(SyncEngine.favourites, "favourite", "favourites"), (SyncEngine.readingList, "Reading List item", "Reading List items"),
                     (SyncEngine.history, "history visit", "history visits"), (SyncEngine.addresses, "saved address", "saved addresses"),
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
    @State private var confirmingCertificate = false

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
        Section {
            if sync.status == .signedOut {
                Text("This Mac was signed out, perhaps because the passphrase changed on another device or this Mac was removed. Sign in again to keep syncing.")
                    .fixedSize(horizontal: false, vertical: true)
                HStack {
                    SecureField("Passphrase", text: $passphrase)
                    Button("Sign In") {
                        working = true
                        let secret = passphrase
                        Task {
                            await sync.signInAgain(passphrase: secret)
                            working = false
                            if sync.status != .signedOut { passphrase = "" }
                        }
                    }
                    .disabled(passphrase.isEmpty || working)
                }
            } else {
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
                Button("Sync Now") { sync.syncNow() }.disabled(sync.status == .syncing || sync.changedCertificate != nil)
            }
            SyncErrorText(text: sync.lastError)
            if let certificate = sync.changedCertificate {
                VStack(alignment: .leading, spacing: 6) {
                    Text("The server now presents a different certificate. Saker won't connect until you confirm it. Check that its fingerprint matches the one on the server's admin page:")
                        .font(.callout).fixedSize(horizontal: false, vertical: true)
                    Text(certificate.grouped).font(.system(.body, design: .monospaced)).textSelection(.enabled)
                    Text("Certificate for \(certificate.subject)").font(.caption).foregroundStyle(.secondary)
                    Button("Trust the New Certificate…") { confirmingCertificate = true }
                }
            }
        } header: {
            Text("Status")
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
            Button("Change Passphrase…") { changingPassphrase = true }.disabled(sync.status == .signedOut)
            Button("Turn Off Sync for This Profile…", role: .destructive) { confirmingTurnOff = true }
                .disabled(sync.status == .syncing)
        }
        .task { if sync.status != .signedOut { await sync.refreshDevices() } }
        .sheet(isPresented: $changingPassphrase) { ChangePassphraseSheet() }
        .confirmationDialog("Trust the server's new certificate?", isPresented: $confirmingCertificate) {
            Button("Trust This Certificate") { sync.trustChangedCertificate() }
        } message: {
            Text("Only if its fingerprint, \(sync.changedCertificate?.grouped ?? ""), matches the one on the server's admin page. A certificate you didn't expect can mean someone is intercepting the connection.")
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
            Text("It is signed out and must sign in again with the passphrase to sync. If it was lost or stolen, change the passphrase too, so it can't read anything synced from now on. It keeps what it already synced.")
        }
    }

    static func describe(_ device: SyncAPI.Device) -> String {
        let platform = device.platform == "macos" ? "Mac" : device.platform == "windows" ? "Windows" : device.platform
        guard let seen = try? Date(device.lastSeen, strategy: .iso8601) else { return platform }
        return "\(platform), last seen \(seen.formatted(.relative(presentation: .named)))"
    }
}

private struct ChangePassphraseSheet: View {
    @Environment(\.dismiss) private var dismiss
    private var sync = SyncManager.shared
    @State private var current = ""
    @State private var new = ""
    @State private var confirm = ""
    @State private var working = false

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            Text("Change Passphrase").font(.headline)
            Form {
                SecureField("Current passphrase", text: $current)
                SecureField("New passphrase", text: $new)
                SecureField("Confirm new passphrase", text: $confirm)
            }
            PassphraseStrengthView(passphrase: $new, confirm: $confirm)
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
                .disabled(current.isEmpty || !PassphraseStrength.cached(new).acceptable || new != confirm || working)
            }
        }
        .padding(20)
        .frame(width: 420)
    }
}
