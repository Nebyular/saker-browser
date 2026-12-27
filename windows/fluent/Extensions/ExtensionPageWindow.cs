using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Windowing;
using Windows.Graphics;

namespace SakerBrowser.Extensions;

// Purpose controls presentation lifetime; the independently authenticated page
// role controls API authority. A browser popup editor is not an action widget.
internal sealed class ExtensionPageWindow : Window
{
    private readonly WebKitHost host;
    private readonly Grid root=new(),viewport=new();
    private readonly Button close=new(){Content="Close"};
    private readonly IntPtr hwnd,ownerWindow;
    private readonly Action onClosed;
    private readonly string extensionName,extensionId;
    private readonly List<ScriptDialogRequest> dialogs=[];
    private IntPtr surface;
    private EngineTab? page;
    private ContentDialog? activeDialog;
    private ScriptDialogRequest? activeRequest;
    private TaskCompletionSource? closeCompletion;
    private bool ended,destroyed,activated,active,permitClose,acceptedClose,dialogPumpRunning;
    private bool returnActionFocus;
    private bool actionMonitorPlaced,actionShowRequested,actionContentReady,actionPresented;
    private bool actionPresentationRequested;
    private readonly ExtensionPopupPaintState actionPaint=new();
    private long actionPresentationSerial;
    private double actionCssWidth=ActionPopupSizing.ViewportCssWidth,actionCssHeight=ActionPopupSizing.ViewportCssHeight;
    private IDisposable? popupLayout;
    private IDisposable? popupPresentation;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? popupRevealDeadline;
    private bool? surfaceShown;
    private (int,int,int,int,double)? lastBounds;
    internal EngineTab? Page=>page;
    internal ExtensionPagePurpose Purpose {get;}
    internal bool IsActive=>!ended && ExtensionWindowFacts.IsForeground(hwnd);
    internal event Action? BrowserActivated;

    internal ExtensionPageWindow(WebKitHost host,IntPtr owner,string id,string name,string url,string prefix,string epoch,string role,Action onClosed,
        ExtensionPagePurpose? purpose=null,int logicalTabId=-1,int windowId=-1,int? width=null,int? height=null,Action<ExtensionPageWindow>? beforeNavigate=null)
    {
        name=DisplayText.Clean(name);if(name.Length==0)name="Extension";
        this.host=host;this.onClosed=onClosed;extensionName=name;extensionId=id;ownerWindow=owner;
        Purpose=purpose??(role=="popup"?ExtensionPagePurpose.ActionPopup:ExtensionPagePurpose.ManifestOptions);
        var actionWidget=Purpose==ExtensionPagePurpose.ActionPopup;
        Title=name+(actionWidget?" — Extension popup":Purpose==ExtensionPagePurpose.BrowserPopup?" — Extension window":" — Extension options");
        root.RequestedTheme=ElementTheme.Light;root.Background=new SolidColorBrush(Microsoft.UI.Colors.White);
        if(!actionWidget){
            root.RowDefinitions.Add(new RowDefinition{Height=GridLength.Auto});root.RowDefinitions.Add(new RowDefinition());
            var top=new Grid{Margin=new Thickness(12,6,12,6),ColumnSpacing=8};top.ColumnDefinitions.Add(new ColumnDefinition());top.ColumnDefinitions.Add(new ColumnDefinition{Width=GridLength.Auto});
            top.Children.Add(new TextBlock{Text=name,VerticalAlignment=VerticalAlignment.Center,TextTrimming=TextTrimming.CharacterEllipsis});Grid.SetColumn(close,1);top.Children.Add(close);root.Children.Add(top);
            Grid.SetRow(viewport,1);
        }
        // A toolbar popup is content-only. The browser toolbar identifies its
        // owner; document-window controls belong only to persistent editors.
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(root,name+" extension popup");
        root.Children.Add(viewport);Content=root;
        hwnd=WinRT.Interop.WindowNative.GetWindowHandle(this);
        close.Click+=(_,_)=>BeginUserClose();
        root.PreviewKeyDown+=(_,args)=>{if(HandleCloseShortcut((uint)args.Key,(NativeWindow.GetKeyState(0x11)&0x8000)!=0))args.Handled=true;};
        root.LayoutUpdated+=(_,_)=>UpdateBounds();root.Loaded+=(_,_)=>{UpdateBounds();PumpDialogs();};
        Activated+=(_,args)=>{
            active=args.WindowActivationState!=WindowActivationState.Deactivated;
            if(!active){if(actionWidget && activated)DispatcherQueue.TryEnqueue(()=>{if(!ended && !active)ForceClose();});}
            else {activated=true;BrowserActivated?.Invoke();DispatcherQueue.TryEnqueue(()=>{if(!ended && active && page!=null && activeRequest==null)host.FocusExtensionPage(page);});}
        };
        AppWindow.Closing+=(_,args)=>{
            if(permitClose || ended)return;
            if(Purpose==ExtensionPagePurpose.BrowserPopup){args.Cancel=true;BeginUserClose();}
            else Release();
        };
        Closed+=(_,_)=>{
            destroyed=true;Release();
            if(acceptedClose)closeCompletion?.TrySetResult();else closeCompletion?.TrySetCanceled();
            closeCompletion=null;
            if(actionWidget && returnActionFocus)DispatcherQueue.TryEnqueue(()=>host.ExtensionActionReturnFocus?.Invoke(extensionId));
        };
        try {
            NativeWindow.SetWindowLongPtr(hwnd,-8,owner);surface=NativeWindow.CreateContainer(hwnd);
            if(Purpose==ExtensionPagePurpose.BrowserPopup)PlaceBrowserPopup(owner,width??800,height??600);
            else if(actionWidget){
                // WinUI still needs an owned native host for WebKit's HWND.
                // Its presenter is a transient toolbar panel, with none of the
                // caption, resize or task-switcher affordances of an editor.
                if(AppWindow.Presenter is OverlappedPresenter presenter){
                    presenter.SetBorderAndTitleBar(false,false);
                    presenter.IsResizable=false;presenter.IsMinimizable=false;presenter.IsMaximizable=false;
                }
                AppWindow.IsShownInSwitchers=false;
                ExtensionPopupChrome.ConfigurePanel(hwnd,surface);
                PlaceActionPopup();
            } else {
                AppWindow.Resize(new SizeInt32(900,720));
                if(NativeWindow.GetWindowRect(owner,out var ownerRect))AppWindow.Move(new PointInt32(Math.Max(0,ownerRect.Right-920),Math.Max(0,ownerRect.Top+105)));
            }
            // Install dialog/accepted-close hooks before Navigate can create a
            // script endpoint. A logical popup is registered by the factory,
            // not by pretending this privileged view is ordinary content.
            page=host.CreateExtensionPage(id,url,prefix,epoch,role,surface,logicalTabId:logicalTabId,windowId:windowId,purpose:Purpose,configureBeforeNavigate:created=>{
                page=created;
                created.ExtensionSurfaceClose=AcceptNativeClose;
                created.ExtensionSurfaceShortcut=HandleCloseShortcut;
                created.ExtensionFocusTraversal=_=>DispatcherQueue.TryEnqueue(()=>{
                    if(ended || activeRequest!=null)return;
                    if(actionWidget){returnActionFocus=true;BeginUserClose();}else close.Focus(FocusState.Programmatic);
                });
                if(Purpose==ExtensionPagePurpose.BrowserPopup){created.ExtensionSurfaceDialog=QueueDialog;created.ExtensionSurfaceCloseCancelled=CancelClose;created.ExtensionSurfaceRequestsCancelled=CancelDialogs;}
                beforeNavigate?.Invoke(this);
            });
            if(actionWidget){
                ExtensionPopupChrome.ConfigureWebView(page.NativeViewWindow);
                SeedActionSurfaceBounds();
            }
        }catch {permitClose=true;Release();base.Close();throw;}
    }

    internal ExtensionBrowserWindow Snapshot(int id)=>ended?throw new InvalidOperationException("The extension window is no longer open."):ExtensionWindowFacts.Snapshot(AppWindow,hwnd,id,"popup");
    internal void Show()
    {
        if(ended)throw new InvalidOperationException("The extension window is no longer open.");
        if(Purpose==ExtensionPagePurpose.ActionPopup){
            actionShowRequested=true;
            if(popupLayout==null)popupLayout=host.ObserveExtensionPopupLayout(page!,ApplyPopupLayout);
            if(actionContentReady)PresentActionPopup();
            else if(popupRevealDeadline==null){
                // One bounded initial fallback, never a layout polling lane.
                // Normally the document observer supplies its first ready size
                // before the panel is visible, avoiding a blank oversized sheet.
                popupRevealDeadline=DispatcherQueue.CreateTimer();popupRevealDeadline.IsRepeating=false;popupRevealDeadline.Interval=TimeSpan.FromSeconds(2);
                popupRevealDeadline.Tick+=PopupRevealDeadlineTick;
                popupRevealDeadline.Start();
            }
            return;
        }
        if(AppWindow.Presenter is OverlappedPresenter {State:OverlappedPresenterState.Minimized} presenter)presenter.Restore();
        Activate();UpdateBounds();
    }
    private void ApplyPopupLayout(ExtensionPopupLayout layout)
    {
        if(ended || page is not {Closed:false,RendererTerminated:false} || !layout.Ready || layout.DocumentGeneration!=page.DocumentGeneration)return;
        if(!double.IsFinite(layout.CssWidth) || !double.IsFinite(layout.CssHeight) || layout.CssWidth<=0 || layout.CssHeight<=0)return;
        actionPaint.Observe(layout.DocumentGeneration,layout.HasControls);
        actionCssWidth=layout.CssWidth;actionCssHeight=layout.CssHeight;actionContentReady=true;StopPopupRevealDeadline();
        if(ExtensionPopupContentLayout.Background(layout.Background) is {} background)root.Background=new SolidColorBrush(background);
        if(!actionShowRequested)return;
        if(!actionPresented)PresentActionPopup();
        else {PlaceActionPopup();UpdateBounds();}
    }
    private void PresentActionPopup()
    {
        if(ended || !actionShowRequested || !actionContentReady || page is not {Closed:false,RendererTerminated:false})return;
        PlaceActionPopup();actionPresented=true;Activate();UpdateBounds();
    }
    private void RefreshActionPresentation()
    {
        if(ended || !actionPresented || Purpose!=ExtensionPagePurpose.ActionPopup
            || page is not {Closed:false,RendererTerminated:false} || viewport.ActualWidth<=1 || viewport.ActualHeight<=1
            || !NativeWindow.IsWindowVisible(page.NativeViewWindow))return;
        var current=page;var generation=current.DocumentGeneration;var nativePage=current.Page;var view=current.NativeViewWindow;
        if(actionPaint.Request(generation)==ExtensionPopupPaintPhase.None)return;
        // Latch the milestone before native calls can reenter layout. A newer
        // milestone can supersede this request without an old callback painting
        // the new document. Controls already present coalesce with the initial.
        var serial=++actionPresentationSerial;
        bool LiveView()=>!ended && !current.Closed && !current.RendererTerminated && ReferenceEquals(page,current)
            && current.Page==nativePage && current.NativeViewWindow==view;
        bool Current()=>LiveView() && current.DocumentGeneration==generation && actionPresentationSerial==serial;
        try{
            if(!actionPresentationRequested){
                // Windows tracks engine visibility through the child's own
                // WM_SHOWWINDOW. Do this once per window, never on later content.
                actionPresentationRequested=true;WK.ShowWindow(view,0);
                // Restore this same live view even if hiding it reentered a
                // document change; only the repaint belongs to the old phase.
                if(!LiveView())return;
                WK.ShowWindow(view,5);
                if(!Current())return;
                Log.Write("Extension popup native visibility refreshed tab="+current.Id);
            }
            if(!Current())return;
            var previous=popupPresentation;popupPresentation=null;previous?.Dispose();
            if(!Current())return;
            popupPresentation=host.RefreshFirstExtensionPopupPresentation(current);
        }
        catch(Exception error){Log.Write("Extension popup presentation: "+error.GetType().Name);}
    }
    private void PopupRevealDeadlineTick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender,object args)
    {
        StopPopupRevealDeadline();
        if(!ended && !actionContentReady && page is {Closed:false,RendererTerminated:false}){
            actionContentReady=true;actionPaint.Observe(page.DocumentGeneration,false);PresentActionPopup();
        }
    }
    private void StopPopupRevealDeadline()
    {
        var deadline=popupRevealDeadline;popupRevealDeadline=null;
        if(deadline==null)return;
        deadline.Stop();deadline.Tick-=PopupRevealDeadlineTick;
    }
    private void SeedActionSurfaceBounds()
    {
        if(page==null || surface==IntPtr.Zero)return;
        var factor=ExtensionWindowFacts.Scale(hwnd);var size=ActionPopupSizing.ContentClientSize(actionCssWidth,actionCssHeight,factor);
        NativeWindow.SetWindowPos(surface,IntPtr.Zero,0,0,size.Width,size.Height,0x10);
        host.SetExtensionSurfaceBounds(page,0,0,size.Width,size.Height,factor);
        // The owning window remains hidden. Its real view still needs a useful
        // viewport so layout can be measured before first activation/XamlRoot.
        WK.ShowWindow(surface,5);
    }
    private void PlaceActionPopup()
    {
        var area=ActionPopupSizing.WorkArea(ownerWindow);
        // Move only while hidden to establish DPI. Later content changes keep
        // the visible panel anchored instead of jumping through a monitor corner.
        if(!actionMonitorPlaced){actionMonitorPlaced=true;AppWindow.Move(new PointInt32(area.X,area.Y));}
        var factor=ExtensionWindowFacts.Scale(hwnd);var client=ActionPopupSizing.ContentClientSize(actionCssWidth,actionCssHeight,factor);
        AppWindow.ResizeClient(new SizeInt32(client.Width,client.Height));
        PopupPixelRect? owner=null;
        if(NativeWindow.GetWindowRect(ownerWindow,out var rect))owner=new(rect.Left,rect.Top,checked(rect.Right-rect.Left),checked(rect.Bottom-rect.Top));
        var anchor=host.ExtensionActionAnchor?.Invoke(extensionId);
        var outer=AppWindow.Size;var placed=ActionPopupSizing.Place(area,owner,new(outer.Width,outer.Height),factor,anchor);
        AppWindow.MoveAndResize(new RectInt32(placed.X,placed.Y,placed.Width,placed.Height));
    }
    private void PlaceBrowserPopup(IntPtr owner,int cssWidth,int cssHeight)
    {
        if(cssWidth<=0 || cssHeight<=0)throw new ArgumentOutOfRangeException(nameof(cssWidth));
        var area=DisplayArea.GetFromWindowId(Microsoft.UI.Win32Interop.GetWindowIdFromWindow(owner),DisplayAreaFallback.Nearest)?.WorkArea??throw new InvalidOperationException("The owning display is unavailable.");
        if(area.Width<=0 || area.Height<=0)throw new InvalidOperationException("The owning display has no usable area.");
        // Move onto the owner's monitor before querying the new HWND's actual
        // DPI. AppWindow sizes are physical outer-frame pixels, not CSS pixels.
        AppWindow.Move(new PointInt32(area.X,area.Y));
        var factor=ExtensionWindowFacts.Scale(hwnd);
        var width=Math.Clamp(ExtensionWindowFacts.Physical(cssWidth,factor),1,area.Width);
        var height=Math.Clamp(ExtensionWindowFacts.Physical(cssHeight,factor),1,area.Height);
        var left=area.X+(area.Width-width)/2;var top=area.Y+(area.Height-height)/2;
        if(NativeWindow.GetWindowRect(owner,out var ownerRect)){
            left=Math.Clamp(ownerRect.Right-width-ExtensionWindowFacts.Physical(20,factor),area.X,area.X+area.Width-width);
            top=Math.Clamp(ownerRect.Top+ExtensionWindowFacts.Physical(80,factor),area.Y,area.Y+area.Height-height);
        }
        AppWindow.MoveAndResize(new RectInt32(left,top,width,height));
    }
    private bool HandleCloseShortcut(uint key,bool control)
    {
        var escape=key==0x1B && Purpose!=ExtensionPagePurpose.BrowserPopup;
        var closeKey=control && key==0x57 || key==0x73 && (NativeWindow.GetKeyState(0x12)&0x8000)!=0;
        if(!escape && !closeKey)return false;
        if(Purpose==ExtensionPagePurpose.ActionPopup)returnActionFocus=true;
        DispatcherQueue.TryEnqueue(()=>{if(!ended)BeginUserClose();});return true;
    }
    private async void BeginUserClose()
    {
        if(ended)return;
        if(Purpose!=ExtensionPagePurpose.BrowserPopup){ForceClose();return;}
        try{await RequestCloseAsync();}catch(OperationCanceledException){ }catch(Exception error){Log.Write("Extension window close failed: "+error.GetType().Name);}
    }
    internal Task RequestCloseAsync()
    {
        if(!DispatcherQueue.HasThreadAccess)throw new InvalidOperationException("Extension window close belongs to its dispatcher.");
        if(ended || page==null || page.Closed)throw new InvalidOperationException("The extension window is no longer open.");
        if(closeCompletion!=null)return closeCompletion.Task;
        var completion=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);closeCompletion=completion;close.IsEnabled=false;
        try{if(host.TryClose(page))AcceptNativeClose();}
        catch(Exception error){closeCompletion=null;close.IsEnabled=true;completion.TrySetException(error);}
        return completion.Task;
    }
    private void CancelClose()
    {
        if(ended || closeCompletion==null)return;
        var pending=closeCompletion;closeCompletion=null;close.IsEnabled=true;pending.TrySetCanceled();
    }
    private void AcceptNativeClose()
    {
        if(ended)return;
        acceptedClose=true;permitClose=true;Release();
        try{base.Close();}catch(Exception error){closeCompletion?.TrySetException(error);closeCompletion=null;Log.Write("Accepted extension window destruction failed: "+error.GetType().Name);}
    }
    internal void ForceClose()
    {
        if(ended || destroyed)return;
        permitClose=true;acceptedClose=false;closeCompletion?.TrySetCanceled();closeCompletion=null;
        Release();base.Close();
    }
    private void UpdateBounds()
    {
        if(ended || page==null || page.Closed || root.XamlRoot==null)return;
        var factor=root.XamlRoot.RasterizationScale;var rect=viewport.TransformToVisual(root).TransformBounds(new Windows.Foundation.Rect(0,0,viewport.ActualWidth,viewport.ActualHeight));
        var x=(int)Math.Round(rect.Left*factor);var y=(int)Math.Round(rect.Top*factor);var width=Math.Max(1,(int)Math.Round(rect.Width*factor));var height=Math.Max(1,(int)Math.Round(rect.Height*factor));
        var bounds=(x,y,width,height,factor);
        if(bounds!=lastBounds){lastBounds=bounds;NativeWindow.SetWindowPos(surface,IntPtr.Zero,x,y,width,height,0x10);host.SetExtensionSurfaceBounds(page,0,0,width,height,factor);}
        // An owning XAML dialog must cover the real native surface; suppress
        // only this window's container, never the main page or another editor.
        var show=activeRequest==null && (Purpose!=ExtensionPagePurpose.ActionPopup || actionContentReady);if(surfaceShown!=show){WK.ShowWindow(surface,show?5:0);surfaceShown=show;}
        if(show)RefreshActionPresentation();
    }
    private void QueueDialog(ScriptDialogRequest request)
    {
        if(request.IsCompleted)return;
        if(ended || Purpose!=ExtensionPagePurpose.BrowserPopup || page==null || request.Tab!=page || request.DocumentGeneration!=page.DocumentGeneration || page.Closed || page.RendererTerminated || dialogs.Count>=16){request.Complete(false);return;}
        // Explicit close intent may originate from the main owner. Put its
        // actual dirty child in front so the decision is not hidden behind it.
        if(request.IsCloseNegotiation && !IsActive)Show();
        dialogs.Add(request);PumpDialogs();
    }
    private async void PumpDialogs()
    {
        if(ended || dialogPumpRunning || root.XamlRoot==null)return;
        dialogPumpRunning=true;
        try{
            foreach(var stale in dialogs.Where(value=>value.IsCompleted || value.Tab!=page || value.DocumentGeneration!=page?.DocumentGeneration).ToArray()){
                dialogs.Remove(stale);if(!stale.IsCompleted)stale.Complete(false);
            }
            while(!ended && page is {Closed:false}){
                var request=dialogs.FirstOrDefault(value=>!value.IsCompleted && value.Tab==page && value.DocumentGeneration==page.DocumentGeneration);
                if(request==null)break;
                dialogs.Remove(request);activeRequest=request;UpdateBounds();
                try{var answer=await ShowDialog(request);if(!request.IsCompleted)request.Complete(answer.Accepted,answer.Text);}
                catch(Exception error){Log.Write("Extension window dialog failed: "+error.GetType().Name);if(!request.IsCompleted)request.Complete(false);}
                finally{activeDialog=null;activeRequest=null;UpdateBounds();if(!ended && IsActive && page is {Closed:false})host.FocusExtensionPage(page);}
            }
        }catch(Exception error){Log.Write("Extension window dialog queue failed: "+error.GetType().Name);CancelDialogs();}
        finally{dialogPumpRunning=false;dialogs.RemoveAll(value=>value.IsCompleted);}
    }
    private async Task<ScriptDialogAnswer> ShowDialog(ScriptDialogRequest request)
    {
        if(request.IsCompleted || root.XamlRoot==null)return new(false);
        var beforeUnload=request.Kind==ScriptDialogKind.BeforeUnload;
        var content=new StackPanel{Spacing=12,MinWidth=240,MaxWidth=520};
        content.Children.Add(new TextBlock{Text="Extension: "+extensionName,TextWrapping=TextWrapping.Wrap});
        content.Children.Add(new TextBlock{Text="Requesting page: "+request.Origin,TextWrapping=TextWrapping.Wrap});
        var message=beforeUnload?"Changes you made may not be saved.":request.Message;if(message.Length>8192)message=message[..8192]+"…";
        content.Children.Add(new ScrollViewer{MaxHeight=260,Content=new TextBlock{Text=message,TextWrapping=TextWrapping.Wrap}});
        TextBox? prompt=null;
        if(request.Kind==ScriptDialogKind.Prompt){prompt=new TextBox{Text=request.DefaultText,PlaceholderText="Your response"};Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(prompt,"Your response");content.Children.Add(prompt);}
        var dialog=new ContentDialog{XamlRoot=root.XamlRoot,Content=content,Title=beforeUnload?"Leave this page?":request.Kind==ScriptDialogKind.Alert?"This extension page says":request.Kind==ScriptDialogKind.Confirm?"This extension page asks":"This extension page requests input",PrimaryButtonText=beforeUnload?"Leave":"OK",CloseButtonText=request.Kind==ScriptDialogKind.Alert?"":beforeUnload?"Stay":"Cancel",DefaultButton=request.Kind==ScriptDialogKind.Alert?ContentDialogButton.Primary:ContentDialogButton.Close};
        activeDialog=dialog;var result=await dialog.ShowAsync();return new(result==ContentDialogResult.Primary,result==ContentDialogResult.Primary?prompt?.Text:null);
    }
    private void CancelDialogs()
    {
        activeDialog?.Hide();if(activeRequest is {IsCompleted:false})activeRequest.Complete(false);
        foreach(var request in dialogs.ToArray())if(!request.IsCompleted)request.Complete(false);dialogs.Clear();
    }
    private void Release()
    {
        if(ended)return;ended=true;BrowserActivated=null;actionPaint.End();actionPresentationSerial++;
        StopPopupRevealDeadline();
        var presentation=popupPresentation;popupPresentation=null;
        try{presentation?.Dispose();}catch(Exception error){Log.Write("Extension popup presentation cleanup failed: "+error.GetType().Name);}
        var layout=popupLayout;popupLayout=null;
        try{layout?.Dispose();}catch(Exception error){Log.Write("Extension popup layout cleanup failed: "+error.GetType().Name);}
        // Retire endpoint/logical IDs before native destruction. Revocation
        // callbacks may reenter ForceClose, so ended is already latched.
        try{onClosed();}catch(Exception error){Log.Write("Extension window authority cleanup failed: "+error.GetType().Name);}
        try{
            CancelDialogs();
            if(page is {} current){page=null;current.ExtensionSurfaceClose=null;current.ExtensionSurfaceShortcut=null;current.ExtensionFocusTraversal=null;current.ExtensionSurfaceDialog=null;current.ExtensionSurfaceCloseCancelled=null;current.ExtensionSurfaceRequestsCancelled=null;host.CloseExtensionPage(current);}
        }catch(Exception error){Log.Write("Extension window native cleanup failed: "+error.GetType().Name);}
        finally{if(surface!=IntPtr.Zero){WK.DestroyWindow(surface);surface=IntPtr.Zero;}}
    }
}
