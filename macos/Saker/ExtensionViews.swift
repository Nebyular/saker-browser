import AppKit
import SwiftUI
import WebKit

/// Toolbar buttons for turned-on extensions: icon and badge; clicking runs the action or opens its popup.
struct ExtensionToolbar: View {
    let model: BrowserWindowModel
    private let manager = ExtensionManager.shared

    var body: some View {
        HStack(spacing: 2) {
            // In a private window, only extensions the user allowed there.
            ForEach(manager.contexts.filter { !model.isPrivate || $0.hasAccessToPrivateData }, id: \.uniqueIdentifier) { context in
                ExtensionButton(context: context, tab: model.selectedTab, revision: manager.actionRevision)
            }
        }
    }
}

private struct ExtensionButton: View {
    let context: WKWebExtensionContext
    let tab: BrowserTab?
    /// Changes whenever WebKit updates an action (icon, badge, label), so the button redraws.
    let revision: Int

    var body: some View {
        let action = context.action(for: tab)
        let name = action?.label.isEmpty == false ? action!.label : (context.webExtension.displayName ?? "Extension")
        let icon = action?.icon(for: CGSize(width: 16, height: 16)) ?? context.webExtension.icon(for: CGSize(width: 16, height: 16))
        Button {
            ExtensionManager.shared.performAction(context)
        } label: {
            ZStack(alignment: .bottomTrailing) {
                if let icon {
                    Image(nsImage: icon).resizable().frame(width: 16, height: 16)
                } else {
                    Image(systemName: "puzzlepiece.extension")
                }
                if let badge = action?.badgeText, !badge.isEmpty {
                    Text(badge)
                        .font(.system(size: 8, weight: .bold))
                        .padding(.horizontal, 2)
                        .background(.red, in: Capsule())
                        .foregroundStyle(.white)
                        .offset(x: 6, y: 5)
                }
            }
            .frame(width: 22, height: 22)
        }
        .buttonStyle(.borderless)
        .disabled(action?.isEnabled == false)
        .help(name)
        .accessibilityLabel(name + ((action?.badgeText ?? "").isEmpty ? "" : ", " + (action?.badgeText ?? "")))
        .background(PopupAnchor(context: context))
    }
}

/// An invisible view under each extension button, so its popup can point at the button.
private struct PopupAnchor: NSViewRepresentable {
    let context: WKWebExtensionContext

    func makeNSView(context: Context) -> AnchorView {
        let view = AnchorView()
        view.extensionContext = self.context
        return view
    }

    func updateNSView(_ view: AnchorView, context: Context) {
        view.extensionContext = self.context
        view.register()
    }

    final class AnchorView: NSView {
        weak var extensionContext: WKWebExtensionContext?
        override func viewDidMoveToWindow() {
            super.viewDidMoveToWindow()
            register()
        }
        func register() {
            guard let extensionContext, let window else { return }
            ExtensionManager.shared.registerAnchor(self, for: extensionContext, window: window)
        }
    }
}

/// Settings › Extensions: Safari web extensions found in apps on this Mac, and extensions added from Firefox packages.
struct ExtensionsSettings: View {
    private let manager = ExtensionManager.shared
    @State private var busy: String?

    var body: some View {
        Form {
            Section {
                if manager.available.filter({ !$0.fromFile }).isEmpty {
                    Text("No Safari web extensions were found in Applications. Install one from the App Store and it appears here.")
                        .foregroundStyle(.secondary)
                }
                ForEach(manager.available.filter { !$0.fromFile }) { item in
                    ExtensionRow(item: item, busy: $busy)
                }
                Button("Find in the App Store") { NSWorkspace.shared.open(SetupCatalog.storeGallery) }
                    .help("Opens the App Store's Safari extensions page")
            } header: {
                Text("Safari web extensions on this Mac")
            } footer: {
                VStack(alignment: .leading, spacing: 4) {
                    if let error = manager.lastError { Text(error).foregroundStyle(.red) }
                    Text("Safari web extensions run in Saker through the system WebKit, but cannot reach their own app (only Safari can load it).")
                        .foregroundStyle(.secondary)
                }
                .font(.caption)
            }
            Section {
                ForEach(manager.available.filter(\.fromFile)) { item in
                    ExtensionRow(item: item, busy: $busy)
                }
                if !manager.hasOnePassword {
                    Button("Get 1Password…") {
                        busy = "listing"
                        Task { await manager.installFromListing(.onePassword); busy = nil }
                    }
                    .disabled(busy != nil)
                    .help("Downloads 1Password’s Firefox extension from addons.mozilla.org; it can unlock with the 1Password app")
                }
                if manager.available.contains(where: \.fromFile) {
                    HStack {
                        Button("Check for Updates") {
                            busy = "updates"
                            Task { await manager.checkForUpdates(interactive: true); busy = nil }
                        }
                        .disabled(busy != nil)
                        if let message = manager.updateMessage {
                            Text(message).font(.caption).foregroundStyle(.secondary)
                        }
                    }
                }
                HStack {
                    Button("Find on Firefox Add-ons") {
                        BrowserWindowModel.handleOpen([SetupCatalog.firefoxAddOns])
                    }
                    .help("Opens addons.mozilla.org in a tab; on an extension’s page, choose Add to Saker")
                    Button("Add from File…") {
                        busy = "file"
                        Task { await manager.installFromFile(); busy = nil }
                    }
                    .disabled(busy != nil)
                }
            } header: {
                Text("Firefox extensions")
            } footer: {
                Text("From addons.mozilla.org or a package file (.xpi). On an extension’s page on addons.mozilla.org, Saker offers Add to Saker: it downloads the package from Mozilla, checks it, and shows you its permissions before installing. These can talk to their desktop app, for example 1Password’s with the 1Password app. Ones listed on addons.mozilla.org update automatically; an update that asks for new access is shown to you first.")
                    .font(.caption).foregroundStyle(.secondary)
            }
        }
        .formStyle(.grouped)
        .frame(minHeight: 300)
        .onAppear { manager.refreshAvailable() }
    }
}

struct ExtensionRow: View {
    let item: AvailableExtension
    @Binding var busy: String?
    private let manager = ExtensionManager.shared

    private func confirmRemove() {
        let alert = NSAlert()
        alert.messageText = "Remove “\(item.displayName)”?"
        alert.informativeText = "Its files and the data it stored in Saker are deleted."
        alert.addButton(withTitle: "Remove")
        alert.addButton(withTitle: "Cancel")
        if alert.runModal() == .alertFirstButtonReturn { manager.remove(item) }
    }

    var body: some View {
        let context = manager.context(for: item)
        let record = manager.record(for: item)
        VStack(alignment: .leading, spacing: 6) {
            Toggle(isOn: Binding(get: { context != nil }, set: { on in
                if on {
                    busy = item.id
                    Task { await manager.turnOn(item); busy = nil }
                } else {
                    manager.turnOff(item)
                }
            })) {
                VStack(alignment: .leading) {
                    Text(item.displayName)
                    Text("From \(item.appName)").font(.caption).foregroundStyle(.secondary)
                }
            }
            .disabled(busy == item.id)
            if let context {
                Toggle("Allow in private windows", isOn: Binding(get: { record?.privateWindows == true },
                                                                  set: { manager.setPrivateWindows($0, for: item) }))
                    .font(.callout)
                    .accessibilityLabel("Allow \(item.displayName) in private windows")
                Text("Website access: " + (ExtensionManager.describe(Set(context.currentPermissionMatchPatterns)).isEmpty
                                           ? "none" : ExtensionManager.describe(Set(context.currentPermissionMatchPatterns))))
                    .font(.caption).foregroundStyle(.secondary)
                if context.optionsPageURL != nil {
                    Button("Options…") {
                        Task { try? await manager.webExtensionController(manager.controller, openOptionsPageFor: context) }
                    }
                    .accessibilityLabel("\(item.displayName) options")
                }
            }
            if item.fromFile {
                Button("Remove…", role: .destructive) { confirmRemove() }
                    .accessibilityLabel("Remove \(item.displayName)")
            }
        }
    }
}
