import WebKit

/// Notes that the user typed or chose something in a frame inside the page. Saker can read a page's own fields before it
/// closes the tab for another device, but not those of a frame from another site.
@MainActor
enum FrameInput {
    private static let world = WKContentWorld.world(name: "Saker frame input")
    private static let handlerName = "sakerFrameInput"

    /// Only the fact is sent, once per frame, never what was typed.
    static let script = """
    (() => {
        if (window === window.top) return;
        const note = (event) => {
            if (!event.isTrusted) return;
            for (const type of ['input', 'change']) document.removeEventListener(type, note, true);
            window.webkit.messageHandlers.\(handlerName).postMessage(null);
        };
        for (const type of ['input', 'change']) document.addEventListener(type, note, true);
    })();
    """

    /// Whether anything in the page itself differs from how it loaded, or is text in an editor.
    static let unsaved = """
    const changed = (root) => [...root.querySelectorAll('*')].some((e) => {
        if (e.shadowRoot && changed(e.shadowRoot)) return true;
        if (e.isContentEditable) return e.innerText.trim() !== '';
        if (e.tagName === 'SELECT') {
            const options = [...e.options], standard = options.filter((o) => o.defaultSelected);
            if (e.multiple) return options.some((o) => o.selected !== o.defaultSelected);
            const first = e.size > 1 ? undefined : options.find((o) => !o.disabled) ?? options[0];
            return options[e.selectedIndex] !== (standard.at(-1) ?? first);
        }
        if (e.tagName === 'TEXTAREA') return e.value !== e.defaultValue;
        if (e.tagName !== 'INPUT' || e.type === 'hidden') return false;
        return e.type === 'checkbox' || e.type === 'radio' ? e.checked !== e.defaultChecked : e.value !== e.defaultValue;
    });
    return document.designMode === 'on' || changed(document);
    """

    static func install(in configuration: WKWebViewConfiguration) {
        let controller = configuration.userContentController
        controller.addUserScript(WKUserScript(source: script, injectionTime: .atDocumentStart, forMainFrameOnly: false, in: world))
        controller.add(Messages(), contentWorld: world, name: handlerName)
    }

    private final class Messages: NSObject, WKScriptMessageHandler {
        func userContentController(_ userContentController: WKUserContentController, didReceive message: WKScriptMessage) {
            guard !message.frameInfo.isMainFrame else { return }
            (message.webView as? SakerWebView)?.tab?.typedInFrame = true
        }
    }
}
