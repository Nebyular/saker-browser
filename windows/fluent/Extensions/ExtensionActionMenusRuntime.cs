using System.Text.Json;

namespace SakerBrowser.Extensions;

// Opaque chrome presentation snapshot. Only the coordinator's exact object
// table owns its authority; no native Frame/Document is represented here.
internal sealed class ExtensionActionMenuSession(string ownerName)
{
    internal string OwnerName {get;}=ownerName;
    internal IReadOnlyList<ExtensionMenuNode> Items {get;private set;}=[];
    internal event Action? Updated;
    internal void Replace(IReadOnlyList<ExtensionMenuNode> items){Items=items;Updated?.Invoke();}
}

internal sealed partial class ExtensionRuntimeCoordinator
{
    private sealed class ActionMenuWork(ExtensionActionMenuSession session,MenuOwner owner,string contextName,EngineTab? tab,Func<bool> current,string? url)
    {
        internal readonly ExtensionActionMenuSession Session=session;
        internal readonly MenuOwner Owner=owner;
        internal readonly string ContextName=contextName;
        internal readonly EngineTab? Tab=tab;
        internal readonly IntPtr Page=tab?.Page??IntPtr.Zero;
        internal readonly long Generation=tab?.DocumentGeneration??0;
        internal readonly Func<bool> Current=current;
        internal readonly string? Url=url;
        internal long RegistryRevision;
        internal bool Shown,Closed,Retired;
    }
    private sealed record ActionMenuEvent(ActionMenuWork Work,string Name,ExtensionMenuClick? Click=null,IReadOnlyList<string>? Modifiers=null,IReadOnlyList<ExtensionMenuNode>? Shown=null);
    private readonly Dictionary<ExtensionActionMenuSession,ActionMenuWork> actionMenuSessions=[];
    private readonly Dictionary<string,Queue<ActionMenuEvent>> actionMenuEvents=[];
    private readonly HashSet<string> actionMenuDraining=[];
    private int actionMenuEventCount;

    private bool CurrentActionMenu(ActionMenuWork work)
    {
        if(disposed || work.Retired || !CurrentMenuOwner(work.Owner) || work.ContextName!="tab" && work.Owner.Package.Action==null || !actionsAttached || browser==null)return false;
        try{if(!work.Current())return false;}catch{return false;}
        return work.Tab==null || !work.Tab.Closed && !work.Tab.RendererTerminated && !work.Tab.IsExtensionHost && work.Tab.Page!=IntPtr.Zero && work.Tab.Page==work.Page && work.Tab.DocumentGeneration==work.Generation
            && !work.Tab.CloseNegotiationPending && !work.Tab.ResourceDiscardPending && work.Tab.DeferredRestoreUrl==null;
    }
    internal ExtensionActionMenuSession? OpenActionMenu(string id,EngineTab? tab,Func<bool> current)
    {
        try{
            if(disposed || browser==null || !actionsAttached || actionMenuSessions.Count>=32 || actionMenuEventCount>=128)return null;
            var package=manager.Installed.SingleOrDefault(value=>value.Id==id && value.Enabled && value.Unsupported.Length==0 && value.Action!=null);
            if(package==null || !package.Permissions.Any(value=>value is "contextMenus" or "menus"))return null;
            var owner=MenuOwnerFor(package);var context=manager.ActionMenuContext(package);
            // This runs on the UI dispatcher, outside native bundle IPC. The
            // actual browser snapshot is permission-filtered at event delivery.
            var snapshot=tab==null?null:browser.GetTabs().SingleOrDefault(value=>value.Id==tab.ExtensionTabId);
            if(tab!=null && snapshot==null)return null;
            var session=new ExtensionActionMenuSession(package.Name);var work=new ActionMenuWork(session,owner,context,tab,current,snapshot?.Url){RegistryRevision=owner.Registry.Revision};
            if(!CurrentActionMenu(work))return null;
            session.Replace(owner.Registry.BuildAction(context,work.Url));actionMenuSessions.Add(session,work);Schedule();return session;
        }catch(Exception error){Log.Write("Extension action menu admission: "+error.GetType().Name);return null;}
    }
    // Unlike action menus, a tab-strip menu is eligible for each current
    // owner declaring the explicit tab context. "all" intentionally excludes
    // tab. The clicked (possibly inactive) real tab stays the gesture target.
    internal IReadOnlyList<ExtensionActionMenuSession> OpenTabMenus(EngineTab tab,Func<bool> current)
    {
        var result=new List<ExtensionActionMenuSession>();
        if(disposed || browser==null || !actionsAttached || tab.IsExtensionHost)return result;
        var snapshot=browser.GetTabs().SingleOrDefault(value=>value.Id==tab.ExtensionTabId);if(snapshot==null)return result;
        try{
            foreach(var package in manager.Installed.Where(value=>value.Enabled && value.Unsupported.Length==0 && value.Permissions.Any(permission=>permission is "contextMenus" or "menus")).ToArray()){
                if(actionMenuSessions.Count>=32 || actionMenuEventCount>=128)break;
                var owner=MenuOwnerFor(package);var session=new ExtensionActionMenuSession(package.Name);
                var work=new ActionMenuWork(session,owner,"tab",tab,current,snapshot.Url){RegistryRevision=owner.Registry.Revision};
                if(!CurrentActionMenu(work))continue;
                // One extension's items over the limit must not hide the others'.
                try{session.Replace(owner.Registry.BuildAction("tab",work.Url));}catch(NotSupportedException error){Log.Write("Extension tab menu skipped: "+error.GetType().Name);continue;}
                actionMenuSessions.Add(session,work);result.Add(session);
            }
            Schedule();return result.AsReadOnly();
        }catch{
            foreach(var session in result)if(actionMenuSessions.Remove(session,out var work))work.Retired=true;
            Schedule();throw;
        }
    }
    private static IEnumerable<ExtensionMenuItem> ActionMenuItems(IReadOnlyList<ExtensionMenuNode> nodes,bool withPatterns=true)
    {foreach(var node in nodes){if(!withPatterns && node.Item.DocumentPatterns!=null)continue;yield return node.Item;foreach(var child in ActionMenuItems(node.Children,withPatterns))yield return child;}}
    internal void ShowActionMenu(ExtensionActionMenuSession session)
    {
        if(!actionMenuSessions.TryGetValue(session,out var work) || work.Shown || work.Closed || !CurrentActionMenu(work))return;
        work.Shown=true;QueueActionMenuEvent(new(work,"shown",Shown:session.Items));
    }
    internal void CloseActionMenu(ExtensionActionMenuSession session,ExtensionMenuItem? selected,IReadOnlyList<string> modifiers)
    {
        if(!actionMenuSessions.Remove(session,out var work) || work.Closed)return;
        work.Closed=true;
        try{
            if(!work.Shown || !CurrentActionMenu(work))return;
            if(selected!=null && work.RegistryRevision==work.Owner.Registry.Revision && ActionMenuItems(session.Items).Any(value=>ReferenceEquals(value,selected))){
                var allowed=new HashSet<string>(StringComparer.Ordinal){"Alt","Ctrl","Shift"};
                if(modifiers.Count>3 || modifiers.Any(value=>!allowed.Contains(value)) || modifiers.Distinct(StringComparer.Ordinal).Count()!=modifiers.Count)throw new ArgumentException("Invalid toolbar click modifiers.");
                // The real WinUI click is the authority. Capture/toggle once,
                // before an event-page wake can recreate any registry entries.
                var click=work.Owner.Registry.SelectAction(selected,work.ContextName,work.Url);
                QueueActionMenuEvent(new(work,"clicked",click,Array.AsReadOnly(modifiers.ToArray())));
            }
        }catch(Exception error){Log.Write("Extension action menu selection: "+error.GetType().Name);}
        finally{
            if(work.Shown && CurrentActionMenu(work))QueueActionMenuEvent(new(work,"hidden"));
            Schedule();
        }
    }
    private void RefreshActionMenus(MenuOwner owner)
    {
        foreach(var work in actionMenuSessions.Values.Where(value=>ReferenceEquals(value.Owner,owner) && !value.Closed && value.Shown).ToArray()){
            if(!CurrentActionMenu(work))continue;
            var items=owner.Registry.BuildAction(work.ContextName,work.Url);work.RegistryRevision=owner.Registry.Revision;
            // No guest call occurs here; a real WinUI observer rebuilds the
            // open menu. Its snapshot/revision replaces the previous intent.
            try{work.Session.Replace(items);}catch(Exception error){Log.Write("Extension action menu refresh: "+error.GetType().Name);}
        }
    }
    private void QueueActionMenuEvent(ActionMenuEvent item)
    {
        if(!CurrentActionMenu(item.Work) || actionMenuEventCount>=128)return;
        var id=item.Work.Owner.Package.Id;if(!actionMenuEvents.TryGetValue(id,out var queue))actionMenuEvents[id]=queue=new();
        if(queue.Count>=32)return;queue.Enqueue(item);actionMenuEventCount++;
        if(actionMenuDraining.Add(id))Queue(()=>DrainActionMenuEvents(id));Schedule();
    }
    private async void DrainActionMenuEvents(string id)
    {
        try{
            while(actionMenuEvents.TryGetValue(id,out var queue) && queue.TryDequeue(out var item)){
                try{
                    var work=item.Work;if(!CurrentActionMenu(work))continue;
                    var interested=item.Name switch{"shown"=>work.Owner.BackgroundShownInterested,"hidden"=>work.Owner.BackgroundHiddenInterested,_=>work.Owner.BackgroundInterested};
                    if(interested && work.Owner.Package.Background!=null){var background=EnsureBackground(id);await background.Ready.Task.WaitAsync(TimeSpan.FromSeconds(15));}
                    if(!CurrentActionMenu(work))continue;
                    var tab=work.Tab==null?null:browser!.GetTabs().SingleOrDefault(value=>value.Id==work.Tab.ExtensionTabId);
                    if(work.Tab!=null && tab==null)continue;
                    if(item.Name=="clicked" && tab!=null)GrantUserActiveTab(id,tab.Id);
                    var listeners=item.Name switch{"shown"=>work.Owner.ShownListeners,"hidden"=>work.Owner.HiddenListeners,_=>work.Owner.Listeners};
                    object? info=null;
                    if(item.Name=="shown"){
                        // An item limited to addresses would tell which address the
                        // tab has, so it is left out when the tab cannot be read.
                        var menuIds=ActionMenuItems(item.Shown??[],tab==null || CanReadTab(id,tab)).Select(value=>value.Id.Value).ToArray();
                        info=new{contexts=work.ContextName=="tab"?new[]{"tab"}:new[]{"all",work.ContextName},menuIds,editable=false};
                    }
                    else if(item.Click is {} click){var values=new Dictionary<string,object?>{{"menuItemId",click.Item.Id.Value},{"editable",false},{"modifiers",item.Modifiers??[]}};
                        if(click.Item.ParentId is {} parent)values["parentMenuItemId"]=parent.Value;if(click.WasChecked is {} before){values["wasChecked"]=before;values["checked"]=click.Checked;}info=values;}
                    // A toolbar has no pageUrl/frameUrl/frameId/hit-test token.
                    // TabValue applies actual permission/activeTab redaction.
                    foreach(var endpoint in listeners.Where(value=>endpoints.TryGetValue(value.DocumentId,out var current) && current==value).ToArray()){
                        if(endpoint.Role=="background" && (!backgrounds.TryGetValue(id,out var background) || background.Endpoint!=endpoint || !background.Ready.Task.IsCompletedSuccessfully))continue;
                        if(!CurrentActionMenu(work))break;Touch(id);bridge.SendEvent(new{target=endpoint.Target,type="menus."+item.Name,info,tab=tab==null?null:TabValue(id,tab)});
                    }
                }catch(Exception error){if(!disposed)Log.Write("Extension action menu event: "+error.GetType().Name);}
                finally{actionMenuEventCount--;}
            }
        }finally{actionMenuDraining.Remove(id);actionMenuEvents.Remove(id);Schedule();}
    }
    private bool HasActionMenuWork(string id)=>actionMenuSessions.Values.Any(value=>value.Owner.Package.Id==id) || actionMenuDraining.Contains(id) || actionMenuEvents.TryGetValue(id,out var queue) && queue.Count!=0;
    private void RetireActionMenus(MenuOwner owner)
    {
        foreach(var work in actionMenuSessions.Values.Where(value=>ReferenceEquals(value.Owner,owner)).ToArray()){
            work.Retired=true;actionMenuSessions.Remove(work.Session);try{work.Session.Replace([]);}catch(Exception error){Log.Write("Extension action menu retirement: "+error.GetType().Name);}
        }
        if(actionMenuEvents.TryGetValue(owner.Package.Id,out var queue))foreach(var item in queue.Where(value=>ReferenceEquals(value.Work.Owner,owner)))item.Work.Retired=true;
    }
    private void ReconcileActionMenus()
    {
        foreach(var work in actionMenuSessions.Values.Where(value=>!CurrentActionMenu(value)).ToArray()){
            work.Retired=true;actionMenuSessions.Remove(work.Session);try{work.Session.Replace([]);}catch(Exception error){Log.Write("Extension action menu retirement: "+error.GetType().Name);}
        }
    }
    private void DisposeActionMenus()
    {
        foreach(var owner in menuOwners.Values.ToArray())RetireActionMenus(owner);
        actionMenuSessions.Clear();foreach(var queue in actionMenuEvents.Values)while(queue.TryDequeue(out _))actionMenuEventCount--;
        actionMenuEvents.Clear();
    }
}
