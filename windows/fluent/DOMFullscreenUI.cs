using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using System.Runtime.InteropServices;

namespace SakerBrowser;

public sealed partial class MainWindow
{
    private sealed class DOMFullscreenPresentation
    {
        internal required DOMFullscreenSession Session;
        internal required AppWindowPresenter PreviousPresenter;
        internal required AppWindowPresenter FullscreenPresenter;
        internal DOMFullscreenWindowPlacement Placement;
        internal required (UIElement Element,Visibility Visibility)[] Chrome;
        internal GridLength LoadingRowHeight;
        internal ulong LastTransition;
    }
    private DOMFullscreenPresentation? domFullscreenPresentation;
    private Border? domFullscreenNotice;
    private DispatcherTimer? domFullscreenNoticeTimer;

    private void AttachDOMFullscreenUI()
    {
        if(host==null)return;
        host.DOMFullscreenTransition=ApplyDOMFullscreenTransition;
        host.DOMFullscreenReset=RestoreDOMFullscreen;
    }
    private bool ApplyDOMFullscreenTransition(DOMFullscreenRequest request)
    {
        var session=request.Session;
        if(request.IsEnter && (closing || windowCloseRequested || menuIsOpen || appDialogActive || activeScriptRequest!=null
            || FileExchangeOverlayActive || host==null || SelectedTab!=session.Tab || host.Selected!=session.Tab
            || session.Tab.Closed || session.Tab.DocumentGeneration!=session.Generation || session.Cancelled))return false;
        if(request.Phase==DOMFullscreenPhase.PrepareEnter){
            if(domFullscreenPresentation!=null)return false;
            var placement=new DOMFullscreenWindowPlacement{Length=(uint)Marshal.SizeOf<DOMFullscreenWindowPlacement>()};
            if(!GetDOMFullscreenWindowPlacement(WinRT.Interop.WindowNative.GetWindowHandle(this),ref placement))return false;
            var prior=AppWindow.Presenter;
            // Retain the actual presenter instance, including its overlapped
            // options. WINDOWPLACEMENT preserves normal bounds and show state.
            var presentation=new DOMFullscreenPresentation{
                Session=session,PreviousPresenter=prior,FullscreenPresenter=prior,Placement=placement,LastTransition=request.Transition,
                Chrome=new[]{((UIElement)BrowserTabs,BrowserTabs.Visibility),((UIElement)NavigationBar,NavigationBar.Visibility),
                    ((UIElement)ErrorBar,ErrorBar.Visibility),((UIElement)SyncBar,SyncBar.Visibility),((UIElement)FindPanel,FindPanel.Visibility),
                    ((UIElement)LoadingBar,LoadingBar.Visibility),((UIElement)StatusText,StatusText.Visibility)},
                LoadingRowHeight=RootGrid.RowDefinitions[4].Height};
            domFullscreenPresentation=presentation;
            try{
                host!.DismissExtensionActionPopups();
                if(prior.Kind!=AppWindowPresenterKind.FullScreen)AppWindow.SetPresenter(AppWindowPresenterKind.FullScreen);
                presentation.FullscreenPresenter=AppWindow.Presenter;
                if(presentation.FullscreenPresenter.Kind!=AppWindowPresenterKind.FullScreen)throw new InvalidOperationException("The fullscreen presenter did not activate.");
                EnforceDOMFullscreenChrome();ShowDOMFullscreenNotice(presentation);
                RootGrid.UpdateLayout();UpdateCaptionInsets();UpdateBounds();
                return true;
            }catch{RestoreDOMFullscreen(session,request.Transition);throw;}
        }
        if(request.Phase==DOMFullscreenPhase.BeganEnter){
            if(domFullscreenPresentation is not {} presentation || !ReferenceEquals(presentation.Session,session))return false;
            presentation.LastTransition=request.Transition;
            EnforceDOMFullscreenChrome();RootGrid.UpdateLayout();UpdateBounds();
            return ReferenceEquals(AppWindow.Presenter,presentation.FullscreenPresenter) && AppWindow.Presenter.Kind==AppWindowPresenterKind.FullScreen;
        }
        if(request.Phase is DOMFullscreenPhase.PrepareExit or DOMFullscreenPhase.BeganExit){
            // Exit may arrive after an early Escape, native Reset or tab switch.
            // Settle it without changing a different session or manual F11.
            if(domFullscreenPresentation is {} presentation && ReferenceEquals(presentation.Session,session)){
                presentation.LastTransition=request.Transition;RestoreDOMFullscreen(session,request.Transition);
            }
            return true;
        }
        return false;
    }
    private void EnforceDOMFullscreenChrome()
    {
        if(domFullscreenPresentation is not {} presentation)return;
        foreach(var (element,_) in presentation.Chrome)element.Visibility=Visibility.Collapsed;
        // The loading indicator has a fixed three-DIP row even when collapsed.
        RootGrid.RowDefinitions[4].Height=new GridLength(0);
    }
    private static string FullscreenOwner(EngineTab tab)
    {
        var address=tab.Committed;
        if(address.StartsWith("file:",StringComparison.OrdinalIgnoreCase))return "a file on this PC";
        if(address.StartsWith("blob:",StringComparison.OrdinalIgnoreCase))address=address[5..];
        var site=WebKitHost.SiteOf(address);
        if(site.Length==0 && (address.Length==0 || address.StartsWith("about:",StringComparison.OrdinalIgnoreCase)))site=tab.OpenerSite;
        return site.Length!=0?site:"an unknown website";
    }
    private void ShowDOMFullscreenNotice(DOMFullscreenPresentation presentation)
    {
        HideDOMFullscreenNotice();
        var origin=FullscreenOwner(presentation.Session.Tab);
        var text=new TextBlock{Text="Fullscreen — top-level page: "+origin+". Press Esc to exit.",TextWrapping=TextWrapping.Wrap,
            VerticalAlignment=VerticalAlignment.Center,MaxWidth=760};
        AutomationProperties.SetLiveSetting(text,Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Assertive);
        var exit=new Button{Content="Exit fullscreen",VerticalAlignment=VerticalAlignment.Center};
        AutomationProperties.SetName(exit,"Exit website fullscreen (Esc)");
        exit.Click+=(_,_)=>{if(domFullscreenPresentation==presentation)host?.RequestExitDOMFullscreen(presentation.Session);};
        var strip=new Grid{ColumnSpacing=16,Padding=new Thickness(18,10,18,10)};
        strip.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(1,GridUnitType.Star)});
        strip.ColumnDefinitions.Add(new ColumnDefinition{Width=GridLength.Auto});
        strip.Children.Add(text);Grid.SetColumn(exit,1);strip.Children.Add(exit);
        // Reserve real chrome/viewport space. XAML overlays cannot reliably
        // cover WebKit's native child HWND because of Win32 airspace ordering.
        domFullscreenNotice=new Border{Child=strip,Background=Application.Current.Resources["SolidBackgroundFillColorBaseBrush"] as Brush};
        Grid.SetRow(domFullscreenNotice,0);RootGrid.Children.Add(domFullscreenNotice);
        // Five seconds in view: time under a dialog, a menu or another window doesn't count.
        var window=WinRT.Interop.WindowNative.GetWindowHandle(this);var left=5;
        domFullscreenNoticeTimer=new DispatcherTimer{Interval=TimeSpan.FromSeconds(1)};
        domFullscreenNoticeTimer.Tick+=(_,_)=>{
            if(menuIsOpen || host?.NativeContentSuppressed!=false || !ExtensionWindowFacts.IsForeground(window)){left=5;return;}
            if(--left<=0 && domFullscreenPresentation==presentation){HideDOMFullscreenNotice();RootGrid.UpdateLayout();UpdateBounds();}
        };
        domFullscreenNoticeTimer.Start();
    }
    private void HideDOMFullscreenNotice()
    {
        var timer=domFullscreenNoticeTimer;var notice=domFullscreenNotice;
        domFullscreenNoticeTimer=null;domFullscreenNotice=null;
        // Closed can run after the XAML tree/dispatcher begins teardown. Drop
        // our roots first, and never let unavailable notice chrome prevent
        // native client/delegate retirement during normal window cleanup.
        try{timer?.Stop();}catch(Exception error) when(closing){Log.Write("Fullscreen notice timer closed: "+error.GetType().Name);}
        if(notice!=null)try{RootGrid.Children.Remove(notice);}catch(Exception error) when(closing){Log.Write("Fullscreen notice chrome closed: "+error.GetType().Name);}
    }
    private void RestoreDOMFullscreen(DOMFullscreenSession session,ulong transition)
    {
        if(domFullscreenPresentation is not {} presentation || !ReferenceEquals(presentation.Session,session)
            || !session.OwnsRollback(presentation.LastTransition,transition))return;
        // Invalidate UI ownership before presenter/layout events can reenter.
        domFullscreenPresentation=null;HideDOMFullscreenNotice();
        // Cleanup is reached from Window.Closed. There is no live window to
        // restore then, and AppWindow/XAML/native bounds calls can already fail.
        // Native retirement still runs in DisposeDOMFullscreenForWindow.
        if(closing)return;
        foreach(var (element,visibility) in presentation.Chrome)element.Visibility=visibility;
        RootGrid.RowDefinitions[4].Height=presentation.LoadingRowHeight;
        try{
            // A different presenter is a newer window owner. Never overwrite
            // that state merely because an old fullscreen completion was late.
            if(ReferenceEquals(AppWindow.Presenter,presentation.FullscreenPresenter)){
                if(!ReferenceEquals(presentation.PreviousPresenter,presentation.FullscreenPresenter))AppWindow.SetPresenter(presentation.PreviousPresenter);
                if(presentation.PreviousPresenter.Kind!=AppWindowPresenterKind.FullScreen){
                    var placement=presentation.Placement;
                    if(!SetDOMFullscreenWindowPlacement(WinRT.Interop.WindowNative.GetWindowHandle(this),ref placement))
                        Log.Write("Website fullscreen could not restore the saved window placement.");
                }
            }
        }finally{RootGrid.UpdateLayout();UpdateCaptionInsets();UpdateBounds();}
    }
    private void DisposeDOMFullscreenUI()
    {
        // Retire native callbacks while the UI owner and delegate roots still
        // exist. The normal unsaved-page close negotiation precedes Cleanup.
        host?.DisposeDOMFullscreenForWindow();
        if(domFullscreenPresentation is {} presentation)RestoreDOMFullscreen(presentation.Session,0);
        HideDOMFullscreenNotice();
    }
    [StructLayout(LayoutKind.Sequential)] private struct DOMFullscreenPoint {internal int X,Y;}
    [StructLayout(LayoutKind.Sequential)] private struct DOMFullscreenWindowPlacement
    {
        internal uint Length,Flags,ShowCommand;
        internal DOMFullscreenPoint MinimumPosition,MaximumPosition;
        internal WK.Rect NormalPosition;
    }
    [DllImport("user32.dll",EntryPoint="GetWindowPlacement",SetLastError=true)] [return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDOMFullscreenWindowPlacement(IntPtr window,ref DOMFullscreenWindowPlacement placement);
    [DllImport("user32.dll",EntryPoint="SetWindowPlacement",SetLastError=true)] [return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetDOMFullscreenWindowPlacement(IntPtr window,ref DOMFullscreenWindowPlacement placement);
}
