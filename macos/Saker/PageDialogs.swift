import AppKit
import WebKit

/// When a page may put a dialog on the window, and how the user is kept safe from ones that are badly timed.
extension BrowserTab {
    /// Waits until the user is looking at this tab, which is marked in the tab strip meanwhile. A page never pulls its
    /// own tab to the front. False when the tab closed instead.
    func waitUntilOnScreen() async -> Bool {
        guard let window else { return false }
        if window.selectedTabID == id { return true }
        return await withCheckedContinuation { continuation in
            dialogsWaiting.append(continuation)
            wantsAttention = true
        }
    }

    /// The tab was selected (its waiting dialogs may show) or closed (they never will).
    func answerWaitingDialogs(onScreen: Bool) {
        wantsAttention = false
        let waiting = dialogsWaiting
        dialogsWaiting = []
        waiting.forEach { $0.resume(returning: onScreen) }
    }

    /// A question for the user as a sheet on the tab's window, once the user is on the tab. A tab without a window (it
    /// closed) gets `.cancel`, which no button returns.
    func presentSheet(_ alert: NSAlert) async -> NSApplication.ModalResponse {
        guard await waitUntilOnScreen(), let host = window?.window else { return .cancel }
        return await alert.beginSheetModal(for: host)
    }

    /// A dialog of the page's own (alert, confirm, prompt). From a page's third one on, the user can stop them.
    func presentPageDialog(_ alert: NSAlert) async -> NSApplication.ModalResponse {
        guard !dialogsStopped else { return .cancel }
        dialogsShown += 1
        if dialogsShown > 2 {
            alert.showsSuppressionButton = true
            alert.suppressionButton?.title = "Don’t let this page show more dialogs"
            alert.suppressionButton?.state = .off
        }
        let response = await presentSheet(alert)
        if alert.suppressionButton?.state == .on { dialogsStopped = true }
        return response
    }
}

extension NSAlert {
    /// Keeps a button that gives something away off until the sheet has been in front for a second, so a click or key
    /// press meant for the page cannot land on it.
    func holdBack(_ button: NSButton) {
        button.isEnabled = false
        Task { @MainActor [weak window, weak button] in
            var inFrontSince: ContinuousClock.Instant?, wasShown = false
            while let window, let button {
                if window.isVisible { wasShown = true } else if wasShown { return }
                let now = ContinuousClock.now
                inFrontSince = window.isKeyWindow ? inFrontSince ?? now : nil
                button.isEnabled = inFrontSince.map { now - $0 >= .seconds(1) } ?? false
                try? await Task.sleep(for: .milliseconds(100))
            }
        }
    }
}
