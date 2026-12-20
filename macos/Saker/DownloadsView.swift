import SwiftUI

/// The toolbar's downloads button and its panel: progress, cancel, retry, copy link and show in Finder.
struct DownloadsButton: View {
    let model: BrowserWindowModel
    private let manager = DownloadManager.shared

    var body: some View {
        Button {
            model.showsDownloads.toggle()
        } label: {
            Label("Downloads", systemImage: manager.activeCount(in: model) > 0 ? "arrow.down.circle.fill" : "arrow.down.circle")
        }
        .help(manager.activeCount(in: model) > 0 ? "Downloads, \(manager.activeCount(in: model)) active" : "Downloads")
        .accessibilityLabel(manager.activeCount(in: model) > 0 ? "Downloads, \(manager.activeCount(in: model)) active, this session" : "Downloads, this session")
        .popover(isPresented: Binding(get: { model.showsDownloads }, set: { model.showsDownloads = $0 }), arrowEdge: .bottom) {
            DownloadsPanel(manager: manager, model: model)
        }
    }
}

private struct DownloadsPanel: View {
    let manager: DownloadManager
    /// The window showing the panel: a private window's downloads are listed only there.
    let model: BrowserWindowModel

    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            Text("Downloads for this session")
                .font(.headline)
                .padding(12)
            Divider()
            if manager.items(in: model).isEmpty {
                Text("No downloads this session.")
                    .foregroundStyle(.secondary)
                    .padding(12)
            } else {
                ScrollView {
                    VStack(spacing: 0) {
                        ForEach(manager.items(in: model)) { item in
                            DownloadRow(item: item, manager: manager)
                            Divider()
                        }
                    }
                }
                .frame(maxHeight: 360)
            }
        }
        .frame(width: 360)
    }
}

private struct DownloadRow: View {
    let item: DownloadItem
    let manager: DownloadManager

    var body: some View {
        VStack(alignment: .leading, spacing: 6) {
            Text(item.filename)
                .lineLimit(1)
                .truncationMode(.middle)
            if item.state == .downloading {
                if let fraction = item.fraction {
                    ProgressView(value: fraction)
                } else {
                    ProgressView().progressViewStyle(.linear)
                }
            }
            Text(status)
                .font(.caption)
                .foregroundStyle(.secondary)
            HStack(spacing: 12) {
                switch item.state {
                case .downloading:
                    Button("Cancel") { manager.cancel(item) }
                case .completed:
                    Button("Show in Finder") { manager.showInFinder(item) }
                case .cancelled, .failed:
                    Button("Retry") { manager.retry(item) }
                }
                if item.sourceURL != nil {
                    Button("Copy Link") { manager.copyLink(item) }
                }
            }
            .buttonStyle(.link)
            .font(.caption)
        }
        .padding(12)
        .frame(maxWidth: .infinity, alignment: .leading)
        .accessibilityElement(children: .contain)
    }

    private var status: String {
        let received = ByteCountFormatter.string(fromByteCount: item.receivedBytes, countStyle: .file)
        switch item.state {
        case .downloading:
            if item.expectedBytes > 0 {
                return "\(received) of \(ByteCountFormatter.string(fromByteCount: item.expectedBytes, countStyle: .file))"
            }
            return received
        case .completed:
            return "Completed · \(received)"
        case .cancelled:
            return "Cancelled"
        case .failed(let message):
            return "Failed: \(message)"
        }
    }
}
