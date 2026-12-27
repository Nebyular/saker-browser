using System.Diagnostics;
using System.Text.Json;

namespace SakerBrowser.Extensions;

internal sealed partial class ExtensionRuntimeCoordinator
{
    private sealed record OwnedPopup(InstalledExtension Owner,ExtensionResourceServer Server,string Epoch,int WindowId,int TabId)
    {internal ExtensionPagePurpose Purpose=>ExtensionPagePurpose.BrowserPopup;internal bool Published;}
    private sealed record WindowIntent(InstalledExtension Owner,Endpoint Sender,string Method,JsonElement Arguments,long Expires,NativeCreationLease Creation);
    private IExtensionWindowBrowser? windowBrowser;
    private readonly Dictionary<int,OwnedPopup> ownedPopups=[];
    private readonly Dictionary<string,WindowIntent> windowIntents=[];
    private int nextWindowId=1;

    internal void AttachWindows(IExtensionWindowBrowser windows)
    {
        if(windowBrowser!=null && !ReferenceEquals(windowBrowser,windows))throw new InvalidOperationException("The browser window host is already attached.");
        windowBrowser=windows;
    }
    private bool TrustedOwnedUi(Endpoint endpoint)=>ownedPopups.TryGetValue(endpoint.WindowId,out var popup)
        && popup.Owner.Id==endpoint.Id && HasPopupOwner(popup) && popup.Epoch==endpoint.Epoch && endpoint.Role=="options"
        && endpoint.TabId==popup.TabId && endpoint.Url.StartsWith(popup.Server.BaseUrl,StringComparison.Ordinal);
    private OwnedPopup? PopupTab(int id)=>ownedPopups.Values.FirstOrDefault(popup=>popup.TabId==id);
    private bool HasPopupOwner(OwnedPopup popup)=>bridge.CreationWorkIsCurrent && manager.Installed.Any(extension=>ReferenceEquals(extension,popup.Owner) && extension.Enabled && extension.Unsupported.Length==0);
    private static JsonElement WindowObject(JsonElement args,string name)
    {
        var value=Value(args,name);if(value.ValueKind!=JsonValueKind.Object)throw new ArgumentException("Expected window properties.");return value;
    }
    private static int PopupDimension(JsonElement properties,string name,int fallback)
    {
        if(!properties.TryGetProperty(name,out var value))return fallback;
        if(value.ValueKind!=JsonValueKind.Number || !value.TryGetInt32(out var dimension) || dimension is <100 or >4096)throw new ArgumentException("Popup dimensions must be integers from 100 to 4096 CSS pixels.");
        return dimension;
    }
    private static string PopupUrlArgument(JsonElement properties)
    {
        if(!properties.TryGetProperty("url",out var value) || value.ValueKind!=JsonValueKind.String || value.GetString() is not {Length:>0 and <=8192} url || url.Any(char.IsControl))throw new ArgumentException("A packaged popup URL is required.");
        return url;
    }
    private object? DispatchWindows(Endpoint sender,string method,JsonElement args)
    {
        if(windowBrowser==null || browser==null || sender.Role=="content")throw new UnauthorizedAccessException("Window APIs require an extension page and native window host.");
        if(method=="windows.listen")return ListenWindowLifecycle(sender,args);
        if(method is "windows.get" or "windows.getAll" or "windows.getCurrent" or "windows.getLastFocused")ValidateWindowQuery(method,args);
        else if(method=="windows.create") {
            Keys(args,"createData");var properties=WindowObject(args,"createData");Keys(properties,"type","url","width","height","focused");
            if(Text(properties,"type")!="popup")throw new NotSupportedException("Only owned package popup windows are implemented.");
            _=PopupUrlArgument(properties);_=PopupDimension(properties,"width",800);_=PopupDimension(properties,"height",600);
            if(properties.TryGetProperty("focused",out var focused) && focused.ValueKind!=JsonValueKind.True)throw new NotSupportedException("Only focused popup creation is implemented.");
        } else if(method=="windows.update") {
            Keys(args,"windowId","updateInfo");if(Integer(args,"windowId",0)<=0)throw new ArgumentException("A live window ID is required.");
            var properties=WindowObject(args,"updateInfo");Keys(properties,"focused");
            if(!properties.TryGetProperty("focused",out var focused) || focused.ValueKind!=JsonValueKind.True)throw new NotSupportedException("Only focused:true window updates are implemented.");
        } else throw new NotSupportedException("This window API is not implemented.");
        RequirePendingSpace(sender);
        if(windowIntents.Count>=128)throw new InvalidOperationException("Too many extension window operations.");
        var owner=EnabledExtension(sender.Id);var request=Token();var expires=Stopwatch.GetTimestamp()+IdleTicks;
        pending[request]=new(sender,expires){DiagnosticName=StartupDiagnosticOperation(method)};
        // This admitted browser intent has its own lifetime. Dark Reader closes
        // its action popup immediately after create/update without awaiting it.
        // Endpoint retirement can drop the reply, but cannot retract the intent.
        windowIntents[request]=new(owner,sender,method,args.Clone(),expires,sender.NativeCreation?.CreationLease??throw new UnauthorizedAccessException());
        Queue(()=>RunWindowIntent(request));return new {pendingId=request};
    }
    private void RunWindowIntent(string request)
    {
        if(!windowIntents.Remove(request,out var intent))return;
        try {
            if(disposed || !bridge.CreationWorkIsCurrent || !bridge.IsCurrentCreationLease(intent.Creation) || windowBrowser==null || Stopwatch.GetTimestamp()>=intent.Expires || !manager.Installed.Any(extension=>ReferenceEquals(extension,intent.Owner) && extension.Enabled && extension.Unsupported.Length==0))throw new OperationCanceledException("The popup operation is no longer current.");
            object result=intent.Method switch {
                "windows.create"=>CreateOwnedPopup(intent.Owner,WindowObject(intent.Arguments,"createData")),
                "windows.update"=>FocusOwnedWindow(intent.Owner.Id,Integer(intent.Arguments,"windowId",0)),
                _=>ReadWindowQuery(intent.Owner,intent.Sender,intent.Method,intent.Arguments)
            };
            Reply(request,result,null);
        }catch(Exception error){if(!disposed)Reply(request,null,error is UnauthorizedAccessException?"The window is not available to this extension.":error.Message,failure:PendingFailureForException(error));}
    }
    private object CreateOwnedPopup(InstalledExtension owner,JsonElement properties)
    {
        if(windowBrowser==null || host.CanShowExtensionUi?.Invoke()!=true)throw new InvalidOperationException("Extension windows are unavailable during another browser interaction.");
        if(OwnedUiSurfaceCount>=32)throw new InvalidOperationException("Too many extension UI surfaces.");
        var path=PopupPath(owner.Id,PopupUrlArgument(properties))!;
        var suffix=path.IndexOfAny(['?','#']);var resource=suffix<0?path:path[..suffix];
        if(Path.GetExtension(resource).ToLowerInvariant() is not (".html" or ".htm"))throw new NotSupportedException("The popup must be an existing packaged HTML page.");
        var server=Server(owner.Id);var windowId=checked(++nextWindowId);var tabId=host.ReserveExtensionTabId();
        var popup=new OwnedPopup(owner,server,Token(),windowId,tabId);ownedPopups.Add(windowId,popup);
        try {
            // Authority/identity exists before CreatePopup binds the real page
            // and navigates it. Native UI registration consumes this reservation.
            windowBrowser.CreatePopup(new(owner.Id,owner.Name,server.ResourceUrl(path),server.BaseUrl,popup.Epoch,windowId,tabId,PopupDimension(properties,"width",800),PopupDimension(properties,"height",600)),()=>RetireOwnedPopup(windowId,popup.Epoch));
            if(!ownedPopups.TryGetValue(windowId,out var current) || !ReferenceEquals(current,popup))throw new OperationCanceledException("The popup closed during creation.");
            var tab=OwnedPopupTab(popup);var nativeWindow=windowBrowser.GetWindow(windowId);var value=WindowValue(owner.Id,nativeWindow,tab);
            popup.Published=true;QueueBrowserEvent("onCreated",[tab],owner);
            QueueBrowserEvent("windows.onCreated",[nativeWindow],owner);return value;
        } catch {
            RetireOwnedPopup(windowId,popup.Epoch);
            try{windowBrowser.ForceClosePopup(windowId);}catch(Exception error){Log.Write("Popup creation cleanup: "+error.GetType().Name);}
            throw;
        } finally {host.ReleaseReservedExtensionTabId(tabId);}
    }
    private ExtensionBrowserTab OwnedPopupTab(OwnedPopup popup)
    {
        if(windowBrowser==null || !HasPopupOwner(popup))throw new KeyNotFoundException("The tab is no longer open.");
        var tab=windowBrowser.GetPopupTab(popup.WindowId);
        if(tab.Id!=popup.TabId || tab.WindowId!=popup.WindowId)throw new InvalidOperationException("The native popup identity does not match its logical registration.");
        return tab;
    }
    private object FocusOwnedWindow(string ownerId,int id)
    {
        if(windowBrowser==null || id!=1 && (!ownedPopups.TryGetValue(id,out var popup) || popup.Owner.Id!=ownerId || !HasPopupOwner(popup)))throw new KeyNotFoundException("The window is not available to this extension.");
        // A popup must not come forward over a browser question or another interaction.
        if(id!=1 && host.CanShowExtensionUi?.Invoke()!=true)throw new InvalidOperationException("Extension windows are unavailable during another browser interaction.");
        var window=windowBrowser.Focus(id);if(window.Id!=id)throw new InvalidOperationException("The native focus result does not match its logical window.");
        return WindowValue(ownerId,window);
    }
    private Dictionary<string,object?> WindowValue(string ownerId,ExtensionBrowserWindow window,ExtensionBrowserTab? tab=null)
    {
        if(tab!=null && (window.Id!=tab.WindowId || window.Type!="popup"))throw new InvalidOperationException("The native popup window snapshot is inconsistent.");
        var value=new Dictionary<string,object?>{{"id",window.Id},{"type",window.Type},{"focused",window.Focused},{"left",window.Left},{"top",window.Top},{"width",window.Width},{"height",window.Height},{"state",window.State},{"alwaysOnTop",window.AlwaysOnTop},{"incognito",false}};
        if(tab!=null)value["tabs"]=new[]{TabValue(ownerId,tab)};return value;
    }
    private void RetireOwnedPopup(int windowId,string epoch)
    {
        if(!ownedPopups.TryGetValue(windowId,out var popup) || popup.Epoch!=epoch)return;
        ownedPopups.Remove(windowId);
        foreach(var endpoint in endpoints.Values.Where(endpoint=>endpoint.Id==popup.Owner.Id && endpoint.Epoch==epoch).ToArray()){endpoints.Remove(endpoint.DocumentId);RemoveEndpoint(endpoint);}
        if(popup.Published){
            QueueBrowserEvent("onRemoved",[popup.TabId,new {windowId=popup.WindowId,isWindowClosing=true}],popup.Owner);
            QueueBrowserEvent("windows.onRemoved",[popup.WindowId],popup.Owner);
        }
        SignalContentChanged();Log.Write("Extension browser popup retired window="+windowId+" tab="+popup.TabId);
    }
    private void ForceCloseOwnedPopup(OwnedPopup popup)
    {
        RetireOwnedPopup(popup.WindowId,popup.Epoch);
        try{windowBrowser?.ForceClosePopup(popup.WindowId);}catch(Exception error){Log.Write("Popup forced teardown: "+error.GetType().Name);}
    }
    internal async Task RequestCloseOwnedPopupsAsync()
    {
        // Main-owner HWND destruction must not bypass a dirty persistent child.
        // Earlier accepted children may close before a later Stay cancels shutdown.
        foreach(var popup in ownedPopups.Values.ToArray())if(ownedPopups.TryGetValue(popup.WindowId,out var current) && ReferenceEquals(current,popup) && windowBrowser!=null)await windowBrowser.ClosePopupAsync(popup.WindowId);
    }
    private void ReconcileWindows(Dictionary<string,InstalledExtension> enabled)
    {
        foreach(var popup in ownedPopups.Values.Where(popup=>!enabled.TryGetValue(popup.Owner.Id,out var owner) || !ReferenceEquals(owner,popup.Owner)).ToArray())ForceCloseOwnedPopup(popup);
        foreach(var pair in windowIntents.Where(pair=>!enabled.TryGetValue(pair.Value.Owner.Id,out var owner) || !ReferenceEquals(owner,pair.Value.Owner)).ToArray()){windowIntents.Remove(pair.Key);Reply(pair.Key,null,"The popup operation was cancelled.");}
    }
    private void DisposeWindows()
    {
        windowIntents.Clear();foreach(var popup in ownedPopups.Values.ToArray())ForceCloseOwnedPopup(popup);windowBrowser=null;
    }
}
