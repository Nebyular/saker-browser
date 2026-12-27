using System.Diagnostics;
using System.Text.Json;

namespace SakerBrowser.Extensions;

internal sealed record ExtensionActionView(string Id,string Name,string Title,string Popup,string Badge,int[] Color,string? IconUrl,int[] TextColor,string? IconPath);

internal sealed partial class ExtensionRuntimeCoordinator
{
    private sealed class ActionState {internal string? Title,Popup,Badge;internal int[]? Color,TextColor;internal Dictionary<int,string>? Icons;}
    private sealed class HostedPage(string id,string role,string epoch,ExtensionResourceServer server,ExtensionPagePurpose purpose)
    {internal readonly string Id=id,Role=role,Epoch=epoch;internal readonly ExtensionResourceServer Server=server;internal readonly ExtensionPagePurpose Purpose=purpose;internal ExtensionPageWindow? Window;internal ExtensionStartupWorkDiagnostics.Window? StartupWork;}
    private readonly Dictionary<(string Id,int Tab),ActionState> actionStates=[];
    private readonly Dictionary<string,HostedPage> uiPages=[];
    private readonly HashSet<Endpoint> actionListeners=[];
    private readonly HashSet<string> backgroundActionInterests=[];
    private readonly HashSet<string> actionDispatching=[];
    private bool actionsAttached;
    internal void AttachActions()
    {
        actionsAttached=true;UpdateRuntimeCapabilities();Queue(Reconcile);Queue(()=>host.ExtensionActionsChanged?.Invoke());
    }
    private InstalledExtension EnabledExtension(string id){bridge.RequireCurrentCreationWork();return manager.Installed.Single(value=>value.Id==id && value.Enabled && value.Unsupported.Length==0);}
    private bool TrustedUi(Endpoint endpoint)=>TrustedOwnedBrowserTab(endpoint) || TrustedOwnedUi(endpoint) || uiPages.TryGetValue(endpoint.Epoch,out var page) && page.Id==endpoint.Id && page.Role==endpoint.Role && endpoint.Url.StartsWith(page.Server.BaseUrl,StringComparison.Ordinal);
    private ActionState State(string id,int tab)=>actionStates.GetValueOrDefault((id,tab))??new();
    private ExtensionActionView ActionView(InstalledExtension extension,int tab)
    {
        var defaults=extension.Action??throw new InvalidOperationException("This extension has no toolbar action.");var global=State(extension.Id,-1);var local=State(extension.Id,tab);
        var popup=local.Popup??global.Popup??defaults.DefaultPopup??"";var server=Server(extension.Id);
        var icons=local.Icons??global.Icons;
        var icon=icons!=null?SelectActionIcon(icons):defaults.DefaultIcons.Where(pair=>SupportedActionIcon(pair.Value)).OrderBy(pair=>pair.Key=="default"?0:Math.Abs(int.Parse(pair.Key)-32)).ThenByDescending(pair=>pair.Key=="default"?0:int.Parse(pair.Key)).Select(pair=>pair.Value).FirstOrDefault();
        var color=local.Color??global.Color??[217,0,0,255];var textColor=local.TextColor??global.TextColor??DefaultBadgeTextColor(color);
        return new(extension.Id,extension.Name,local.Title??global.Title??defaults.DefaultTitle,popup==""?"":server.ResourceUrl(popup),local.Badge??global.Badge??"",color,icon==null?null:server.ResourceUrl(icon),textColor,icon);
    }
    internal IReadOnlyList<ExtensionActionView> ActionViews()
    {
        if(disposed || !actionsAttached)return [];
        // One extension's bad state must not remove the other toolbar buttons.
        var result=new List<ExtensionActionView>();
        foreach(var value in manager.Installed.Where(value=>value.Enabled && value.Unsupported.Length==0 && value.Action!=null))
            try{result.Add(ActionView(value,ActionTabId(value.Id)));}catch(Exception error){Log.Write("Extension action unavailable: "+error.GetType().Name);}
        return result.ToArray();
    }
    private object? DispatchAction(Endpoint sender,string method,JsonElement args)
    {
        if(!actionsAttached || sender.Role=="content")throw new UnauthorizedAccessException("Extension UI APIs require an extension page.");
        if(method=="action.listen") {
            var enabled=Boolean(args,"enabled")??throw new ArgumentException();if(enabled)actionListeners.Add(sender);else actionListeners.Remove(sender);
            if(sender.Role=="background"){if(enabled)backgroundActionInterests.Add(sender.Id);else backgroundActionInterests.Remove(sender.Id);}return null;
        }
        if(method=="runtime.openOptionsPage")return AdmitOptionsIntent(sender,args);
        RequirePendingSpace(sender);
        var request=Token();pending[request]=new(sender,Stopwatch.GetTimestamp()+IdleTicks){DiagnosticName=StartupDiagnosticOperation(method)};var copied=args.Clone();Queue(()=>RunActionOperation(request,sender,method,copied));return new {pendingId=request};
    }
    private object AdmitOptionsIntent(Endpoint sender,JsonElement args)
    {
        Keys(args);
        RequirePendingSpace(sender);
        var owner=EnabledExtension(sender.Id);if(owner.Options==null)throw new InvalidOperationException("This extension has no options page.");
        var lease=sender.NativeCreation?.CreationLease??throw new UnauthorizedAccessException();
        if(!bridge.IsCurrentCreationLease(lease))throw new UnauthorizedAccessException("The extension configuration is no longer current.");
        var request=Token();pending[request]=new(sender,Stopwatch.GetTimestamp()+IdleTicks){DiagnosticName="runtime.openOptionsPage"};
        // An options-opening intent belongs to the admitted package, not its
        // short-lived popup. Closing that popup may drop the reply, but cannot
        // cancel this queued mutation or transfer it to another package epoch.
        if(!TryQueueCreationWork(()=>{
            try{
                if(disposed || !bridge.IsCurrentCreationLease(lease) || !CurrentOwnedPackage(owner))throw new OperationCanceledException("The extension configuration changed.");
                OpenOptionsCore(owner);Reply(request,null,null);
            }catch(Exception error){if(!disposed)Reply(request,null,error.Message,failure:PendingFailureForException(error));}
        },()=>{if(!disposed)Reply(request,null,"The options request was cancelled.");})){
            pending.Remove(request);throw new InvalidOperationException("The options page could not be queued.");
        }
        return new {pendingId=request};
    }
    private void RunActionOperation(string request,Endpoint sender,string method,JsonElement args)
    {
        try {
            if(!pending.ContainsKey(request) || !endpoints.ContainsKey(sender.DocumentId))return;
            var extension=EnabledExtension(sender.Id);object? result=null;
            if(method=="runtime.openOptionsPage")OpenOptionsCore(extension);
            else if(method=="action.getUserSettings")result=ReadActionUserSettings(sender,args);
            else if(method=="action.openPopup") {Keys(Value(args,"options"),"windowId");if(Integer(Value(args,"options"),"windowId",1)!=1)throw new NotSupportedException("Only the current window is supported.");
                // Only the user may replace another extension's open popup.
                if(uiPages.Values.Any(page=>page.Purpose==ExtensionPagePurpose.ActionPopup && page.Id!=extension.Id))throw new InvalidOperationException("Another extension's popup is open.");
                OpenPopup(extension);}
            else {
                if(extension.Action==null)throw new InvalidOperationException("No toolbar action was declared.");
                var details=Value(args,"details");var property=method[(method.IndexOf('.')+1)..];var field=property[3..];var key=field switch{"Title"=>"title","Popup"=>"popup","BadgeText"=>"text","BadgeBackgroundColor" or "BadgeTextColor"=>"color","Icon" when property=="setIcon"=>"path",_=>throw new NotSupportedException()};
                Keys(details,"tabId",key);var tabId=Integer(details,"tabId",-1);if(tabId< -1 || tabId==0)throw new ArgumentException("Invalid tab ID.");if(tabId>0)_=VisibleTab(sender.Id,tabId);
                var view=ActionView(extension,tabId);
                if(property.StartsWith("get",StringComparison.Ordinal))result=field switch{"Title"=>view.Title,"Popup"=>view.Popup,"BadgeText"=>view.Badge,"BadgeBackgroundColor"=>view.Color,"BadgeTextColor"=>view.TextColor,_=>null};
                else if(property.StartsWith("set",StringComparison.Ordinal)) {
                    var value=Value(details,key);var clear=value.ValueKind==JsonValueKind.Null;
                    if(clear && tabId<0 && field is not ("BadgeTextColor" or "Icon"))throw new ArgumentException("Null clears only a tab-specific override.");
                    string? String(int max){if(clear)return null;if(value.ValueKind!=JsonValueKind.String || value.GetString() is not {} text || text.Length>max || text.Contains('\0'))throw new ArgumentException("Invalid action value.");return text;}
                    // Validate the complete new value before allocating or mutating an
                    // override. A bad size-map cannot leave a partially changed icon.
                    object? replacement=field switch{"Title"=>String(1024),"Popup"=>PopupPath(sender.Id,String(8192)),"BadgeText"=>String(64),"BadgeBackgroundColor" or "BadgeTextColor"=>clear?null:BadgeColor(value),"Icon"=>ActionIcons(sender.Id,value),_=>throw new NotSupportedException()};
                    if(!actionStates.TryGetValue((sender.Id,tabId),out var state)){if(actionStates.Count>=4096)throw new InvalidOperationException("Action override quota reached.");actionStates[(sender.Id,tabId)]=state=new();}
                    switch(field){case "Title":state.Title=(string?)replacement;break;case "Popup":state.Popup=(string?)replacement;break;case "BadgeText":state.Badge=(string?)replacement;break;case "BadgeBackgroundColor":state.Color=(int[]?)replacement;break;case "BadgeTextColor":state.TextColor=(int[]?)replacement;break;case "Icon":state.Icons=(Dictionary<int,string>?)replacement;break;}
                    Queue(()=>host.ExtensionActionsChanged?.Invoke());
                }else throw new NotSupportedException();
            }
            Reply(request,result,null);
        }catch(Exception error){Reply(request,null,error is UnauthorizedAccessException?"Extension UI access denied.":error.Message,failure:PendingFailureForException(error));}
    }
    private static bool SupportedActionIcon(string path)=>Path.GetExtension(path).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".gif" or ".bmp" or ".ico" or ".tif" or ".tiff" or ".svg";
    private static string? SelectActionIcon(Dictionary<int,string> icons)=>icons.OrderBy(pair=>Math.Abs(pair.Key-32)).ThenByDescending(pair=>pair.Key).Select(pair=>pair.Value).FirstOrDefault();
    private Dictionary<int,string>? ActionIcons(string id,JsonElement value)
    {
        // Only packaged path icons are admitted. ImageData and external/file/data
        // URLs remain explicit unsupported inputs rather than native UI fetches.
        if(value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)return null;
        string Icon(string? text) {
            if(string.IsNullOrEmpty(text) || text.Length>8192 || text.Contains('\0') || text.IndexOfAny(['?','#'])>=0)throw new ArgumentException("Invalid packaged icon path.");
            var path=PopupPath(id,text)??throw new ArgumentException("Invalid packaged icon path.");
            if(!SupportedActionIcon(path))throw new NotSupportedException("Use a packaged raster or SVG icon.");
            if(manager.ReadResource(id,path).Length>2*1024*1024)throw new InvalidOperationException("The packaged icon exceeds 2 MiB.");
            return path;
        }
        if(value.ValueKind==JsonValueKind.String)return new(){{32,Icon(value.GetString())}};
        if(value.ValueKind!=JsonValueKind.Object)throw new ArgumentException("Icon path must be a string or size map.");
        Dictionary<int,string> result=[];
        foreach(var entry in value.EnumerateObject()) {
            if(result.Count>=16 || !int.TryParse(entry.Name,System.Globalization.NumberStyles.None,System.Globalization.CultureInfo.InvariantCulture,out var size) || size is <1 or >1024 || result.ContainsKey(size) || entry.Value.ValueKind!=JsonValueKind.String)throw new ArgumentException("Invalid icon size map.");
            result.Add(size,Icon(entry.Value.GetString()));
        }
        return result.Count==0?null:result;
    }
    private static int[] DefaultBadgeTextColor(int[] background)
    {
        // Choose the higher WCAG contrast against the actual badge background;
        // composite a translucent badge over white before comparing black/white.
        var alpha=background[3]/255.0;
        double Linear(int channel){var value=(background[channel]*alpha+255*(1-alpha))/255;return value<=0.04045?value/12.92:Math.Pow((value+0.055)/1.055,2.4);}
        var luminance=0.2126*Linear(0)+0.7152*Linear(1)+0.0722*Linear(2);
        return (luminance+0.05)/0.05>=1.05/(luminance+0.05)?[0,0,0,255]:[255,255,255,255];
    }
    private void ResetActionVisualsForNavigation(int tabId)
    {
        foreach(var entry in actionStates.Where(entry=>entry.Key.Tab==tabId)){entry.Value.Icons=null;entry.Value.TextColor=null;}
        if(actionsAttached)Queue(()=>host.ExtensionActionsChanged?.Invoke());
    }
    private string? PopupPath(string id,string? text)
    {
        if(string.IsNullOrEmpty(text))return text;
        if(Uri.TryCreate(text,UriKind.Absolute,out var absolute)) {var prefix=Server(id).BaseUrl;if(!absolute.AbsoluteUri.StartsWith(prefix,StringComparison.Ordinal))throw new ArgumentException("Popup must be a packaged page.");text=Uri.UnescapeDataString(absolute.AbsoluteUri[prefix.Length..]);}
        if(text.Any(char.IsControl))throw new ArgumentException("Popup must be a packaged page.");
        var suffixAt=text.IndexOfAny(['?','#']);var suffix=suffixAt<0?"":text[suffixAt..];var path=ExtensionManager.NormalizeResourcePath(suffixAt<0?text:text[..suffixAt]);_=manager.ReadResource(id,path);return path+suffix;
    }
    private static int[] BadgeColor(JsonElement value)
    {
        if(value.ValueKind==JsonValueKind.Array){var color=value.EnumerateArray().Select(part=>part.GetInt32()).ToArray();if(color.Length is not (3 or 4) || color.Any(part=>part is <0 or >255))throw new ArgumentException("Expected three or four color channels.");return color.Length==3?[..color,255]:color;}
        if(value.ValueKind!=JsonValueKind.String)throw new ArgumentException("Invalid badge color.");var text=value.GetString()!.ToLowerInvariant();
        var named=text switch{"red"=>"#ff0000","blue"=>"#0000ff","green"=>"#008000","black"=>"#000000","white"=>"#ffffff","gray" or "grey"=>"#808080","yellow"=>"#ffff00","orange"=>"#ffa500","purple"=>"#800080","transparent"=>"#00000000",_=>text};
        if(named.Length is 4 or 5 && named[0]=='#')named="#"+string.Concat(named[1..].Select(character=>new string(character,2)));
        if(named.Length is not (7 or 9) || named[0]!='#')throw new ArgumentException("Use RGBA channels or a supported hex color.");
        try{return [Convert.ToInt32(named.Substring(1,2),16),Convert.ToInt32(named.Substring(3,2),16),Convert.ToInt32(named.Substring(5,2),16),named.Length==9?Convert.ToInt32(named.Substring(7,2),16):255];}catch(FormatException){throw new ArgumentException("Invalid badge color.");}
    }
    internal void InvokeAction(string id)=>Queue(()=>ClickAction(id));
    internal void DismissActionPopups()=>Queue(()=>{
        foreach(var popup in uiPages.Values.Where(page=>page.Purpose==ExtensionPagePurpose.ActionPopup).ToArray())CloseUiPage(popup.Epoch);
    });
    private async void ClickAction(string id,bool allowPage=true)
    {
        if(!actionDispatching.Add(id))return;
        try {
            // An explicit second invocation toggles its current action panel.
            // Programmatic action.openPopup retains its separate open behavior.
            var current=uiPages.Values.FirstOrDefault(page=>page.Id==id && page.Purpose==ExtensionPagePurpose.ActionPopup);
            if(current!=null){CloseUiPage(current.Epoch);return;}
            var extension=EnabledExtension(id);var tabId=ActionTabId(id);if(allowPage)GrantUserActiveTab(id,tabId);if(ActionView(extension,tabId).Popup!=""){OpenPopup(extension);return;}
            if(tabId<=0)throw new InvalidOperationException("No accessible active tab.");
            if(extension.Background!=null){var background=EnsureBackground(id);await background.Ready.Task.WaitAsync(TimeSpan.FromSeconds(15));}
            if(disposed)return;_=EnabledExtension(id);
            foreach(var endpoint in actionListeners.Where(endpoint=>endpoint.Id==id && endpoints.ContainsKey(endpoint.DocumentId)).ToArray())bridge.SendEvent(new {target=endpoint.Target,type="action.clicked",tab=TabValue(id,VisibleTab(id,tabId)),info=new {button=0,modifiers=Array.Empty<string>()}});
        }catch(Exception error){Log.Write("Extension action: "+error.Message);}finally{actionDispatching.Remove(id);Touch(id);Schedule();}
    }
    private void OpenPopup(InstalledExtension extension)
    {
        var view=ActionView(extension,ActionTabId(extension.Id));if(view.Popup=="")throw new InvalidOperationException("This action has no popup.");
        foreach(var page in uiPages.Values.Where(page=>page.Purpose==ExtensionPagePurpose.ActionPopup).ToArray())CloseUiPage(page.Epoch);
        OpenUiPage(extension,"popup",view.Popup,ExtensionPagePurpose.ActionPopup);
    }
    internal void OpenOptions(string id)=>Queue(()=>{try{OpenOptionsCore(EnabledExtension(id));}catch(Exception error){Log.Write("Extension options: "+error.Message);}});
    private void OpenOptionsCore(InstalledExtension extension)
    {
        if(extension.Options==null)throw new InvalidOperationException("This extension has no options page.");
        // Embedded options belong to browser chrome as well. This host uses an
        // owned settings tab for both manifest preferences, rather than opening
        // a document window when open_in_tab is false. Explicit windows.create
        // requests retain their separate BrowserPopup presentation/lifetime.
        OpenManifestOptionsTab(extension);
    }
    private void OpenUiPage(InstalledExtension extension,string role,string url,ExtensionPagePurpose purpose)
    {
        if(host.CanShowExtensionUi?.Invoke()!=true)throw new InvalidOperationException("Extension windows are unavailable during another browser interaction.");
        if(OwnedUiSurfaceCount>=32)throw new InvalidOperationException("Too many extension UI surfaces.");
        var startup=purpose==ExtensionPagePurpose.ActionPopup?ExtensionStartupWorkDiagnostics.Begin():null;
        HostedPage? page=null;
        try{
            var opened=new HostedPage(extension.Id,role,Token(),Server(extension.Id),purpose){StartupWork=startup};page=opened;uiPages[opened.Epoch]=opened;
            opened.Window=new ExtensionPageWindow(host,host.OwnerWindow,extension.Id,extension.Name,url,opened.Server.BaseUrl,opened.Epoch,role,()=>RevokeUiPage(opened.Epoch),purpose:purpose,
                beforeNavigate:startup==null?null:window=>ExtensionStartupWorkDiagnostics.Bind(startup,window.Page));
            opened.Window.Show();Log.Write("Extension "+role+" opened id="+extension.Id);
        }
        catch{ExtensionStartupWorkDiagnostics.Close(startup);if(page!=null)RevokeUiPage(page.Epoch);throw;}
    }
    private void RevokeUiPage(string epoch)
    {
        if(!uiPages.Remove(epoch,out var page))return;
        ExtensionStartupWorkDiagnostics.Close(page.StartupWork);
        foreach(var endpoint in endpoints.Values.Where(endpoint=>endpoint.Epoch==epoch && endpoint.Id==page.Id).ToArray()){endpoints.Remove(endpoint.DocumentId);RemoveEndpoint(endpoint);}
        Log.Write("Extension "+page.Role+" revoked id="+page.Id);
    }
    private void CloseUiPage(string epoch)
    {
        if(!uiPages.TryGetValue(epoch,out var page))return;RevokeUiPage(epoch);page.Window?.ForceClose();
    }
    private void ReconcileActions(Dictionary<string,InstalledExtension> enabled)
    {
        foreach(var page in uiPages.Values.Where(page=>!enabled.ContainsKey(page.Id)).ToArray())CloseUiPage(page.Epoch);
        foreach(var key in actionStates.Keys.Where(key=>!enabled.ContainsKey(key.Id)).ToArray())actionStates.Remove(key);
        actionListeners.RemoveWhere(endpoint=>!enabled.ContainsKey(endpoint.Id));backgroundActionInterests.RemoveWhere(id=>!enabled.ContainsKey(id));host.ExtensionActionsChanged?.Invoke();
    }
    private void DisposeActions(){foreach(var epoch in uiPages.Keys.ToArray())CloseUiPage(epoch);actionStates.Clear();actionListeners.Clear();backgroundActionInterests.Clear();}
}
