using System.Net.Http;
using System.Text.Json;

namespace SakerBrowser.Extensions;

internal sealed partial class ExtensionRuntimeCoordinator
{
    private readonly DnrRuleStore declarativeRules=new();
    private readonly Dictionary<string,InstalledExtension> declarativePackages=new(StringComparer.Ordinal);
    // This packet does not attach the private-native-fetch path. Root must
    // leave DNR manifest/permission/API capability admission OFF until every
    // required path is actually wired and final headers/CORS are observed.
    // Keep the native client attached for an enabled DNR owner even while its
    // rule set is empty. A session-rule update must not race a later queued
    // native-client attachment, and background idle must not drop the policy.
    private bool DeclarativeHeadersHaveInterests=>declarativePackages.Values.Any(DnrOwnerCurrent);
    private static bool DeclaresDnr(InstalledExtension owner)=>owner.Permissions.Contains("declarativeNetRequestWithHostAccess",StringComparer.Ordinal);
    private bool DnrOwnerCurrent(InstalledExtension owner)=>manager.Installed.Any(current=>ReferenceEquals(current,owner) && current.Enabled && current.Unsupported.Length==0)
        && DeclaresDnr(owner) && manager.HasPermission(owner,"declarativeNetRequestWithHostAccess");
    private DnrOwnerSnapshot EnsureDeclarativeOwner(InstalledExtension owner)
    {
        if(!DnrOwnerCurrent(owner))throw new UnauthorizedAccessException("Declarative host access is not granted.");
        if(!declarativePackages.TryGetValue(owner.Id,out var prior) || !ReferenceEquals(prior,owner)){
            declarativeRules.SetPackage(owner.Id,owner,manager.ReadDeclarativeHeaderManifest(owner));declarativePackages[owner.Id]=owner;
        }
        return declarativeRules.Capture(owner.Id,owner);
    }
    private object? DispatchDeclarativeNetRequest(Endpoint sender,string method,JsonElement args)
    {
        if(sender.Role is not ("background" or "popup" or "options") || sender.NativeCreation?.Role!=1 || !bridge.IsCurrentNativeIdentity(sender.NativeCreation)
            || !endpoints.TryGetValue(sender.DocumentId,out var current) || current!=sender)throw new UnauthorizedAccessException("Declarative rules require a current owned extension document.");
        var owner=EnabledExtension(sender.Id);EnsureDeclarativeOwner(owner);
        switch(method){
            case "declarativeNetRequest.updateSessionRules":
                WebRequestKeys(args,"options");declarativeRules.UpdateSessionRules(owner.Id,owner,Value(args,"options"));Queue(PublishWebRequestInterests);return null;
            case "declarativeNetRequest.getSessionRules":WebRequestKeys(args);return declarativeRules.GetSessionRules(owner.Id,owner);
            case "declarativeNetRequest.getEnabledRulesets":WebRequestKeys(args);return declarativeRules.GetEnabledRulesets(owner.Id,owner);
            default:throw new NotSupportedException("This declarative API is unavailable.");
        }
    }
    private void ReconcileDeclarativeHeaderOwners()
    {
        var current=manager.Installed.Where(DnrOwnerCurrent).ToDictionary(owner=>owner.Id,StringComparer.Ordinal);
        foreach(var pair in declarativePackages.ToArray())if(!current.TryGetValue(pair.Key,out var owner) || !ReferenceEquals(owner,pair.Value))declarativePackages.Remove(pair.Key);
        declarativeRules.Reconcile(current.ToDictionary(pair=>pair.Key,pair=>(object)pair.Value,StringComparer.Ordinal));
        foreach(var owner in current.Values)EnsureDeclarativeOwner(owner);
    }
    private bool DeclarativePlanCurrent(DnrHeaderPlan plan,InstalledExtension owner,Uri? initiator,int tabId)
        =>declarativeRules.Current(plan.Owner) && DnrOwnerCurrent(owner) && manager.HasHostPermission(owner.Id,plan.Destination.AbsoluteUri,tabId)
            && initiator!=null && manager.HasHostPermission(owner.Id,initiator.AbsoluteUri,tabId);
    private DnrHeaderPlan[] DeclarativePlans(WebRequestIntercept request)
    {
        if(!request.NetworkBroker || request.EventName is not ("onBeforeSendHeaders" or "onHeadersReceived"))return [];
        Uri? initiator=Uri.TryCreate(request.EffectiveDocumentUrl,UriKind.Absolute,out var parsed) && DnrRuleParser.HttpUrl(parsed)?parsed:null;
        // The original package uses XHR only. No resource-type hint grants a
        // navigation exception: native navigation support remains narrower.
        var context=new DnrRequestContext(request.Url,request.Type,initiator,false,null);var plans=new List<DnrHeaderPlan>();
        foreach(var owner in declarativePackages.Values){
            if(!DnrOwnerCurrent(owner))continue;var snapshot=declarativeRules.Capture(owner.Id,owner);
            var response=request.EventName=="onHeadersReceived";
            if(!snapshot.Rules.Any(rule=>rule.Matches(context) && (response?rule.Response:rule.Request).Count!=0))continue;
            // No matching grant is an ordinary nonmatch, never permission to
            // disclose request metadata or weaken another owner's policy.
            if(!manager.HasHostPermission(owner.Id,request.Url.AbsoluteUri,request.Tab.ExtensionTabId) || initiator==null
                || !manager.HasHostPermission(owner.Id,initiator.AbsoluteUri,request.Tab.ExtensionTabId))continue;
            var plan=DnrHeaderPolicy.Evaluate(snapshot,context,response,declarativeRules.Current,(_,url)=>manager.HasHostPermission(owner.Id,url.AbsoluteUri,request.Tab.ExtensionTabId));
            if(plan.Edits.Count!=0)plans.Add(plan);
        }
        // Competing owners modifying the same name need a reviewed Firefox
        // cross-owner precedence implementation. Fail instead of guessing.
        if(plans.SelectMany(plan=>plan.Edits.Select(edit=>(plan.Owner.Id,edit.Header))).GroupBy(value=>value.Header,StringComparer.OrdinalIgnoreCase).Any(group=>group.Select(value=>value.Id).Distinct(StringComparer.Ordinal).Count()>1))throw new NotSupportedException("Competing declarative header owners are not yet supported.");
        return plans.ToArray();
    }
    private void ApplyDeclarativeHeaderStart(WebRequestIntercept request)
    {
        request.DeclarativePlans=DeclarativePlans(request);request.DeclarativeHeaderDecision=request.DeclarativePlans.Length!=0;
        ReassertDeclarativeHeaders(request);
    }
    private void ReassertDeclarativeHeaders(WebRequestIntercept request)
    {
        if(request.FailedClosed || request.NativeCancelled || request.DeclarativePlans==null)return;
        foreach(var plan in request.DeclarativePlans){
            if(plan.Owner.Package is not InstalledExtension owner)throw new UnauthorizedAccessException();
            Uri? initiator=Uri.TryCreate(request.EffectiveDocumentUrl,UriKind.Absolute,out var parsed)?parsed:null;
            var before=plan.Response?request.ResponseHeaders:request.RequestHeaders;
            var after=plan.Rewrite(before,()=>DeclarativePlanCurrent(plan,owner,initiator,request.Tab.ExtensionTabId));
            if(plan.Response){request.ResponseHeadersChanged|=!ExtensionWebRequestHeaders.Same(before,after);request.ResponseHeaders=after;}
            else{request.RequestHeadersChanged|=!ExtensionWebRequestHeaders.Same(before,after);request.RequestHeaders=after;}
        }
    }
    private DnrManagedHeaderHooks? CreateBackgroundDnrHooks(BackgroundFetch fetch,long revision)
    {
        if(!DeclaresDnr(fetch.Package))return null;
        async Task<DnrHeaderPlan> Plan(Uri url,bool response,CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            return await WebRequestUI(()=>{
                if(!FetchCurrent(fetch,revision) || !manager.HasHostPermission(fetch.Package.Id,url.AbsoluteUri))throw new UnauthorizedAccessException("Background declarative request authority changed.");
                var owner=EnsureDeclarativeOwner(fetch.Package);
                return DnrHeaderPolicy.Evaluate(owner,new(url,"xmlhttprequest",null,false,fetch.Package),response,declarativeRules.Current,(_,target)=>manager.HasHostPermission(fetch.Package.Id,target.AbsoluteUri));
            }).ConfigureAwait(false);
        }
        bool Current(DnrHeaderPlan plan,CancellationToken token)=>!token.IsCancellationRequested && revision==Volatile.Read(ref fetchRevision) && declarativeRules.Current(plan.Owner);
        return new(async(request,token)=>{
            var plan=await Plan(request.RequestUri??throw new InvalidDataException("Missing prepared background destination."),false,token).ConfigureAwait(false);
            plan.ApplyManagedRequest(request,()=>Current(plan,token));
        },async(response,token)=>{
            var plan=await Plan(response.RequestMessage?.RequestUri??throw new InvalidDataException("Missing background response destination."),true,token).ConfigureAwait(false);
            plan.ApplyManagedResponse(response,()=>Current(plan,token));
        });
    }
    private void DisposeDeclarativeHeaders(){declarativePackages.Clear();declarativeRules.Clear();}
}
