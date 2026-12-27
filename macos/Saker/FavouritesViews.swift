import SwiftUI
import UniformTypeIdentifiers

/// Favourites (Saker's bookmarks) grouped as menus show them: those outside a folder first, then one submenu per
/// folder, in the user's order.
@MainActor
enum FavouriteGroups {
    /// At most 1000 outside folders, and 2000 in 200 folders: the bar and the menus build every one, and more would
    /// freeze them. Manage Favourites shows all.
    static func loose() -> [BookmarkRecord] { Array(ProfileStore.shared.bookmarks.lazy.filter { $0.folder.isEmpty }.prefix(1000)) }

    static func folders() -> [(name: String, items: [BookmarkRecord])] {
        var order: [String] = []
        var items: [String: [BookmarkRecord]] = [:]
        for record in ProfileStore.shared.bookmarks where !record.folder.isEmpty {
            if items[record.folder] == nil { order.append(record.folder) }
            items[record.folder, default: []].append(record)
        }
        var room = 2000
        return order.prefix(200).map { name in
            let shown = Array((items[name] ?? []).prefix(room))
            room -= shown.count
            return (name, shown)
        }
    }
}

/// The favourites as menu items: for the Favourites menu, the toolbar menu and folders on the bar.
struct FavouritesMenuItems: View {
    let open: (URL) -> Void

    var body: some View {
        ForEach(FavouriteGroups.folders(), id: \.name) { folder in
            Menu(folder.name) {
                ForEach(folder.items) { item in button(item) }
            }
        }
        ForEach(FavouriteGroups.loose()) { item in button(item) }
    }

    private func button(_ item: BookmarkRecord) -> some View {
        Button { if let url = URL(string: item.url) { open(url) } } label: {
            FavouriteMenuLabel(item: item)
        }
        .help(item.url)
    }
}

/// A favourite in a menu: its site's icon and title.
struct FavouriteMenuLabel: View {
    let item: BookmarkRecord

    var body: some View {
        Label {
            Text(String(item.title.prefix(80)))
        } icon: {
            if let icon = SiteIcons.shared.image(for: URL(string: item.url)) { Image(nsImage: icon) } else { Image(systemName: "globe") }
        }
    }
}

/// The star at the end of the address bar: adds the page to Favourites, with the editor in a popover beside it.
struct FavouriteStar: View {
    let model: BrowserWindowModel

    var body: some View {
        let saved = ProfileStore.shared.bookmark(for: model.selectedTab?.url) != nil
        Button(saved ? "Remove from Favourites" : "Add to Favourites", systemImage: saved ? "star.fill" : "star") {
            // The star toggles: a filled star removes the page. ⌘D and the Favourites menu still edit it.
            if let address = model.selectedTab?.url?.absoluteString, ProfileStore.shared.bookmark(for: model.selectedTab?.url) != nil {
                model.bookmarkDraft = nil
                // Every copy of the page (it may be in more than one folder), so the star empties.
                ProfileStore.shared.removeBookmarks(Set(ProfileStore.shared.bookmarks.filter { $0.url == address }.map(\.id)))
            } else {
                model.bookmarkCurrentPage()
            }
        }
        .labelStyle(.iconOnly)
        .buttonStyle(.borderless)
        .foregroundStyle(saved ? Color.accentColor : Color.secondary)
        .help(saved ? "Remove from Favourites (⌘D to edit)" : "Add to Favourites (⌘D)")
        .disabled(!model.canBookmark)
        .popover(item: Binding(get: { model.bookmarkDraft }, set: { model.bookmarkDraft = $0 }), arrowEdge: .bottom) { draft in
            BookmarkEditor(draft: draft) { model.bookmarkDraft = nil }
        }
    }
}

/// The toolbar's Favourites menu: add this page, the favourites with folders as submenus, the bar, and the manager.
struct FavouritesMenuButton: View {
    let model: BrowserWindowModel

    var body: some View {
        Menu {
            FavouritesMenuContent(model: model)
        } label: {
            Label("Favourites", systemImage: "star")
                .frame(width: 28, height: 28)
        }
        .menuIndicator(.hidden)
        .padding(.horizontal, 4)
        .help("Favourites")
    }
}

/// What the Favourites button and the browser menu's Favourites submenu list.
struct FavouritesMenuContent: View {
    let model: BrowserWindowModel
    @Environment(\.openWindow) private var openWindow

    var body: some View {
        Group {
            Button(ProfileStore.shared.bookmark(for: model.selectedTab?.url) == nil ? "Add This Page" : "Edit This Favourite…") {
                model.bookmarkCurrentPage()
            }
            .disabled(!model.canBookmark)
            Divider()
            if ProfileStore.shared.bookmarks.isEmpty {
                Text("No favourites yet")
            } else {
                FavouritesMenuItems { model.selectedTab?.loadForUser($0) }
            }
            Divider()
            Button(ProfileStore.shared.settings.showFavouritesBar ? "Hide Favourites Bar" : "Show Favourites Bar") {
                ProfileStore.shared.settings.showFavouritesBar.toggle()
            }
            Button("Manage Favourites…") { openWindow(id: "bookmarks") }
        }
    }
}

/// The favourites bar under the toolbar (View › Show Favourites Bar, ⇧⌘B): favourites as buttons, folders as menus.
/// Drag a favourite to reorder; drop a link to add it.
struct FavouritesBar: View {
    let model: BrowserWindowModel
    @Environment(\.openWindow) private var openWindow

    var body: some View {
        ScrollView(.horizontal, showsIndicators: false) {
            HStack(spacing: 2) {
                ForEach(FavouriteGroups.folders(), id: \.name) { folder in
                    Menu {
                        ForEach(folder.items) { item in
                            Button { open(item, newTab: false) } label: { FavouriteMenuLabel(item: item) }
                        }
                        Divider()
                        Button("Open All in Tabs") { folder.items.forEach { open($0, newTab: true) } }
                    } label: {
                        Label(folder.name, systemImage: "folder").labelStyle(.titleAndIcon)
                    }
                    .menuStyle(.button)
                    .buttonStyle(.borderless)
                    .fixedSize()
                    .padding(.horizontal, 4)
                }
                ForEach(FavouriteGroups.loose()) { item in
                    Button { open(item, newTab: NSEvent.modifierFlags.contains(.command)) } label: {
                        HStack(spacing: 5) {
                            SiteIcon(url: URL(string: item.url))
                            Text(item.title).lineLimit(1)
                        }
                        .frame(maxWidth: 180)
                    }
                    .buttonStyle(.borderless)
                    .padding(.horizontal, 6)
                    .help(item.url)
                    .contextMenu {
                        Button("Open in New Tab") { open(item, newTab: true) }
                        Button("Edit…") {
                            model.bookmarkDraft = BookmarkDraft(existing: item.id, title: item.title,
                                                                url: URL(string: item.url)!, folder: item.folder)
                        }
                        Button("Remove from Favourites") { ProfileStore.shared.removeBookmarks([item.id]) }
                    }
                    .draggable(item.id.uuidString)
                    .dropDestination(for: String.self) { ids, _ in
                        guard let id = ids.first.flatMap(UUID.init) else { return false }
                        ProfileStore.shared.moveBookmark(id, before: item.id)
                        return true
                    }
                }
                if ProfileStore.shared.bookmarks.isEmpty {
                    Text("Add favourites with the star, or drag a link here.").font(.callout).foregroundStyle(.secondary)
                }
            }
            .padding(.horizontal, 8)
            .frame(maxWidth: .infinity, minHeight: 26, alignment: .leading)
        }
        .font(.callout)
        .dropDestination(for: URL.self) { urls, _ in
            var added = false
            for url in urls where BrowsingDataRules.isRecordable(url) && ProfileStore.shared.bookmark(for: url) == nil {
                ProfileStore.shared.saveBookmark(title: url.host() ?? url.absoluteString, url: url, folder: "")
                added = true
            }
            return added
        }
        .accessibilityElement(children: .contain)
        .accessibilityLabel("Favourites bar")
    }

    private func open(_ item: BookmarkRecord, newTab: Bool) {
        guard let url = URL(string: item.url) else { return }
        if newTab { model.open(url, select: false) } else { model.selectedTab?.loadForUser(url) }
    }
}
