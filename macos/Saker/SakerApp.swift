import SwiftUI

@main
enum Main {
    /// The profile first: if another Saker has it, the message about that must not run inside SwiftUI's own start, where
    /// something as small as the Dock asking for a menu would start it a second time and crash.
    @MainActor static func main() {
        _ = ProfileStore.shared
        SakerApp.main()
    }
}

struct SakerApp: App {
    @NSApplicationDelegateAdaptor(AppDelegate.self) private var appDelegate

    var body: some Scene {
        // The value is the index of a saved window to restore; a new window has none.
        WindowGroup(id: "browser", for: Int.self) { $restoreIndex in
            BrowserWindowView(restoreIndex: restoreIndex)
        }
        .defaultSize(width: 1200, height: 800)
        .windowToolbarStyle(.unified(showsTitle: false))
        // Saker restores its own session; macOS window restoration would bring windows back twice.
        .restorationBehavior(.disabled)
        .commands { BrowserCommands() }

        WindowGroup("Private Window", id: "private") {
            BrowserWindowView(restoreIndex: nil, isPrivate: true)
        }
        .defaultSize(width: 1200, height: 800)
        .windowToolbarStyle(.unified(showsTitle: false))
        .restorationBehavior(.disabled)

        Window("History", id: "history") {
            HistoryView()
        }
        .defaultSize(width: 640, height: 520)
        .restorationBehavior(.disabled)

        Window("Favourites", id: "bookmarks") {
            BookmarksView()
        }
        .defaultSize(width: 640, height: 520)
        .restorationBehavior(.disabled)
        Window("Profiles", id: "profiles") {
            ProfilesView()
        }
        .windowResizability(.contentSize)
        .restorationBehavior(.disabled)
        Window("Reading List", id: "reading-list") {
            ReadingListView()
        }
        .defaultSize(width: 680, height: 520)
        .restorationBehavior(.disabled)

        Window("Downloads", id: "downloads") {
            DownloadsWindowView()
        }
        .defaultSize(width: 640, height: 520)
        .restorationBehavior(.disabled)

        Window("Clear Browsing Data", id: "clear-data") {
            ClearBrowsingDataView()
        }
        .windowResizability(.contentSize)
        .restorationBehavior(.disabled)

        Window("Send Feedback", id: "feedback") {
            FeedbackView()
        }
        .windowResizability(.contentSize)
        .restorationBehavior(.disabled)

        Settings {
            SettingsView()
        }
    }
}
