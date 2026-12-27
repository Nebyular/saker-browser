namespace SakerBrowser;

// What Saker Sync carries for a profile, as plain values. The app reads and applies them through ISyncLocalStore.

internal sealed record SyncFavourite(Guid Id,string Title,string Url,string Folder);
internal sealed record SyncReadingItem(string Title,string Url,bool Read,DateTimeOffset Added);
// Visits never change once sent, so one whose title may still change (the page is loading) isn't `Settled` and waits.
internal sealed record SyncVisit(Guid Id,string Url,string Title,DateTimeOffset Visited,bool Settled=true);
internal sealed record SyncTab(string Title,string Url,bool Pinned,DateTimeOffset LastUsed);
internal sealed record SyncAddress(Guid Id,string GivenName="",string FamilyName="",string Organisation="",string Email="",string Phone="",
    string AddressLine1="",string AddressLine2="",string City="",string Region="",string Postcode="",string Country="");
// An add-on from addons.mozilla.org, never one from a local file. `Permissions`: everything the user approved, in the manifest's own
// text (spec 5.10); null when it isn't known.
internal sealed record SyncExtension(string Id,string Name,bool Enabled,IReadOnlyList<string>? Permissions);

internal sealed record SyncLocalData
{
    internal IReadOnlyList<SyncFavourite> Favourites {get;init;}=[];
    // Whether the order of `Favourites` is the user's own. If not, it is never sent as a move.
    internal bool FavouritesOrdered {get;init;}
    internal IReadOnlyList<SyncReadingItem> ReadingList {get;init;}=[];
    // By the spec's names (5.8): only the settings this app has. Others stay on the server untouched.
    internal IReadOnlyDictionary<string,SyncJson> Settings {get;init;}=new Dictionary<string,SyncJson>();
    // The values nobody has chosen yet: they never replace one a user chose on another device.
    internal IReadOnlyDictionary<string,SyncJson> DefaultSettings {get;init;}=new Dictionary<string,SyncJson>();
    internal string ProfileName {get;init;}="";
    // Null when this app has no profile colours: the space's is then kept.
    internal string? ProfileColour {get;init;}
    // Never compared for deletions: those come from SyncSession.HistoryDeleted and HistoryCleared.
    internal IReadOnlyList<SyncVisit> History {get;init;}=[];
    // This device's ordinary windows, without private ones and without shared tabs; null until known.
    internal IReadOnlyList<IReadOnlyList<SyncTab>>? Tabs {get;init;}
    // Null when the address book can't be read: address records are then left alone.
    internal IReadOnlyList<SyncAddress>? Addresses {get;init;}
    // Null before the list is loaded. Then every installed one, also while it is off or fails to start: one that is missing was removed.
    internal IReadOnlyList<SyncExtension>? Extensions {get;init;}
    // Pinned and grouped tabs, in strip order; null while no ordinary window is open.
    internal SharedTabsSnapshot? SharedTabs {get;init;}
    // Shared tabs that stay open as ordinary ones. Read: the user unpinned or ungrouped them here. Applied: on another device.
    internal IReadOnlySet<Guid> KeptTabs {get;init;}=new HashSet<Guid>();
    // Applied only: local tabs and groups that turned out to be ones the space has, with their new ids (first sync).
    internal IReadOnlyDictionary<Guid,Guid> RenamedTabs {get;init;}=new Dictionary<Guid,Guid>();
}

// Where a profile's synced data lives. Called off the UI thread, one call at a time.
internal interface ISyncLocalStore
{
    // Everything as it is now, as one consistent snapshot of values that don't change afterwards.
    Task<SyncLocalData> Read(CancellationToken cancellation);
    // Makes the changes that lead from `before` to `after`, saved together. What the user changed since `before` was read stays as it is
    // now: use SyncMerge.Combine(before, after, now) under the same lock that guards the data. A value the app refuses stays unchanged.
    Task Apply(SyncLocalData before,SyncLocalData after,CancellationToken cancellation);
    // Completes once everything Read has returned is on disk. Fails when it can't be saved.
    Task Persist(CancellationToken cancellation);
    // Whether the app would take this value for a setting if the user entered it (templates, home page). Called on any thread.
    bool AcceptsSetting(string name,SyncJson value);
}

internal static class SyncMerge
{
    // `now` with the changes from `before` to `after`, except where `now` no longer is what `before` was.
    internal static SyncLocalData Combine(SyncLocalData before,SyncLocalData after,SyncLocalData now)=>now with{
        Favourites=List(before.Favourites,after.Favourites,now.Favourites,f=>f.Id),
        ReadingList=List(before.ReadingList,after.ReadingList,now.ReadingList,r=>SyncCrypto.NormalisedUrl(r.Url)??r.Url),
        Settings=Map(before.Settings,after.Settings,now.Settings),
        ProfileName=now.ProfileName==before.ProfileName?after.ProfileName:now.ProfileName,
        ProfileColour=now.ProfileColour==before.ProfileColour?after.ProfileColour:now.ProfileColour,
        History=Visits(before.History,after.History,now.History),
        Addresses=before.Addresses==null||after.Addresses==null||now.Addresses==null?now.Addresses:List(before.Addresses,after.Addresses,now.Addresses,a=>a.Id),
        SharedTabs=Shared(before.SharedTabs,after.SharedTabs,now.SharedTabs),
    };

    internal static SharedTabsSnapshot? Shared(SharedTabsSnapshot? before,SharedTabsSnapshot? after,SharedTabsSnapshot? now)=>
        before==null||after==null||now==null?now:new(List(before.Groups,after.Groups,now.Groups,g=>g.Id),List(before.Tabs,after.Tabs,now.Tabs,t=>t.Id));

    internal static IReadOnlyList<T> List<T,TId>(IReadOnlyList<T> before,IReadOnlyList<T> after,IReadOnlyList<T> now,Func<T,TId> id) where T:class where TId:notnull
    {
        if(ReferenceEquals(before,after))return now;
        if(ReferenceEquals(before,now)||before.SequenceEqual(now))return after;
        var was=new Dictionary<TId,T>();foreach(var item in before)was.TryAdd(id(item),item);
        var wanted=new Dictionary<TId,T>();foreach(var item in after)wanted.TryAdd(id(item),item);
        var result=new List<T>(now.Count);var present=new HashSet<TId>();
        foreach(var item in now){
            var key=id(item);present.Add(key);
            if(!was.TryGetValue(key,out var old)||!old.Equals(item))result.Add(item);
            else if(wanted.TryGetValue(key,out var changed))result.Add(changed);
        }
        foreach(var item in after)if(!was.ContainsKey(id(item))&&present.Add(id(item)))result.Add(item);
        return result;
    }

    private static IReadOnlyDictionary<string,SyncJson> Map(IReadOnlyDictionary<string,SyncJson> before,IReadOnlyDictionary<string,SyncJson> after,IReadOnlyDictionary<string,SyncJson> now)
    {
        if(ReferenceEquals(before,after))return now;
        var result=new Dictionary<string,SyncJson>(now,StringComparer.Ordinal);
        foreach(var (name,value) in after)if(now.TryGetValue(name,out var current)&&before.TryGetValue(name,out var old)&&old.Equals(current))result[name]=value;
        return result;
    }

    // Visits never change, so only what was added and removed matters. Oldest first.
    private static IReadOnlyList<SyncVisit> Visits(IReadOnlyList<SyncVisit> before,IReadOnlyList<SyncVisit> after,IReadOnlyList<SyncVisit> now)
    {
        if(ReferenceEquals(before,after))return now;
        if(ReferenceEquals(before,now))return after;
        var was=before.Select(v=>v.Id).ToHashSet();var stays=after.Select(v=>v.Id).ToHashSet();var present=now.Select(v=>v.Id).ToHashSet();
        return Merge(now.Where(v=>!was.Contains(v.Id)||stays.Contains(v.Id)).ToList(),after.Where(v=>!was.Contains(v.Id)&&!present.Contains(v.Id)));
    }

    // Puts visits, in any order, into a list that is oldest first.
    internal static IReadOnlyList<SyncVisit> Merge(IReadOnlyList<SyncVisit> visits,IEnumerable<SyncVisit> added)
    {
        var sorted=added.OrderBy(v=>v.Visited).ToList();
        if(sorted.Count==0)return visits;
        var result=new List<SyncVisit>(visits.Count+sorted.Count);int i=0,j=0;
        while(i<visits.Count||j<sorted.Count)
            result.Add(j>=sorted.Count||i<visits.Count&&visits[i].Visited<=sorted[j].Visited?visits[i++]:sorted[j++]);
        return result;
    }
}

// Another device's open tabs, checked for showing (spec 5.7).
internal sealed record SyncRemoteDevice(string Id,string Name,string Platform,DateTimeOffset? Updated,IReadOnlyList<IReadOnlyList<SyncTab>> Windows);

// An add-on another device has and this one doesn't (spec 5.10). `Permissions` null: offer it with the usual review, never install it by itself.
// It joins SyncLocalData.Extensions only once it has loaded, or a failed install would look like the user removing it.
internal sealed record SyncExtensionOffer(string Id,string Name,IReadOnlyList<string>? Permissions)
{
    // Condition 6: everything the package asks for was, character for character, approved on another device.
    internal bool Covers(IEnumerable<string> asked)=>Permissions is {} approved&&asked.All(approved.ToHashSet(StringComparer.Ordinal).Contains);

    // Everything a manifest, as published, asks for: what `permissions` lists, and what Covers is given. Something in it that isn't text is
    // listed as its JSON, so that it is never passed over.
    internal static IReadOnlyList<string> Required(SyncJson manifest)
    {
        static string Entry(SyncJson value)=>value.Text??value.ToString();
        var all=new SortedSet<string>(Comparer<string>.Create(SyncJson.CompareUtf8));
        foreach(string name in (string[])["permissions","host_permissions"])all.UnionWith((manifest[name]?.Items??[]).Select(Entry));
        foreach(var script in manifest["content_scripts"]?.Items??[])all.UnionWith((script["matches"]?.Items??[]).Select(Entry));
        if(manifest["omnibox"]?["keyword"]?.Text is {} keyword)all.Add("omnibox:"+keyword);
        foreach(string name in (string[])["devtools_page","chrome_settings_overrides","chrome_url_overrides"])if(manifest[name]!=null)all.Add(name);
        foreach(string name in (string[])["browser_specific_settings","applications"])
            all.UnionWith((manifest[name]?["gecko"]?["data_collection_permissions"]?["required"]?.Items??[]).Select(Entry).Where(d=>d!="none").Select(d=>"data:"+d));
        return [..all];
    }
}

// History that commands from before this device's first sync would remove, for the user to decide (spec 5.6).
internal sealed class SyncLateRemoval(IReadOnlySet<string> stamps,IReadOnlySet<Guid> ids) : Exception("Saker Sync is waiting for an answer about older history.")
{
    internal IReadOnlySet<string> Stamps {get;}=stamps;
    internal IReadOnlySet<Guid> Ids {get;}=ids;
    internal int Visits=>Ids.Count;
}
