using System.Diagnostics;
using System.Text.Json;

namespace SakerBrowser.Extensions;

internal sealed partial class ExtensionRuntimeCoordinator
{
    private sealed record ThemeSelection(InstalledExtension Owner,ExtensionThemeSnapshot Theme);
    private sealed record ThemeNotice(JsonElement Info,int Bytes);
    private sealed class ThemeObserver(InstalledExtension package)
    {
        internal readonly InstalledExtension Package=package;
        internal NativeCreationLease? Creation;
        internal readonly HashSet<Endpoint> Listeners=[];
        internal readonly Queue<ThemeNotice> Notices=[];
        internal bool BackgroundInterested,Queued,Draining;
        internal Task<Endpoint>? FailedReady;
    }
    private IExtensionThemeHost? themeHost;
    private ThemeSelection? globalTheme,windowTheme;
    private readonly Dictionary<string,ThemeObserver> themeObservers=[];
    private int themeNoticeCount;
    private long themeNoticeBytes;
    private long themeVisualRevision;
    private static readonly JsonElement emptyThemeDetails=JsonSerializer.SerializeToElement(new {colors=(object?)null,images=(object?)null,properties=(object?)null});
    internal void AttachTheme(IExtensionThemeHost value)
    {
        ObjectDisposedException.ThrowIf(disposed,this);
        if(themeHost!=null && !ReferenceEquals(themeHost,value))throw new InvalidOperationException("The browser theme host is already attached.");
        themeHost=value;UpdateRuntimeCapabilities();Queue(Reconcile);
    }
    private bool CurrentThemePackage(InstalledExtension package)=>!disposed && manager.Installed.Any(value=>ReferenceEquals(value,package) && value.Enabled && value.Unsupported.Length==0);
    private bool CurrentThemeObserver(ThemeObserver owner)=>bridge.CreationWorkIsCurrent && bridge.IsCurrentCreationLease(owner.Creation) && CurrentThemePackage(owner.Package) && themeObservers.TryGetValue(owner.Package.Id,out var current) && ReferenceEquals(current,owner);
    private ThemeObserver ThemeObserverFor(InstalledExtension package)
    {
        if(themeObservers.TryGetValue(package.Id,out var owner)){if(ReferenceEquals(owner.Package,package) && bridge.IsCurrentCreationLease(owner.Creation))return owner;DropThemeObserver(owner);}
        themeObservers[package.Id]=owner=new(package){Creation=bridge.CaptureCreationLease()};return owner;
    }
    private static int? ThemeWindow(JsonElement args)
    {
        if(!args.TryGetProperty("windowId",out var value))return null;
        if(value.ValueKind!=JsonValueKind.Number || !value.TryGetInt32(out var id) || id!=1)throw new NotSupportedException("Only browser window 1 is supported by this theme host.");return id;
    }
    private object? DispatchTheme(Endpoint sender,string method,JsonElement args)
    {
        if(sender.Role is not ("background" or "popup" or "options"))throw new UnauthorizedAccessException("Theme APIs require an authenticated extension page.");
        if(themeHost==null)throw new NotSupportedException("The browser theme host is unavailable.");
        var package=EnabledExtension(sender.Id);
        if(method=="theme.listen"){
            Keys(args,"enabled");var enabled=Boolean(args,"enabled")??throw new ArgumentException("Expected theme listener state.");var owner=ThemeObserverFor(package);
            if(enabled)owner.Listeners.Add(sender);else owner.Listeners.Remove(sender);if(sender.Role=="background")owner.BackgroundInterested=enabled;return null;
        }
        if(method=="theme.getCurrent"){Keys(args,"windowId");_=ThemeWindow(args);return (windowTheme??globalTheme)?.Theme.Details.Clone()??emptyThemeDetails.Clone();}
        if(method is not ("theme.update" or "theme.reset"))throw new NotSupportedException("This theme API is not implemented.");
        if(!package.Permissions.Contains("theme",StringComparer.Ordinal))throw new UnauthorizedAccessException("The theme permission is required to change browser colors.");
        Keys(args,method=="theme.update"?new[]{"windowId","details"}:new[]{"windowId"});_=ThemeWindow(args);
        if(method=="theme.update")_ = ExtensionThemeModel.Parse(Value(args,"details"));
        if(pending.Count>=1024)throw new InvalidOperationException("Too many pending extension operations.");
        var token=Token();pending[token]=new(sender,Stopwatch.GetTimestamp()+IdleTicks){DiagnosticName=StartupDiagnosticOperation(method)};var copied=args.Clone();
        // No UI/native re-entry while the bundle's synchronous request waits.
        if(!TryQueueCreationWork(()=>{if(!disposed)RunThemeOperation(token,sender,package,method,copied);})){pending.Remove(token);throw new InvalidOperationException("The theme operation could not be queued.");}
        return new {pendingId=token};
    }
    private void RunThemeOperation(string token,Endpoint sender,InstalledExtension package,string method,JsonElement args)
    {
        try{
            if(!pending.ContainsKey(token))return;
            if(!CurrentThemePackage(package) || !endpoints.TryGetValue(sender.DocumentId,out var live) || live!=sender)throw new UnauthorizedAccessException("The extension document or package has changed.");
            var window=ThemeWindow(args);var nextGlobal=globalTheme;var nextWindow=windowTheme;JsonElement details;
            if(method=="theme.update"){
                var replacement=new ThemeSelection(package,ExtensionThemeModel.Parse(Value(args,"details")));details=replacement.Theme.Details;
                if(window!=null)nextWindow=replacement;else{nextGlobal=replacement;nextWindow=null;}
            }else{
                // Firefox reset only unloads an applicable caller-owned theme.
                // A global unload clears all window overrides, just as a new
                // global update does; a window reset exposes the global theme.
                if(window!=null){if(!ReferenceEquals((windowTheme??globalTheme)?.Owner,package)){Reply(token,null,null);return;}nextWindow=null;}
                else{if(!ReferenceEquals(globalTheme?.Owner,package)){Reply(token,null,null);return;}nextGlobal=null;nextWindow=null;}
                details=JsonSerializer.SerializeToElement(new {});
            }
            var notice=ThemeNotification(details,window);var observers=InterestedThemeObservers();
            ReserveThemeNotices(observers,notice);
            var oldVisual=(windowTheme??globalTheme)?.Theme;var newVisual=(nextWindow??nextGlobal)?.Theme;
            try{themeHost!.ApplyTheme(newVisual);}catch{try{themeHost!.ApplyTheme(oldVisual);}catch(Exception restore){Log.Write("Browser theme rollback: "+restore.GetType().Name);}throw;}
            globalTheme=nextGlobal;windowTheme=nextWindow;
            themeVisualRevision++;
            foreach(var observer in observers)EnqueueThemeNotice(observer,notice);
            Reply(token,null,null);Schedule();
        }catch(Exception error){Reply(token,null,error is UnauthorizedAccessException?"Theme access denied.":error.Message,failure:PendingFailureForException(error));}
    }
    private static ThemeNotice ThemeNotification(JsonElement details,int? window)
    {
        var info=window is {} id?JsonSerializer.SerializeToElement(new {theme=details,windowId=id}):JsonSerializer.SerializeToElement(new {theme=details});return new(info,System.Text.Encoding.UTF8.GetByteCount(info.GetRawText()));
    }
    private ThemeObserver[] InterestedThemeObservers()=>themeObservers.Values.Where(owner=>CurrentThemeObserver(owner) && (owner.BackgroundInterested || owner.Listeners.Count!=0)).ToArray();
    private void ReserveThemeNotices(ThemeObserver[] recipients,ThemeNotice notice)
    {
        if(themeNoticeCount>=512 || themeNoticeCount+recipients.Length>512 || themeNoticeBytes+(long)notice.Bytes*recipients.Length>8*1024*1024 || recipients.Any(owner=>owner.Notices.Count>=64))throw new InvalidOperationException("The theme notification queue is full.");
    }
    private void EnqueueThemeNotice(ThemeObserver owner,ThemeNotice notice)
    {if(!CurrentThemeObserver(owner))return;owner.Notices.Enqueue(notice);themeNoticeCount++;themeNoticeBytes+=notice.Bytes;QueueThemeDrain(owner);}
    private void QueueThemeDrain(ThemeObserver owner)
    {
        if(owner.Queued || owner.Draining || owner.Notices.Count==0 || !CurrentThemeObserver(owner))return;owner.Queued=true;
        if(!TryQueueCreationWork(()=>{owner.Queued=false;if(CurrentThemeObserver(owner))DrainThemeNotices(owner);else DropThemeObserver(owner);})){owner.Queued=false;DropThemeObserver(owner);}
    }
    private async void DrainThemeNotices(ThemeObserver owner)
    {
        if(owner.Draining || !CurrentThemeObserver(owner))return;owner.Draining=true;
        try{
            for(var count=0;count<16 && CurrentThemeObserver(owner) && owner.Notices.TryPeek(out var notice);count++){
                if(owner.BackgroundInterested && owner.Package.Background!=null){
                    try{
                        var background=EnsureBackground(owner.Package.Id);var task=background.Ready.Task;
                        if(!ReferenceEquals(owner.FailedReady,task) || task.IsCompletedSuccessfully){try{await task.WaitAsync(TimeSpan.FromSeconds(15));owner.FailedReady=null;}catch{owner.FailedReady=task;throw;}}
                    }catch(Exception error){if(!disposed)Log.Write("Theme event background unavailable: "+error.GetType().Name);}
                }
                if(!CurrentThemeObserver(owner) || !owner.Notices.TryPeek(out var first) || !ReferenceEquals(first,notice))break;
                foreach(var endpoint in owner.Listeners.Where(endpoint=>endpoints.TryGetValue(endpoint.DocumentId,out var current) && current==endpoint).ToArray()){
                    if(endpoint.Role=="background" && (!backgrounds.TryGetValue(endpoint.Id,out var background) || background.Endpoint!=endpoint || !background.Ready.Task.IsCompletedSuccessfully))continue;
                    Touch(endpoint.Id);bridge.SendEvent(new {target=endpoint.Target,type="theme.updated",info=notice.Info});
                }
                owner.Notices.Dequeue();themeNoticeCount--;themeNoticeBytes-=notice.Bytes;Schedule();
            }
        }catch(Exception error){if(!disposed)Log.Write("Theme event delivery: "+error.GetType().Name);DropThemeObserver(owner);}
        finally{owner.Draining=false;if(!disposed){QueueThemeDrain(owner);Schedule();}}
    }
    private void DropThemeObserver(ThemeObserver owner)
    {
        if(!themeObservers.TryGetValue(owner.Package.Id,out var current) || !ReferenceEquals(current,owner))return;themeObservers.Remove(owner.Package.Id);
        foreach(var notice in owner.Notices){themeNoticeCount--;themeNoticeBytes-=notice.Bytes;}owner.Notices.Clear();owner.Listeners.Clear();owner.BackgroundInterested=false;
    }
    private void RemoveThemeEndpoint(Endpoint endpoint)
    {if(themeObservers.TryGetValue(endpoint.Id,out var observer))observer.Listeners.Remove(endpoint);}
    private bool HasThemeWork(string id)=>themeObservers.TryGetValue(id,out var observer) && (observer.Queued || observer.Draining || observer.Notices.Count!=0);
    private void ReconcileThemes(IReadOnlyDictionary<string,InstalledExtension> enabled)
    {
        foreach(var observer in themeObservers.Values.ToArray())if(!enabled.TryGetValue(observer.Package.Id,out var package) || !ReferenceEquals(package,observer.Package))DropThemeObserver(observer);
        var notices=new List<ThemeNotice>();var nextGlobal=globalTheme;var nextWindow=windowTheme;
        if(windowTheme!=null && !CurrentThemePackage(windowTheme.Owner)){nextWindow=null;notices.Add(ThemeNotification(JsonSerializer.SerializeToElement(new{}),1));}
        if(globalTheme!=null && !CurrentThemePackage(globalTheme.Owner)){nextGlobal=null;nextWindow=null;notices.Add(ThemeNotification(JsonSerializer.SerializeToElement(new{}),null));}
        if(notices.Count==0)return;
        globalTheme=nextGlobal;windowTheme=nextWindow;
        RestoreRevokedTheme((windowTheme??globalTheme)?.Theme,notices);
    }
    private void RestoreRevokedTheme(ExtensionThemeSnapshot? desired,IReadOnlyList<ThemeNotice> notices)
    {
        var target=themeHost;var revision=++themeVisualRevision;if(target==null)return;
        void Attempt(int remaining){
            if(disposed || revision!=themeVisualRevision || !ReferenceEquals(themeHost,target))return;
            try{target.RevokeTheme(desired);}catch(Exception error){
                Log.Write("Revoked browser theme restore: "+error.GetType().Name);
                // Three attempts across dispatcher turns, never polling. The
                // host retains the authoritative desired snapshot even when a
                // paint fails, so a later system refresh cannot revive it.
                if(remaining>1)TryQueueCreationWork(()=>Attempt(remaining-1));return;
            }
            if(revision!=themeVisualRevision)return;
        // Revocation cannot be refused by notification backpressure. At most
        // two active selections exist. Their small reset notices may cross the
        // normal queue watermark; further updates reject until it drains.
            foreach(var notice in notices)foreach(var observer in InterestedThemeObservers())EnqueueThemeNotice(observer,notice);
        }
        Attempt(3);
    }
    private void DisposeThemes()
    {
        themeVisualRevision++;
        try{themeHost?.RevokeTheme(null);}catch(Exception error){Log.Write("Browser theme shutdown restore: "+error.GetType().Name);}
        themeHost=null;globalTheme=null;windowTheme=null;themeObservers.Clear();themeNoticeCount=0;themeNoticeBytes=0;
    }
}
