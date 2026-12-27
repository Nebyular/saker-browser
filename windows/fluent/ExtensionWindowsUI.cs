using System.Runtime.InteropServices;
using SakerBrowser.Extensions;
using Microsoft.UI.Windowing;

namespace SakerBrowser;

internal sealed partial class EngineTab
{
    // Installed only by a real owning window before its initial navigation.
    internal Action<ScriptDialogRequest>? ExtensionSurfaceDialog;
    internal Action? ExtensionSurfaceCloseCancelled;
    internal Action? ExtensionSurfaceRequestsCancelled;
}

internal static class ExtensionWindowFacts
{
    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr GetForegroundWindow();
    internal static bool IsForeground(IntPtr window)=>window!=IntPtr.Zero && GetForegroundWindow()==window;
    internal static double Scale(IntPtr window)
    {var dpi=WK.GetDpiForWindow(window);if(dpi==0)throw new InvalidOperationException("The native window DPI is unavailable.");return dpi/96.0;}
    internal static int Physical(int css,double factor)=>checked((int)Math.Round(css*factor,MidpointRounding.AwayFromZero));
    private static int Css(int physical,double factor)=>checked((int)Math.Round(physical/factor,MidpointRounding.AwayFromZero));
    internal static ExtensionBrowserWindow Snapshot(AppWindow window,IntPtr hwnd,int id,string type)
    {
        var factor=Scale(hwnd);var position=window.Position;var size=window.Size;
        var state=window.Presenter.Kind==AppWindowPresenterKind.FullScreen?"fullscreen":window.Presenter is OverlappedPresenter presenter?presenter.State switch{OverlappedPresenterState.Maximized=>"maximized",OverlappedPresenterState.Minimized=>"minimized",_=>"normal"}:"normal";
        // AppWindow outer bounds are physical pixels. Use this HWND's current
        // per-monitor transform, not a cached main-window or assumed 96DPI.
        return new(id,type,IsForeground(hwnd),Css(position.X,factor),Css(position.Y,factor),Css(size.Width,factor),Css(size.Height,factor),state,window.Presenter is OverlappedPresenter {IsAlwaysOnTop:true});
    }
}

public sealed partial class MainWindow : IExtensionWindowBrowser
{
    private readonly Dictionary<int,ExtensionPageWindow> extensionPopupWindows=[];
    private int lastFocusedExtensionWindow=-1;
    private bool mainExtensionWindowEverActive;
    private void ExtensionMainActivationChanged(bool active)
    {if(active){mainExtensionWindowEverActive=true;lastFocusedExtensionWindow=1;}host?.PublishExtensionWindowFocus(active?1:-1);}
    private readonly HashSet<IntPtr> hiddenExtensionWindows=[];
    // Extension windows stay above the main window, so they could cover a browser
    // dialog or take its place under the pointer. Hide them while one is open.
    private void UpdateExtensionWindowVisibility()
    {
        if(closing || host==null)return;
        if(appDialogActive){
            var foreground=false;
            foreach(var handle in host.ExtensionWindowHandles()){
                if(!NativeWindow.IsWindowVisible(handle))continue;
                foreground|=ExtensionWindowFacts.IsForeground(handle);hiddenExtensionWindows.Add(handle);WK.ShowWindow(handle,0);
            }
            host?.DismissExtensionActionPopups();if(foreground)Activate();
        }else if(hiddenExtensionWindows.Count!=0){
            var hidden=hiddenExtensionWindows.ToArray();hiddenExtensionWindows.Clear();
            var live=host.ExtensionWindowHandles();
            foreach(var handle in hidden)if(live.Contains(handle))WK.ShowWindow(handle,8); // Shown again without taking focus.
        }
    }
    private void RequireExtensionWindowThread()
    {
        if(!DispatcherQueue.HasThreadAccess)throw new InvalidOperationException("Browser windows belong to the UI dispatcher.");
        if(closing || host==null)throw new InvalidOperationException("The browser window is unavailable.");
    }
    private ExtensionPageWindow ExtensionPopup(int id)
    {
        if(id<=1 || !extensionPopupWindows.TryGetValue(id,out var window) || window.Page is not {Closed:false,RendererTerminated:false,Error:""})throw new KeyNotFoundException("The extension window is no longer open.");
        return window;
    }
    ExtensionBrowserWindow IExtensionWindowBrowser.GetWindow(int id)
    {
        RequireExtensionWindowThread();
        return id==1?ExtensionWindowFacts.Snapshot(AppWindow,WinRT.Interop.WindowNative.GetWindowHandle(this),1,"normal"):ExtensionPopup(id).Snapshot(id);
    }
    ExtensionBrowserTab IExtensionWindowBrowser.GetPopupTab(int windowId)
    {
        RequireExtensionWindowThread();var window=ExtensionPopup(windowId);var page=window.Page!;
        if(page.ExtensionTabId<=0 || page.ExtensionWindowId!=windowId)throw new InvalidOperationException("The native extension window identity differs.");
        var url=page.Committed!=""?page.Committed:page.Pending;
        return new(page.ExtensionTabId,windowId,0,true,false,page.AudioMuted,host!.IsAudioPlaying(page),false,page.Loading?"loading":"complete",url,page.Title,null);
    }
    int IExtensionWindowBrowser.LastFocusedWindowId
    {
        get{
            RequireExtensionWindowThread();
            if(ExtensionWindowFacts.IsForeground(WinRT.Interop.WindowNative.GetWindowHandle(this))){mainExtensionWindowEverActive=true;lastFocusedExtensionWindow=1;}
            else foreach(var pair in extensionPopupWindows)if(pair.Value.IsActive){lastFocusedExtensionWindow=pair.Key;break;}
            if(lastFocusedExtensionWindow>1 && extensionPopupWindows.TryGetValue(lastFocusedExtensionWindow,out var window) && window.Page is {Closed:false,RendererTerminated:false})return lastFocusedExtensionWindow;
            return mainExtensionWindowEverActive?1:-1;
        }
    }
    void IExtensionWindowBrowser.CreatePopup(ExtensionPopupCreate properties,Action closed)
    {
        host?.RequireExtensionCreationWork();
        RequireExtensionWindowThread();
        if(windowCloseRequested || pendingCloses.Count!=0 || host!.CanShowExtensionUi?.Invoke()!=true || properties.WindowId<=1 || properties.TabId<=0 || extensionPopupWindows.ContainsKey(properties.WindowId))throw new InvalidOperationException("The browser cannot create that extension window now.");
        ExtensionPageWindow? window=null;
        try{
            window=new ExtensionPageWindow(host,WinRT.Interop.WindowNative.GetWindowHandle(this),properties.OwnerId,properties.Name,properties.Url,properties.Prefix,properties.Epoch,"options",()=>{
                extensionPopupWindows.Remove(properties.WindowId);closed();
            },purpose:ExtensionPagePurpose.BrowserPopup,logicalTabId:properties.TabId,windowId:properties.WindowId,width:properties.Width,height:properties.Height,beforeNavigate:created=>extensionPopupWindows.Add(properties.WindowId,created));
            if(!extensionPopupWindows.TryGetValue(properties.WindowId,out var registered) || !ReferenceEquals(registered,window))throw new InvalidOperationException("The extension window closed during creation.");
            window.BrowserActivated+=()=>{lastFocusedExtensionWindow=properties.WindowId;host?.PublishExtensionWindowFocus(properties.WindowId,properties.OwnerId);};
            window.Show();
        }catch{window?.ForceClose();extensionPopupWindows.Remove(properties.WindowId);throw;}
    }
    ExtensionBrowserWindow IExtensionWindowBrowser.Focus(int id)
    {
        host?.RequireExtensionCreationWork();
        RequireExtensionWindowThread();if(windowCloseRequested)throw new InvalidOperationException("The browser is closing.");
        if(id==1){if(AppWindow.Presenter is OverlappedPresenter {State:OverlappedPresenterState.Minimized} presenter)presenter.Restore();Activate();return ExtensionWindowFacts.Snapshot(AppWindow,WinRT.Interop.WindowNative.GetWindowHandle(this),1,"normal");}
        if(host!.CanShowExtensionUi?.Invoke()!=true)throw new InvalidOperationException("Extension windows are unavailable during another browser interaction.");
        var popup=ExtensionPopup(id);popup.Show();return popup.Snapshot(id);
    }
    Task IExtensionWindowBrowser.ClosePopupAsync(int id)
    {RequireExtensionWindowThread();return ExtensionPopup(id).RequestCloseAsync();}
    void IExtensionWindowBrowser.ForceClosePopup(int id)
    {
        if(!DispatcherQueue.HasThreadAccess)throw new InvalidOperationException("Browser windows belong to the UI dispatcher.");
        if(extensionPopupWindows.TryGetValue(id,out var popup))popup.ForceClose();
    }
}
