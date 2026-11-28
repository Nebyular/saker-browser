using System.Globalization;
using System.Text.Json;
using System.Threading;

namespace SakerBrowser.Extensions;

// Native metadata only. Website authority is returned from the UI process's
// authenticated page callback after comparing the adapter's claimed metadata.
internal sealed record NativeCreationIdentity(string Owner,string OwnerGeneration,string ConfigurationGeneration,string NativePageProxyId,string TargetPageId,string TargetFrameId,string TargetDocumentId,string TargetDocumentProcessId,string TargetGeneration,byte Role,string ActualUrl,string EffectiveUrl,bool Inherited)
{
    internal string? BrowserDocumentIncarnation {get;init;}
    internal string AuthorityKey=>string.Join('/',Owner,OwnerGeneration,ConfigurationGeneration,NativePageProxyId,TargetPageId,TargetFrameId,TargetDocumentId,TargetDocumentProcessId,TargetGeneration,Role.ToString(CultureInfo.InvariantCulture))+(BrowserDocumentIncarnation is {} incarnation?"/"+incarnation:"");
    internal NativeCreationLease CreationLease=>new(Owner,OwnerGeneration,ConfigurationGeneration);
    internal static string RequiredString(JsonElement value,string key,int maximum=256)
    {if(!value.TryGetProperty(key,out var item) || item.ValueKind!=JsonValueKind.String || item.GetString() is not {Length:>0} text || text.Length>maximum || text.Any(char.IsControl))throw new UnauthorizedAccessException("Native creation metadata is missing.");return text;}
    internal static string Decimal(JsonElement value,string key)
    {var text=RequiredString(value,key,20);if(!ulong.TryParse(text,NumberStyles.None,CultureInfo.InvariantCulture,out var number) || number==0 || number.ToString(CultureInfo.InvariantCulture)!=text)throw new UnauthorizedAccessException("Native identity is not lossless decimal.");return text;}
    internal static NativeCreationIdentity Parse(JsonElement value,string expectedUrl,bool content)
    {
        if(value.ValueKind!=JsonValueKind.Object)throw new UnauthorizedAccessException();
        var role=value.GetProperty("role").GetByte();if(role!=(content?2:1))throw new UnauthorizedAccessException("Native creation role differs.");
        var actual=RequiredString(value,"actualURL",8192);if(actual!=expectedUrl)throw new UnauthorizedAccessException("Native actual URL differs.");
        var inherited=value.TryGetProperty("inherited",out var inheritedValue) && inheritedValue.ValueKind==JsonValueKind.True;
        var effective=value.TryGetProperty("effectiveURL",out var effectiveValue) && effectiveValue.ValueKind==JsonValueKind.String?effectiveValue.GetString()??"":"";
        if(content) {
            if(!Uri.TryCreate(effective,UriKind.Absolute,out var effectiveUri) || effectiveUri.Scheme is not ("http" or "https"))throw new UnauthorizedAccessException("No native effective HTTP URL.");
            var actualKind=actual.Split('?', '#')[0];
            if(inherited ? actualKind is not ("about:blank" or "about:srcdoc") : effective!=actual)throw new UnauthorizedAccessException("Invalid inherited native URL record.");
        } else if(inherited || effective.Length!=0)throw new UnauthorizedAccessException("Owned metadata cannot supply creator authority.");
        return new(RequiredString(value,"owner"),Decimal(value,"ownerGeneration"),Decimal(value,"configurationGeneration"),Decimal(value,"nativePageProxyId"),Decimal(value,"targetPageId"),Decimal(value,"targetFrameId"),RequiredString(value,"targetDocumentId",128),Decimal(value,"targetDocumentProcessId"),Decimal(value,"targetGeneration"),role,actual,effective,inherited);
    }
}

internal enum NativeCreationState { Ready, Retiring, RecreateRequired, Failed }
internal sealed record NativeCreationTicket(long Token,NativeCreationPlan Plan);
internal sealed class NativeCreationReservations
{
    private long next;
    private readonly Dictionary<long,NativeCreationTicket> pending=[];
    internal int Count=>pending.Count;
    internal NativeCreationTicket Reserve(NativeCreationPlan plan)
    {var ticket=new NativeCreationTicket(checked(++next),plan);pending.Add(ticket.Token,ticket);return ticket;}
    internal bool Contains(NativeCreationTicket ticket)=>pending.TryGetValue(ticket.Token,out var current) && ReferenceEquals(current,ticket);
    internal void Complete(NativeCreationTicket ticket)
    {if(!Contains(ticket))throw new InvalidOperationException("Creation reservation is not live.");pending.Remove(ticket.Token);}
}
// A browser intent can outlive its initiating Document, but never the admitted
// owner/configuration. This is also the execution-context stamp for queued work.
internal sealed record NativeCreationLease(string Owner,string OwnerGeneration,string ConfigurationGeneration)
{
    internal static NativeCreationLease From(NativeCreationPlan plan)=>new(plan.Owner,plan.OwnerGeneration.ToString(CultureInfo.InvariantCulture),plan.ConfigurationGeneration.ToString(CultureInfo.InvariantCulture));
    internal bool IsCurrent(NativeCreationPlan? plan,NativeCreationState state)=>state==NativeCreationState.Ready && plan!=null && this==From(plan);
    internal bool TryRun(NativeCreationPlan? plan,NativeCreationState state,Action action)
    {
        if(!IsCurrent(plan,state))return false;
        using var scope=NativeCreationWorkScope.Enter(this);action();return true;
    }
}
internal static class NativeCreationWorkScope
{
    private static readonly AsyncLocal<NativeCreationLease?> current=new();
    internal static NativeCreationLease? Current=>current.Value;
    internal static IDisposable Enter(NativeCreationLease lease)
    {var previous=current.Value;current.Value=lease;return new Restore(previous);}
    private sealed class Restore(NativeCreationLease? previous):IDisposable
    {public void Dispose()=>current.Value=previous;}
}
internal static class NativeCreationTestHeader
{
    internal const string OptIn="I_ACCEPT_UNPROVEN_CREATOR_V2";
    internal static void Validate(JsonElement root,string optIn)
    {
        if(root.EnumerateObject().Select(value=>value.Name).Distinct(StringComparer.Ordinal).Count()!=root.EnumerateObject().Count())throw new InvalidDataException("Duplicate test admission field.");
        if(optIn!=OptIn || root.GetProperty("version").GetInt32()!=1 || root.GetProperty("kind").GetString()!="native-creator-first-runtime-test" || root.GetProperty("admission").GetString()!="test-only" || root.GetProperty("sourceRole").GetString()!="frozen-isolated-host-fork" || root.GetProperty("nativeExtensionCreationABI").GetInt32()!=2 || root.GetProperty("architecture").GetString()!="x64")throw new InvalidDataException("Explicit native creator test admission is required.");
        var evidence=root.GetProperty("runtimeEvidence");
        if(evidence.EnumerateObject().Select(value=>value.Name).Distinct(StringComparer.Ordinal).Count()!=evidence.EnumerateObject().Count())throw new InvalidDataException("Duplicate test evidence field.");
        foreach(var field in new[]{"runtimeTested","initialStaticPreparation","nativeGenerationDispatch","retirementBarrier"})if(evidence.GetProperty(field).ValueKind!=JsonValueKind.False)throw new InvalidDataException("First-runtime test admission must remain explicitly unproven.");
    }
}
internal sealed record NativeCreationPlan(string Owner,ulong OwnerGeneration,ulong ConfigurationGeneration,string PackageJson,string Json)
{
    internal static NativeCreationPlan Create(string owner,ulong ownerGeneration,ulong generation,string configuration)
    {
        using var parsed=JsonDocument.Parse(configuration,new JsonDocumentOptions{MaxDepth=64});
        var value=parsed.RootElement;
        var json=JsonSerializer.Serialize(new {version=2,creation=new {abi=1,owner,ownerGeneration=ownerGeneration.ToString(CultureInfo.InvariantCulture),configurationGeneration=generation.ToString(CultureInfo.InvariantCulture)},extensions=value.GetProperty("extensions")});
        if(json.Length>16*1024*1024)throw new InvalidDataException("Creation plan exceeds its native string bound.");
        return new(owner,ownerGeneration,generation,configuration,json);
    }
}

// Barrier membership is supplied by the UI engine, never inferred from renderer
// PageBound announcements. Process death is a failure, not an implicit ack.
internal sealed record NativeCreationBarrierResult(bool Success,string Owner,string OwnerGeneration,string ConfigurationGeneration,string NativePageProxyId,string BarrierId,string Error)
{
    internal static NativeCreationBarrierResult Parse(JsonElement value)
    {
        var owner=NativeCreationIdentity.RequiredString(value,"owner");
        var ownerGeneration=NativeCreationIdentity.Decimal(value,"ownerGeneration");
        var generation=NativeCreationIdentity.Decimal(value,"configurationGeneration");
        var page=NativeCreationIdentity.Decimal(value,"nativePageProxyId");
        var barrier=NativeCreationIdentity.Decimal(value,"barrierId");
        bool success=value.GetProperty("success").ValueKind==JsonValueKind.True;
        var processes=value.GetProperty("processes");if(processes.ValueKind!=JsonValueKind.Array || processes.GetArrayLength()>256)throw new InvalidDataException("Invalid authoritative retirement set.");
        var seen=new HashSet<string>(StringComparer.Ordinal);
        foreach(var process in processes.EnumerateArray()) {
            var key=NativeCreationIdentity.Decimal(process,"processId")+"/"+NativeCreationIdentity.Decimal(process,"rendererPageId");
            if(!seen.Add(key) || process.GetProperty("retired").ValueKind!=JsonValueKind.True)success=false;
        }
        if(value.GetProperty("version").GetInt32()!=2 || value.GetProperty("recreationRequired").ValueKind!=JsonValueKind.True)success=false;
        return new(success,owner,ownerGeneration,generation,page,barrier,value.TryGetProperty("reason",out var error) && error.ValueKind==JsonValueKind.String?error.GetString()??"":"");
    }
}
