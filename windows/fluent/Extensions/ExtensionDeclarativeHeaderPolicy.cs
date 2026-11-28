using System.Net.Http;
using System.Text.Json;

namespace SakerBrowser.Extensions;

internal sealed record DnrHeaderPlan(DnrOwnerSnapshot Owner,Uri Destination,bool Response,IReadOnlyList<DnrHeaderEdit> Edits,IReadOnlyList<int> MatchedRuleIds)
{
    internal ExtensionHttpHeader[] Rewrite(ExtensionHttpHeader[] original,Func<bool> authorityCurrent)
    {
        if(!authorityCurrent())throw new UnauthorizedAccessException("Declarative authority changed.");
        var result=original.ToList();
        foreach(var edit in Edits){result.RemoveAll(header=>header.Name.Equals(edit.Header,StringComparison.OrdinalIgnoreCase));if(edit.Operation=="set")result.Add(new(edit.Header,edit.Value));}
        var detached=ExtensionWebRequestHeaders.Read(JsonSerializer.SerializeToElement(result));ExtensionWebRequestHeaders.RequireTransportUnchanged(original,detached);
        if(!authorityCurrent())throw new UnauthorizedAccessException("Declarative authority changed.");return detached;
    }
    internal void ApplyManagedRequest(HttpRequestMessage request,Func<bool> authorityCurrent)
    {
        if(Response || request.RequestUri==null || DnrRuleParser.RequestUrl(request.RequestUri)!=DnrRuleParser.RequestUrl(Destination) || !authorityCurrent())throw new UnauthorizedAccessException("The prepared request differs from the declarative authority.");
        foreach(var edit in Edits){
            request.Headers.Remove(edit.Header);
            if(edit.Operation=="set" && !request.Headers.TryAddWithoutValidation(edit.Header,edit.Value))throw new InvalidDataException("The prepared request header edit was rejected.");
        }
        if(!authorityCurrent())throw new UnauthorizedAccessException("Declarative authority changed before send.");
    }
    internal void ApplyManagedResponse(HttpResponseMessage response,Func<bool> authorityCurrent)
    {
        if(!Response || response.RequestMessage?.RequestUri is not {} uri || DnrRuleParser.RequestUrl(uri)!=DnrRuleParser.RequestUrl(Destination) || !authorityCurrent())throw new UnauthorizedAccessException("The response differs from the declarative authority.");
        foreach(var edit in Edits){
            response.Headers.Remove(edit.Header);
            if(edit.Operation=="set" && !response.Headers.TryAddWithoutValidation(edit.Header,edit.Value))throw new InvalidDataException("The response header edit was rejected.");
        }
        if(!authorityCurrent())throw new UnauthorizedAccessException("Declarative authority changed before response exposure.");
    }
}

internal static class DnrHeaderPolicy
{
    // Caller supplies real UI/native request facts or its current managed-fetch
    // package lease. Never derive InitiatingPackage/NativeNavigation from JS.
    // This planner handles ONE owner's rules; cross-owner ordering remains an
    // explicit integration decision instead of silently guessing precedence.
    internal static DnrHeaderPlan Evaluate(DnrOwnerSnapshot owner,DnrRequestContext request,bool response,
        Func<DnrOwnerSnapshot,bool> ownerCurrent,Func<DnrOwnerSnapshot,Uri,bool> hostGranted)
    {
        if(!ownerCurrent(owner) || !DnrRuleParser.HttpUrl(request.Url) || !hostGranted(owner,request.Url))throw new UnauthorizedAccessException("Declarative destination/owner access is not current.");
        var own=ReferenceEquals(request.InitiatingPackage,owner.Package);
        if(!request.NativeNavigation && !own && (request.Initiator==null || !DnrRuleParser.HttpUrl(request.Initiator) || !hostGranted(owner,request.Initiator)))throw new UnauthorizedAccessException("Declarative initiator access is not granted.");
        var edits=new List<DnrHeaderEdit>();var locked=new HashSet<string>(StringComparer.OrdinalIgnoreCase);var matched=new List<int>();
        foreach(var rule in owner.Rules.Where(rule=>rule.Matches(request)).OrderByDescending(rule=>rule.Priority).ThenByDescending(rule=>rule.Session).ThenBy(rule=>rule.Ruleset,StringComparer.Ordinal).ThenBy(rule=>rule.Id)){
            var fields=response?rule.Response:rule.Request;if(fields.Count==0)continue;matched.Add(rule.Id);
            // With only set/remove, the first modification locks this name.
            // Firefox's session-before-static tie rule is explicit above.
            foreach(var edit in fields)if(locked.Add(edit.Header))edits.Add(edit);
        }
        if(!ownerCurrent(owner))throw new UnauthorizedAccessException("Declarative rules changed during policy evaluation.");
        return new(owner,request.Url,response,edits.AsReadOnly(),matched.AsReadOnly());
    }
}
