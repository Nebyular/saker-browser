import SwiftUI

/// Saker › Profiles…: list, rename, create and switch profiles, with Windows' wording.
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
                        Text(entry.id == profiles.id ? "Current profile" : entry.id == ProfileCatalog.defaultID ? "First profile" : "Separate profile")
                            .font(.caption).foregroundStyle(.secondary)
                    }
                }
                .padding(.vertical, 2)
                .tag(entry.id)
            }
            .frame(height: 170)
            .accessibilityLabel("Profiles")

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

    private func act(_ change: () throws -> Void) {
        do { try change() } catch { status = error.localizedDescription }
    }
}
