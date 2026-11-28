using System.Text;
using System.Text.Json.Serialization;

namespace SakerBrowser.Extensions;

internal sealed record ExtensionAlarmInfo(double? When=null,double? DelayInMinutes=null,double? PeriodInMinutes=null);
internal sealed record ExtensionAlarmValue(
    [property:JsonPropertyName("name")]string Name,
    [property:JsonPropertyName("scheduledTime")]double ScheduledTime,
    [property:JsonPropertyName("periodInMinutes"),JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]double? PeriodInMinutes);
internal sealed record ExtensionAlarmFire(long Owner,long Serial,ExtensionAlarmValue Alarm);

// Pure UI-owned bookkeeping: clocks are supplied by the coordinator/tests, and
// this class never starts a timer or calls an extension. A selected fire owns a
// quota unit until completion, even if clear/replace removes its future alarm.
internal sealed class ExtensionAlarmScheduler(long frequency)
{
    internal const int MaximumPerOwner=500,MaximumTotal=4096,MaximumNameBytes=1024;
    private static readonly UTF8Encoding utf8=new(false,true);
    private sealed class Entry(long owner,string name,long serial,long due,double scheduled,double? period)
    {
        internal readonly long Owner=owner,Serial=serial;
        internal readonly string Name=name;
        internal readonly double? Period=period;
        internal long Due=due;
        internal double Scheduled=scheduled;
        internal bool Active=true,Pending;
        internal ExtensionAlarmValue Value=>new(Name,Scheduled,Period);
    }
    private readonly Dictionary<(long Owner,string Name),Entry> active=[];
    private readonly Dictionary<long,Entry> units=[];
    private readonly Dictionary<long,int> counts=[];
    private long serial;
    internal int WorkUnits=>units.Count;
    internal int OwnerWorkUnits(long owner)=>counts.GetValueOrDefault(owner);
    internal long? NextDue=>active.Values.Where(value=>!value.Pending).Select(value=>(long?)value.Due).Min();

    internal static string ValidateName(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        if(utf8.GetByteCount(name)>MaximumNameBytes)throw new ArgumentException("Alarm name exceeds the 1024-byte UTF-8 limit.");
        return name; // Empty, control and NUL characters are valid opaque names.
    }
    private static double Finite(double value)
    {
        if(!double.IsFinite(value))throw new ArgumentException("Alarm timing must be finite.");return value;
    }
    private long Due(long now,double milliseconds)
    {
        if(frequency<=0 || now<0)throw new ArgumentException("Invalid monotonic alarm clock.");
        var ticks=Math.Ceiling(Math.Max(0,milliseconds)*frequency/1000.0);
        try {var delta=checked((long)ticks);var result=checked(now+delta);if(result==long.MaxValue)throw new OverflowException();return result;}
        catch(OverflowException){throw new ArgumentException("Alarm delay exceeds the monotonic scheduling range.");}
    }
    internal void Create(long owner,string name,ExtensionAlarmInfo info,long now,double unixMilliseconds)
    {
        if(owner<=0)throw new ArgumentException("An alarm owner is required.");
        ValidateName(name);Finite(unixMilliseconds);
        if(info.When is {} when)Finite(when);
        if(info.DelayInMinutes is {} delay)Finite(delay);
        if(info.PeriodInMinutes is {} period){Finite(period);if(period<0)throw new ArgumentException("A repeating alarm period must not be negative.");Due(now,Finite(period*60000));}
        // Firefox's pinned implementation uses truthy when, then truthy delay,
        // then period. A supplied empty info object is normalized to an immediate
        // finite scheduledTime instead of propagating its internal NaN corner.
        var scheduled=info.When is {} at && at!=0?at:Finite(unixMilliseconds+Finite((info.DelayInMinutes is {} after && after!=0?after:info.PeriodInMinutes??0)*60000));
        var due=Due(now,Finite(scheduled-unixMilliseconds));
        active.TryGetValue((owner,name),out var previous);
        var additional=previous is {Pending:false}?0:1;
        if(units.Count+additional>MaximumTotal || counts.GetValueOrDefault(owner)+additional>MaximumPerOwner)throw new InvalidOperationException("Alarm quota exceeded, including selected fires awaiting delivery.");
        var nextSerial=checked(serial+1);
        if(previous!=null)Retire(previous);
        var entry=new Entry(owner,name,nextSerial,due,scheduled,info.PeriodInMinutes);serial=nextSerial;
        active[(owner,name)]=entry;units.Add(entry.Serial,entry);counts[owner]=counts.GetValueOrDefault(owner)+1;
    }
    internal ExtensionAlarmValue? Get(long owner,string name)
    {ValidateName(name);return active.TryGetValue((owner,name),out var entry)?entry.Value:null;}
    internal ExtensionAlarmValue[] GetAll(long owner)=>active.Values.Where(value=>value.Owner==owner).OrderBy(value=>value.Serial).Select(value=>value.Value).ToArray();
    internal bool Clear(long owner,string name)
    {ValidateName(name);if(!active.TryGetValue((owner,name),out var entry))return false;Retire(entry);return true;}
    internal void ClearAll(long owner)
    {foreach(var entry in active.Values.Where(value=>value.Owner==owner).ToArray())Retire(entry);}
    private void Retire(Entry entry)
    {
        active.Remove((entry.Owner,entry.Name));entry.Active=false;
        if(!entry.Pending)RemoveUnit(entry);
    }
    private void RemoveUnit(Entry entry)
    {
        if(!units.Remove(entry.Serial))return;
        var count=counts[entry.Owner]-1;if(count==0)counts.Remove(entry.Owner);else counts[entry.Owner]=count;
    }
    internal ExtensionAlarmFire[] TakeDue(long now,int maximum=64)
    {
        if(maximum<=0)throw new ArgumentOutOfRangeException(nameof(maximum));
        var selected=active.Values.Where(value=>!value.Pending && value.Due<=now).OrderBy(value=>value.Due).ThenBy(value=>value.Serial).Take(maximum).ToArray();
        foreach(var entry in selected) {
            entry.Pending=true;
            if(entry.Period is not >0){active.Remove((entry.Owner,entry.Name));entry.Active=false;}
        }
        return selected.Select(value=>new ExtensionAlarmFire(value.Owner,value.Serial,value.Value)).ToArray();
    }
    internal bool Complete(ExtensionAlarmFire fire,long now,double unixMilliseconds)
    {
        if(!units.TryGetValue(fire.Serial,out var entry) || entry.Owner!=fire.Owner || !entry.Pending)return true;
        if(!entry.Active){entry.Pending=false;RemoveUnit(entry);return true;}
        // Rearm after delivery, never once per missed interval. A replaced or
        // cleared instance is inactive, so its late completion cannot rearm the
        // new alarm with the same name. One repeat has only one selected fire.
        try {
            var scheduled=Finite(unixMilliseconds+Finite(entry.Period!.Value*60000));
            var due=Due(now,entry.Period.Value*60000);
            entry.Scheduled=scheduled;entry.Due=due;entry.Pending=false;return true;
        }catch(ArgumentException) {
            // An accepted near-range period can cease to fit after its first
            // delivery. Retire it without escaping the async-void UI drainer.
            entry.Pending=false;Retire(entry);return false;
        }
    }
    internal void RemoveOwner(long owner)
    {
        foreach(var entry in units.Values.Where(value=>value.Owner==owner).ToArray()) {
            if(entry.Active)active.Remove((entry.Owner,entry.Name));units.Remove(entry.Serial);
        }
        counts.Remove(owner);
    }
    internal void Clear(){active.Clear();units.Clear();counts.Clear();}
}
