import SwiftUI

/// The toolbar's downloads button and its panel of recent downloads. The Downloads window has the whole list.
struct DownloadsButton: View {
    let model: BrowserWindowModel
    private let manager = DownloadManager.shared

    var body: some View {
        let active = manager.items(in: model).filter { $0.state == .downloading }
        Button {
            model.showsDownloads.toggle()
        } label: {
            Group {
                if active.isEmpty { Label("Downloads", systemImage: "arrow.down.circle") } else { DownloadsRing(items: active) }
            }
            // A file that flew here lands with a bounce.
            .keyframeAnimator(initialValue: 1.0, trigger: model.downloadLandings) { $0.scaleEffect($1) } keyframes: { _ in
                SpringKeyframe(1.35, duration: 0.15)
                SpringKeyframe(0.9, duration: 0.15)
                SpringKeyframe(1.0, duration: 0.25)
            }
        }
        .background(DownloadFlight.Target())
        .help(active.isEmpty ? "Downloads (⌥⌘L)" : "Downloads, \(active.count) active")
        .accessibilityLabel(active.isEmpty ? "Downloads" : "Downloads, \(active.count) active")
        .popover(isPresented: Binding(get: { model.showsDownloads }, set: { model.showsDownloads = $0 }), arrowEdge: .bottom) {
            DownloadsPanel(manager: manager, model: model)
        }
    }
}

/// Feeds the progress to the arrow. It is a view of its own, and reads the sizes twice a second: a toolbar button that
/// changes with every piece received loses clicks.
private struct DownloadsRing: View {
    let items: [DownloadItem]
    @State private var fraction: Double?

    var body: some View {
        DownloadArrow(fraction: fraction)
            .frame(width: DownloadArrowView.size, height: DownloadArrowView.size)
            .task(id: items.map(\.id)) {
                while !Task.isCancelled {
                    fraction = items.contains { $0.expectedBytes > 0 } ? DownloadManager.fraction(of: items) : nil
                    try? await Task.sleep(for: .milliseconds(500))
                }
            }
    }
}

private struct DownloadsPanel: View {
    let manager: DownloadManager
    /// The window showing the panel: a private window's downloads are listed only there.
    let model: BrowserWindowModel
    @Environment(\.openWindow) private var openWindow

    var body: some View {
        let items = manager.items(in: model)
        VStack(alignment: .leading, spacing: 0) {
            Text("Downloads").font(.headline).padding(12)
            Divider()
            if items.isEmpty {
                Text("No downloads.").foregroundStyle(.secondary).padding(12)
            } else {
                ScrollView {
                    LazyVStack(spacing: 0) {
                        // A private window has no other list, so its panel shows everything.
                        ForEach(model.isPrivate ? items : Array(items.prefix(20))) { item in
                            DownloadRow(item: item, manager: manager).padding(12)
                            Divider()
                        }
                    }
                }
                .frame(maxHeight: 360)
            }
            if !model.isPrivate {
                Button("Show All Downloads") {
                    model.showsDownloads = false
                    openWindow(id: "downloads")
                }
                .buttonStyle(.link)
                .padding(12)
            }
        }
        .frame(width: 380)
    }
}

/// The Downloads window: every ordinary download of the profile, searchable, with the running ones first.
struct DownloadsWindowView: View {
    @State private var query = ""
    @State private var confirmClear = false
    private let manager = DownloadManager.shared

    private var shown: [DownloadItem] {
        let items = manager.items(in: nil).filter { BrowsingDataRules.matches(query, title: $0.filename, url: $0.sourceURL?.absoluteString ?? "") }
        return items.filter { $0.state == .downloading } + items.filter { $0.state != .downloading }
    }

    var body: some View {
        let shown = shown
        VStack(spacing: 0) {
            List(shown) { item in
                DownloadRow(item: item, manager: manager, showsDate: true).padding(.vertical, 4)
                    .contextMenu {
                        if item.state != .downloading { Button("Remove from List") { manager.forget { $0 === item } } }
                        if item.canDeleteFile { Button("Move File to Trash") { manager.deleteFile(of: item) } }
                    }
            }
            .overlay {
                if shown.isEmpty { Text(query.isEmpty ? "No downloads." : "No matching downloads.").foregroundStyle(.secondary) }
            }
            Divider()
            HStack {
                Button("Clear List…") { confirmClear = true }
                    .disabled(!manager.items(in: nil).contains { $0.state != .downloading })
                Spacer()
                Button("Open Downloads Folder") {
                    if let folder = FileManager.default.urls(for: .downloadsDirectory, in: .userDomainMask).first { NSWorkspace.shared.open(folder) }
                }
            }
            .padding(10)
        }
        .searchable(text: $query, placement: .toolbar, prompt: "Search downloads by name or address")
        .navigationTitle("Downloads")
        .confirmationDialog("Clear the list of downloads?", isPresented: $confirmClear) {
            Button("Clear List", role: .destructive) { manager.forget { !$0.isPrivate } }
        } message: {
            Text("Downloaded files are kept. Paused and unfinished downloads are discarded.")
        }
    }
}

private struct DownloadRow: View {
    let item: DownloadItem
    let manager: DownloadManager
    var showsDate = false

    var body: some View {
        VStack(alignment: .leading, spacing: 6) {
            HStack(spacing: 8) {
                Image(systemName: symbol).foregroundStyle(tint).frame(width: 16)
                Text(item.filename)
                    .lineLimit(1)
                    .truncationMode(.middle)
                    .strikethrough(item.isMissing)
            }
            if item.state == .downloading || item.state == .paused {
                if let fraction = item.fraction {
                    ProgressView(value: fraction)
                } else if item.state == .downloading {
                    ProgressView().progressViewStyle(.linear)
                }
            }
            Text(status)
                .font(.caption)
                .monospacedDigit()
                .foregroundStyle(.secondary)
                .fixedSize(horizontal: false, vertical: true)
            HStack(spacing: 12) {
                switch item.state {
                case .downloading:
                    if item.canPause { Button("Pause") { manager.pause(item) } }
                    Button("Cancel") { manager.cancel(item) }
                case .paused:
                    Button("Resume") { manager.retry(item) }
                    Button("Cancel") { manager.cancel(item) }
                case .completed:
                    if !item.isMissing {
                        // A new row can push another file's button under the pointer.
                        Button("Open") { if manager.isSettled { manager.open(item) } }
                        Button("Show in Finder") { manager.showInFinder(item) }
                    }
                    if item.canDeleteFile {
                        Button("Delete File") { if manager.isSettled { manager.deleteFile(of: item) } }
                            .help("Move the file to the Trash")
                    }
                case .cancelled, .failed:
                    Button("Retry") { manager.retry(item) }
                }
                if item.sourceURL != nil {
                    Button("Copy Link") { manager.copyLink(item) }
                }
                if item.state != .downloading {
                    Button("Remove") { manager.forget { $0 === item } }
                        .help("Remove from this list; a finished file is kept")
                }
            }
            .buttonStyle(.link)
            .font(.caption)
        }
        .frame(maxWidth: .infinity, alignment: .leading)
        .accessibilityElement(children: .contain)
    }

    private var symbol: String {
        switch item.state {
        case .downloading: "arrow.down.circle"
        case .paused: "pause.circle"
        case .completed: "checkmark.circle"
        case .cancelled: "xmark.circle"
        case .failed: "exclamationmark.triangle"
        }
    }

    private var tint: Color {
        switch item.state {
        case .completed: .green
        case .failed: .orange
        default: .secondary
        }
    }

    private var status: String {
        func size(_ bytes: Int64) -> String { ByteCountFormatter.string(fromByteCount: bytes, countStyle: .file) }
        let progress = item.expectedBytes > 0 ? "\(size(item.receivedBytes)) of \(size(item.expectedBytes))" : size(item.receivedBytes)
        var parts: [String]
        switch item.state {
        case .downloading:
            parts = [progress]
            if item.speed > 1 { parts.append("\(size(Int64(item.speed)))/s") }
            if let left = item.timeLeft, left < 86_400 {
                parts.append(Duration.seconds(left.rounded(.up)).formatted(.units(allowed: [.hours, .minutes, .seconds], width: .abbreviated, maximumUnitCount: 2)) + " left")
            }
        case .paused:
            parts = ["Paused", progress]
        case .completed:
            parts = item.isMissing ? ["Moved or deleted"] : ["Completed", size(item.receivedBytes)]
        case .cancelled:
            parts = ["Cancelled"]
        case .failed(let message):
            parts = ["Failed: \(message)"]
        }
        if let site = item.site { parts.append(site) }
        if showsDate { parts.append(item.started.formatted(date: .abbreviated, time: .shortened)) }
        return parts.joined(separator: " · ")
    }
}
