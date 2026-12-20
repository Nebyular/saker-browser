import AppKit
import SwiftUI

extension ProfileCatalog.ProfileColour {
    /// The system's own accent colour (graphite is the system grey).
    var nsColor: NSColor {
        switch self {
        case .blue: .systemBlue
        case .purple: .systemPurple
        case .pink: .systemPink
        case .red: .systemRed
        case .orange: .systemOrange
        case .yellow: .systemYellow
        case .green: .systemGreen
        case .graphite: .systemGray
        }
    }

    var color: Color { Color(nsColor: nsColor) }

    /// A coloured dot for menus, which otherwise draw images in one colour.
    var swatch: NSImage {
        let image = NSImage(size: NSSize(width: 12, height: 12), flipped: false) { rect in
            nsColor.setFill()
            NSBezierPath(ovalIn: rect.insetBy(dx: 1, dy: 1)).fill()
            return true
        }
        image.isTemplate = false
        return image
    }
}

/// The profile button at the start of the tab strip: the profile's colour, a menu of profiles to switch to, the
/// profile's colour, and the Profiles window.
struct ProfileButton: View {
    @Environment(\.openWindow) private var openWindow
    private let profiles = ActiveProfile.shared

    var body: some View {
        Menu {
            Picker("Profiles", selection: Binding(get: { profiles.id }, set: confirmSwitch)) {
                ForEach(profiles.catalog.entries) { entry in
                    Label { Text(entry.name) } icon: { Image(nsImage: profiles.catalog.colour(of: entry.id).swatch) }
                        .tag(entry.id)
                }
            }
            .pickerStyle(.inline)
            Divider()
            Menu("Colour for \(profiles.name)") {
                Picker("Colour", selection: Binding(get: { profiles.colour }, set: { try? profiles.setColour(profiles.id, to: $0) })) {
                    ForEach(ProfileCatalog.ProfileColour.allCases, id: \.self) { colour in
                        Label { Text(colour.title) } icon: { Image(nsImage: colour.swatch) }.tag(colour)
                    }
                }
                .pickerStyle(.inline)
            }
            Button("Manage Profiles…") { openWindow(id: "profiles") }
        } label: {
            Image(systemName: "person.crop.circle.fill")
                .symbolRenderingMode(.palette)
                .foregroundStyle(.white, profiles.colour.color)
                .font(.system(size: 17))
        }
        .menuStyle(.button)
        .buttonStyle(.borderless)
        .menuIndicator(.hidden)
        .fixedSize()
        .padding(.leading, 8)
        .help("Profile: \(profiles.name)")
        .accessibilityLabel("Profile: \(profiles.name), \(profiles.colour.title)")
    }

    /// Switching restarts Saker, so it asks first.
    private func confirmSwitch(_ id: String) {
        guard id != profiles.id, let entry = profiles.catalog.entries.first(where: { $0.id == id }) else { return }
        let alert = NSAlert()
        alert.messageText = "Switch to \(entry.name)?"
        alert.informativeText = "Saker saves \(profiles.name) and restarts in \(entry.name)."
        alert.addButton(withTitle: "Switch")
        alert.addButton(withTitle: "Cancel")
        guard alert.runModal() == .alertFirstButtonReturn else { return }
        do { try profiles.switchTo(id) } catch {
            let failure = NSAlert(error: error)
            failure.runModal()
        }
    }
}
