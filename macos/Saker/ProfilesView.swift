import SwiftUI

/// Saker › Profiles…: list, rename, create, switch and remove profiles, with Windows' wording.
struct ProfilesView: View {
    @State private var selection: String?
    @State private var currentName = ""
    @State private var newName = ""
    @State private var status = ""
    @Environment(\.dismiss) private var dismiss
    private let profiles = ActiveProfile.shared

    var body: some View {
        VStack(alignment: .leading, spacing: 14) {
            Text("Keep separate spaces for work, personal browsing or a fresh start. Each profile has its own browsing data, settings and extensions.")
                .fixedSize(horizontal: false, vertical: true)
            List(profiles.catalog.entries, selection: $selection) { entry in
                HStack(spacing: 8) {
                    Image(systemName: "person.crop.circle.fill")
                        .symbolRenderingMode(.palette)
                        .foregroundStyle(.white, profiles.catalog.colour(of: entry.id).color)
                        .font(.title2)
                        .accessibilityHidden(true)
                    VStack(alignment: .leading, spacing: 2) {
                        Text(entry.name)
                        Text(caption(entry))
                            .font(.caption).foregroundStyle(.secondary)
                    }
                }
                .padding(.vertical, 2)
                .tag(entry.id)
            }
            .frame(height: 170)
            .accessibilityLabel("Profiles")

            HStack {
                Button("Make Default") {
                    act {
                        guard let selected else { return }
                        try profiles.makeDefault(selected.id)
                        status = "\(selected.name) is now the default profile."
                    }
                }
                .disabled(selected == nil || selectedIsDefault)
                Button("Remove Profile…", role: .destructive) { act { try confirmRemoval() } }
                    .disabled(selected == nil || selectedIsDefault || profiles.isSwitching)
                if selectedIsDefault {
                    Text(profiles.catalog.entries.count == 1 ? "To remove this profile, create another and make it the default."
                                                             : "To remove this profile, make another the default first.")
                        .font(.caption).foregroundStyle(.secondary)
                        .fixedSize(horizontal: false, vertical: true)
                }
            }

            Grid(alignment: .leadingFirstTextBaseline, horizontalSpacing: 8, verticalSpacing: 10) {
                GridRow {
                    Text("Current profile name:").gridColumnAlignment(.trailing)
                    TextField("Current profile name", text: $currentName).labelsHidden()
                        .accessibilityLabel("Current profile name")
                    Button("Save Name") { act { try profiles.rename(profiles.id, to: currentName); status = "Profile name saved." } }
                        .disabled(currentName.trimmingCharacters(in: .whitespaces).isEmpty || currentName == profiles.name)
                }
                GridRow {
                    Text("Colour:")
                    let target = selection ?? profiles.id
                    Picker("Colour", selection: Binding(get: { profiles.catalog.colour(of: target) },
                                                        set: { colour in act { try profiles.setColour(target, to: colour) } })) {
                        ForEach(ProfileCatalog.ProfileColour.allCases, id: \.self) { colour in
                            Label { Text(colour.title) } icon: { Image(nsImage: colour.swatch) }.tag(colour)
                        }
                    }
                    .labelsHidden()
                    .accessibilityLabel("Colour for \(profiles.catalog.entries.first { $0.id == target }?.name ?? "profile")")
                    Text("for \(profiles.catalog.entries.first { $0.id == target }?.name ?? "")").foregroundStyle(.secondary)
                }
                GridRow {
                    Text("Create a profile:")
                    TextField("Create a profile", text: $newName, prompt: Text("New profile name")).labelsHidden()
                        .accessibilityLabel("New profile name")
                    Button("Create Profile") {
                        act {
                            let created = try profiles.create(named: newName)
                            newName = ""
                            selection = created.id
                            status = "Profile created. Choose Switch to Selected to open it."
                        }
                    }
                    .disabled(newName.trimmingCharacters(in: .whitespaces).isEmpty)
                }
            }

            if !status.isEmpty {
                Text(status).font(.callout).accessibilityAddTraits(.updatesFrequently)
            }
            Text("Switching saves this profile and restarts Saker in the other one. Your current profile is kept.")
                .font(.caption).foregroundStyle(.secondary)
            HStack {
                Spacer()
                Button("Close") { dismiss() }
                    .keyboardShortcut(.cancelAction)
                Button("Switch to Selected") { act { if let selection { try profiles.switchTo(selection) } } }
                    .keyboardShortcut(.defaultAction)
                    .disabled(selection == nil || selection == profiles.id || profiles.isSwitching)
            }
        }
        .padding(20)
        .frame(width: 480)
        .onAppear {
            profiles.reload()
            currentName = profiles.name
            selection = profiles.id
        }
    }

    private var selected: ProfileCatalog.Entry? { profiles.catalog.entries.first { $0.id == selection } }
    private var selectedIsDefault: Bool { selected.map { $0.id == profiles.catalog.defaultEntry.id } ?? false }

    private func caption(_ entry: ProfileCatalog.Entry) -> String {
        let isDefault = entry.id == profiles.catalog.defaultEntry.id
        if entry.id == profiles.id { return isDefault ? "Current profile, default" : "Current profile" }
        return isDefault ? "Default profile" : "Separate profile"
    }

    /// Nothing removed comes back, so it asks first, and Return doesn't choose Remove.
    private func confirmRemoval() throws {
        guard let selected else { return }
        let alert = NSAlert()
        alert.alertStyle = .warning
        alert.messageText = "Remove the profile “\(selected.name)”?"
        alert.informativeText = "This deletes its history, favourites, Reading List, saved addresses, settings, extensions, and website data and sign-ins from this Mac. You can't undo this.\n\nFiles you downloaded stay. If it used Saker Sync, your server and other devices keep what was synced."
            + (selected.id == profiles.id ? "\n\nSaker restarts in \(profiles.catalog.defaultEntry.name)." : "")
        alert.addButton(withTitle: "Cancel")
        alert.addButton(withTitle: "Remove").hasDestructiveAction = true
        guard alert.runModal() == .alertSecondButtonReturn else { return }
        try profiles.remove(selected.id)
        guard selected.id != profiles.id else { return }
        selection = profiles.id
        status = "\(selected.name) was removed."
    }

    private func act(_ change: () throws -> Void) {
        do { try change() } catch { status = error.localizedDescription }
    }
}
