using System.Security.Cryptography;

namespace SakerBrowser;

// A received record, opened. `Payload` is null for one that is damaged or can't be authenticated.
internal sealed record SyncOpened(SyncEnvelope Envelope,SyncJson? Payload,byte[]? Bytes,bool Waiting=false)
{
    internal UInt128 Hash=>Bytes==null?0:SyncCrypto.Digest(Bytes);
}

internal sealed record SyncUpload(string Name,string Changed,UInt128 Hash,SyncEnvelope Envelope);

internal sealed class SyncApplied(SyncLocalData local)
{
    internal SyncLocalData Local {get;set;}=local;
    internal bool ChangedLocal {get;set;}
    internal int Received {get;set;}
    // Damaged or refused.
    internal int Skipped {get;set;}
    // Sealed with a key from before a rotation still under way: they wait for it.
    internal int Waiting {get;set;}
    internal int RemovedVisits {get;set;}
    // Dropped here because the space keeps history for a shorter time.
    internal int PrunedVisits {get;set;}
    // Records whose newer version was taken, for Settle.
    internal HashSet<string> Accepted {get;}=new(StringComparer.Ordinal);
    // Those, and the ones that were deleted.
    internal HashSet<string> Replaced {get;}=new(StringComparer.Ordinal);
    // Records the server really holds, for Reconcile. Damaged and void ones don't count.
    internal HashSet<string> Seen {get;}=new(StringComparer.Ordinal);
}

// Merging (spec section 6): the larger stamp wins, per record. No network, files or interface; one caller at a time.
internal sealed partial class SyncEngine
{
    internal const string Favourites="favourites",ReadingList="readingList",Settings="settings",Profile="profile",History="history",Tabs="tabs",
        Addresses="addresses",Extensions="extensions",TabGroups="tabGroups",SharedTabs="sharedTabs";
    private static readonly HashSet<string> Collections=[Favourites,ReadingList,Settings,Profile,History,Tabs,Addresses,Extensions,TabGroups,SharedTabs];
    // Collections whose ids come from a natural key (spec 3.4).
    private static readonly HashSet<string> Natural=[ReadingList,Settings,Extensions,Profile,Tabs];
    // The most items sync adds to a list here. Records past it are kept but not shown, never deleted.
    internal static readonly IReadOnlyDictionary<string,int> MaxItems=new Dictionary<string,int>{[Favourites]=50_000,[ReadingList]=50_000,[Addresses]=2_000};
    internal const int MaxSharedTabs=500,MaxTabGroups=100;
    private const long HalfYear=180L*86_400_000;

    internal string Space {get;}
    internal SyncSpaceKeys Keys {get;private set;}
    internal SyncState State {get;private set;}
    // The name other devices show for this one's tabs.
    internal string DeviceName {get;set;}
    private readonly Func<string,SyncJson,bool> accepts;
    // Shared tabs and groups this run has seen in a window: only those can be missing because the user closed them. After a restart, or
    // with no window open, nothing looks like a deletion.
    private readonly HashSet<Guid> shown=[];

    internal SyncEngine(string space,SyncSpaceKeys keys,SyncState state,string deviceName,Func<string,SyncJson,bool>? accepts=null)
    {
        Space=space;Keys=keys;State=state;DeviceName=deviceName;this.accepts=accepts??((_,_)=>true);
        Use(keys);
    }

    // A fresh start before the first sync's merge.
    internal void Reset(){State=new(State.Clock.Device);shown.Clear();Use(Keys);}

    internal static IReadOnlyList<SyncOpened> Open(IReadOnlyList<SyncEnvelope> records,string space,SyncSpaceKeys keys)=>records.Where(r=>r.Space==space).Select(r=>{
        if(keys.Open(r) is {} bytes)return new SyncOpened(r,SyncJson.Parse(bytes) is {Fields:not null} payload?payload:null,bytes);
        return new SyncOpened(r,null,null,keys.OpenOlder(r)!=null);
    }).ToArray();

    // MARK: Local items as records

    private sealed record Item(string Collection,string Id,string? Key,(string Name,SyncJson? Value)[] Content,string Digest)
    {
        internal string Name=>SyncState.Name(Collection,Id);
    }

    private Item Make(string collection,string? key,string id,params (string Name,SyncJson? Value)[] content)=>
        new(collection,id,key,content,Digest(SyncJson.Of().With(content)));
    private static string Digest(SyncJson content)=>Convert.ToHexStringLower(SHA256.HashData(content.Canonical()).AsSpan(0,16));
    private static SyncJson Str(string text)=>SyncJson.Of(text);

    // Every local item as the record it would be, with positions kept where their order allows. With `only`, just those records.
    private Dictionary<string,Item> Items(SyncLocalData local,HashSet<string>? only=null,bool tabs=true)
    {
        var result=new Dictionary<string,Item>(StringComparer.Ordinal);forms=null;
        bool Wanted(string collection)=>only==null||only.Any(n=>n.StartsWith(collection+"/",StringComparison.Ordinal));
        void Add(string collection,string? key,string id,Func<(string,SyncJson?)[]> content){
            string name=SyncState.Name(collection,id);
            if(!result.ContainsKey(name)&&(only==null||only.Contains(name)))result[name]=Make(collection,key,id,content());
        }
        if(Wanted(Favourites)){
            var valid=local.Favourites.Where(f=>SyncText.ValidUrl(f.Url)).ToArray();
            var positions=Positions(Favourites,valid,f=>f.Id,f=>f.Folder,local.FavouritesOrdered);
            foreach(var f in valid)Add(Favourites,null,f.Id.ToString("D"),()=>[("title",Str(f.Title)),("url",Str(Written(Favourites,f.Id.ToString("D"),f.Url))),("folder",Str(f.Folder)),("position",Str(positions[f.Id]))]);
        }
        if(Wanted(ReadingList))foreach(var r in local.ReadingList)
            if(SyncText.ValidUrl(r.Url)&&ReadingKey(r.Url) is {} key)
                Add(ReadingList,key,ReadingId(key),()=>[("title",Str(r.Title)),("url",Str(Written(ReadingList,ReadingId(key),r.Url))),("added",Str(SyncText.Date(r.Added))),("read",SyncJson.Of(r.Read))]);
        if(Wanted(Settings))foreach(string name in SyncSettings.Names)if(local.Settings.TryGetValue(name,out var value))Add(Settings,name,Keys.Id(Settings,name),()=>[("value",value)]);
        if(Wanted(Profile))Add(Profile,Profile,Keys.Id(Profile,Profile),()=>local.ProfileColour==null?[("name",Str(local.ProfileName))]:[("name",Str(local.ProfileName)),("colour",Str(local.ProfileColour))]);
        if(tabs&&local.Tabs!=null&&Wanted(Tabs))Add(Tabs,State.Clock.Device,Keys.Id(Tabs,State.Clock.Device),()=>TabsContent(local.Tabs));
        if(local.Addresses!=null&&Wanted(Addresses))foreach(var a in local.Addresses)if(ValidAddress(a))Add(Addresses,null,a.Id.ToString("D"),()=>AddressContent(a));
        if(local.Extensions!=null&&Wanted(Extensions))foreach(var e in local.Extensions){
            if(!SyncText.ValidFirefoxId(e.Id))continue;
            string key="firefox:"+e.Id,id=Keys.Id(Extensions,key);Add(Extensions,key,id,()=>ExtensionContent(e,id));
        }
        if(local.SharedTabs is {} shared){
            if(Wanted(TabGroups)){
                var positions=Positions(TabGroups,shared.Groups,g=>g.Id,_=>"",true);
                foreach(var g in shared.Groups)Add(TabGroups,null,g.Id.ToString("D"),()=>[("name",Str(g.Name)),("colour",Str(g.Colour)),("position",Str(positions[g.Id]))]);
            }
            if(Wanted(SharedTabs)){
                var valid=shared.Tabs.Where(t=>SyncText.ValidUrl(t.Url)&&(t.Pinned||t.Group!=null)).ToArray();
                var positions=Positions(SharedTabs,valid,t=>t.Id,t=>t.Pinned?"":t.Group!.Value.ToString("D"),true);
                foreach(var t in valid)Add(SharedTabs,null,t.Id.ToString("D"),()=>SharedContent(t,positions[t.Id]));
            }
        }
        return result;
    }

    // Reading List ids already worked out: the whole list's are needed for every page of a sync.
    private readonly Dictionary<string,string> readingIds=new(StringComparer.Ordinal);
    private string ReadingId(string key)
    {
        if(readingIds.TryGetValue(key,out var id))return id;
        if(readingIds.Count>=100_000)readingIds.Clear();
        return readingIds[key]=Keys.Id(ReadingList,key);
    }

    // An address as the record has it, where this device only keeps it in another form: that is no change.
    private string Written(string collection,string id,string url)=>State.Find(collection,id) is {Deleted:false,Url:not ""} record&&record.Url!=url
        &&(record.CanonicalUrl==url||record.CanonicalUrl==SyncText.CanonicalUrl(url))?record.Url:url;
    // The key of a page in the Reading List. The form this device keeps can have another key than the one the record was made with.
    private string? ReadingKey(string url)
    {
        if(SyncCrypto.NormalisedUrl(url) is not {} key||State.Find(ReadingList,ReadingId(key))!=null)return SyncCrypto.NormalisedUrl(url);
        forms??=Forms();
        return forms.Count==0?key:forms.GetValueOrDefault(SyncText.CanonicalUrl(url),key);
    }
    // The keys of the Reading List's records whose address has another form here. Made again for every look at the local data.
    private Dictionary<string,string>? forms;
    private Dictionary<string,string> Forms()
    {
        var result=new Dictionary<string,string>(StringComparer.Ordinal);
        foreach(var record in State.Records.Values)if(record is {Collection:ReadingList,Deleted:false,Key:not null}&&record.Url!=record.CanonicalUrl)result.TryAdd(record.CanonicalUrl,record.Key);
        return result;
    }

    private Dictionary<Guid,string> Positions<T>(string collection,IReadOnlyList<T> items,Func<T,Guid> id,Func<T,string> container,bool ordered)
    {
        var result=new Dictionary<Guid,string>();
        foreach(var group in items.GroupBy(container,StringComparer.Ordinal)){
            var members=group.ToArray();
            var known=members.Select(m=>{string text=id(m).ToString("D");return (text,State.Find(collection,text)?.Position??"");}).ToArray();
            var positions=SyncPositions.Assign(known,ordered);
            for(int i=0;i<members.Length;i++)result[id(members[i])]=positions[i];
        }
        return result;
    }

    // MARK: Local changes

    // In place of the digest of a deleted extension that is still installed here: this, and whether it is on ("" until the list is loaded).
    private const string Kept="kept:";

    // Stamps every local change since the last look: new and changed items, and deletions of synced ones. Returns how many. This device's
    // own tabs record only with `tabs`, since it is sent less often.
    internal int Capture(SyncLocalData local,long now,bool tabs=true)
    {
        var current=Items(local,null,tabs);int changes=0;var behind=new HashSet<Guid>();
        void Put(SyncRecord record){State.Records[SyncState.Name(record.Collection,record.Id)]=record;changes++;}
        void Delete(SyncRecord record,bool kept=false)=>Put(Tombstone(record.Collection,record.Id,record.Key,State.Clock.Tick(now),kept));
        foreach(var (name,item) in current){
            var known=State.Records.GetValueOrDefault(name);
            // A stamp from the far future, taken by mistake, would win for good: such a record is stamped again.
            if(known is {Deleted:true,Collection:Extensions}&&known.Digest.StartsWith(Kept,StringComparison.Ordinal)){
                // Removed elsewhere and kept here: an update may change its name or permissions, but only the user turning it on or off sends
                // it back (spec 5.10).
                string state=Kept+item.Content.First(c=>c.Name=="enabled").Value;
                if(known.Digest==Kept||known.Digest==state){known.Digest=state;continue;}
            }
            if(known!=null&&known.Digest==item.Digest&&!SyncStamp.TooFarAhead(known.Changed,now))continue;
            var shared=item.Collection is SharedTabs or TabGroups?Guid.ParseExact(item.Id,"D"):Guid.Empty;
            // A tab from an earlier run, or one that changed elsewhere since: the window catches up, and nothing is sent, unless the
            // record is still as this device last had it. One that was deleted never comes back under its old id.
            if(shared!=Guid.Empty&&known!=null&&(known.Deleted||!shown.Contains(shared)&&!ChangedHere(known,item))){behind.Add(shared);continue;}
            var payload=known is {Deleted:false}?known.Json()??SyncJson.Of():SyncJson.Of();
            // A setting nobody has changed is sent with the oldest stamp, so it never replaces one a user chose, even if the server
            // hides that one from a new device.
            bool untouched=known==null&&item.Collection==Settings&&local.DefaultSettings.TryGetValue(item.Key!,out var value)&&item.Content[0].Value!.Equals(value);
            string changed=untouched?new SyncStamp(0,0,State.Clock.Device).ToString():State.Clock.Tick(now);
            payload=payload.With(item.Content).With(("v",SyncJson.Of(Math.Max(2,payload["v"]?.Int??2))),("changed",Str(changed)),("key",item.Key==null?null:Str(item.Key)));
            Put(new(item.Collection,item.Id,item.Key,changed,false,payload.Canonical()){Digest=item.Digest,Dirty=true});
            // Installed here again after it was removed or dismissed.
            if(item.Collection==Extensions)State.Dismissed.Remove(item.Key!);
        }
        // An address this device can't send (too long, say), or a favourite that now opens a file, is still here: it is never deleted.
        var addresses=local.Addresses?.Select(a=>a.Id.ToString("D")).ToHashSet(StringComparer.Ordinal);var favourites=local.Favourites.Select(f=>f.Id.ToString("D")).ToHashSet(StringComparer.Ordinal);
        foreach(var (name,record) in State.Records.ToArray()){
            if(current.ContainsKey(name))continue;
            if(record is {Deleted:true,Collection:SharedTabs or TabGroups}){if(local.SharedTabs!=null)record.Digest="";continue;}
            // An extension removed elsewhere but kept here, then removed here too: installing it again later sends it.
            if(record.Collection==Extensions&&record.Deleted&&record.Digest!=""&&local.Extensions!=null){if(record.Digest!=Kept)State.Dismissed.Add(record.Key!);record.Digest="";}
            if(record.Deleted||record.Held)continue;
            switch(record.Collection){
                case ReadingList:Delete(record);break;
                case Favourites when !favourites.Contains(record.Id):Delete(record);break;
                case Addresses when addresses?.Contains(record.Id)==false:Delete(record);break;
                case Extensions when local.Extensions!=null&&record.Digest!="":Delete(record);State.Dismissed.Add(record.Key!);break;
                case SharedTabs when local.SharedTabs!=null&&shown.Contains(Guid.ParseExact(record.Id,"D")):
                    // One that lost its last address that can sync is still open.
                    if(local.SharedTabs.Tabs.All(t=>t.Id.ToString("D")!=record.Id))Delete(record,local.KeptTabs.Contains(Guid.ParseExact(record.Id,"D")));
                    break;
            }
        }
        if(local.SharedTabs is {} open){
            // The device that takes out a group's last tab deletes the group, but not while it has tabs that aren't shown here.
            var used=State.Records.Values.Where(r=>r is {Collection:SharedTabs,Deleted:false}).Select(r=>r.Json()).Where(p=>p?["pinned"]?.Flag!=true).Select(p=>p?["group"]?.Text).ToHashSet();
            foreach(var record in State.Records.Values.Where(r=>r is {Collection:TabGroups,Deleted:false}).ToArray())
                if(shown.Contains(Guid.ParseExact(record.Id,"D"))&&open.Groups.All(g=>g.Id.ToString("D")!=record.Id)&&!used.Contains(record.Id))Delete(record);
        }
        // The ones that still have to catch up stay out until they have (SettleShared).
        Look(local);shown.ExceptWith(behind);
        // The device's id changed (signed in again): its old tabs record goes.
        if(tabs&&local.Tabs!=null&&State.TabsDevice!=State.Clock.Device){
            if(State.TabsDevice is {} old&&State.Find(Tabs,Keys.Id(Tabs,old)) is {Deleted:false} record)Delete(record);
            State.TabsDevice=State.Clock.Device;
        }
        return changes;
    }

    private void Look(SyncLocalData local)
    {
        shown.Clear();
        if(local.SharedTabs is {} shared){shown.UnionWith(shared.Tabs.Select(t=>t.Id));shown.UnionWith(shared.Groups.Select(g=>g.Id));}
    }

    // A deletion (spec 5.1): sealed like any record, so only a device with the keys can delete.
    private static SyncRecord Tombstone(string collection,string id,string? key,string changed,bool kept=false)=>
        new(collection,id,key,changed,true,SyncJson.Of(("v",SyncJson.Of(2)),("changed",Str(changed)),("deleted",SyncJson.True)).With(("key",key==null?null:Str(key)),("kept",kept?SyncJson.True:null)).Canonical()){Dirty=true};

    // MARK: Received changes

    // A list being changed by record id, so applying many records doesn't search it for each.
    private sealed class Slots<T>(IReadOnlyList<T> source,Func<T,string?> id) where T:class
    {
        private readonly List<T?> items=[..source];private Dictionary<string,int>? index;private Dictionary<string,List<int>>? twins;private int removed;
        private Dictionary<string,int> Index()
        {
            if(index!=null)return index;
            index=new(StringComparer.Ordinal);
            for(int i=0;i<items.Count;i++)if(items[i] is {} item&&id(item) is {} key&&!index.TryAdd(key,i))((twins??=[]).TryGetValue(key,out var more)?more:twins[key]=[]).Add(i);
            return index;
        }
        internal int Count=>items.Count-removed;
        internal bool Changed {get;private set;}
        internal T? Find(string key)=>Index().TryGetValue(key,out int at)?items[at]:null;
        internal void Set(string key,T item){int at=Index()[key];if(!items[at]!.Equals(item)){items[at]=item;Changed=true;}}
        internal void Add(string key,T item){Index()[key]=items.Count;items.Add(item);Changed=true;}
        internal void Rename(string old,string key,T item){int at=Index()[old];index!.Remove(old);index[key]=at;items[at]=item;Changed=true;}
        internal void Remove(string key)
        {
            if(!Index().Remove(key,out int at))return;
            items[at]=null;removed++;Changed=true;
            if(twins?.Remove(key,out var more)==true)foreach(int twin in more){items[twin]=null;removed++;}
        }
        internal List<T> List()=>items.OfType<T>().ToList();
    }

    // Applies opened records: keeps the newer version of each, and works out the local data to match (`Local` of the result).
    internal SyncApplied Apply(IReadOnlyList<SyncOpened> records,SyncLocalData local,long now)
    {
        // As they are before a deletion among these records takes one away.
        var result=new SyncApplied(local);forms=Forms();
        var favourites=new Slots<SyncFavourite>(local.Favourites,f=>f.Id.ToString("D"));
        var reading=new Slots<SyncReadingItem>(local.ReadingList,r=>ReadingKey(r.Url) is {} key?ReadingId(key):null);
        var addresses=new Slots<SyncAddress>(local.Addresses??[],a=>a.Id.ToString("D"));
        // Local favourites that were never synced, by address and folder.
        Dictionary<(string,string),Queue<SyncFavourite>>? unsynced=null;
        var settings=new Dictionary<string,SyncJson>(StringComparer.Ordinal);
        string profileName=local.ProfileName;string? profileColour=local.ProfileColour;
        var visits=new VisitChanges(local.History);

        foreach(var received in records){
            var opened=received;var envelope=opened.Envelope;string collection=envelope.Collection,name=SyncState.Name(collection,envelope.Id);
            if(opened.Waiting){result.Waiting++;continue;}
            // A deletion counts only if its tombstone opens and says so (spec 5.1): a server can't delete anything by itself, or turn a
            // record into a deletion.
            if(opened.Payload is not {} payload||(payload["deleted"]?.Flag==true)!=envelope.Deleted){result.Skipped++;Log(collection,"a record that isn't authentic");continue;}
            // Says only that this id holds nothing: never a deletion, and its stamp means nothing (spec 3.5).
            if(envelope.Deleted&&payload["void"]?.Flag==true){State.Known.Remove(name);continue;}
            var key=payload["key"]?.Text;long version=payload["v"]?.Int??0;
            // Only a good copy counts as present: this device's own replaces a damaged one after a full read. One in a newer format, which this
            // version can't judge, is left alone.
            if(version>2)result.Seen.Add(name);
            if(payload["changed"]?.Text is not {} changed||SyncStamp.Parse(changed) is not {} stamp||version<1){result.Skipped++;Know(name,opened.Hash,key);Log(collection,"a damaged record");continue;}
            // The key its id must be made from (spec 3.4). A version 1 deletion may lack one.
            if(payload["key"]!=null?key==null||envelope.Id!=Keys.Id(collection,key):Natural.Contains(collection)&&!(envelope.Deleted&&version==1)){
                result.Skipped++;Log(collection,"a record under an id that isn't its own");continue;
            }
            // Such a stamp would pin the record on every device for good (spec 6.1). It may be this device's clock that is wrong.
            if(SyncStamp.TooFarAhead(changed,now)){
                result.Seen.Add(name);result.Skipped++;Know(name,opened.Hash,key);if(State.RefusedFuture==0)State.RefusedFuture=now;
                Log(collection,"a record stamped in the future");continue;
            }
            if(!envelope.Deleted&&!Agrees(collection,key,payload,stamp)){result.Skipped++;Know(name,opened.Hash,key);Log(collection,"a record that doesn't match its key");continue;}
            result.Seen.Add(name);
            if(!Collections.Contains(collection)){Know(name,opened.Hash,key);continue;}
            State.Clock.Receive(changed,now);
            if(collection==History){ApplyVisit(opened,payload,changed,visits,result,now);continue;}

            // A deletion that couldn't say what it deleted was left under an id from before a rotation (spec 3.5, step 4).
            if(envelope.Deleted&&key==null&&State.OldIds.TryGetValue(name,out var moved)&&State.Records.TryGetValue(moved,out var target)){
                Know(name,opened.Hash,null);
                if(target.Deleted||SyncStamp.Compare(target.Changed,changed)>=0)continue;
                name=moved;envelope=envelope with{Id=target.Id};
                opened=new(envelope,payload,opened.Bytes);key=target.Key;
            }
            var known=State.Records.GetValueOrDefault(name);
            if(known!=null&&!SyncStamp.TooFarAhead(known.Changed,now)){
                int order=SyncStamp.Compare(known.Changed,changed);
                if(order==0){
                    if(known.Payload==null||SyncJson.Parse(known.Payload)?.Equals(payload)==true){Know(name,opened.Hash,key);known.Dirty=false;}
                    continue;
                }
                // The server has an older version than this device: send ours again.
                if(order>0){known.Dirty=true;continue;}
            }
            Know(name,opened.Hash,key);
            if(envelope.Deleted){
                bool had=known is {Deleted:false};
                // Settings and the profile stay as they are; an extension installed here stays and isn't sent back (spec 5.10);
                // addresses stay while the address book can't be read.
                bool keeps=collection is Settings or Profile or Extensions||collection==Addresses&&local.Addresses==null;
                // A shared tab's look is kept until the window has closed it, so that it isn't taken for a new one meanwhile.
                string look=known?.Digest??"";
                if(collection==Extensions){
                    State.Unnamed.Remove(key??"");
                    if(had&&look!="")look=Kept+(local.Extensions?.FirstOrDefault(e=>"firefox:"+e.Id==key) is {} here?SyncJson.Of(here.Enabled).ToString():"");
                }
                State.Records[name]=new(collection,envelope.Id,key??known?.Key,changed,true,opened.Bytes){Digest=!had||keeps||collection is SharedTabs or TabGroups?look:"",Held=had?keeps:known?.Held??false};
                result.Replaced.Add(name);
                if(!had)continue;
                switch(collection){
                    case Favourites:favourites.Remove(envelope.Id);break;
                    case ReadingList:reading.Remove(envelope.Id);break;
                    case Addresses:addresses.Remove(envelope.Id);break;
                }
                result.Received++;continue;
            }
            if(collection==Settings&&key==SyncSettings.Retention&&State.Answers.GetValueOrDefault(changed)){
                // The user keeps this device's own history limit: it is stamped again, as if just chosen, and sent (spec 5.6).
                State.Records[name]=new(collection,envelope.Id,key,changed,false,opened.Bytes);continue;
            }
            // A shared tab's last look is kept until a window shows the new one.
            State.Records[name]=new(collection,envelope.Id,key,changed,false,opened.Bytes){Digest=collection is SharedTabs or TabGroups?known?.Digest??"":""};
            result.Accepted.Add(name);result.Replaced.Add(name);result.Received++;

            switch(collection){
                case Favourites:{
                    if(SyncText.Uuid(envelope.Id) is not {} id||SyncText.ReceivedUrl(payload["url"]?.Text) is not {} url)break;
                    string title=SyncText.Title(payload["title"]?.Text??url),folder=SyncText.Clean(payload["folder"]?.Text,256)??"";
                    if(favourites.Find(envelope.Id) is {} mine){favourites.Set(envelope.Id,new(id,title,SyncText.SameUrl(mine.Url,url)?mine.Url:url,folder));break;}
                    if(unsynced==null){
                        unsynced=[];
                        foreach(var f in local.Favourites)if(State.Find(Favourites,f.Id.ToString("D"))==null){if(!unsynced.TryGetValue((SyncText.CanonicalUrl(f.Url),f.Folder),out var same))unsynced[(SyncText.CanonicalUrl(f.Url),f.Folder)]=same=new();same.Enqueue(f);}
                    }
                    // The same favourite saved on both devices before they synced (6.3): one record, not two.
                    SyncFavourite? twin=null;
                    if(unsynced.TryGetValue((SyncText.CanonicalUrl(url),folder),out var waiting))while(twin==null&&waiting.TryDequeue(out var candidate))
                        if(State.Find(Favourites,candidate.Id.ToString("D"))==null&&favourites.Find(candidate.Id.ToString("D"))!=null)twin=candidate;
                    if(twin!=null)favourites.Rename(twin.Id.ToString("D"),envelope.Id,new(id,title,twin.Url,folder));
                    else if(favourites.Count<MaxItems[Favourites])favourites.Add(envelope.Id,new(id,title,url,folder));
                    break;
                }
                case ReadingList:{
                    if(SyncText.ReceivedUrl(payload["url"]?.Text) is not {} url||SyncCrypto.NormalisedUrl(url)!=key)break;
                    var item=new SyncReadingItem(SyncText.Title(payload["title"]?.Text??url),url,payload["read"]?.Flag??false,SyncText.Date(payload["added"]?.Text)??DateTimeOffset.FromUnixTimeMilliseconds(now));
                    // Saved here before the two synced, in the form this device keeps, which can have another key.
                    if(reading.Find(envelope.Id)==null&&SyncCrypto.NormalisedUrl(SyncText.CanonicalUrl(url)) is {} form&&form!=key&&State.Find(ReadingList,ReadingId(form))==null&&reading.Find(ReadingId(form)) is {} same)
                        reading.Rename(ReadingId(form),envelope.Id,same);
                    if(reading.Find(envelope.Id) is {} old)reading.Set(envelope.Id,item with{Url=SyncText.SameUrl(old.Url,url)?old.Url:url,Added=SyncText.Date(payload["added"]?.Text)??old.Added});
                    else if(reading.Count<MaxItems[ReadingList])reading.Add(envelope.Id,item);
                    break;
                }
                case Settings when key==SyncSettings.HistoryClear:
                    if(ReadClear(payload,changed) is {} clear){
                        // Kept visits are sent after the command was made, so other devices keep them too.
                        State.History.Remember(clear);
                        if(State.Answers.GetValueOrDefault(changed)){
                            if(State.Find(Settings,Keys.Id(Settings,SyncSettings.Retention)) is {} limit)limit.Digest="";
                        }else{State.History.Prune(clear.Contains);result.RemovedVisits+=visits.Remove(clear.Contains);}
                    }else Log(collection,"a command to clear history with an impossible range");
                    break;
                case Settings:if(payload["value"] is {} value)settings[key!]=value;break;
                // Until the user has seen it in the first sync's summary, one that was there before is only offered (spec 5.10).
                case Extensions:if(!State.Merged||stamp.Millis<=State.Joined)State.Unnamed.Add(key!);break;
                case Addresses:{
                    if(local.Addresses==null||ReadAddress(envelope.Id,payload) is not {} address)break;
                    if(addresses.Find(envelope.Id)!=null)addresses.Set(envelope.Id,address);
                    else if(addresses.Count<MaxItems[Addresses])addresses.Add(envelope.Id,address);
                    break;
                }
                case Profile:
                    if(payload["name"]?.Text?.Trim() is {} given&&SyncText.Length(given) is >=1 and <=80&&!SyncText.HasUnsafe(given))profileName=given;
                    if(local.ProfileColour!=null&&payload["colour"]?.Text is {} colour&&SyncText.ProfileColours.Contains(colour))profileColour=colour;
                    break;
            }
        }

        var after=local;
        if(favourites.Changed||result.Accepted.Any(n=>n.StartsWith(Favourites+"/",StringComparison.Ordinal))){
            var list=favourites.List();if(local.FavouritesOrdered)Order(list);
            if(!list.SequenceEqual(local.Favourites))after=after with{Favourites=list};
        }
        if(reading.Changed)after=after with{ReadingList=reading.List()};
        if(addresses.Changed)after=after with{Addresses=addresses.List()};
        if(settings.Count>0)after=after with{Settings=ApplySettings(local.Settings,settings)};
        if(profileName!=local.ProfileName||profileColour!=local.ProfileColour)after=after with{ProfileName=profileName,ProfileColour=profileColour};
        after=FinishHistory(local,after,visits,result,now);
        after=ApplyShared(after,now);
        result.Local=after;result.ChangedLocal=!ReferenceEquals(after,local);
        // Until the app has applied it, what each accepted record looks like here is what it should. Settle corrects that.
        Settle(result.Accepted,after,after,after,now);
        if(ReferenceEquals(after.SharedTabs,local.SharedTabs))SettleShared(after,after,after);
        return result;
    }

    private void Know(string name,UInt128 hash,string? key)=>State.Known[name]=new(hash,key);
    private static void Log(string collection,string what)=>SyncLog.Write($"Skipped {what} in {(Collections.Contains(collection)?collection:"an unknown collection")}");

    // In a record that isn't a deletion, the key agrees with the other fields (spec 3.4).
    private static bool Agrees(string collection,string? key,SyncJson payload,SyncStamp stamp)=>collection switch{
        ReadingList=>payload["url"]?.Text is {} url&&SyncCrypto.NormalisedUrl(url)==key,
        Extensions=>payload["kind"]?.Text+":"+payload["id"]?.Text==key,
        Profile=>key==Profile,
        Tabs=>key==stamp.Device,
        _=>true,
    };

    // After the app applied `after` to `before` and now has `actual`: what it didn't take (a name another profile uses, say) counts as what
    // this device has, so it isn't sent back over the other devices' newer one. It is sent only when the user changes it here.
    internal void Settle(IReadOnlySet<string> names,SyncLocalData before,SyncLocalData after,SyncLocalData actual,long now)
    {
        if(names.Count>0){
            var only=names as HashSet<string>??[..names];var wanted=Items(after,only);
            bool same=ReferenceEquals(after,actual);var had=same?wanted:Items(before,only);var have=same?wanted:Items(actual,only);
            foreach(string name in names)if(State.Records.TryGetValue(name,out var record)&&!record.Deleted&&!record.Dirty){
                Item? want=wanted.GetValueOrDefault(name),has=have.GetValueOrDefault(name);
                if(record.Collection is SharedTabs or TabGroups){if(has!=null)record.Digest=has.Digest;continue;}
                // Something that is neither what was wanted nor what was there: the user changed it meanwhile, which the next Capture finds.
                record.Digest=(same||Explained(has,want,had.GetValueOrDefault(name))?has:want)?.Digest??"";
                record.Held=record.Digest=="";
                // An add-on whose approved permissions the space doesn't have yet: this device adds them (spec 5.10).
                if(record.Collection==Extensions&&!record.Held&&record.Json() is {} fields&&fields["permissions"]==null
                    &&actual.Extensions!.First(e=>"firefox:"+e.Id==record.Key) is {Permissions:not null} own&&own.Enabled==(fields["enabled"]?.Flag??true))record.Digest="unsent";
            }
        }
        if(!ReferenceEquals(after,actual))SettleShared(before,after,actual);
    }

    // Records that were being applied when Saker stopped, or when applying failed. What the app has taken of them is this device's version
    // now, not a change the user made; the rest is read from the server again. Leaves the ones that can't be judged yet, because their part
    // of the local data isn't there.
    internal void Recover(List<SyncRecord> received,SyncLocalData local)
    {
        bool Ready(SyncRecord r)=>r.Collection switch{SharedTabs or TabGroups=>local.SharedTabs!=null,Addresses=>local.Addresses!=null,_=>true};
        var before=new Dictionary<string,SyncRecord?>(StringComparer.Ordinal);
        foreach(var r in received.Where(Ready)){
            // An add-on's record changes nothing here. One under an id from before the keys changed is read again.
            if(r.Collection==Extensions||r.Key!=null&&r.Id!=Keys.Id(r.Collection,r.Key))continue;
            string name=SyncState.Name(r.Collection,r.Id);var known=State.Records.GetValueOrDefault(name);
            if(known!=null&&SyncStamp.Compare(known.Changed,r.Changed)>=0)continue;
            before[name]=known;State.Records[name]=r;
        }
        received.RemoveAll(Ready);
        if(before.Count==0)return;
        var have=Items(local,before.Keys.ToHashSet(StringComparer.Ordinal));
        foreach(var (name,was) in before){
            var record=State.Records[name];var has=have.GetValueOrDefault(name);SyncJson? wanted=record.Json(),old=was?.Json();
            bool taken=record.Deleted?has==null:has!=null&&has.Digest!=was?.Digest
                &&(has.Digest==record.Digest||has.Content.All(c=>c.Name=="position"||Equals(c.Value,wanted?[c.Name])||old!=null&&Equals(c.Value,old[c.Name])));
            if(!taken){if(was==null)State.Records.Remove(name);else State.Records[name]=was;continue;}
            record.Digest=has?.Digest??"";record.Dirty=record.Held=false;
            if(record.Payload!=null)Know(name,SyncCrypto.Digest(record.Payload),record.Key);
        }
    }

    // Whether every field is as it was wanted or as it was before. The app may take one field of a record and refuse another.
    private static bool Explained(Item? has,Item? want,Item? was)=>has==null?want==null||was==null:has.Content.All(c=>Field(want,c)||Field(was,c));
    private static bool Field(Item? item,(string Name,SyncJson? Value) field)=>item!=null&&item.Content.Any(c=>c.Name==field.Name&&Equals(c.Value,field.Value));

    private void Order(List<SyncFavourite> favourites)
    {
        var slots=new Dictionary<string,List<int>>(StringComparer.Ordinal);
        for(int i=0;i<favourites.Count;i++)if(State.Find(Favourites,favourites[i].Id.ToString("D")) is {Deleted:false}){
            if(!slots.TryGetValue(favourites[i].Folder,out var list))slots[favourites[i].Folder]=list=[];
            list.Add(i);
        }
        foreach(var indexes in slots.Values){
            var sorted=indexes.Select(i=>favourites[i]).OrderBy(f=>State.Find(Favourites,f.Id.ToString("D"))!.Position,StringComparer.Ordinal).ThenBy(f=>f.Id.ToString("D"),StringComparer.Ordinal).ToArray();
            for(int i=0;i<sorted.Length;i++)favourites[indexes[i]]=sorted[i];
        }
    }

    // Records kept but not shown because a list here is full.
    internal int OverLimit(SyncLocalData local)=>State.Records.Values.Count(r=>r.Held&&!r.Deleted&&r.Collection switch{
        Favourites=>local.Favourites.Count>=MaxItems[Favourites],ReadingList=>local.ReadingList.Count>=MaxItems[ReadingList],Addresses=>local.Addresses?.Count>=MaxItems[Addresses],_=>false});

    // After reading the whole space again (spec 7.7): what the server no longer has is sent again, with its stamp and payload. Nothing here
    // is dropped for being absent, since a server could otherwise delete anything by leaving it out. Deletions are sent again too, while
    // they are no older than a server keeps them.
    internal void Reconcile(IReadOnlySet<string> seen,long now)
    {
        string own=Keys.Id(Tabs,State.Clock.Device);
        foreach(var (name,record) in State.Records.ToArray()){
            if(seen.Contains(name)||record.Dirty)continue;
            if(record.Collection==Tabs&&record.Id!=own&&!record.Deleted){State.Records.Remove(name);State.Known.Remove(name);continue;}
            if(record.Deleted&&(SyncStamp.Parse(record.Changed)?.Millis??0)<now-HalfYear)continue;
            record.Dirty=record.Payload!=null;
        }
        ReconcileHistory(seen,now);
        State.OldIds.Clear();State.ResyncMark=SyncSpaceKeys.Mark(Keys.ActiveData);State.LastFull=now;
    }

    // MARK: Uploads

    // Records waiting to be sent that are larger than the server accepts. They stay waiting; Settings says so.
    internal int TooLarge(int maxRecordBytes)=>State.Records.Values.Count(r=>r.Dirty&&r.Payload?.Length+16>maxRecordBytes);

    // Every record waiting to be sent, sealed. A `history-clear` command goes last, after the deletions it stands for.
    internal IReadOnlyList<SyncUpload> Pending(int maxRecordBytes)=>State.Records.Values.Where(r=>r.Dirty&&r.Payload!=null&&r.Payload.Length+16<=maxRecordBytes)
        .OrderBy(r=>r.Key==SyncSettings.HistoryClear).ThenBy(r=>r.Collection==TabGroups?0:1).ThenBy(r=>r.Collection,StringComparer.Ordinal).ThenBy(r=>r.Id,StringComparer.Ordinal)
        .Select(r=>new SyncUpload(SyncState.Name(r.Collection,r.Id),r.Changed,SyncCrypto.Digest(r.Payload),Keys.Seal(Space,r.Collection,r.Id,r.Payload!,r.Deleted))).ToArray();

    internal void Uploaded(IEnumerable<SyncUpload> uploads)
    {
        foreach(var upload in uploads){
            if(!State.Records.TryGetValue(upload.Name,out var record))continue;
            Know(upload.Name,upload.Hash,record.Key);
            if(record.Changed==upload.Changed)record.Dirty=false;
        }
    }

    // What a first sync would send: new local items per collection (this device's open tabs aren't counted).
    internal IReadOnlyDictionary<string,int> WaitingCounts(SyncLocalData local,long now)
    {
        var counts=State.Records.Values.Where(r=>r.Dirty&&!r.Deleted&&r.Collection!=Tabs).GroupBy(r=>r.Collection).ToDictionary(g=>g.Key,g=>g.Count(),StringComparer.Ordinal);
        int visits=PendingVisits(local,now).Count;if(visits>0)counts[History]=visits;
        return counts;
    }
}

// One place for what sync writes to the log. The app sets the writer; nothing a server or another device wrote goes in.
internal static class SyncLog
{
    internal static Action<string>? Writer {get;set;}
    internal static void Write(string text)=>Writer?.Invoke("Sync: "+text);
}
