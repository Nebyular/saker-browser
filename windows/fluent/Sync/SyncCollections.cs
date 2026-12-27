namespace SakerBrowser;

// The collections' own rules (spec sections 5.6 to 5.12).
internal sealed partial class SyncEngine
{
    // MARK: Settings

    private IReadOnlyDictionary<string,SyncJson> ApplySettings(IReadOnlyDictionary<string,SyncJson> local,Dictionary<string,SyncJson> received)
    {
        var result=new Dictionary<string,SyncJson>(local,StringComparer.Ordinal);bool changed=false;
        foreach(string name in SyncSettings.Names){
            if(!received.TryGetValue(name,out var value)||!local.TryGetValue(name,out var now)||value.Equals(now))continue;
            // An invalid value is ignored: this device keeps its own (spec 5.8). Where the search engines themselves don't sync, `accepts`
            // knows whether the app has the one that is chosen.
            if(!SyncSettings.Valid(name,value)||!accepts(name,value)
                ||name==SyncSettings.Provider&&value.Text?.StartsWith(SyncSettings.CustomPrefix,StringComparison.Ordinal)==true&&result.TryGetValue(SyncSettings.Engines,out var engines)&&!SyncSettings.HasEngine(engines,value.Text[SyncSettings.CustomPrefix.Length..])){
                SyncLog.Write("Kept this device's own value for a setting it doesn't accept");continue;
            }
            result[name]=value;changed=true;
            // The chosen engine is gone from the list: no engine is chosen.
            if(name==SyncSettings.Engines&&result.GetValueOrDefault(SyncSettings.Provider)?.Text is {} chosen&&chosen.StartsWith(SyncSettings.CustomPrefix,StringComparison.Ordinal)
                &&!SyncSettings.HasEngine(value,chosen[SyncSettings.CustomPrefix.Length..]))result[SyncSettings.Provider]=SyncJson.Null;
        }
        return changed?result:local;
    }

    // MARK: History

    private static long Seconds(DateTimeOffset date)=>date.ToUnixTimeSeconds();
    private static long? Cutoff(long days,long now)=>days is >=1 and <=3650?now/1000-days*86_400:null;

    // The local history while a page of records is applied.
    private sealed class VisitChanges(IReadOnlyList<SyncVisit> local)
    {
        private HashSet<Guid>? ids;private readonly HashSet<Guid> removed=[];private readonly Dictionary<Guid,SyncVisit> added=[];
        private HashSet<Guid> Ids=>ids??=local.Select(v=>v.Id).ToHashSet();
        internal bool Has(Guid id)=>added.ContainsKey(id)||Ids.Contains(id)&&!removed.Contains(id);
        internal void Add(SyncVisit visit)=>added[visit.Id]=visit;
        internal bool Remove(Guid id)=>added.Remove(id)||Ids.Contains(id)&&removed.Add(id);
        internal int Remove(Func<long,bool> matches)
        {
            RemoveAdded(matches);
            return local.Count(v=>matches(Seconds(v.Visited))&&removed.Add(v.Id));
        }
        internal void RemoveAdded(Func<long,bool> matches)
        {
            foreach(var id in added.Values.Where(v=>matches(Seconds(v.Visited))).Select(v=>v.Id).ToArray())added.Remove(id);
        }
        internal IReadOnlyList<SyncVisit> Result()=>removed.Count==0&&added.Count==0?local:SyncMerge.Merge(removed.Count==0?local:local.Where(v=>!removed.Contains(v.Id)).ToList(),added.Values);
    }

    private void ApplyVisit(SyncOpened opened,SyncJson payload,string changed,VisitChanges visits,SyncApplied result,long now)
    {
        if(SyncText.Uuid(opened.Envelope.Id) is not {} id){result.Skipped++;return;}
        var history=State.History;
        if(opened.Envelope.Deleted){
            history.Known.Remove(id);history.Deletions.Remove(id);history.RememberDeleted(id,now/1000);
            if(visits.Remove(id)){result.RemovedVisits++;result.Received++;}
            return;
        }
        if(history.Deletions.Contains(id))return;
        // An old copy of a visit that was deleted: deleted again.
        if(history.Deleted.ContainsKey(id)){history.Deletions.Add(id);return;}
        if(SyncText.Date(payload["visited"]?.Text) is not {} visited||SyncText.ReceivedUrl(payload["url"]?.Text) is not {} url){
            // Kept on the server, at a time that no command clears, unless this device has a good copy to replace it with.
            result.Skipped++;
            if(visits.Has(id)&&payload["v"]?.Int<=2){history.Known.Remove(id);result.Seen.Remove(SyncState.Name(History,opened.Envelope.Id));}
            else history.Known[id]=(long.MaxValue,opened.Hash);
            return;
        }
        long seconds=Seconds(visited);
        if(history.IsCleared(seconds,changed)){history.Known.Remove(id);history.Deletions.Add(id);return;}
        history.Known[id]=(seconds,opened.Hash);
        if(visits.Has(id))return;
        visits.Add(new(id,url,SyncText.Title(payload["title"]?.Text),visited));result.Received++;
    }

    // Once a page is applied: a history limit that arrived with it drops what is older, here only (sync itself is pruned after the whole
    // sync, by PruneHistory).
    private static SyncLocalData FinishHistory(SyncLocalData before,SyncLocalData after,VisitChanges visits,SyncApplied result,long now)
    {
        long days=SyncSettings.Days(after);
        if(Cutoff(days,now) is {} cutoff){
            if(days!=SyncSettings.Days(before))result.PrunedVisits+=visits.Remove(time=>time<cutoff);else visits.RemoveAdded(time=>time<cutoff);
        }
        var history=visits.Result();
        return ReferenceEquals(history,after.History)?after:after with{History=history};
    }

    // The user deleted visits here: synced ones are deleted everywhere.
    internal void HistoryDeleted(IEnumerable<Guid> ids)
    {
        foreach(var id in ids)if(State.History.Known.Remove(id))State.History.Deletions.Add(id);
    }

    // "Clear history" here: the command for the range, and deletions for the synced visits in it (spec 5.6). Whole seconds, both inclusive.
    internal void HistoryCleared(DateTimeOffset after,DateTimeOffset before,long now)
    {
        long start=Math.Max(0,Seconds(after)),end=(before.ToUnixTimeMilliseconds()+999)/1000;
        if(start>end)return;
        string changed=State.Clock.Tick(now),id=Keys.Id(Settings,SyncSettings.HistoryClear);var clear=new SyncClear(start,end,changed);
        var payload=SyncJson.Of(("v",SyncJson.Of(2)),("changed",Str(changed)),("key",Str(SyncSettings.HistoryClear)),("after",Str(SyncText.Date(start))),("before",Str(SyncText.Date(end))));
        State.Records[SyncState.Name(Settings,id)]=new(Settings,id,SyncSettings.HistoryClear,changed,false,payload.Canonical()){Dirty=true,Held=true};
        State.History.Remember(clear);State.History.Prune(clear.Contains);
    }

    private static SyncClear? ReadClear(SyncJson payload,string changed)=>
        SyncText.Date(payload["after"]?.Text) is {} after&&SyncText.Date(payload["before"]?.Text) is {} before&&after<=before
        &&new SyncClear(Seconds(after),(before.ToUnixTimeMilliseconds()+999)/1000,changed) is {Possible:true} clear?clear:null;

    // The space's history limit (spec 5.6): only a value this device accepted from the space or set itself, never a default nobody chose
    // (stamp 0) or a value it refused. Null keeps everything.
    internal long? SpaceCutoff(SyncLocalData local,long now)=>State.Find(Settings,Keys.Id(Settings,SyncSettings.Retention)) is {Deleted:false} record
        &&SyncStamp.Parse(record.Changed) is {Millis:>0}&&record.Json()?["value"]?.Int is {} days&&days==SyncSettings.Days(local)?Cutoff(days,now):null;
    internal void PruneHistory(SyncLocalData local,long now)
    {
        if(SpaceCutoff(local,now) is {} cutoff)State.History.Prune(time=>time<cutoff);
    }

    // Commands to clear history, and a shorter limit, that are older than this device's first sync but weren't in its summary: a server may
    // have held them back until the user agreed (spec 5.6). Null if they remove nothing here.
    internal SyncLateRemoval? LateRemoval(IReadOnlyList<SyncOpened> records,SyncLocalData local,long now)
    {
        if(!State.Merged)return null;
        var stamps=new HashSet<string>(StringComparer.Ordinal);var clears=new List<SyncClear>();long cutoff=long.MinValue;
        foreach(var record in records){
            if(record.Payload is not {} payload||record.Envelope.Collection!=Settings||record.Envelope.Deleted)continue;
            string? key=payload["key"]?.Text;
            if(key is not (SyncSettings.HistoryClear or SyncSettings.Retention)||record.Envelope.Id!=Keys.Id(Settings,key)||payload["changed"]?.Text is not {} changed)continue;
            if(SyncStamp.Parse(changed) is not {} made||made.Millis>State.Joined||State.Answers.ContainsKey(changed))continue;
            if(State.Find(Settings,record.Envelope.Id) is {} known&&SyncStamp.Compare(known.Changed,changed)>=0&&!SyncStamp.TooFarAhead(known.Changed,now))continue;
            if(key==SyncSettings.HistoryClear){if(ReadClear(payload,changed) is {} clear){clears.Add(clear);stamps.Add(changed);}}
            else if(Cutoff(payload["value"]?.Int??0,now) is {} limit){cutoff=Math.Max(cutoff,limit);stamps.Add(changed);}
        }
        if(stamps.Count==0)return null;
        var visits=local.History.Where(v=>Seconds(v.Visited) is var time&&(time<cutoff||clears.Any(c=>c.Contains(time)))).Select(v=>v.Id).ToHashSet();
        return visits.Count>0?new(stamps,visits):null;
    }

    // Local visits that aren't on the server yet, oldest first.
    internal IReadOnlyList<SyncVisit> PendingVisits(SyncLocalData local,long now)
    {
        var history=State.History;long cutoff=Cutoff(SyncSettings.Days(local),now)??long.MinValue;
        return local.History.Where(v=>v.Settled&&!history.Known.ContainsKey(v.Id)&&!history.Deletions.Contains(v.Id)&&!history.Deleted.ContainsKey(v.Id)&&Seconds(v.Visited)>=cutoff&&SyncText.ValidUrl(v.Url)).ToArray();
    }

    internal static int VisitSize(SyncVisit visit)=>(System.Text.Encoding.UTF8.GetByteCount(visit.Url)+Math.Min(System.Text.Encoding.UTF8.GetByteCount(visit.Title),4096*4)+200)*4/3+256;

    // Visits about to be sent, each with its stamp, sealed.
    internal IReadOnlyList<(SyncVisit Visit,UInt128 Hash,SyncEnvelope Envelope)> SealVisits(IEnumerable<SyncVisit> visits,long now)=>visits.Select(v=>{
        var payload=SyncJson.Of(("v",SyncJson.Of(2)),("changed",Str(State.Clock.Tick(now))),("url",Str(v.Url)),("title",Str(SyncText.Prefix(v.Title,4096))),("visited",Str(SyncText.Date(v.Visited)))).Canonical();
        return (v,SyncCrypto.Digest(payload),Keys.Seal(Space,History,v.Id.ToString("D"),payload,false));
    }).ToArray();
    internal void VisitsUploaded(IEnumerable<(SyncVisit Visit,UInt128 Hash,SyncEnvelope Envelope)> sent)
    {
        foreach(var (visit,hash,_) in sent)State.History.Known[visit.Id]=(Seconds(visit.Visited),hash);
    }

    // Tombstones for visits deleted here, sealed.
    internal IReadOnlyList<SyncEnvelope> SealVisitDeletions(IEnumerable<Guid> ids,long now)=>
        ids.Select(id=>Keys.Seal(Space,History,id.ToString("D"),Tombstone(History,id.ToString("D"),null,State.Clock.Tick(now)).Payload!,true)).ToArray();
    internal void VisitDeletionsSent(IEnumerable<Guid> ids,long now)
    {
        foreach(var id in ids){State.History.Deletions.Remove(id);State.History.RememberDeleted(id,now/1000);}
    }

    private void ReconcileHistory(IReadOnlySet<string> seen,long now)
    {
        bool Has(Guid id)=>seen.Contains(SyncState.Name(History,id.ToString("D")));
        // Sent again from the local history, if it is still there.
        foreach(var id in State.History.Known.Keys.Where(id=>!Has(id)).ToArray())State.History.Known.Remove(id);
        foreach(var (id,when) in State.History.Deleted)if(when*1000>now-HalfYear&&!Has(id))State.History.Deletions.Add(id);
    }

    // MARK: Open tabs

    // Tabs are kept well under the server's record size (spec 5.7).
    internal const int TabsBudget=160_000,MaxRemoteTabs=1000,MaxRemoteTabsInAll=10_000,MaxRemoteDevices=50;

    private (string,SyncJson?)[] TabsContent(IReadOnlyList<IReadOnlyList<SyncTab>> windows)
    {
        int remaining=TabsBudget,total=0;var output=new List<SyncJson>();
        foreach(var window in windows.Take(50)){
            var tabs=new List<SyncJson>();
            foreach(var tab in window){
                if(!SyncText.ValidUrl(tab.Url))continue;
                string title=SyncText.Clean(tab.Title,256)??"";int cost=System.Text.Encoding.UTF8.GetByteCount(tab.Url)+System.Text.Encoding.UTF8.GetByteCount(title)*2+120;
                if(remaining<cost||total>=MaxRemoteTabs){remaining=0;break;}
                remaining-=cost;total++;
                tabs.Add(SyncJson.Of(("title",Str(title)),("url",Str(tab.Url)),("pinned",SyncJson.Of(tab.Pinned)),("lastUsed",Str(SyncText.Date(tab.LastUsed)))));
            }
            if(tabs.Count>0)output.Add(SyncJson.Of(("tabs",SyncJson.Of(tabs))));
            if(remaining==0)break;
        }
        return [("deviceName",Str(SyncText.Clean(DeviceName,64)??"Windows PC")),("platform",Str(SyncClient.Platform)),("windows",SyncJson.Of(output))];
    }

    // Other devices' open tabs, each checked as untrusted (spec 5.7). Devices with nothing to show are left out.
    internal IReadOnlyList<SyncRemoteDevice> OtherDevices()
    {
        string own=Keys.Id(Tabs,State.Clock.Device);var devices=new List<SyncRemoteDevice>();int all=0;
        foreach(var record in State.Records.Values.Where(r=>r is {Collection:Tabs,Deleted:false}&&r.Id!=own).OrderByDescending(r=>r.Changed,StringComparer.Ordinal).ThenBy(r=>r.Id,StringComparer.Ordinal).Take(MaxRemoteDevices)){
            var fields=record.Json();var windows=new List<IReadOnlyList<SyncTab>>();int total=0;
            foreach(var window in (fields?["windows"]?.Items??[]).Take(100)){
                var tabs=new List<SyncTab>();
                foreach(var tab in window["tabs"]?.Items??[]){
                    if(total>=MaxRemoteTabs||all>=MaxRemoteTabsInAll)break;
                    if(SyncText.ReceivedUrl(tab["url"]?.Text) is not {} url)continue;
                    tabs.Add(new(SyncText.Clean(tab["title"]?.Text,256)??url,url,tab["pinned"]?.Flag??false,SyncText.Date(tab["lastUsed"]?.Text)??DateTimeOffset.UnixEpoch));total++;all++;
                }
                if(tabs.Count>0)windows.Add(tabs);
            }
            if(windows.Count==0)continue;
            devices.Add(new(record.Id,SyncText.Clean(fields?["deviceName"]?.Text,64)??"Another device",fields?["platform"]?.Text is {} platform&&SyncText.ValidPlatform(platform)?platform:"",
                SyncStamp.Parse(record.Changed) is {} made?DateTimeOffset.FromUnixTimeMilliseconds(made.Millis):null,windows));
        }
        return devices.OrderBy(d=>d.Name,StringComparer.CurrentCultureIgnoreCase).ThenBy(d=>d.Id,StringComparer.Ordinal).ToArray();
    }

    // Another device was removed from the account: its open tabs go too.
    internal void DeleteTabs(string device,long now)
    {
        if(device!=State.Clock.Device&&State.Find(Tabs,Keys.Id(Tabs,device)) is {Deleted:false} record)State.Records[SyncState.Name(Tabs,record.Id)]=Tombstone(Tabs,record.Id,device,State.Clock.Tick(now));
    }

    // This device's own open tabs, deleted, for when sync is turned off.
    internal SyncEnvelope OwnTabsDeletion(long now)
    {
        string device=State.Clock.Device,id=Keys.Id(Tabs,device);
        return Keys.Seal(Space,Tabs,id,Tombstone(Tabs,id,device,State.Clock.Tick(now)).Payload!,true);
    }

    // MARK: Addresses

    private static (string Name,string Value)[] Fields(SyncAddress a)=>[("givenName",a.GivenName),("familyName",a.FamilyName),("organisation",a.Organisation),("email",a.Email),("phone",a.Phone),
        ("addressLine1",a.AddressLine1),("addressLine2",a.AddressLine2),("city",a.City),("region",a.Region),("postcode",a.Postcode),("country",a.Country)];
    private static bool ValidField(string text)=>SyncText.Length(text)<=1024&&!SyncText.HasUnsafe(text);
    private static bool ValidAddress(SyncAddress a)=>Fields(a) is var fields&&fields.Any(f=>f.Value!="")&&fields.All(f=>ValidField(f.Value));
    private static (string,SyncJson?)[] AddressContent(SyncAddress a)=>Fields(a).Select(f=>(f.Name,(SyncJson?)Str(f.Value))).ToArray();
    // Null if it breaks the rules of spec 5.9.
    private static SyncAddress? ReadAddress(string id,SyncJson payload)
    {
        if(SyncText.Uuid(id) is not {} uuid)return null;
        bool valid=true;
        string Field(string name){var value=payload[name];if(value!=null&&value.Text==null)valid=false;return value?.Text??"";}
        var address=new SyncAddress(uuid,Field("givenName"),Field("familyName"),Field("organisation"),Field("email"),Field("phone"),
            Field("addressLine1"),Field("addressLine2"),Field("city"),Field("region"),Field("postcode"),Field("country"));
        return valid&&ValidAddress(address)?address:null;
    }

    // MARK: Add-ons

    internal const int MaxPermissions=500,MaxPermissionsLength=65_536;
    private static bool FewEnough(IReadOnlyCollection<string> permissions)=>permissions.Count<=MaxPermissions&&permissions.All(p=>SyncText.Length(p)<=1024)&&permissions.Sum(p=>(long)SyncText.Length(p))<=MaxPermissionsLength;

    private (string,SyncJson?)[] ExtensionContent(SyncExtension e,string id)
    {
        // What the user approved here is added to what others did.
        var known=State.Find(Extensions,id) is {Deleted:false} record?ReadPermissions(record.Json()):null;
        var all=e.Permissions==null?known:Sorted(e.Permissions.Concat(known??[]));
        return [("kind",Str("firefox")),("id",Str(e.Id)),("name",Str(SyncText.Clean(e.Name,200)??e.Id)),("enabled",SyncJson.Of(e.Enabled)),
            ("permissions",all!=null&&FewEnough(all)?SyncJson.Of(all):null)];
    }
    private static List<string> Sorted(IEnumerable<string> permissions)
    {
        var list=permissions.Distinct(StringComparer.Ordinal).ToList();list.Sort(SyncJson.CompareUtf8);return list;
    }
    private static IReadOnlyList<string>? ReadPermissions(SyncJson? payload)=>payload?["permissions"]?.Items is {Count:<=MaxPermissions} items&&items.All(p=>p.Text!=null)
        &&items.Select(p=>p.Text!).ToArray() is var texts&&FewEnough(texts)?texts:null;

    // Add-ons that aren't turned off elsewhere and that this device doesn't have, without the ones removed or dismissed here. With permissions
    // only where the rest of the conditions for installing by itself hold too: it says `enabled`, and the user knows of it.
    internal IReadOnlyList<SyncExtensionOffer> Offers(SyncLocalData local)
    {
        if(local.Extensions==null)return [];
        var have=local.Extensions.Select(e=>"firefox:"+e.Id).ToHashSet(StringComparer.Ordinal);var offers=new List<SyncExtensionOffer>();
        foreach(var record in State.Records.Values){
            if(record is not {Collection:Extensions,Deleted:false}||have.Contains(record.Key!)||State.Dismissed.Contains(record.Key!)||record.Json() is not {} fields)continue;
            if(fields["kind"]?.Text!="firefox"||fields["id"]?.Text is not {} id||!SyncText.ValidFirefoxId(id)||fields["enabled"]?.Flag==false)continue;
            if(fields["name"]?.Text is not {} given||SyncText.Length(given)>200||SyncText.Clean(given,200) is not {} name)continue;
            offers.Add(new(id,name,fields["enabled"]?.Flag==true&&!State.Unnamed.Contains(record.Key!)?ReadPermissions(fields):null));
        }
        return offers.OrderBy(o=>o.Name,StringComparer.CurrentCultureIgnoreCase).ToArray();
    }
    internal void Dismiss(string firefoxId)=>State.Dismissed.Add("firefox:"+firefoxId);

    // MARK: Pinned tabs and tab groups (spec 5.11 and 5.12)

    private (string,SyncJson?)[] SharedContent(SharedTabInfo tab,string position)=>[("title",Str(SyncText.Prefix(tab.Title,4096))),("url",Str(Written(SharedTabs,tab.Id.ToString("D"),tab.Url))),("pinned",SyncJson.Of(tab.Pinned)),
        ("group",tab.Pinned?null:Str(tab.Group!.Value.ToString("D"))),("colour",tab.Pinned&&SyncText.ValidColour(tab.Colour)?Str(tab.Colour!):null),("position",Str(position))];

    // Whether the record is still what this device last showed, so that a difference was made here. Its place alone doesn't count: that
    // also changes with its neighbours'.
    private static bool ChangedHere(SyncRecord known,Item item)
    {
        if(known.Deleted||known.Json() is not {} payload)return false;
        var last=item.Content.Select(c=>(c.Name,payload[c.Name])).ToArray();
        return Digest(SyncJson.Of().With(last))==known.Digest&&item.Content.Any(c=>c.Name!="position"&&!Equals(c.Value,payload[c.Name]));
    }

    private IEnumerable<(Guid Id,SyncJson Fields)> Live(string collection)=>State.Records.Values.Where(r=>r.Collection==collection&&!r.Deleted&&SyncText.Uuid(r.Id)!=null)
        .OrderBy(r=>r.Position,StringComparer.Ordinal).ThenBy(r=>r.Id,StringComparer.Ordinal).Select(r=>(Guid.ParseExact(r.Id,"D"),r.Json()??SyncJson.Of()));

    // The space's pinned tabs and groups as this device shows them: checked, in order and within the limits, with the local ones that can't
    // sync yet. Worked out from the records each time, so what the window couldn't take before is tried again.
    private SyncLocalData ApplyShared(SyncLocalData after,long now)
    {
        if(after.SharedTabs is not {} local)return after;
        var orphans=new List<string>();var open=local.Groups.ToDictionary(g=>g.Id);var groups=new List<TabGroupInfo>();var tabs=new List<SharedTabInfo>();var here=local.Tabs.ToDictionary(t=>t.Id);
        foreach(var (id,fields) in Live(TabGroups).Take(MaxTabGroups))
            groups.Add(new(id,SyncText.Clean(fields["name"]?.Text,64)??"",SyncText.ValidColour(fields["colour"]?.Text)?fields["colour"]!.Text!:TabColours.Default,open.GetValueOrDefault(id)?.Collapsed??false));
        var there=groups.Select(g=>g.Id).ToHashSet();
        foreach(var (id,fields) in Live(SharedTabs)){
            if(tabs.Count>=MaxSharedTabs)break;
            if(SyncText.ReceivedUrl(fields["url"]?.Text) is not {} url)continue;
            string title=SyncText.Title(fields["title"]?.Text??url);if(here.TryGetValue(id,out var shows)&&SyncText.SameUrl(shows.Url,url))url=shows.Url;
            if(fields["pinned"]?.Flag==true)tabs.Add(new(id,title,url,true,null,SyncText.ValidColour(fields["colour"]?.Text)?fields["colour"]!.Text:null));
            else if(SyncText.Uuid(fields["group"]?.Text) is {} group){
                if(there.Contains(group))tabs.Add(new(id,title,url,false,group,null));
                // Another device closed the group's last tab while this one was added: an ordinary tab from now on, where it is open.
                else if(State.Find(TabGroups,group.ToString("D")) is {Deleted:true}&&local.Tabs.Any(t=>t.Id==id))orphans.Add(id.ToString("D"));
            }
        }
        foreach(string id in orphans){
            string name=SyncState.Name(SharedTabs,id);string look=State.Records[name].Digest;
            var gone=Tombstone(SharedTabs,id,null,State.Clock.Tick(now),true);gone.Digest=look;State.Records[name]=gone;
        }
        // What this device hasn't sent yet. At the first sync, a pinned tab with the same address as one in the space becomes that one, and so
        // does a group with the same name and colour, and in it a tab with the same address.
        var renamed=new Dictionary<Guid,Guid>();var mine=local.Tabs.Select(t=>t.Id).ToHashSet();
        foreach(var group in local.Groups)if(State.Find(TabGroups,group.Id.ToString("D"))==null){
            if(!State.Merged&&groups.FirstOrDefault(g=>g.Name==group.Name&&g.Colour==group.Colour&&!open.ContainsKey(g.Id)&&!renamed.ContainsValue(g.Id)) is {} same)renamed[group.Id]=same.Id;
            else groups.Add(group);
        }
        foreach(var tab in local.Tabs)if(State.Find(SharedTabs,tab.Id.ToString("D"))==null){
            var own=tab.Group is {} group&&renamed.TryGetValue(group,out var other)?tab with{Group=other}:tab;
            if(!State.Merged&&tabs.FirstOrDefault(t=>SyncText.SameUrl(t.Url,own.Url)&&t.Pinned==own.Pinned&&t.Group==own.Group&&!mine.Contains(t.Id)&&!renamed.ContainsValue(t.Id)) is {} same)renamed[tab.Id]=same.Id;
            else tabs.Add(own);
        }
        // Strip order: pinned tabs, then each group's. A group without tabs isn't shown.
        var used=tabs.Where(t=>!t.Pinned).Select(t=>t.Group!.Value).ToHashSet();groups.RemoveAll(g=>!used.Contains(g.Id));
        var place=new Dictionary<Guid,int>();for(int i=0;i<groups.Count;i++)place[groups[i].Id]=i;
        tabs=tabs.Where(t=>t.Pinned||place.ContainsKey(t.Group!.Value)).OrderBy(t=>t.Pinned?-1:place[t.Group!.Value]).ToList();
        // A tab that only went out of view stays open as an ordinary one; one that was closed elsewhere goes.
        var wanted=tabs.Select(t=>t.Id).ToHashSet();
        var kept=mine.Where(id=>!wanted.Contains(id)&&!renamed.ContainsKey(id)&&(State.Find(SharedTabs,id.ToString("D")) is not {Deleted:true} gone||gone.Json()?["kept"]?.Flag==true)).ToHashSet();
        return Same(local,groups,tabs)?after:after with{SharedTabs=new(groups,tabs),KeptTabs=kept,RenamedTabs=renamed};
    }

    // Tabs and groups that were deleted. One restored from an old session file must become an ordinary tab, or stay closed.
    internal IReadOnlySet<Guid> DeletedShared()=>State.Records.Values.Where(r=>r is {Collection:SharedTabs or TabGroups,Deleted:true}).Select(r=>SyncText.Uuid(r.Id)).OfType<Guid>().ToHashSet();

    private static bool Same(SharedTabsSnapshot local,List<TabGroupInfo> groups,List<SharedTabInfo> tabs)=>local.Groups.SequenceEqual(groups)
        &&local.Tabs.Where(t=>t.Pinned).SequenceEqual(tabs.Where(t=>t.Pinned))&&local.Groups.All(g=>local.Tabs.Where(t=>!t.Pinned&&t.Group==g.Id).SequenceEqual(tabs.Where(t=>!t.Pinned&&t.Group==g.Id)))
        &&local.Tabs.Count==tabs.Count;

    // What the windows show after `after` was applied to `before`.
    private void SettleShared(SyncLocalData before,SyncLocalData after,SyncLocalData actual)
    {
        if(before.SharedTabs is not {} old||after.SharedTabs is not {} wanted||actual.SharedTabs is not {} now)return;
        var only=State.Records.Values.Where(r=>r.Collection is SharedTabs or TabGroups).Select(r=>SyncState.Name(r.Collection,r.Id)).ToHashSet(StringComparer.Ordinal);
        var have=Items(actual,only);var want=Items(after,only);
        static Dictionary<string,object> Raw(SharedTabsSnapshot s)=>s.Tabs.Select(t=>(t.Id,(object)t)).Concat(s.Groups.Select(g=>(g.Id,(object)(g with{Collapsed=false})))).ToDictionary(p=>p.Id.ToString("D"),p=>p.Item2);
        var was=Raw(old);var asked=Raw(wanted);var shows=Raw(now);
        foreach(string name in only){
            var record=State.Records[name];
            if(!have.TryGetValue(name,out var item)){if(record.Deleted)record.Digest="";continue;}
            if(record.Dirty)continue;
            // Something else than what was asked for or was there: the user changed it meanwhile, which the next Capture finds.
            var current=shows[record.Id];
            record.Digest=current.Equals(asked.GetValueOrDefault(record.Id))||current.Equals(was.GetValueOrDefault(record.Id))?item.Digest:want.GetValueOrDefault(name)?.Digest??item.Digest;
        }
        // One the user closed meanwhile was there before and wanted after; one the window didn't take never counts as closed.
        var stayed=was.Keys.Where(asked.ContainsKey).Select(Guid.Parse).ToArray();
        Look(actual);shown.UnionWith(stayed);
    }
}
