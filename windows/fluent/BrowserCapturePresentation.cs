using Microsoft.UI.Dispatching;

namespace SakerBrowser;

internal sealed partial class WebKitHost
{
    private bool browserCapturePresentationActive;
    private bool browserCapturePresentationWaiting;

    // Acquire while the feedback dialog still hides the native container. This
    // pauses ordinary observations before restoration can enqueue capture work.
    // A live native request is kept until its own reply; its slot is never reset.
    // The caller hides the container again before disposing this UI-thread lease.
    internal IDisposable BeginBrowserCapturePresentation(EngineTab tab)
    {
        if(disposed||browserCapturePresentationActive||Selected!=tab||tab.Closed||!tab.IsMainBrowserSurface||tab.IsExtensionHost||tab.RendererTerminated||tab.Error!=""||tab.Page==IntPtr.Zero||tab.View==IntPtr.Zero||tab.NativeViewWindow==IntPtr.Zero||tab.UsesOffscreenRendering)
            throw new InvalidOperationException("The selected page is not ready for capture.");
        browserCapturePresentationActive=true;
        tabPresentations?.Observe(null);
        return new BrowserCapturePresentationLease(this);
    }

    private sealed class BrowserCapturePresentationLease(WebKitHost owner):IDisposable
    {
        private WebKitHost? host=owner;
        public void Dispose()
        {
            if(host is not {} live)return;
            host=null;live.browserCapturePresentationActive=false;
        }
    }

    // Run LAST after restoration/XAML paint has drained. Normal WC GPU views
    // have no GDI backing store: Select/RedrawWindow after this completion can
    // overwrite the presented frame. The native reply acknowledges scene swap
    // submission, not visible scanout; the subsequent guarded copy DwmFlushes.
    internal async Task PrepareBrowserCaptureAsync(EngineTab tab,CancellationToken cancellation)
    {
        if(!browserCapturePresentationActive||CaptureTabPresentation(tab) is not {} current)throw new InvalidOperationException("The selected page is not ready for capture.");
        // Match normal modal-close focus restoration without permitting native
        // input or repeating Select's child hide/show and WM_SIZE lifecycle.
        WK.SetFocus(current.Window);
        var presentation=EnsureTabPresentations()??throw new InvalidOperationException("The browser dispatcher is unavailable.");
        var ready=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if(browserCapturePresentationWaiting)throw new InvalidOperationException("The page already has a capture waiter.");
        browserCapturePresentationWaiting=true;
        try {
            using var wait=presentation.AwaitNextPresentation(tab,current.Revision,
                success=>{if(success)ready.TrySetResult();else ready.TrySetException(new InvalidOperationException("The page could not be prepared for capture."));});
            // Timeout/cancel releases only this waiter. The scheduler retains a
            // pending native token, so a late reply cannot overlap a new slot.
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(3),cancellation);
        } finally {browserCapturePresentationWaiting=false;}
    }
}
