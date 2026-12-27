using System.Text.Json;

namespace SakerBrowser.Extensions;

internal sealed record ExtensionInstallEvent(string Token,string Reason,string? PreviousVersion=null);
internal sealed record ExtensionInstallState(int Schema,string Version,string UninstallUrl,ExtensionInstallEvent? Pending=null);
internal sealed record ExtensionRemoval(string? UninstallUrl,string? CleanupWarning);

internal sealed partial class ExtensionManager
{
    // Registry metadata is held separately from runtime package records. Pure
    // metadata writes must not replace the identity used by alarms, commands,
    // styles and in-flight permission/lifecycle work.
    private readonly Dictionary<string,ExtensionInstallState> installStates=new(StringComparer.Ordinal);
    private readonly HashSet<string> startupExtensions=new(StringComparer.Ordinal);
    private bool installStateNeedsSave;
    private readonly HashSet<string> unsavedInstallStates=new(StringComparer.Ordinal); // Saved as absent.
    private static ExtensionInstallState NewInstallState(string version)=>new(1,version,"",new(Guid.NewGuid().ToString("N"),"install"));
    // Damaged lifecycle metadata puts only its own package out of service (P2):
    // the registry load checks a saved state first. A state that is still not
    // valid here belongs to a package that is out of service; it is kept as it
    // was for later saves and gives no event.
    internal static bool ValidInstallState(ExtensionInstallState state)
        =>state.Schema==1 && state.Version is {Length:>0 and <=1024} && UninstallUrlValid(state.UninstallUrl)
        && (state.Pending is not {} pending || pending.Token is {} token && IsId(token) && (pending.Reason=="install" && pending.PreviousVersion==null || pending.Reason=="update" && pending.PreviousVersion is {Length:>0 and <=1024}));
    private void LoadInstallState(InstalledExtension saved,InstalledExtension package)
    {
        // A row without a state whose package cannot be read now has no real
        // version: keep a placeholder in memory only, so that the next good load
        // builds the state from the package and no false update is reported (OF2).
        if(saved.InstallState==null && IsUnavailable(saved.Id)){installStates[saved.Id]=new(1,package.Version,"");unsavedInstallStates.Add(saved.Id);return;}
        // A registry row without a version (A10) takes the version of its package.
        var state=saved.InstallState??new(1,package.Version,"");
        if(!ValidInstallState(state)){installStates[saved.Id]=state;return;}
        if(saved.InstallState==null){state=state with {Version=package.Version};installStateNeedsSave=true;}
        else if(state.Version!=package.Version){
            // Coalesce updates that happened before a ready receiver. A fresh
            // install remains an install; otherwise preserve the first version
            // that the pending update replaced. This is not an XPI updater.
            var update=state.Pending?.Reason=="install"?state.Pending:new ExtensionInstallEvent(Guid.NewGuid().ToString("N"),"update",state.Pending?.PreviousVersion??state.Version);
            state=state with {Version=package.Version,Pending=update};installStateNeedsSave=true;
        }
        installStates[saved.Id]=state;
        if(saved.Enabled && state.Pending?.Reason!="install")startupExtensions.Add(saved.Id);
    }
    internal bool HasStartupEvent(string id){lock(gate)return startupExtensions.Contains(id);}
    internal ExtensionInstallEvent? PendingInstallEvent(InstalledExtension owner)
    {lock(gate)return installed.Any(value=>ReferenceEquals(value,owner) && value.Enabled && value.Unsupported.Length==0)?installStates[owner.Id].Pending:null;}
    internal bool ConsumeInstallEvent(InstalledExtension owner,ExtensionInstallEvent selected)
    {
        lock(gate){if(!installed.Any(value=>ReferenceEquals(value,owner) && value.Enabled && value.Unsupported.Length==0) || !installStates.TryGetValue(owner.Id,out var state) || state.Pending!=selected)return false;
            installStates[owner.Id]=state with {Pending=null};try{Save();}catch{installStates[owner.Id]=state;throw;}return true;}
    }
    internal bool ConsumeStartupEvent(InstalledExtension owner)
    {lock(gate)return installed.Any(value=>ReferenceEquals(value,owner) && value.Enabled && value.Unsupported.Length==0) && startupExtensions.Remove(owner.Id);}
    internal void SetUninstallUrl(InstalledExtension owner,string url)
    {
        ValidateUninstallUrl(url);
        lock(gate){if(!installed.Any(value=>ReferenceEquals(value,owner) && value.Enabled && value.Unsupported.Length==0))throw new UnauthorizedAccessException("The extension package has changed.");
            var before=installStates[owner.Id];if(before.UninstallUrl==url)return;installStates[owner.Id]=before with {UninstallUrl=url};try{Save(grows:true);}catch{installStates[owner.Id]=before;throw;}}
    }
    private static bool UninstallUrlValid(string? url)
        =>url!=null && url.Length<=1023 && !url.Any(char.IsControl) && (url.Length==0 || Uri.TryCreate(url,UriKind.Absolute,out var parsed) && parsed.Scheme is "http" or "https" && parsed.Host.Length!=0);
    private static void ValidateUninstallUrl(string url)
    {
        if(!UninstallUrlValid(url))throw new ArgumentException("Uninstall URL must be an HTTP(S) URL of at most 1023 characters, or an empty string.");
    }
}

internal sealed partial class ExtensionRuntimeCoordinator
{
    private sealed class LifecycleOwner(InstalledExtension package)
    {
        internal readonly InstalledExtension Package=package;
        internal NativeCreationLease? Creation;
        internal bool Queued,Draining;
        internal Task<Endpoint>? FailedReady;
    }
    private readonly Dictionary<string,LifecycleOwner> lifecycleOwners=[];
    private readonly Dictionary<Endpoint,HashSet<string>> lifecycleListeners=[];
    private bool CurrentLifecycleOwner(LifecycleOwner owner)=>!disposed && bridge.CreationWorkIsCurrent && bridge.IsCurrentCreationLease(owner.Creation) && lifecycleOwners.TryGetValue(owner.Package.Id,out var current) && ReferenceEquals(current,owner) && manager.Installed.Any(value=>ReferenceEquals(value,owner.Package) && value.Enabled && value.Unsupported.Length==0);
    private object? DispatchLifecycle(Endpoint sender,string method,JsonElement args)
    {
        if(sender.Role is not ("background" or "popup" or "options"))throw new UnauthorizedAccessException("This API requires an authenticated extension page.");
        var package=EnabledExtension(sender.Id);
        if(method=="runtime.suspendHandled"){
            Keys(args,"token");AcknowledgeBackgroundSuspension(sender,Text(args,"token"));return null;
        }
        if(method=="extension.isAllowedFileSchemeAccess"){Keys(args);return false;} // No file document authority exists in this host.
        if(method=="runtime.setUninstallURL"){
            Keys(args,"url");if(!args.TryGetProperty("url",out var value) || value.ValueKind!=JsonValueKind.String)throw new ArgumentException("Uninstall URL must be a string.");
            manager.SetUninstallUrl(package,value.GetString()!);return null;
        }
        if(method!="runtime.listenLifecycle")throw new NotSupportedException("This lifecycle API is not implemented.");
        // Registration also exists when no newer package is available. The
        // installer currently defers updates, so no update-available event is
        // fabricated; a future updater must deliver its actual version here.
        Keys(args,"name","enabled");var name=Text(args,"name");if(name is not ("onInstalled" or "onStartup" or "onUpdateAvailable" or "onSuspend" or "onSuspendCanceled"))throw new ArgumentException("Unknown lifecycle event.");var enabled=Boolean(args,"enabled")??throw new ArgumentException("Expected listener state.");
        if(enabled){if(!lifecycleListeners.TryGetValue(sender,out var names))lifecycleListeners[sender]=names=[];names.Add(name);}
        else if(lifecycleListeners.TryGetValue(sender,out var names)){names.Remove(name);if(names.Count==0)lifecycleListeners.Remove(sender);}
        return null;
    }
    private void ReconcileLifecycle(IReadOnlyDictionary<string,InstalledExtension> enabled)
    {
        foreach(var pair in lifecycleOwners.ToArray())if(!enabled.TryGetValue(pair.Key,out var package) || !ReferenceEquals(package,pair.Value.Package))lifecycleOwners.Remove(pair.Key);
        foreach(var endpoint in lifecycleListeners.Keys.Where(value=>!enabled.ContainsKey(value.Id) || !endpoints.ContainsKey(value.DocumentId)).ToArray())lifecycleListeners.Remove(endpoint);
        foreach(var package in enabled.Values){if(!lifecycleOwners.TryGetValue(package.Id,out var owner) || !bridge.IsCurrentCreationLease(owner.Creation))lifecycleOwners[package.Id]=owner=new(package){Creation=bridge.CaptureCreationLease()};QueueLifecycle(owner);}
    }
    private void LifecycleReady(string id)
    {if(lifecycleOwners.TryGetValue(id,out var owner))QueueLifecycle(owner);}
    private void QueueLifecycle(LifecycleOwner owner)
    {
        if(owner.Queued || owner.Draining || !CurrentLifecycleOwner(owner) || manager.PendingInstallEvent(owner.Package)==null && !manager.HasStartupEvent(owner.Package.Id))return;
        owner.Queued=true;
        if(!TryQueueCreationWork(()=>{owner.Queued=false;if(CurrentLifecycleOwner(owner))DrainLifecycle(owner);})){owner.Queued=false;}
    }
    private async void DrainLifecycle(LifecycleOwner owner)
    {
        if(owner.Draining || !CurrentLifecycleOwner(owner))return;owner.Draining=true;
        try{
            var id=owner.Package.Id;
            Background? expected=null;Endpoint? readyEndpoint=null;
            if(owner.Package.Background!=null){
                expected=EnsureBackground(id);var task=expected.Ready.Task;
                if(ReferenceEquals(owner.FailedReady,task) && !task.IsCompletedSuccessfully)return;
                try{readyEndpoint=await task.WaitAsync(TimeSpan.FromSeconds(15));owner.FailedReady=null;}catch{owner.FailedReady=task;throw;}
                if(!CurrentLifecycleOwner(owner) || !backgrounds.TryGetValue(id,out var current) || !ReferenceEquals(current,expected) || expected.Endpoint!=readyEndpoint || !endpoints.TryGetValue(readyEndpoint.DocumentId,out var live) || live!=readyEndpoint)return;
            }else if(!endpoints.Values.Any(value=>value.Id==id && value.Role is "popup" or "options" && contentReady.Contains(value.DocumentId)))return;
            if(!CurrentLifecycleOwner(owner))return;
            var pending=manager.PendingInstallEvent(owner.Package);
            if(pending!=null && manager.ConsumeInstallEvent(owner.Package,pending)){
                // Selection is durably consumed BEFORE sending. A crash in the
                // following IPC gap can lose delivery; it cannot replay an
                // install on every launch/wake. There is no exactly-once IPC.
                var details=new Dictionary<string,object>{{"reason",pending.Reason},{"temporary",false}};if(pending.PreviousVersion!=null)details["previousVersion"]=pending.PreviousVersion;
                DeliverLifecycle(owner,"onInstalled",new object[]{details});
            }
            if(CurrentLifecycleOwner(owner) && manager.ConsumeStartupEvent(owner.Package))DeliverLifecycle(owner,"onStartup",Array.Empty<object>());
        }catch(Exception error){if(!disposed)Log.Write("Extension lifecycle delivery: "+error.GetType().Name);}
        finally{owner.Draining=false;Schedule();}
    }
    private void DeliverLifecycle(LifecycleOwner owner,string name,object[] args)
    {
        if(!CurrentLifecycleOwner(owner))return;
        foreach(var pair in lifecycleListeners.Where(pair=>pair.Key.Id==owner.Package.Id && pair.Value.Contains(name)).ToArray()){
            var endpoint=pair.Key;if(!endpoints.TryGetValue(endpoint.DocumentId,out var live) || live!=endpoint)continue;
            if(endpoint.Role=="background" && (!backgrounds.TryGetValue(endpoint.Id,out var background) || background.Endpoint!=endpoint || !background.Ready.Task.IsCompletedSuccessfully))continue;
            if(endpoint.Role is "popup" or "options" && !contentReady.Contains(endpoint.DocumentId))continue;
            Touch(endpoint.Id);bridge.SendEvent(new {target=endpoint.Target,type="runtime.lifecycle",name,args});
        }
    }
    private bool HasLifecycleWork(string id)=>lifecycleOwners.TryGetValue(id,out var owner) && (owner.Queued || owner.Draining);
    private void DisposeLifecycle(){backgroundSuspensions.Clear();lifecycleOwners.Clear();lifecycleListeners.Clear();}
}
