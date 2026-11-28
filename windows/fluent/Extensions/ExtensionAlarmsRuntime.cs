using System.Diagnostics;
using System.Text.Json;

namespace SakerBrowser.Extensions;

internal sealed partial class ExtensionRuntimeCoordinator
{
    private sealed class AlarmOwner(InstalledExtension package,long token)
    {
        internal readonly InstalledExtension Package=package;
        internal NativeCreationLease? Creation;
        internal readonly long Token=token;
        internal readonly Queue<ExtensionAlarmFire> Fires=[];
        internal bool BackgroundInterested,Queued,Draining;
        internal Task<Endpoint>? FailedReady;
    }
    private readonly ExtensionAlarmScheduler alarms=new(Stopwatch.Frequency);
    private readonly Dictionary<string,AlarmOwner> alarmOwners=[];
    private readonly HashSet<Endpoint> alarmListeners=[];
    private long alarmOwnerSerial;
    private static double AlarmWallClock()=>DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    private bool CurrentAlarmOwner(AlarmOwner owner)=>!disposed && bridge.CreationWorkIsCurrent && bridge.IsCurrentCreationLease(owner.Creation) && alarmOwners.TryGetValue(owner.Package.Id,out var current) && ReferenceEquals(current,owner)
        && manager.Installed.Any(value=>ReferenceEquals(value,owner.Package) && value.Enabled && value.Unsupported.Length==0 && value.Permissions.Contains("alarms"));
    private AlarmOwner GetAlarmOwner(InstalledExtension package)
    {
        if(alarmOwners.TryGetValue(package.Id,out var owner)) {
            if(ReferenceEquals(owner.Package,package) && bridge.IsCurrentCreationLease(owner.Creation))return owner;DropAlarmOwner(owner);
        }
        owner=new(package,checked(++alarmOwnerSerial)){Creation=bridge.CaptureCreationLease()};alarmOwners[package.Id]=owner;return owner;
    }
    private static string AlarmName(JsonElement args)
    {
        if(!args.TryGetProperty("name",out var value))return "";
        if(value.ValueKind!=JsonValueKind.String)throw new ArgumentException("Alarm name must be a string.");
        return ExtensionAlarmScheduler.ValidateName(value.GetString()!);
    }
    private static ExtensionAlarmInfo AlarmInfo(JsonElement args)
    {
        if(!args.TryGetProperty("alarmInfo",out var info) || info.ValueKind!=JsonValueKind.Object)throw new ArgumentException("Alarm information must be an object.");
        var fields=new HashSet<string>(StringComparer.Ordinal);double? when=null,delay=null,period=null;
        foreach(var property in info.EnumerateObject()) {
            if(!fields.Add(property.Name))throw new ArgumentException("Duplicate alarm information field.");
            if(property.Name is not ("when" or "delayInMinutes" or "periodInMinutes"))throw new NotSupportedException("This alarm information field is not implemented.");
            if(property.Value.ValueKind!=JsonValueKind.Number || !property.Value.TryGetDouble(out var value) || !double.IsFinite(value))throw new ArgumentException("Alarm timing must be a finite number.");
            switch(property.Name){case "when":when=value;break;case "delayInMinutes":delay=value;break;case "periodInMinutes":period=value;break;}
        }
        return new(when,delay,period);
    }
    private object? DispatchAlarms(Endpoint sender,string method,JsonElement args)
    {
        if(sender.Role is not ("background" or "popup" or "options"))throw new UnauthorizedAccessException("Alarms require an authenticated extension page.");
        var package=EnabledExtension(sender.Id);
        if(!package.Permissions.Contains("alarms"))throw new UnauthorizedAccessException("This extension did not request the alarms permission.");
        if(args.ValueKind!=JsonValueKind.Object)throw new ArgumentException("Expected alarm API arguments.");
        var owner=GetAlarmOwner(package);
        switch(method) {
            case "alarms.listen":
                Keys(args,"enabled");var enabled=Boolean(args,"enabled")??throw new ArgumentException("Expected alarm listener state.");
                if(enabled)alarmListeners.Add(sender);else alarmListeners.Remove(sender);
                // The logical background interest outlives an idle realm; live
                // endpoints themselves never do. Explicit removeListener clears it.
                if(sender.Role=="background")owner.BackgroundInterested=enabled;return null;
            case "alarms.create":Keys(args,"name","alarmInfo");alarms.Create(owner.Token,AlarmName(args),AlarmInfo(args),Stopwatch.GetTimestamp(),AlarmWallClock());return null;
            case "alarms.get":Keys(args,"name");return alarms.Get(owner.Token,AlarmName(args));
            case "alarms.getAll":Keys(args);return alarms.GetAll(owner.Token);
            case "alarms.clear":Keys(args,"name");return alarms.Clear(owner.Token,AlarmName(args));
            case "alarms.clearAll":Keys(args);alarms.ClearAll(owner.Token);return null;
            default:throw new NotSupportedException("This alarms method is not implemented.");
        }
    }
    private void CollectAlarms(long now)
    {
        foreach(var fire in alarms.TakeDue(now)) {
            var owner=alarmOwners.Values.SingleOrDefault(value=>value.Token==fire.Owner);
            if(owner==null || !CurrentAlarmOwner(owner)){if(owner!=null)DropAlarmOwner(owner);else alarms.RemoveOwner(fire.Owner);continue;}
            owner.Fires.Enqueue(fire);QueueAlarmDrain(owner);
        }
    }
    private void QueueAlarmDrain(AlarmOwner owner)
    {
        if(owner.Queued || owner.Draining || owner.Fires.Count==0 || !CurrentAlarmOwner(owner))return;
        owner.Queued=true;
        if(!TryQueueCreationWork(()=>{owner.Queued=false;if(CurrentAlarmOwner(owner))DrainAlarms(owner);else DropAlarmOwner(owner);})) {owner.Queued=false;DropAlarmOwner(owner);}
    }
    private async void DrainAlarms(AlarmOwner owner)
    {
        if(owner.Draining || !CurrentAlarmOwner(owner))return;owner.Draining=true;
        try {
            // Bound each UI turn. Already-ready backgrounds may complete awaits
            // inline, so a full quota of immediate alarms must still yield.
            for(var count=0;count<16 && CurrentAlarmOwner(owner) && owner.Fires.TryDequeue(out var fire);count++) {
                try {
                    if(owner.BackgroundInterested && owner.Package.Background!=null) {
                        try {
                            var background=EnsureBackground(owner.Package.Id);var ready=background.Ready.Task;
                            // A failed readiness generation is not awaited for
                            // every queued alarm. A new page/task may try again;
                            // existing popup/options listeners still receive this fire.
                            if(!ReferenceEquals(owner.FailedReady,ready) || ready.IsCompletedSuccessfully) {
                                try {await ready.WaitAsync(TimeSpan.FromSeconds(15));owner.FailedReady=null;}
                                catch {owner.FailedReady=ready;throw;}
                            }
                        }
                        catch(Exception error){if(!disposed)Log.Write("Extension alarm background unavailable: "+error.GetType().Name);}
                    }
                    if(!CurrentAlarmOwner(owner))break;
                    foreach(var endpoint in alarmListeners.Where(value=>value.Id==owner.Package.Id && endpoints.TryGetValue(value.DocumentId,out var current) && current==value).ToArray()) {
                        if(!CurrentAlarmOwner(owner))break;
                        bridge.SendEvent(new {target=endpoint.Target,type="alarms.alarm",alarm=fire.Alarm});
                    }
                    Touch(owner.Package.Id);
                }catch(Exception error){if(!disposed)Log.Write("Extension alarm delivery: "+error.GetType().Name);}
                finally {if(!alarms.Complete(fire,Stopwatch.GetTimestamp(),AlarmWallClock()))Log.Write("Extension repeating alarm exceeded the scheduling range and was retired.");}
            }
        }finally {
            owner.Draining=false;
            if(CurrentAlarmOwner(owner))QueueAlarmDrain(owner);else DropAlarmOwner(owner);
            Schedule();
        }
    }
    private bool HasAlarmWork(string id)=>alarmOwners.TryGetValue(id,out var owner) && (owner.Fires.Count!=0 || owner.Queued || owner.Draining);
    private void DropAlarmOwner(AlarmOwner owner)
    {
        // An old async drainer must not remove a replacement incarnation.
        if(alarmOwners.TryGetValue(owner.Package.Id,out var current) && ReferenceEquals(current,owner)) {
            alarmOwners.Remove(owner.Package.Id);alarmListeners.RemoveWhere(value=>value.Id==owner.Package.Id);
        }
        alarms.RemoveOwner(owner.Token);owner.Fires.Clear();owner.BackgroundInterested=false;
    }
    private void ReconcileAlarms(Dictionary<string,InstalledExtension> enabled)
    {
        foreach(var owner in alarmOwners.Values.ToArray())if(!enabled.TryGetValue(owner.Package.Id,out var current) || !ReferenceEquals(current,owner.Package) || !current.Permissions.Contains("alarms"))DropAlarmOwner(owner);
        alarmListeners.RemoveWhere(endpoint=>!enabled.TryGetValue(endpoint.Id,out var extension) || !extension.Permissions.Contains("alarms") || !endpoints.TryGetValue(endpoint.DocumentId,out var current) || current!=endpoint);
    }
    private void RemoveAlarmEndpoint(Endpoint endpoint)=>alarmListeners.Remove(endpoint);
    private void DisposeAlarms(){alarms.Clear();alarmOwners.Clear();alarmListeners.Clear();}
}
