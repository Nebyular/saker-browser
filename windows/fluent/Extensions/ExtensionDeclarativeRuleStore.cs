using System.Text.Json;

namespace SakerBrowser.Extensions;

internal sealed class DnrOwnerSnapshot(string id,object package,IReadOnlyList<DnrStaticRuleset> sets,IReadOnlyList<DnrHeaderRule> session,long revision)
{
    internal string Id {get;}=id;
    internal object Package {get;}=package;
    internal IReadOnlyList<DnrStaticRuleset> Static {get;}=sets;
    internal IReadOnlyList<DnrHeaderRule> Session {get;}=session;
    internal long Revision {get;}=revision;
    internal IEnumerable<DnrHeaderRule> Rules=>Session.Concat(Static.Where(set=>set.Enabled).SelectMany(set=>set.Rules));
}

// API admission belongs to the current authenticated privileged endpoint and
// actual DNR permission. Package is its exact InstalledExtension reference,
// never a source ID/URL/renderer-supplied owner. Session rules survive an event
// page's idle unload, but not disable/removal/package replacement/browser exit.
internal sealed class DnrRuleStore
{
    private readonly object gate=new();
    private readonly Dictionary<string,DnrOwnerSnapshot> owners=new(StringComparer.Ordinal);
    private long revision;
    internal void SetPackage(string id,object package,IReadOnlyList<DnrStaticRuleset> rulesets)
    {
        ArgumentNullException.ThrowIfNull(package);
        if(id.Length!=32 || id.Any(character=>character is not (>= '0' and <= '9') and not (>= 'a' and <= 'f')) || rulesets.Count>DnrRuleParser.MaximumRulesets)throw new ArgumentException("Invalid browser-owned declarative package binding.");
        lock(gate){
            if(owners.Count>=32 && !owners.ContainsKey(id))throw new InvalidOperationException("Declarative owner quota exceeded.");
            var session=owners.TryGetValue(id,out var previous) && ReferenceEquals(previous.Package,package)?previous.Session:Array.Empty<DnrHeaderRule>();
            var next=checked(revision+1);owners[id]=new(id,package,Array.AsReadOnly(rulesets.ToArray()),session,next);revision=next;
        }
    }
    internal DnrOwnerSnapshot Capture(string id,object package)
    {
        lock(gate)return owners.TryGetValue(id,out var owner) && ReferenceEquals(owner.Package,package)?owner:throw new UnauthorizedAccessException("The declarative package incarnation is not current.");
    }
    internal bool Current(DnrOwnerSnapshot snapshot)
    {lock(gate)return owners.TryGetValue(snapshot.Id,out var owner) && ReferenceEquals(owner,snapshot);}
    internal IReadOnlyList<JsonElement> GetSessionRules(string id,object package)
        =>Array.AsReadOnly(Capture(id,package).Session.Select(rule=>rule.Original.Clone()).ToArray());
    internal IReadOnlyList<string> GetEnabledRulesets(string id,object package)
        =>Array.AsReadOnly(Capture(id,package).Static.Where(set=>set.Enabled).Select(set=>set.Id).ToArray());
    internal void UpdateSessionRules(string id,object package,JsonElement options)
    {
        DnrRuleParser.Object(options,"removeRuleIds","addRules");
        var remove=new HashSet<int>();
        if(options.TryGetProperty("removeRuleIds",out var removed)){
            if(removed.ValueKind!=JsonValueKind.Array || removed.GetArrayLength()>DnrRuleParser.MaximumSessionRules)throw new InvalidDataException("Invalid removal list.");
            foreach(var value in removed.EnumerateArray()){
                if(value.ValueKind!=JsonValueKind.Number || !value.TryGetInt32(out var number) || number<=0)throw new InvalidDataException("Invalid rule ID to remove.");remove.Add(number);
            }
        }
        var added=options.TryGetProperty("addRules",out var additions)?DnrRuleParser.Rules(additions,"_session",true,DnrRuleParser.MaximumSessionRules):Array.Empty<DnrHeaderRule>();
        // Parse/validate the whole update before touching current state. Removed
        // unknown IDs are harmless; remove+add of one ID is an atomic replace.
        lock(gate){
            var previous=Capture(id,package);var next=previous.Session.Where(rule=>!remove.Contains(rule.Id)).ToDictionary(rule=>rule.Id);
            foreach(var rule in added)if(!next.TryAdd(rule.Id,rule))throw new InvalidDataException("The session rule ID already exists.");
            if(next.Count>DnrRuleParser.MaximumSessionRules || owners.Values.Sum(owner=>owner.Session.Count)-previous.Session.Count+next.Count>4096)throw new InvalidOperationException("Session rule quota exceeded.");
            var serial=checked(revision+1);owners[id]=new(id,package,previous.Static,Array.AsReadOnly(next.Values.OrderBy(rule=>rule.Id).ToArray()),serial);revision=serial;
        }
    }
    internal void Reconcile(IReadOnlyDictionary<string,object> currentlyEnabledGrantedPackages)
    {
        lock(gate)foreach(var pair in owners.ToArray())if(!currentlyEnabledGrantedPackages.TryGetValue(pair.Key,out var package) || !ReferenceEquals(package,pair.Value.Package))owners.Remove(pair.Key);
    }
    internal void Clear(){lock(gate)owners.Clear();}
}
