using System.Globalization;
using System.Text.Json;

namespace SakerBrowser.Extensions;

// Optional diagnostic surface: copied handles are ordinary WK objects. Neither
// an observation nor a decoded field can authorize a navigation/resource.
internal interface IExtensionFramePartitionDiagnosticsNative
{
    IntPtr CopyDiagnosticFrameHandle(IntPtr page,IntPtr action,ulong expectedFrame);
    bool TryReadPartitionDiagnostic(IntPtr page,IntPtr handle,ulong expectedFrame,out ExtensionFramePartitionDiagnosticState state);
}
internal sealed record ExtensionFramePartitionDiagnosticState(string Phase,string Lifecycle,string Retirement,string Resource,
    uint Total,uint Rejected,uint Private,uint Public,bool HasCounters,bool Clamped,bool Attested,bool ResourceReady,bool ApiReady);

// Fixed, process-wide evidence for the first private-frame gates. This helper
// cannot admit a request or retain a page/owner. No caller text or native object
// enters the log; the saturating budget is shared by UI and read completions.
internal static class ExtensionFrameFlowDiagnostics
{
    internal enum Stage { RootCurrent,RootAnchor,RootNative,InheritedAction,Hold,Page,Selection,Target,Owner,OwnerReady,Entry,Use,ResourceStart,ResourceAdmission,ResourceRead,ResourceComplete,PartitionSample }
    internal enum Result { Observed,Accepted,Rejected,Fault,Inherited,NotInherited,Held,Declined,Stale,PrivateRead,PublicRead,Unavailable }
    private const int Limit=64;
    private static int emitted,partitionSamples;
    private static bool Reserve(ref int counter,int limit,out int ordinal)
    {
        while(true){var current=Volatile.Read(ref counter);if(current>=limit){ordinal=0;return false;}ordinal=current+1;if(Interlocked.CompareExchange(ref counter,ordinal,current)==current)return true;}
    }
    internal static bool TryReservePartitionSample()=>Reserve(ref partitionSamples,2,out _);
    internal static void Mark(Stage stage,Result result,bool privateRoot=false,uint kind=0)
    {
        try{
            if(!Reserve(ref emitted,Limit,out var ordinal))return;
            var stageName=stage switch {
                Stage.RootCurrent=>"root-current",Stage.RootAnchor=>"root-anchor",Stage.RootNative=>"root-native",
                Stage.InheritedAction=>"inherited-action",Stage.Hold=>"hold",Stage.Page=>"page",Stage.Selection=>"selection",
                Stage.Target=>"target",Stage.Owner=>"owner",Stage.OwnerReady=>"owner-ready",Stage.Entry=>"entry",Stage.Use=>"use",
                Stage.ResourceStart=>"resource-start",Stage.ResourceAdmission=>"resource-admission",
                Stage.ResourceRead=>"resource-read",Stage.ResourceComplete=>"resource-complete",Stage.PartitionSample=>"partition-sample",_=>"other"};
            var resultName=result switch {
                Result.Observed=>"observed",Result.Accepted=>"accepted",Result.Rejected=>"rejected",Result.Fault=>"fault",Result.Inherited=>"inherited",
                Result.NotInherited=>"not-inherited",Result.Held=>"held",Result.Declined=>"declined",Result.Stale=>"stale",
                Result.PrivateRead=>"private-read",Result.PublicRead=>"public-read",Result.Unavailable=>"unavailable",_=>"other"};
            var kindName=kind switch {0=>"none",1=>"pending",2=>"committed",_=>"other"};
            Log.Write("Extension frame flow v1 stage="+stageName+" result="+resultName+" root="+(privateRoot?"private":"ordinary")
                +" kind="+kindName+" ordinal="+ordinal.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }catch{/* Diagnostic allocation/queue failure never changes a gate. */}
    }

    private static string Label(JsonElement root,string name)
    {
        if(!root.TryGetProperty(name,out var field))return "unavailable";
        if(field.ValueKind!=JsonValueKind.String)return "other";
        return FixedLabel(field.GetString());
    }
    private static string FixedLabel(string? value)
    {
        // Return fixed literals only; never echo an unexpected native value.
        return value switch {
            "unavailable"=>"unavailable",
            "none"=>"none","attested-private-resources"=>"attested-private-resources","attested-no-publication"=>"attested-no-publication",
            "bind-issued"=>"bind-issued","committed-unbound"=>"committed-unbound","pending-unbound"=>"pending-unbound",
            "pending-cleared"=>"pending-cleared","committed-cleared"=>"committed-cleared","new-navigation"=>"new-navigation",
            "native-ticket-retired"=>"native-ticket-retired","native-document-retired"=>"native-document-retired",
            "commit-replaced"=>"commit-replaced","commit-promoted"=>"commit-promoted","commit-rejected"=>"commit-rejected",
            "provisional-failed"=>"provisional-failed","process-changed"=>"process-changed",
            "connection-rejected"=>"connection-rejected","owner-rejected"=>"owner-rejected","public-no-private-policy"=>"public-no-private-policy",
            "context-request-or-quota-rejected"=>"context-request-or-quota-rejected","frame-rejected"=>"frame-rejected",
            "document-rejected"=>"document-rejected","authority-current-rejected"=>"authority-current-rejected",
            "identifier-or-duplicate-rejected"=>"identifier-or-duplicate-rejected","private-authority-staged"=>"private-authority-staged",_=>"other"};
    }
    internal static bool TryParsePartitionState(string json,out ExtensionFramePartitionDiagnosticState state)
    {
        state=null!;
        try{
            if(json.Length>16*1024)return false;
            using var document=JsonDocument.Parse(json,new JsonDocumentOptions{MaxDepth=8});var root=document.RootElement;
            if(root.ValueKind!=JsonValueKind.Object)return false;
            bool Flag(string key,out bool result){result=false;if(!root.TryGetProperty(key,out var value) || value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))return false;result=value.GetBoolean();return true;}
            var clamped=false;var present=0;
            bool Counter(string key,out uint result){
                result=0;if(!root.TryGetProperty(key,out var value))return true;present++;
                if(value.ValueKind!=JsonValueKind.String || value.GetString() is not {} text || text.Length>20
                    || !ulong.TryParse(text,NumberStyles.None,CultureInfo.InvariantCulture,out var count) || count.ToString(CultureInfo.InvariantCulture)!=text)return false;
                clamped|=count>255;result=(uint)Math.Min(count,255UL);return true;
            }
            if(!Flag("documentIdentityAttested",out var attested) || !Flag("resourceReady",out var resourceReady) || !Flag("apiReady",out var apiReady)
                || !Counter("resourceStageCount",out var total) || !Counter("resourceRejectedCount",out var rejected)
                || !Counter("resourcePrivateCount",out var privateCount) || !Counter("resourcePublicCount",out var publicCount) || present is not (0 or 4))return false;
            state=new(Label(root,"phase"),Label(root,"lastLifecycleStage"),Label(root,"lastRetirementStage"),Label(root,"lastResourceStage"),
                total,rejected,privateCount,publicCount,present==4,clamped,attested,resourceReady,apiReady);return true;
        }catch{return false;}
    }
    internal static void Partition(ExtensionFramePartitionDiagnosticState state)
    {
        try{
            if(!Reserve(ref emitted,Limit,out var ordinal))return;
            static string B(bool value)=>value?"true":"false";
            static string N(uint value)=>Math.Min(value,255U).ToString(CultureInfo.InvariantCulture);
            Log.Write("Extension frame flow v1 stage=partition-sample result=observed root=private phase="+FixedLabel(state.Phase)
                +" lifecycle="+FixedLabel(state.Lifecycle)+" retirement="+FixedLabel(state.Retirement)+" resourceStage="+FixedLabel(state.Resource)
                +" total="+N(state.Total)+" rejected="+N(state.Rejected)+" private="+N(state.Private)+" public="+N(state.Public)
                +" counters="+(state.HasCounters?"present":"absent")+" clamped="+B(state.Clamped)+" attested="+B(state.Attested)
                +" resourceReady="+B(state.ResourceReady)+" apiReady="+B(state.ApiReady)+" ordinal="+ordinal.ToString(CultureInfo.InvariantCulture));
        }catch{/* Fixed projection failure never changes native state. */}
    }
}
