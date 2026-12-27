import SwiftUI

/// What the toolbar's sync button shows, from the sync manager's state.
enum SyncIndicator: Equatable {
    case off, needsSetup, syncing, synced, failed

    init(status: SyncManager.Status, hasError: Bool, needsAttention: Bool, hasSynced: Bool) {
        switch status {
        case .off: self = .off
        case .signedOut: self = .failed
        case .choosingSpace, .confirmingFirstSync: self = hasError ? .failed : .needsSetup
        case .syncing: self = .syncing
        case .idle: self = hasError || needsAttention ? .failed : hasSynced ? .synced : .needsSetup
        }
    }

    var symbol: String {
        switch self {
        case .off: "arrow.triangle.2.circlepath"
        case .needsSetup: "ellipsis.circle"
        case .syncing: "arrow.triangle.2.circlepath"
        case .synced: "checkmark.circle"
        case .failed: "exclamationmark.triangle"
        }
    }

    var title: String {
        switch self {
        case .off: "Saker Sync is off"
        case .needsSetup: "Finish setting up Saker Sync"
        case .syncing: "Syncing…"
        case .synced: "Synced"
        case .failed: "Sync needs attention"
        }
    }

    var tint: Color {
        switch self {
        case .off, .needsSetup: .secondary
        case .syncing: .accentColor
        case .synced: .green
        case .failed: .orange
        }
    }

    @MainActor static var current: SyncIndicator {
        let sync = SyncManager.shared
        return SyncIndicator(status: sync.status, hasError: sync.lastError != nil,
                             needsAttention: sync.changedCertificate != nil || sync.lateRemoval != nil || sync.tooLarge > 0, hasSynced: sync.lastSync != nil)
    }
}

/// The sync button beside the extensions: its symbol follows the state, and its panel says what's wrong, syncs now, or
/// leads to setting sync up.
struct SyncButton: View {
    @State private var showing = false

    var body: some View {
        let indicator = SyncIndicator.current
        Button { showing.toggle() } label: {
            Image(systemName: indicator.symbol)
                .foregroundStyle(indicator.tint)
                .symbolEffect(.rotate, options: .repeat(.continuous), isActive: indicator == .syncing)
                .contentTransition(.symbolEffect(.replace))
                .frame(width: 28, height: 28)
        }
        .buttonStyle(.borderless)
        .help(indicator == .off ? "Set up Saker Sync" : "Saker Sync: \(indicator.title)")
        .accessibilityLabel("Saker Sync: \(indicator.title)")
        .popover(isPresented: $showing, arrowEdge: .bottom) { SyncPanel { showing = false } }
    }
}

private struct SyncPanel: View {
    let close: () -> Void
    private let sync = SyncManager.shared
    @Environment(\.openSettings) private var openSettings

    var body: some View {
        let indicator = SyncIndicator.current
        VStack(alignment: .leading, spacing: 10) {
            Label { Text(indicator.title).font(.headline) } icon: {
                Image(systemName: indicator.symbol).foregroundStyle(indicator.tint)
            }
            ForEach(messages, id: \.self) { message in
                Text(message).font(.callout).foregroundStyle(.secondary)
                    .fixedSize(horizontal: false, vertical: true).textSelection(.enabled)
            }
            if let last = sync.lastSync, sync.status != .off {
                TimelineView(.periodic(from: .now, by: 30)) { _ in
                    Text("Last synced \(last.formatted(.relative(presentation: .named)))").font(.caption).foregroundStyle(.secondary)
                }
            }
            if let link = sync.link {
                Text("\(link.username) on \(link.server.url.host() ?? "")").font(.caption).foregroundStyle(.secondary).lineLimit(1)
            }
            Divider()
            HStack {
                if sync.status == .idle || sync.status == .syncing, sync.changedCertificate == nil, sync.lateRemoval == nil {
                    Button("Sync Now") { sync.syncNow() }.disabled(sync.status == .syncing)
                }
                Spacer()
                Button(settingsTitle) {
                    close()
                    SettingsView.show(.sync, using: openSettings)
                }
                .keyboardShortcut(.defaultAction)
            }
        }
        .padding(14)
        .frame(width: 320)
    }

    private var settingsTitle: String {
        switch sync.status {
        case .off: "Set Up Sync…"
        case .choosingSpace, .confirmingFirstSync: "Continue Setup…"
        case .signedOut: "Sign In…"
        case .idle, .syncing: "Sync Settings…"
        }
    }

    private var messages: [String] {
        var result: [String] = []
        switch sync.status {
        case .off:
            result.append("Keep favourites, Reading List, history, open tabs and settings the same on your devices, through a Saker Sync Server you run yourself.")
        case .choosingSpace, .confirmingFirstSync:
            result.append("You're signed in. Finish the last steps in Settings to start syncing.")
        case .signedOut:
            result.append("This Mac was signed out. Sign in again with your passphrase to keep syncing.")
        case .idle, .syncing:
            break
        }
        if sync.changedCertificate != nil {
            result.append("The server's certificate has changed. Nothing is sent until you check it in Settings.")
        } else if sync.lateRemoval != nil {
            result.append("Another device's history was cleared before this Mac started syncing. Choose in Settings whether to remove it here too.")
        } else if let error = sync.lastError {
            result.append(error)
        }
        if sync.tooLarge > 0 {
            result.append("\(sync.tooLarge) item\(sync.tooLarge == 1 ? " is" : "s are") too large for the server and stay\(sync.tooLarge == 1 ? "s" : "") on this Mac.")
        }
        return result
    }
}
