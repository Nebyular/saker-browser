using System.Runtime.InteropServices;
using System.Text;
using System.ComponentModel;
using Microsoft.UI.Dispatching;

namespace SakerBrowser;

internal sealed partial class WebKitHost
{
    internal Action<EngineTab,string>? InspectorUnavailable;

    // A bounded follow-up to an explicit Show command, not periodic browser
    // maintenance. All native reads and changes run on the original UI thread.
    private void ReconcileInspectorFrontend(EngineTab tab,IntPtr inspector,HashSet<IntPtr> before,int generation)
    {
        var dispatcher=DispatcherQueue.GetForCurrentThread();
        if(dispatcher==null){InspectorUnavailable?.Invoke(tab,"Web Inspector requires the browser UI dispatcher.");return;}
        var thread=InspectorWindowApi.GetCurrentThreadId();var attempts=0;string? previousProbe=null;
        var observedVisible=PageToolsNative.WKInspectorIsVisible(inspector);
        void Check(){
            if(disposed || tab.Closed || generation!=tab.InspectorShowGeneration)return;
            var visible=PageToolsNative.WKInspectorIsVisible(inspector);
            if(observedVisible && !visible)return; // The user closed it meanwhile.
            observedVisible|=visible;
            try {
                if(TryPrepareInspectorFrontend(tab,inspector,before,thread,out var probe))return;
                // Bounded command diagnostics contain only validation-stage
                // counts, never a site's URL, document or Inspector contents.
                if(probe!=previousProbe || attempts==39){Log.Write("Inspector frontend pending tab="+tab.Id+" attempt="+(attempts+1)+" nativeVisible="+visible+" "+probe);previousProbe=probe;}
            }catch(Exception error){Log.Write("Inspector surface integration: "+error.Message);}
            if(++attempts>=40){
                CloseInspector(tab);
                const string message="Web Inspector could not create a verified visible frontend. The page was retained.";
                Log.Write(message);InspectorUnavailable?.Invoke(tab,message);return;
            }
            _=Delay();
        }
        async Task Delay(){await Task.Delay(250).ConfigureAwait(false);dispatcher.TryEnqueue(Check);}
        // Creation is asynchronous; never query the frontend reentrantly inside
        // the native show command or overwrite its existing navigation clients.
        dispatcher.TryEnqueue(Check);
    }
    private IEnumerable<IntPtr> InspectorWindowCandidates()
    {
        var result=new HashSet<IntPtr>();
        void Children(IntPtr parent){
            var child=NativeWindow.GetWindow(parent,5); // GW_CHILD, then GW_HWNDNEXT.
            for(var count=0;child!=IntPtr.Zero && count<128;count++,child=NativeWindow.GetWindow(child,2))
                if(InspectorClass(child)=="WebKit2WebViewWindowClass")result.Add(child);
        }
        Children(container);
        // A user may previously have detached the engine-owned inspector. Only
        // this UI thread's exact native inspector-window class is considered.
        InspectorWindowApi.EnumThreadWindow callback=(hwnd,_)=>{if(InspectorClass(hwnd)=="WebInspectorUIProxyClass")Children(hwnd);return true;};
        InspectorWindowApi.EnumThreadWindows(InspectorWindowApi.GetCurrentThreadId(),callback,IntPtr.Zero);
        return result;
    }
    private bool TryPrepareInspectorFrontend(EngineTab tab,IntPtr inspector,HashSet<IntPtr> before,uint thread,out string probe)
    {
        var ordinary=tabs.Where(value=>!value.Closed && value.View!=IntPtr.Zero).Select(value=>WK.WKViewGetWindow(value.View)).ToHashSet();
        var candidates=new List<(IntPtr Window,IntPtr View)>();
        var seen=0;var owned=0;var roundTrips=0;var pages=0;var resources=0;
        foreach(var hwnd in InspectorWindowCandidates()){
            seen++;
            if(ordinary.Contains(hwnd))continue;
            var ownerThread=InspectorWindowApi.GetWindowThreadProcessId(hwnd,out var process);
            if(process!=(uint)Environment.ProcessId || ownerThread!=thread || InspectorClass(hwnd)!="WebKit2WebViewWindowClass")continue;
            owned++;
            // Exact pinned WebViewWndProc stores WebView* in window extra bytes
            // at offset0. WKViewRef maps to that same API object. Validate the
            // round trip before using its page; do not infer from a window title.
            var view=NativeWindow.GetWindowLongPtr(hwnd,0);
            if(view==IntPtr.Zero || WK.WKViewGetWindow(view)!=hwnd)continue;
            roundTrips++;
            var page=WK.WKViewGetPage(view);if(page==IntPtr.Zero)continue;
            pages++;
            var url=WK.ActiveUrl(page);
            if(!Uri.TryCreate(url,UriKind.Absolute,out var uri) || uri.Scheme!="inspector-resource" || uri.AbsolutePath!="/Main.html")continue;
            resources++;
            if(tabs.Any(other=>other!=tab && other.InspectorFrontendWindow==hwnd && other.InspectorFrontendView==view))continue;
            candidates.Add((hwnd,view));
        }
        var remembered=candidates.Where(value=>value.Window==tab.InspectorFrontendWindow && value.View==tab.InspectorFrontendView).ToArray();
        var created=candidates.Where(value=>!before.Contains(value.Window)).ToArray();
        probe=$"windows={seen} owned={owned} roundTrips={roundTrips} pages={pages} resources={resources} eligible={candidates.Count} remembered={remembered.Length} created={created.Length}";
        (IntPtr Window,IntPtr View)? selected=remembered.Length==1 ? remembered[0] : created.Length==1 ? created[0] : null;
        if(selected==null && candidates.Count==1 && PageToolsNative.WKInspectorIsVisible(inspector)){
            // Handles an engine context-menu Inspect Element action before the
            // shell's first Show. Reject ambiguity with another unmapped inspector.
            var anotherVisible=tabs.Any(other=>other!=tab && !other.Closed && other.Page!=IntPtr.Zero && other.InspectorFrontendWindow==IntPtr.Zero && IsInspectorVisible(other));
            if(!anotherVisible)selected=candidates[0];
        }
        if(selected is not {} frontend)return false;
        if(tab.InspectorFrontendWindow!=frontend.Window || tab.InspectorFrontendView!=frontend.View)ReleaseInspectorFrontend(tab);
        tab.InspectorFrontendWindow=frontend.Window;tab.InspectorFrontendView=frontend.View;
        if(!tab.InspectorFrontendSubclassed){
            if(!NativeWindow.SetWindowSubclass(frontend.Window,subclass,(UIntPtr)1,IntPtr.Zero))throw new Win32Exception(Marshal.GetLastWin32Error(),"Inspector shortcut bridge could not be attached");
            tab.InspectorFrontendSubclassed=true;
        }
        WK.WKViewSetIsInWindow(frontend.View,true);
        PageToolsNative.WKViewWindowAncestryDidChange(frontend.View);
        // This verified engine-owned frontend has the same WinUI/GDI fallback
        // interop requirement as an ordinary view. Opaque redirection does not
        // require a second hide/show or a fabricated geometry notification.
        if(nativeProbe is "layered" or "layered-view")MakeLayered(frontend.Window);
        if(LegacyViewRefresh){
            if(NativeWindow.GetClientRect(frontend.Window,out var rect)){
                WK.ShowWindow(frontend.Window,0);WK.ShowWindow(frontend.Window,5);
                NativeWindow.SendMessageW(frontend.Window,5,IntPtr.Zero,new IntPtr(((rect.Bottom-rect.Top)<<16)|((rect.Right-rect.Left)&0xFFFF)));
            }
            NativeWindow.RedrawWindow(frontend.Window,IntPtr.Zero,IntPtr.Zero,0x1|0x4|0x80|0x100);
        }
        UpdateInspectorVisibility();
        Log.Write("Verified inspector frontend attached to visible surface tab="+tab.Id+" "+NativeWindow.Describe(frontend.Window));
        return true;
    }
    // The native context action must keep WebKit's actual hit-test selection.
    // Observe its exact Windows command, let the original procedure consume it,
    // then perform the same bounded surface integration as an explicit F12.
    // Never replace Inspect Element with Show(), which would lose that target.
    private Action? InspectorContextMenuFollowup(IntPtr hwnd,uint message,IntPtr wParam,IntPtr lParam)
    {
        if(message!=0x126 || disposed || nativeContentSuppressed || nativeContentInputSuppressed || !boundsVisible // WM_MENUCOMMAND
            || Selected is not {Closed:false,IsExtensionHost:false,IsMainBrowserSurface:true} tab || tab.NativeViewWindow!=hwnd
            || lParam==IntPtr.Zero || wParam.ToInt64()<0 || wParam.ToInt64()>511)return null;
        // Pinned non-GTK WebCore ContextMenuItem.h: InspectElement=57. This is
        // the native menu ID, distinct from the public WK API tag mapping.
        if(InspectorWindowApi.GetMenuItemID(lParam,(int)wParam.ToInt64())!=57)return null;
        var before=InspectorWindowCandidates().ToHashSet();var page=tab.Page;var generation=tab.DocumentGeneration;
        return ()=>{
            if(disposed || tab.Closed || tab.Page!=page || page==IntPtr.Zero || tab.DocumentGeneration!=generation)return;
            var inspector=PageToolsNative.WKPageGetInspector(page);if(inspector==IntPtr.Zero)return;
            Log.Write("Inspector native context action retained tab="+tab.Id);
            ReconcileInspectorFrontend(tab,inspector,before,++tab.InspectorShowGeneration);
        };
    }
    // Parent calls at the end of its normal native visibility update. Hidden
    // ancestors do not send WebView WM_SHOWWINDOW, so change the frontend's own
    // visibility bit as well. This keeps native activity and pixels in agreement.
    internal void UpdateInspectorVisibility()
    {
        foreach(var tab in tabs.Where(value=>value.InspectorFrontendWindow!=IntPtr.Zero)){
            if(!IsVerifiedInspectorFrontend(tab))continue;
            var show=!disposed && !tab.Closed && Selected==tab && boundsVisible && !nativeContentSuppressed && tab.Error=="" && IsInspectorVisible(tab);
            var shown=(NativeWindow.GetWindowLongPtr(tab.InspectorFrontendWindow,-16).ToInt64()&0x10000000)!=0;
            if(show!=shown)WK.ShowWindow(tab.InspectorFrontendWindow,show ? 5 : 0);
        }
    }
    private static bool IsVerifiedInspectorFrontend(EngineTab tab)
    {
        var hwnd=tab.InspectorFrontendWindow;
        if(hwnd==IntPtr.Zero || tab.InspectorFrontendView==IntPtr.Zero)return false;
        var thread=InspectorWindowApi.GetWindowThreadProcessId(hwnd,out var process);
        return thread==InspectorWindowApi.GetCurrentThreadId() && process==(uint)Environment.ProcessId
            && InspectorClass(hwnd)=="WebKit2WebViewWindowClass"
            && NativeWindow.GetWindowLongPtr(hwnd,0)==tab.InspectorFrontendView;
    }
    private void ReleaseInspectorFrontend(EngineTab tab)
    {
        if(IsVerifiedInspectorFrontend(tab)){
            if(tab.InspectorFrontendSubclassed)NativeWindow.RemoveWindowSubclass(tab.InspectorFrontendWindow,subclass,(UIntPtr)1);
            paintCounts.Remove(tab.InspectorFrontendWindow);
        }
        tab.InspectorFrontendWindow=tab.InspectorFrontendView=IntPtr.Zero;tab.InspectorFrontendSubclassed=false;
    }
    private static string InspectorClass(IntPtr hwnd){var value=new StringBuilder(128);NativeWindow.GetClassNameW(hwnd,value,value.Capacity);return value.ToString();}
    private static class InspectorWindowApi
    {
        [UnmanagedFunctionPointer(CallingConvention.Winapi)] internal delegate bool EnumThreadWindow(IntPtr hwnd,IntPtr context);
        [DllImport("user32.dll")] internal static extern uint GetWindowThreadProcessId(IntPtr hwnd,out uint processId);
        [DllImport("kernel32.dll")] internal static extern uint GetCurrentThreadId();
        [DllImport("user32.dll")] internal static extern bool EnumThreadWindows(uint threadId,EnumThreadWindow callback,IntPtr context);
        [DllImport("user32.dll")] internal static extern uint GetMenuItemID(IntPtr menu,int position);
    }
}
