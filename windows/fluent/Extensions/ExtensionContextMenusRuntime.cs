using System.Diagnostics;
using System.Text.Json;

namespace SakerBrowser.Extensions;

internal sealed record ExtensionMenuGroup(InstalledExtension Owner,long RegistryRevision,IReadOnlyList<ExtensionMenuNode> Items);
internal sealed record ExtensionMenuSelection(ExtensionMenuContext Context,InstalledExtension Owner,ExtensionMenuItem Item,long RegistryRevision,long MenuSequence,IntPtr Page,long DocumentGeneration,IReadOnlyList<string> Modifiers);

internal sealed partial class ExtensionRuntimeCoordinator
{
    private sealed class MenuOwner(InstalledExtension package)
    {
        internal readonly InstalledExtension Package=package;
        internal NativeCreationLease? Creation;
        internal readonly ExtensionMenuRegistry Registry=new();
        internal readonly HashSet<Endpoint> Listeners=[];
        internal bool BackgroundInterested;
        internal readonly HashSet<Endpoint> ShownListeners=[],HiddenListeners=[];
        internal bool BackgroundShownInterested,BackgroundHiddenInterested;
    }
    private sealed class MenuClickWork(string token,EngineTab tab,ExtensionMenuSelection selection,MenuOwner owner,ExtensionMenuClick click)
    {
        internal readonly string Token=token;
        internal readonly EngineTab Tab=tab;
        internal readonly ExtensionMenuSelection Selection=selection;
        internal readonly MenuOwner Owner=owner;
        internal readonly ExtensionMenuClick Click=click;
        internal bool Cancelled;
        internal bool NativeConsumed;
        internal TaskCompletionSource<ExtensionMenuContext>? Validation;
    }
    private readonly Dictionary<string,MenuOwner> menuOwners=[];
    private readonly Dictionary<string,MenuClickWork> menuClicks=[];
    private bool CurrentMenuOwner(MenuOwner owner)=>!disposed && bridge.CreationWorkIsCurrent && bridge.IsCurrentCreationLease(owner.Creation) && menuOwners.TryGetValue(owner.Package.Id,out var current) && ReferenceEquals(current,owner) && manager.Installed.Any(value=>ReferenceEquals(value,owner.Package) && value.Enabled && value.Unsupported.Length==0 && value.Permissions.Any(permission=>permission is "contextMenus" or "menus"));
    private MenuOwner MenuOwnerFor(InstalledExtension package)
    {
        if(menuOwners.TryGetValue(package.Id,out var owner)){if(ReferenceEquals(owner.Package,package) && bridge.IsCurrentCreationLease(owner.Creation))return owner;DropMenuOwner(owner);}
        menuOwners[package.Id]=owner=new(package){Creation=bridge.CaptureCreationLease()};return owner;
    }
    private object? DispatchContextMenus(Endpoint sender,string method,JsonElement args)
    {
        if(sender.Role is not ("background" or "popup" or "options") || browser==null || !host.SupportsExtensionContextMenus)throw new UnauthorizedAccessException("Menus require an authenticated extension page and native browser host.");
        var package=EnabledExtension(sender.Id);var split=method.IndexOf('.');var name=method[..split];var operation=method[(split+1)..];
        if(name is not ("contextMenus" or "menus") || !package.Permissions.Contains(name,StringComparer.Ordinal))throw new UnauthorizedAccessException("The requested menu permission was not declared.");
        var owner=MenuOwnerFor(package);
        if(operation=="listen"){
            Keys(args,"enabled","event");var enabled=Boolean(args,"enabled")??throw new ArgumentException("Expected menu listener state.");
            var eventName=args.TryGetProperty("event",out var eventValue)?eventValue.ValueKind==JsonValueKind.String?eventValue.GetString():throw new ArgumentException("Expected a menu event name."):"clicked";
            var listeners=eventName switch{"clicked"=>owner.Listeners,"shown"=>owner.ShownListeners,"hidden"=>owner.HiddenListeners,_=>throw new NotSupportedException("Unknown menu event.")};
            if(enabled)listeners.Add(sender);else listeners.Remove(sender);
            if(sender.Role=="background"){if(eventName=="clicked")owner.BackgroundInterested=enabled;else if(eventName=="shown")owner.BackgroundShownInterested=enabled;else owner.BackgroundHiddenInterested=enabled;}return null;
        }
        if(operation=="allocateId"){
            Keys(args);if(package.Background?.Persistent!=true)throw new ArgumentException("Menu IDs are required without a persistent background.");return owner.Registry.AllocateId();
        }
        switch(operation){
            // A refresh may rebuild WinUI controls. Defer it until the
            // synchronous native bundle request has returned to its caller.
            case "refresh":Keys(args);Queue(()=>{if(CurrentMenuOwner(owner))RefreshActionMenus(owner);});return null;
            case "create":
                Keys(args,"properties");var properties=Value(args,"properties");
                if(package.Background?.Persistent!=true && (!properties.TryGetProperty("id",out var id) || id.ValueKind!=JsonValueKind.String))throw new ArgumentException("A string menu ID is required for an event background.");
                if(menuOwners.Values.Where(CurrentMenuOwner).Sum(value=>value.Registry.Count)>=512)throw new InvalidOperationException("The browser extension menu quota is full.");
                return owner.Registry.Create(properties).Value;
            case "update":Keys(args,"id","properties");owner.Registry.Update(Value(args,"id"),Value(args,"properties"));return null;
            case "remove":Keys(args,"id");owner.Registry.Remove(Value(args,"id"));return null;
            case "removeAll":Keys(args);owner.Registry.Clear();return null;
            default:throw new NotSupportedException("This menu API is not implemented.");
        }
    }
    internal IReadOnlyList<ExtensionMenuGroup> MenuViews(EngineTab tab,ExtensionMenuContext context)
    {
        if(disposed || browser==null || !host.SupportsExtensionContextMenus || tab.IsExtensionHost || tab.Closed || tab.Page==IntPtr.Zero || context.TabId!=tab.ExtensionTabId || context.WindowId!=1)return [];
        // The page's own process reports these addresses; the browser knows the real one.
        var address=MenuPageUrl(tab);if(!SameOrigin(context.PageUrl,address) || context.BrowserFrameId==0 && !SameOrigin(context.FrameUrl,address))return [];
        var result=new List<ExtensionMenuGroup>();var work=250_000;
        // Only cached immutable registries are consulted inside the native UI
        // callback. No tab snapshot/audio query, IPC or background wake occurs.
        foreach(var package in manager.Installed){if(!menuOwners.TryGetValue(package.Id,out var owner) || !CurrentMenuOwner(owner))continue;
            // Each extension has its own share: one over it loses only its own items.
            var share=Math.Min(work,100_000);var left=share;
            try{var items=owner.Registry.Build(context,ref left);if(items.Count!=0)result.Add(new(package,owner.Registry.Revision,items));}
            catch(NotSupportedException error){Log.Write("Extension menu skipped: "+error.GetType().Name);}
            work-=share-left;
        }
        return result.AsReadOnly();
    }
    private static string MenuPageUrl(EngineTab tab)=>tab.Committed.Length==0?"about:blank":tab.Committed;
    private static bool SameOrigin(string reported,string actual)=>reported==actual || Uri.TryCreate(reported,UriKind.Absolute,out var first) && Uri.TryCreate(actual,UriKind.Absolute,out var second)
        && first.Scheme==second.Scheme && first.Authority.Equals(second.Authority,StringComparison.OrdinalIgnoreCase);
    private bool CurrentMenuWork(MenuClickWork work)=>!disposed && !work.Cancelled && menuClicks.TryGetValue(work.Token,out var current) && ReferenceEquals(current,work) && CurrentMenuOwner(work.Owner)
        && !work.Tab.Closed && !work.Tab.IsExtensionHost && !work.Tab.RendererTerminated && work.Tab.Error=="" && !work.Tab.CloseNegotiationPending && !work.Tab.ResourceDiscardPending && work.Tab.DeferredRestoreUrl==null
        && work.Tab.Page==work.Selection.Page && work.Tab.Page!=IntPtr.Zero && work.Tab.DocumentGeneration==work.Selection.DocumentGeneration && work.Tab.ExtensionTabId==work.Selection.Context.TabId && host.ExtensionContextMenuSequence==work.Selection.MenuSequence;
    internal bool SelectContextMenu(EngineTab tab,ExtensionMenuSelection selection)
    {
        try{
            if(disposed || menuClicks.Count>=128 || !menuOwners.TryGetValue(selection.Owner.Id,out var owner) || !ReferenceEquals(owner.Package,selection.Owner) || !CurrentMenuOwner(owner) || owner.Registry.Revision!=selection.RegistryRevision)return false;
            // Capture the real selected intent synchronously, without mutation
            // or native re-entry. A waking event background may remove/recreate
            // menus; Firefox delivers the already captured click in that case.
            var click=owner.Registry.PreviewSelect(selection.Item.Id,selection.Item.Revision,selection.Context);
            var work=new MenuClickWork(Token(),tab,selection,owner,click);menuClicks[work.Token]=work;if(!CurrentMenuWork(work)){menuClicks.Remove(work.Token);return false;}
            if(!TryQueueCreationWork(()=>DispatchMenuClick(work))){menuClicks.Remove(work.Token);return false;}Schedule();return true;
        }catch(Exception error){Log.Write("Extension menu selection refused: "+error.GetType().Name);return false;}
    }
    internal void CancelMenuToken(EngineTab tab,string token)
    {
        if(token.Length is <1 or >256)return;var page=tab.Page;
        Queue(()=>{if(tab.Closed || tab.Page!=page || page==IntPtr.Zero)return;try{bridge.SendToPage(page,"FluentExtensions.CancelContextMenu",new{menuToken=token});}catch(Exception error){Log.Write("Menu token cancellation: "+error.GetType().Name);}});
    }
    private async void DispatchMenuClick(MenuClickWork work)
    {
        try{
            if(!CurrentMenuWork(work))return;
            await host.WaitForExtensionContextMenuClosureAsync(work.Tab);
            if(!CurrentMenuWork(work))return;
            if(work.Owner.BackgroundInterested && work.Owner.Package.Background!=null){var background=EnsureBackground(work.Owner.Package.Id);await background.Ready.Task.WaitAsync(TimeSpan.FromSeconds(15));}
            if(!CurrentMenuWork(work))return;
            work.Validation=new(TaskCreationOptions.RunContinuationsAsynchronously);
            bridge.SendToPage(work.Selection.Page,"FluentExtensions.ValidateContextMenu",new{requestId=work.Token,id=work.Owner.Package.Id,menuToken=work.Selection.Context.Token});
            var captured=await work.Validation.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if(!CurrentMenuWork(work) || captured!=(work.Selection.Context with{Editable=false}))return;
            work.NativeConsumed=true;
            // Native validation has consumed the token exactly once. Apply a
            // check/radio toggle only to the unchanged original registry. A
            // recreated registry keeps its new state; the event retains the
            // genuine pre-wake selected snapshot, as in Firefox.
            if(work.Owner.Registry.Revision==work.Selection.RegistryRevision)work.Owner.Registry.Select(work.Selection.Item.Id,work.Selection.Item.Revision,work.Selection.Context);
            var tab=browser?.GetTabs().SingleOrDefault(value=>value.Id==captured.TabId);if(tab==null || !CurrentMenuWork(work))return;
            GrantUserActiveTab(work.Owner.Package.Id,tab.Id);
            var info=MenuClickInfo(work);
            foreach(var endpoint in work.Owner.Listeners.Where(endpoint=>endpoints.TryGetValue(endpoint.DocumentId,out var current) && current==endpoint).ToArray()){
                if(endpoint.Role=="background" && (!backgrounds.TryGetValue(endpoint.Id,out var background) || background.Endpoint!=endpoint || !background.Ready.Task.IsCompletedSuccessfully))continue;
                Touch(endpoint.Id);bridge.SendEvent(new{target=endpoint.Target,type="menus.clicked",info,tab=TabValue(endpoint.Id,tab)});
            }
        }catch(Exception error){if(!disposed)Log.Write("Extension menu click not delivered: "+error.GetType().Name);}
        finally{menuClicks.Remove(work.Token);if(!disposed && !work.NativeConsumed && !work.Tab.Closed && work.Tab.Page==work.Selection.Page)CancelMenuToken(work.Tab,work.Selection.Context.Token);Schedule();}
    }
    private object MenuClickInfo(MenuClickWork work)
    {
        var context=work.Selection.Context;var info=new Dictionary<string,object?>{{"menuItemId",work.Click.Item.Id.Value},{"frameId",context.BrowserFrameId==0?0:endpoints.Values.FirstOrDefault(value=>value.Role=="content" && value.TabId==context.TabId && value.FrameId==context.FrameId)?.BrowserFrameId??context.BrowserFrameId},{"pageUrl",MenuPageUrl(work.Tab)},{"editable",context.Editable},{"modifiers",work.Selection.Modifiers.ToArray()}};
        if(work.Click.Item.ParentId is {} parent)info["parentMenuItemId"]=parent.Value;
        if(context.BrowserFrameId>0)info["frameUrl"]=context.FrameUrl;
        if(context.LinkUrl!=""){info["linkUrl"]=context.LinkUrl;info["linkText"]=context.LinkText;}
        if(context.SrcUrl!="")info["srcUrl"]=context.SrcUrl;if(context.MediaType!="")info["mediaType"]=context.MediaType;
        if(work.Click.WasChecked is {} before){info["wasChecked"]=before;info["checked"]=work.Click.Checked;}
        // No invented mouse button/selectionText/targetElementId and no opaque
        // native token or document identifier enters extension-visible data.
        return info;
    }
    private bool ContextMenuNotification(string name,JsonElement data)
    {
        if(name=="FluentExtensions.FrameGone"){
            foreach(var work in menuClicks.Values.Where(value=>value.Selection.Context.PageId==Text(data,"pageId") && (value.Selection.Context.FrameId==Text(data,"frameId") || Integer(data,"browserFrameId",-1)==0)).ToArray())CancelMenuWork(work);
            return false; // Injection/registration owners still need this notification.
        }
        if(name!="FluentExtensions.ContextMenuResult")return false;
        if(!menuClicks.TryGetValue(Text(data,"requestId"),out var selected) || selected.Validation==null)return true;
        try{
            if(!CurrentMenuWork(selected) || Text(data,"menuToken")!=selected.Selection.Context.Token || Boolean(data,"accepted")!=true)throw new InvalidOperationException("The native menu token is no longer valid.");
            var captured=ExtensionMenuContext.Parse(Value(data,"context"));if(captured!=(selected.Selection.Context with{Editable=false}))throw new InvalidOperationException("Native menu response differs from its selected snapshot.");selected.Validation.TrySetResult(captured);
        }catch(Exception error){selected.Validation.TrySetException(error);}
        return true;
    }
    private static void CancelMenuWork(MenuClickWork work){work.Cancelled=true;work.Validation?.TrySetException(new OperationCanceledException("The captured menu document was retired."));}
    private void DropMenuOwner(MenuOwner owner)
    {
        if(menuOwners.TryGetValue(owner.Package.Id,out var current) && ReferenceEquals(current,owner))menuOwners.Remove(owner.Package.Id);
        RetireActionMenus(owner);foreach(var work in menuClicks.Values.Where(value=>ReferenceEquals(value.Owner,owner)).ToArray())CancelMenuWork(work);owner.Listeners.Clear();owner.ShownListeners.Clear();owner.HiddenListeners.Clear();owner.BackgroundInterested=false;owner.BackgroundShownInterested=false;owner.BackgroundHiddenInterested=false;owner.Registry.Clear();
    }
    private void ReconcileContextMenus(IReadOnlyDictionary<string,InstalledExtension> enabled)
    {
        foreach(var owner in menuOwners.Values.ToArray())if(!enabled.TryGetValue(owner.Package.Id,out var package) || !ReferenceEquals(package,owner.Package))DropMenuOwner(owner);
        foreach(var owner in menuOwners.Values){owner.Listeners.RemoveWhere(endpoint=>!endpoints.TryGetValue(endpoint.DocumentId,out var current) || current!=endpoint);owner.ShownListeners.RemoveWhere(endpoint=>!endpoints.TryGetValue(endpoint.DocumentId,out var current) || current!=endpoint);owner.HiddenListeners.RemoveWhere(endpoint=>!endpoints.TryGetValue(endpoint.DocumentId,out var current) || current!=endpoint);}
        ReconcileActionMenus();
        foreach(var work in menuClicks.Values.Where(value=>!CurrentMenuWork(value)).ToArray())CancelMenuWork(work);
    }
    private void RemoveMenuEndpoint(Endpoint endpoint){if(menuOwners.TryGetValue(endpoint.Id,out var owner)){owner.Listeners.Remove(endpoint);owner.ShownListeners.Remove(endpoint);owner.HiddenListeners.Remove(endpoint);}}
    private bool HasMenuWork(string id)=>menuClicks.Values.Any(value=>value.Owner.Package.Id==id) || HasActionMenuWork(id);
    private void DisposeContextMenus(){DisposeActionMenus();foreach(var work in menuClicks.Values)CancelMenuWork(work);menuClicks.Clear();menuOwners.Clear();}
}
