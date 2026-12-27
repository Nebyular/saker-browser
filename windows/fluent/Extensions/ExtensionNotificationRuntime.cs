using System.Diagnostics;
using System.Text.Json;

namespace SakerBrowser.Extensions;

internal sealed partial class ExtensionRuntimeCoordinator
{
    private sealed record NotificationEntry(InstalledExtension Owner,string Id,string Token,ExtensionNotificationOptions Options,byte[]? Icon,NativeCreationLease? Creation)
    {internal string Key=>Owner.Id+"\n"+Id;}
    private sealed record NotificationNotice(string Name,object[] Args);
    private sealed class NotificationObserver(InstalledExtension owner,NativeCreationLease? creation)
    {
        internal readonly InstalledExtension Owner=owner;
        internal readonly NativeCreationLease? Creation=creation;
        internal readonly Dictionary<Endpoint,HashSet<string>> Listeners=[];
        internal readonly HashSet<string> BackgroundInterests=[];
        internal readonly Queue<NotificationNotice> Notices=[];
        internal bool Queued,Draining;
    }
    private IExtensionNotificationHost? notificationHost;
    private readonly Dictionary<(string Owner,string Id),NotificationEntry> notifications=[];
    private readonly Dictionary<string,NotificationObserver> notificationObservers=[];
    private readonly Dictionary<string,(InstalledExtension Owner,CancellationTokenSource Cancel)> notificationOperations=[];
    private readonly HashSet<(string Owner,string Id)> notificationPendingKeys=[];
    private readonly SemaphoreSlim notificationReadSlots=new(2,2);
    private int notificationNoticeCount;
    private bool notificationReconcileQueued;
    internal void AttachNotifications(IExtensionNotificationHost value)
    {
        ObjectDisposedException.ThrowIf(disposed,this);
        if(notificationHost!=null && !ReferenceEquals(notificationHost,value))throw new InvalidOperationException("The notification host is already attached.");
        if(!value.Available)throw new NotSupportedException("The native in-browser notification center is unavailable.");
        notificationHost=value;UpdateRuntimeCapabilities();Queue(Reconcile);
    }
    private bool CurrentNotificationOwner(InstalledExtension owner)=>!disposed && notificationHost?.Available==true && manager.Installed.Any(value=>ReferenceEquals(value,owner) && value.Enabled && value.Unsupported.Length==0) && manager.HasPermission(owner,"notifications");
    private bool CurrentNotificationEntry(NotificationEntry entry)=>CurrentNotificationOwner(entry.Owner) && bridge.IsCurrentCreationLease(entry.Creation) && notifications.TryGetValue((entry.Owner.Id,entry.Id),out var current) && ReferenceEquals(current,entry);
    private bool CurrentNotificationObserver(NotificationObserver owner)=>CurrentNotificationOwner(owner.Owner) && bridge.IsCurrentCreationLease(owner.Creation) && notificationObservers.TryGetValue(owner.Owner.Id,out var current) && ReferenceEquals(current,owner);
    private NotificationObserver NotificationObserverFor(InstalledExtension owner)
    {
        if(notificationObservers.TryGetValue(owner.Id,out var old)){
            if(ReferenceEquals(old.Owner,owner) && bridge.IsCurrentCreationLease(old.Creation))return old;
            DropNotificationObserver(old);
        }
        var result=new NotificationObserver(owner,bridge.CaptureCreationLease());notificationObservers.Add(owner.Id,result);return result;
    }
    private static string NotificationId(JsonElement args,bool generated=false)
    {
        var id=args.TryGetProperty("notificationId",out var value) && value.ValueKind==JsonValueKind.String?value.GetString()!:"";
        if(id.Length==0 && generated)return Guid.NewGuid().ToString("N");
        if(id.Length is <1 or >128 || id.Any(char.IsControl))throw new ArgumentException("Invalid notification ID.");return id;
    }
    private object? DispatchNotifications(Endpoint sender,string method,JsonElement args)
    {
        if(sender.Role is not ("background" or "popup" or "options"))throw new UnauthorizedAccessException("Notifications require an authenticated extension page.");
        var owner=EnabledExtension(sender.Id);
        if(!CurrentNotificationOwner(owner))throw new UnauthorizedAccessException("The notifications permission or native presentation host is unavailable.");
        if(method=="notifications.listen"){
            Keys(args,"eventName","enabled");var name=Text(args,"eventName");if(name is not ("onClicked" or "onButtonClicked" or "onClosed"))throw new ArgumentException("Unknown notification event.");
            var enabled=Boolean(args,"enabled")??throw new ArgumentException("Expected notification listener state.");var observer=NotificationObserverFor(owner);
            if(!observer.Listeners.TryGetValue(sender,out var names)){if(!enabled)return null;if(observer.Listeners.Count>=256)throw new InvalidOperationException("Too many notification listeners.");observer.Listeners.Add(sender,names=[]);}
            if(enabled)names.Add(name);else names.Remove(name);
            if(names.Count==0)observer.Listeners.Remove(sender);
            if(sender.Role=="background"){if(enabled)observer.BackgroundInterests.Add(name);else observer.BackgroundInterests.Remove(name);}
            return null;
        }
        // Negative UI cleanup is deferred too: changing chrome layout can call
        // the native viewport-bound path while a bundle request is waiting.
        InvalidateNotifications();
        if(method=="notifications.getAll"){
            Keys(args);return notifications.Values.Where(value=>ReferenceEquals(value.Owner,owner) && CurrentNotificationEntry(value)).ToDictionary(value=>value.Id,value=>value.Options.Wire,StringComparer.Ordinal);
        }
        if(method is not ("notifications.create" or "notifications.update" or "notifications.clear"))throw new NotSupportedException("This notification API is not implemented.");
        Keys(args,method=="notifications.clear"?["notificationId"]:["notificationId","options"]);
        if(args.TryGetProperty("notificationId",out var idValue) && idValue.ValueKind!=JsonValueKind.String)throw new ArgumentException("Notification ID must be a string.");
        var id=NotificationId(args,method=="notifications.create");var key=(owner.Id,id);
        if(notificationPendingKeys.Contains(key))throw new InvalidOperationException("A notification mutation is already pending for this ID.");
        notifications.TryGetValue(key,out var previous);
        if(method!="notifications.create" && previous==null)return false;
        ExtensionNotificationOptions? options=null;
        if(method!="notifications.clear"){
            options=ExtensionNotificationOptions.Parse(Value(args,"options"),method=="notifications.update"?previous?.Options:null);
            _=ExtensionManager.NotificationIconPath(options.IconUrl,owner.Id);
        }
        RequirePendingSpace(sender);
        if(notificationOperations.Count>=32 || notificationOperations.Values.Count(value=>value.Owner.Id==owner.Id)>=8)throw new InvalidOperationException("The notification operation queue is full.");
        var token=Token();pending[token]=new(sender,Stopwatch.GetTimestamp()+IdleTicks){DiagnosticName=StartupDiagnosticOperation(method)};notificationOperations.Add(token,(owner,new()));notificationPendingKeys.Add(key);
        if(!TryQueueCreationWork(()=>RunNotificationMutation(token,sender,owner,id,method,options,previous),()=>FinishNotificationOperation(token,key,null,"The notification caller was retired."))){
            pending.Remove(token);if(notificationOperations.Remove(token,out var rejected))rejected.Cancel.Dispose();notificationPendingKeys.Remove(key);throw new InvalidOperationException("The notification operation could not be queued.");
        }
        return new{pendingId=token};
    }
    private bool NotificationCallerCurrent(string token,Endpoint sender,InstalledExtension owner)=>pending.ContainsKey(token) && notificationOperations.TryGetValue(token,out var operation) && ReferenceEquals(operation.Owner,owner)
        && CurrentNotificationOwner(owner) && endpoints.TryGetValue(sender.DocumentId,out var live) && live==sender && bridge.IsCurrentNativeIdentity(sender.NativeCreation);
    private async void RunNotificationMutation(string token,Endpoint sender,InstalledExtension owner,string id,string method,ExtensionNotificationOptions? options,NotificationEntry? previous)
    {
        var key=(owner.Id,id);
        try{
            if(!NotificationCallerCurrent(token,sender,owner))throw new UnauthorizedAccessException("The notification caller changed.");
            if(method=="notifications.clear"){
                if(!notifications.TryGetValue(key,out var current) || !ReferenceEquals(current,previous)){FinishNotificationOperation(token,key,false,null);return;}
                RemoveNotification(current,false,true);FinishNotificationOperation(token,key,true,null);return;
            }
            byte[]? icon=null;var path=ExtensionManager.NotificationIconPath(options!.IconUrl,owner.Id);
            if(path.Length!=0){
                var cancellation=notificationOperations[token].Cancel.Token;
                await notificationReadSlots.WaitAsync(cancellation);
                try{icon=await Task.Run(()=>manager.ReadNotificationIcon(owner,path,cancellation),cancellation);}finally{notificationReadSlots.Release();}
            }
            // IO continuations never assume a WinUI SynchronizationContext.
            // If the owning dispatcher is gone, never touch its dictionaries or
            // send a native reply from this IO continuation. Shutdown owns them.
            dispatcher.TryEnqueue(()=>CompleteNotificationPresentation(token,sender,owner,id,method,options,icon,previous));
        }catch(Exception error){
            dispatcher.TryEnqueue(()=>FinishNotificationOperation(token,key,null,error is UnauthorizedAccessException?"Notification access denied.":error.Message));
        }
    }
    private void CompleteNotificationPresentation(string token,Endpoint sender,InstalledExtension owner,string id,string method,ExtensionNotificationOptions options,byte[]? icon,NotificationEntry? previous)
    {
        var key=(owner.Id,id);
        try{
            if(!NotificationCallerCurrent(token,sender,owner))throw new UnauthorizedAccessException("The notification caller changed.");
            notifications.TryGetValue(key,out var current);if(!ReferenceEquals(current,previous))throw new InvalidOperationException("The notification changed while its icon was loading.");
            if(current==null && (notifications.Count>=32 || notifications.Values.Count(value=>value.Owner.Id==owner.Id)>=8))throw new InvalidOperationException("Too many active notifications.");
            if(notifications.Values.Sum(value=>value.Options.TextBytes)-(current?.Options.TextBytes??0)+options.TextBytes>128*1024
                || notifications.Values.Sum(value=>value.Icon?.Length??0)-(current?.Icon?.Length??0)+(icon?.Length??0)>8*1024*1024)throw new InvalidOperationException("Notification presentation exceeds its memory quota.");
            var replacement=new NotificationEntry(owner,id,Token(),options,icon,bridge.CaptureCreationLease());notifications[key]=replacement;
            try{PresentNotification(replacement);}catch{if(current==null)notifications.Remove(key);else{notifications[key]=current;try{PresentNotification(current);}catch{}}throw;}
            FinishNotificationOperation(token,key,method=="notifications.create"?id:true,null);
        }catch(Exception error){FinishNotificationOperation(token,key,null,error is UnauthorizedAccessException?"Notification access denied.":error.Message);}
    }
    private void PresentNotification(NotificationEntry entry)=>notificationHost!.Show(new(entry.Key,entry.Token,entry.Owner.Name,entry.Options,entry.Icon),(kind,index)=>{
        // Native UI callbacks are hints bound to this exact entry incarnation.
        // Never route by extension-supplied text or accept an old row's callback.
        if(!CurrentNotificationEntry(entry))return;
        if(kind=="close"){RemoveNotification(entry,true,true);return;}
        if(kind=="click" && entry.Options.Clickable)QueueNotificationNotice(entry.Owner,new("onClicked",[entry.Id]));
        else if(kind=="button" && index>=0 && index<entry.Options.Buttons.Length)QueueNotificationNotice(entry.Owner,new("onButtonClicked",[entry.Id,index]));
    });
    private void FinishNotificationOperation(string token,(string Owner,string Id) key,object? result,string? error)
    {
        if(notificationOperations.Remove(token,out var operation))operation.Cancel.Dispose();notificationPendingKeys.Remove(key);
        if(!disposed && pending.ContainsKey(token))Reply(token,result,error);
    }
    private void RemoveNotification(NotificationEntry entry,bool byUser,bool notify)
    {
        if(!notifications.TryGetValue((entry.Owner.Id,entry.Id),out var current) || !ReferenceEquals(current,entry))return;
        notificationHost?.Remove(entry.Key);notifications.Remove((entry.Owner.Id,entry.Id));
        if(notify && CurrentNotificationOwner(entry.Owner))QueueNotificationNotice(entry.Owner,new("onClosed",[entry.Id,byUser]));
    }
    private void QueueNotificationNotice(InstalledExtension package,NotificationNotice notice)
    {
        var observer=NotificationObserverFor(package);
        if(!CurrentNotificationObserver(observer) || !observer.BackgroundInterests.Contains(notice.Name) && !observer.Listeners.Values.Any(value=>value.Contains(notice.Name)))return;
        // Actual UI can produce repeated clicks while a background wakes. Bound
        // transport work; delivery pressure never prevents a user closing a row.
        if(notificationNoticeCount>=128 || observer.Notices.Count>=32){Log.Write("Extension notification event queue is full.");return;}
        observer.Notices.Enqueue(notice);notificationNoticeCount++;QueueNotificationDrain(observer);
    }
    private void QueueNotificationDrain(NotificationObserver observer)
    {
        if(observer.Queued || observer.Draining || observer.Notices.Count==0 || !CurrentNotificationObserver(observer))return;observer.Queued=true;
        if(!TryQueueCreationWork(()=>{observer.Queued=false;if(CurrentNotificationObserver(observer))DrainNotificationNotices(observer);else DropNotificationObserver(observer);},()=>DropNotificationObserver(observer)))DropNotificationObserver(observer);
    }
    private async void DrainNotificationNotices(NotificationObserver observer)
    {
        if(observer.Draining || !CurrentNotificationObserver(observer))return;observer.Draining=true;
        try{
            if(observer.BackgroundInterests.Count!=0 && observer.Owner.Background!=null)try{await EnsureBackground(observer.Owner.Id).Ready.Task.WaitAsync(TimeSpan.FromSeconds(15));}catch(Exception error){Log.Write("Notification background unavailable: "+error.GetType().Name);}
            for(var count=0;count<16 && CurrentNotificationObserver(observer) && observer.Notices.TryDequeue(out var notice);count++){
                notificationNoticeCount--;
                foreach(var listener in observer.Listeners.ToArray()){
                    if(!CurrentNotificationObserver(observer))break;
                    if(!listener.Value.Contains(notice.Name))continue;
                    if(!endpoints.TryGetValue(listener.Key.DocumentId,out var live) || live!=listener.Key || !bridge.IsCurrentNativeIdentity(listener.Key.NativeCreation)){observer.Listeners.Remove(listener.Key);continue;}
                    Touch(observer.Owner.Id);bridge.SendEvent(new{target=listener.Key.Target,type="notifications.event",eventName=notice.Name,args=notice.Args});
                }
            }
        }finally{observer.Draining=false;if(!disposed){QueueNotificationDrain(observer);Schedule();}}
    }
    private void DropNotificationObserver(NotificationObserver observer)
    {
        if(!notificationObservers.TryGetValue(observer.Owner.Id,out var current) || !ReferenceEquals(current,observer))return;
        notificationObservers.Remove(observer.Owner.Id);notificationNoticeCount-=observer.Notices.Count;observer.Notices.Clear();observer.Listeners.Clear();
    }
    private void ReconcileNotifications()
    {
        foreach(var entry in notifications.Values.Where(value=>!CurrentNotificationEntry(value)).ToArray())RemoveNotification(entry,false,false);
        foreach(var observer in notificationObservers.Values.Where(value=>!CurrentNotificationObserver(value)).ToArray())DropNotificationObserver(observer);
        foreach(var operation in notificationOperations.Values.Where(value=>!CurrentNotificationOwner(value.Owner)).ToArray())operation.Cancel.Cancel();
    }
    private void InvalidateNotifications()
    {
        if(disposed || notificationReconcileQueued)return;notificationReconcileQueued=true;
        dispatcher.TryEnqueue(()=>{notificationReconcileQueued=false;if(!disposed)ReconcileNotifications();});
    }
    private bool HasNotificationWork(string id)=>notificationOperations.Values.Any(value=>value.Owner.Id==id) || notificationObservers.TryGetValue(id,out var observer) && (observer.Queued || observer.Draining || observer.Notices.Count!=0);
    private void RemoveNotificationEndpoint(Endpoint endpoint)
    {if(notificationObservers.TryGetValue(endpoint.Id,out var observer))observer.Listeners.Remove(endpoint);}
    private void DisposeNotifications()
    {
        foreach(var entry in notifications.Values.ToArray())try{notificationHost?.Remove(entry.Key);}catch(Exception error){Log.Write("Notification shutdown: "+error.GetType().Name);}
        foreach(var operation in notificationOperations.Values)operation.Cancel.Cancel();
        notifications.Clear();notificationObservers.Clear();notificationNoticeCount=0;notificationHost=null;
    }
}
