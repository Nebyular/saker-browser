using System.Security.Cryptography;

namespace SakerBrowser;

// The parts of a profile that belong to its window or to files outside ProfileStore: open tabs, add-ons, the profile's name and the interface
// settings. The window does these on its own thread.
internal interface ISyncWindow
{
    // `data` with what the window has.
    Task<SyncLocalData> Add(SyncLocalData data,CancellationToken cancellation);
    Task Apply(SyncLocalData before,SyncLocalData after,CancellationToken cancellation);
}

// Reads a Windows profile for Saker Sync and makes the changes that came from other devices.
internal sealed class SyncProfile : ISyncLocalStore, IDisposable
{
    // The title of a page that was just opened can still change, and a visit is sent only once.
    internal static readonly TimeSpan TitleWait=TimeSpan.FromSeconds(3);
    private readonly ProfileStore store;private readonly ISyncWindow window;private readonly Timer settled;
    // Read and Apply are called one at a time.
    private ProfileContent? content;private SyncLocalData? converted;private DateTimeOffset settledUntil;private long seen;
    private WindowsDataVault? vault;private Dictionary<Guid,(DateTimeOffset Modified,SyncAddress Address)> addresses=[];

    // `changed`: the user changed something here that syncs; true when it was only the open tabs. Called on any thread.
    internal SyncProfile(ProfileStore store,ISyncWindow window,Action<bool> changed)
    {
        this.store=store;this.window=window;settled=new(_=>changed(false));seen=store.ContentRevision;
        Changed=()=>{long revision=store.ContentRevision;changed(Interlocked.Exchange(ref seen,revision)==revision);};
        store.Changed+=Changed;
    }
    private readonly Action Changed;
    public void Dispose(){store.Changed-=Changed;settled.Dispose();}

    // The pinned and grouped tabs of a saved session, and a new page in front of them.
    internal static SavedSessionRecord SharedOnly(SavedSessionRecord saved,int limit)
    {
        var tabs=saved.Tabs.Where(tab=>tab.Shared!=null).ToList();if(tabs.Count!=0&&tabs.Count<limit)tabs.Add(new("about:blank"));
        return saved with{Tabs=tabs,SelectedIndex=Math.Max(0,tabs.Count-1)};
    }

    public async Task<SyncLocalData> Read(CancellationToken cancellation)
    {
        var data=Content(DateTimeOffset.UtcNow)with{Addresses=await Addresses(store.SecureDataSnapshot,cancellation).ConfigureAwait(false)};
        return await window.Add(data,cancellation).ConfigureAwait(false);
    }

    public async Task Apply(SyncLocalData before,SyncLocalData after,CancellationToken cancellation)
    {
        store.CommitSynced(now=>Changes(before,after,now));
        await ApplyAddresses(before.Addresses,after.Addresses,cancellation).ConfigureAwait(false);
        await window.Apply(before,after,cancellation).ConfigureAwait(false);
        await store.FlushAsync().ConfigureAwait(false);
    }

    public Task Persist(CancellationToken cancellation)=>store.FlushAsync().WaitAsync(cancellation);

    // MARK: Favourites, Reading List, history and the profile's own settings

    private SyncLocalData Content(DateTimeOffset now)
    {
        if(store.ContentSince(content?.Revision??0) is {} fresh)content=fresh;
        else if(now<settledUntil)return converted!;
        settledUntil=DateTimeOffset.MaxValue;
        converted=Convert(content!,now,ref settledUntil);
        if(settledUntil!=DateTimeOffset.MaxValue)settled.Change((long)Math.Max(1,(settledUntil-now).TotalMilliseconds),Timeout.Infinite);
        return converted;
    }

    private static SyncLocalData Convert(ProfileContent content,DateTimeOffset now,ref DateTimeOffset settledUntil)
    {
        var visits=new List<SyncVisit>(content.History.Count);
        foreach(var visit in content.History){
            // A clock that was set back must not hold a visit for longer.
            var due=visit.VisitedUtc+TitleWait;bool ready=due<=now||visit.VisitedUtc>now;if(!ready&&due<settledUntil)settledUntil=due;
            visits.Add(new(visit.Id,visit.Url,visit.Title,visit.VisitedUtc,ready));
        }
        visits.Sort((a,b)=>a.Visited.CompareTo(b.Visited));
        return new(){
            Favourites=[..content.Bookmarks.Select(b=>new SyncFavourite(b.Id,b.Title,b.Url,b.Folder))],
            ReadingList=[..content.ReadingList.Select(Item)],History=visits,Settings=Settings(content),
            DefaultSettings=new Dictionary<string,SyncJson>{[SyncSettings.Provider]=SyncJson.Null,[SyncSettings.Retention]=SyncJson.Of(new BrowserSettings().HistoryRetentionDays)},
        };
    }
    private static SyncReadingItem Item(ReadingListRecord record)=>new(record.Title,record.Url,record.IsRead==true,record.AddedUtc??DateTimeOffset.UnixEpoch);
    private static Dictionary<string,SyncJson> Settings(ProfileContent content)=>new(){
        [SyncSettings.Provider]=content.Settings.SearchProvider switch{
            "None"=>SyncJson.Null,"Custom"=>SyncJson.Of(SyncSettings.CustomPrefix+content.SearchEngines.Records.First(e=>e.Id==content.Settings.CustomSearchEngineId).Definition.Template),
            var provider=>SyncJson.Of(provider)},
        [SyncSettings.Retention]=SyncJson.Of(content.Settings.HistoryRetentionDays),
    };

    private static ProfileContent Changes(SyncLocalData before,SyncLocalData after,ProfileContent now)
    {
        var ignored=DateTimeOffset.MaxValue;var current=Convert(now,DateTimeOffset.UtcNow,ref ignored);var next=SyncMerge.Combine(before,after,current);
        if(!ReferenceEquals(next.Favourites,current.Favourites)){
            var old=now.Bookmarks.ToDictionary(b=>b.Id);
            now=now with{Bookmarks=[..next.Favourites.Select(f=>{
                var folder=f.Folder.Trim();
                if(!old.TryGetValue(f.Id,out var was))return new BookmarkRecord(f.Id,Short(f.Title),Address(f.Url),folder,DateTimeOffset.UtcNow,DateTimeOffset.UtcNow);
                return was.Title==f.Title&&was.Url==f.Url&&was.Folder==f.Folder?was:was with{Title=Short(f.Title),Url=Address(f.Url),Folder=folder,ModifiedUtc=DateTimeOffset.UtcNow};
            })]};
        }
        if(!ReferenceEquals(next.ReadingList,current.ReadingList)){
            var old=new Dictionary<string,ReadingListRecord>(StringComparer.Ordinal);foreach(var r in now.ReadingList)old.TryAdd(Key(r.Url),r);
            now=now with{ReadingList=[..next.ReadingList.Select(r=>{
                var added=r.Added>DateTimeOffset.UtcNow?DateTimeOffset.UtcNow:r.Added;
                if(!old.Remove(Key(r.Url),out var was))return new ReadingListRecord(Guid.NewGuid(),Short(r.Title),Address(r.Url),r.Read,added,DateTimeOffset.UtcNow,null,"Saker Sync");
                if(Item(was)==r)return was;
                return was with{Title=Short(r.Title),IsRead=r.Read,AddedUtc=added,ModifiedUtc=DateTimeOffset.UtcNow,LastReadUtc=r.Read&&was.IsRead!=true?DateTimeOffset.UtcNow:was.LastReadUtc};
            })]};
        }
        if(!ReferenceEquals(next.History,current.History)){
            var old=now.History.ToDictionary(v=>v.Id);
            now=now with{History=[..next.History.Select(v=>old.GetValueOrDefault(v.Id)??new HistoryRecord(v.Id,Address(v.Url),Short(v.Title),v.Visited))]};
        }
        var settings=now.Settings;
        if(next.Settings[SyncSettings.Retention].Int is >=0 and <=3650 and {} days)settings=settings with{HistoryRetentionDays=(int)days};
        if(!next.Settings[SyncSettings.Provider].Equals(current.Settings[SyncSettings.Provider])&&Provider(next.Settings[SyncSettings.Provider],now.SearchEngines) is {} choice)settings=settings with{SearchProvider=choice.Name,CustomSearchEngineId=choice.Engine};
        return settings==now.Settings?now:now with{Settings=settings};
    }
    private static string Key(string url)=>SyncCrypto.NormalisedUrl(url)??url;
    private static string Short(string title)=>title.Length>4096?title[..4096]:title;
    // The form ProfileStore keeps.
    private static string Address(string url)=>Uri.TryCreate(url,UriKind.Absolute,out var uri)?uri.AbsoluteUri:url;

    private static (string Name,Guid? Engine)? Provider(SyncJson value,SearchEngineSnapshot engines)
    {
        if(value.Kind==SyncJson.Type.Null)return ("None",null);
        if(value.Text is not {} text)return null;
        if(!text.StartsWith(SyncSettings.CustomPrefix,StringComparison.Ordinal))return text is "DuckDuckGo" or "Google" or "Bing" or "Brave"?(text,null):null;
        return engines.Records.FirstOrDefault(e=>e.Definition.Template==text[SyncSettings.CustomPrefix.Length..]) is {} engine?("Custom",engine.Id):null;
    }
    public bool AcceptsSetting(string name,SyncJson value)=>name!=SyncSettings.Provider||Provider(value,store.SearchEngines)!=null;

    // MARK: Saved addresses

    // Each one is decrypted once, and again when it changes. Null when they can't be read: then they aren't synced.
    private async Task<IReadOnlyList<SyncAddress>?> Addresses(WindowsDataVault now,CancellationToken cancellation)
    {
        if(!ReferenceEquals(now,vault)){
            var next=new Dictionary<Guid,(DateTimeOffset,SyncAddress)>();
            try{
                foreach(var entry in now.Addresses){
                    if(addresses.TryGetValue(entry.Id,out var known)&&known.Modified==entry.ModifiedUtc){next[entry.Id]=known;continue;}
                    using var lease=await now.ReadAddressAsync(entry.Id,cancellation).ConfigureAwait(false);
                    next[entry.Id]=(entry.ModifiedUtc,SyncAddressRecord.Read(entry.Id,lease));
                }
            }catch(Exception error) when(error is VaultDataException or InvalidDataException or CryptographicException or ArgumentException){SyncLog.Write("Saved addresses can't be read: "+error.GetType().Name);return null;}
            addresses=next;vault=now;
        }
        return [..now.Addresses.Select(a=>addresses[a.Id].Address)];
    }

    private async Task ApplyAddresses(IReadOnlyList<SyncAddress>? before,IReadOnlyList<SyncAddress>? after,CancellationToken cancellation)
    {
        if(before==null||after==null||ReferenceEquals(before,after))return;
        for(int attempt=0;;attempt++){
            var start=store.SecureDataSnapshot;if(await Addresses(start,cancellation).ConfigureAwait(false) is not {} now)return;
            var wanted=SyncMerge.List(before,after,now,a=>a.Id).ToDictionary(a=>a.Id);var next=start;
            foreach(var gone in now.Where(a=>!wanted.ContainsKey(a.Id)))next=await next.PrepareRemoveAsync(VaultRecordKind.Address,gone.Id,cancellation).ConfigureAwait(false);
            var here=now.ToDictionary(a=>a.Id);
            foreach(var address in wanted.Values){
                bool changes=here.TryGetValue(address.Id,out var old);if(changes&&old==address)continue;
                try{
                    if(changes){
                        using var lease=await next.ReadAddressAsync(address.Id,cancellation).ConfigureAwait(false);using var record=SyncAddressRecord.Edit(lease,old!,address);
                        using var input=new VaultAddressInput(start.Addresses.First(a=>a.Id==address.Id).Label,record);next=await next.PrepareAddressUpsertAsync(input,address.Id,cancellation).ConfigureAwait(false);
                    }else{
                        using var record=SyncAddressRecord.Create(address);using var input=new VaultAddressInput(SyncAddressRecord.Label(address),record);
                        next=await next.PrepareAddressUpsertAsync(input,null,cancellation,address.Id).ConfigureAwait(false);
                    }
                // The same contact is here already, or there is no room for it. This one stays as it is.
                }catch(Exception error) when(error is VaultDuplicateKeyException or VaultDataException or ArgumentException){SyncLog.Write("An address from another device wasn't saved: "+error.GetType().Name);}
            }
            if(ReferenceEquals(next,start))return;
            try{await store.CommitSecureDataAsync(start,next,cancellation).ConfigureAwait(false);return;}
            // The user saved something in the meantime.
            catch(InvalidOperationException) when(attempt<5&&!ReferenceEquals(start,store.SecureDataSnapshot)){}
        }
    }
}
