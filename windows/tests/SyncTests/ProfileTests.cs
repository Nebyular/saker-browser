using System.Text;

namespace SakerBrowser
{
    // The app's log is a file of the user's; these checks have none.
    internal static class Log{internal static void Write(string message)=>SyncLog.Write(message);}
}

namespace SakerBrowser.SyncTests
{
    // What the window adds, in memory.
    internal sealed class TestWindow : ISyncWindow
    {
        private readonly Lock gate=new();
        internal SyncLocalData Own=new(){ProfileName="Personal",Extensions=[],SharedTabs=new([],[]),Tabs=[],Settings=new Dictionary<string,SyncJson>{["privacy.httpsOnly"]=SyncJson.False},DefaultSettings=new Dictionary<string,SyncJson>{["privacy.httpsOnly"]=SyncJson.False}};
        public Task<SyncLocalData> Add(SyncLocalData data,CancellationToken cancellation){lock(gate)return Task.FromResult(data with{ProfileName=Own.ProfileName,Extensions=Own.Extensions,SharedTabs=Own.SharedTabs,Tabs=Own.Tabs,
            Settings=new Dictionary<string,SyncJson>([..data.Settings,..Own.Settings]),DefaultSettings=new Dictionary<string,SyncJson>([..data.DefaultSettings,..Own.DefaultSettings])});}
        public Task Apply(SyncLocalData before,SyncLocalData after,CancellationToken cancellation){lock(gate)Own=SyncMerge.Combine(before,after,Own with{Settings=new Dictionary<string,SyncJson>(before.Settings){["privacy.httpsOnly"]=Own.Settings["privacy.httpsOnly"]}})with{Extensions=Own.Extensions,Tabs=Own.Tabs} is {} next?next with{Settings=new Dictionary<string,SyncJson>{["privacy.httpsOnly"]=next.Settings["privacy.httpsOnly"]}}:Own;return Task.CompletedTask;}
    }

    // A real Windows profile in a folder of its own, synced as the app does it.
    internal sealed class ProfileDevice : IAsyncDisposable
    {
        internal required ProfileStore Store {get;init;}internal required SyncSession Session {get;init;}internal required SyncLive Live {get;init;}internal required SyncProfile Profile {get;init;}
        internal TestWindow Window {get;init;}=new();
        internal static async Task<ProfileDevice> Open(Func<string?,bool,SyncTransport>? connect=null)
        {
            string folder=Directory.CreateTempSubdirectory("saker-sync-profile").FullName;var store=await ProfileStore.OpenAsync(folder);var window=new TestWindow();SyncLive? live=null;
            var profile=new SyncProfile(store,window,tabs=>{if(tabs)live?.TabsChanged();else live?.LocalChanged();});var session=new SyncSession(Path.Combine(folder,"sync.json"),new MemorySyncSecretStore(),profile,connect);live=new(session);
            store.HistoryErased+=id=>{if(id is {} one)session.HistoryDeleted([one]);else session.HistoryCleared(DateTimeOffset.UnixEpoch,DateTimeOffset.UtcNow);};
            return new(){Store=store,Session=session,Live=live,Profile=profile,Window=window};
        }
        internal async Task Join(SyncServerAddress server){await Session.SignIn(server,"alex",Device.Passphrase,"PC","PC",false,default);await Session.LinkSpace((await Session.Spaces(default))[0].Id,default);await Session.CommitFirstSync(await Session.PrepareFirstSync(default),default);}
        internal Task<SyncReport> Sync()=>Session.Sync(true,default);
        public async ValueTask DisposeAsync(){await Live.Stop();Profile.Dispose();Session.Dispose();await Store.DisposeAsync();Directory.Delete(Store.DirectoryPath,true);}
    }

    internal static class ProfileTests
    {
        private static HistoryRecord Old(this ProfileStore store,string url,string title){var visit=store.AddVisit(url,title)!;return visit;}

        [Test] internal static async Task AProfileSyncsBothWays()
        {
            var server=new FakeServer();await using var pc=await ProfileDevice.Open(server.Connect);var store=pc.Store;
            store.UpsertBookmark("Here","https://here.example","Work");store.CreateFolder("Empty");var reading=store.UpsertReadingList("Read me","https://read.example/#part");store.SetReadingListRead(reading.Id,true);
            using var mac=await Device.First(server,s=>{
                s.Favourite("One","https://one.example");s.Favourite("Deep","https://deep.example/a b","Home/Plans");s.Visit("https://v.example",DateTimeOffset.UtcNow.AddHours(-1),"V");s.Set("search.provider",SyncJson.Of("Bing"));s.Set(SyncSettings.Retention,SyncJson.Of(30L));s.Set("privacy.httpsOnly",SyncJson.True);
                s.Edit(d=>d with{ReadingList=[new("R","https://r.example/",false,DateTimeOffset.UtcNow.AddDays(-2))],ProfileName="Work"});
            });
            await pc.Join(server.Address);await mac.Sync();
            Check.Same(store.Bookmarks.Select(b=>b.Folder+"|"+b.Title+"|"+b.Url).Order(StringComparer.Ordinal),["Home/Plans|Deep|https://deep.example/a%20b","Work|Here|https://here.example/","|One|https://one.example/"],"favourites here");
            Check.Same(store.Folders,["Empty","Home/Plans","Work"],"folders");Check.Equal(store.Settings with{DownloadDirectory=""},new BrowserSettings{SearchProvider="Bing",HistoryRetentionDays=30,DownloadDirectory=""},"settings");
            Check.Equal((store.ReadingList.Count,store.ReadingList.Single(r=>r.Title=="R").IsRead,store.History.Single().Title,pc.Window.Own.ProfileName,pc.Window.Own.Settings["privacy.httpsOnly"].Flag),(2,(bool?)false,"V","Work",(bool?)true),"the rest here");
            Check.Equal((mac.Store.Data.Favourites.Count,mac.Store.Data.ReadingList.Single(r=>r.Title=="Read me").Read),(3,true),"and there");
            Check.Equal((await pc.Sync()).Sent+(await mac.Sync()).Sent+(await pc.Sync()).Sent,0,"the forms this profile keeps aren't sent as changes");
            // Changes and deletions, each way.
            var one=store.Bookmarks.Single(b=>b.Title=="One");store.UpsertBookmark("Uno",one.Url,one.Folder,one.Id);store.RemoveBookmark(store.Bookmarks.Single(b=>b.Title=="Here").Id);store.RemoveReadingList(store.ReadingList.Single(r=>r.Title=="R").Id);
            store.UpdateSettings(store.Settings with{SearchProvider="None"},store.Settings,store.SearchEngines);await pc.Sync();await mac.Sync();
            Check.Same(mac.Store.Data.Favourites.Select(f=>f.Title).Order(),["Deep","Uno"],"changed there");Check.Equal((mac.Store.Data.ReadingList.Single().Title,mac.Store.Setting("search.provider")),("Read me","null"),"others there");
            mac.Store.Edit(d=>d with{Favourites=[..d.Favourites.Select(f=>f with{Folder="Top"})],ReadingList=[]});await mac.Sync();await pc.Sync();
            Check.That(store.Bookmarks.All(b=>b.Folder=="Top")&&store.ReadingList.Count==0,"changed here");Check.That(store.Bookmarks.Single(b=>b.Title=="Uno").AddedUtc!=null,"keeps its own dates");
            // Everything survives reopening the file.
            await store.FlushAsync();
            Check.That(File.ReadAllText(Path.Combine(store.DirectoryPath,"profile.json")).Contains("Uno"),"saved");
        }

        [Test] internal static void SharedTabsComeBackWhenOthersDont()
        {
            Guid pin=Guid.NewGuid(),grouped=Guid.NewGuid(),group=Guid.NewGuid();
            var saved=new SavedSessionRecord([new("https://pin.example/",Pinned:true,Shared:new(pin)),new("https://own.example/"),new("https://group.example/",Shared:new(grouped,group))],1,DateTimeOffset.UtcNow,[new(group,"G","#0000ff",false)]);
            var kept=SyncProfile.SharedOnly(saved,500);
            Check.Same(kept.Tabs.Select(t=>t.Url),["https://pin.example/","https://group.example/","about:blank"],"tabs");Check.Equal((kept.SelectedIndex,kept.Tabs[1].Shared!.Group,kept.Groups!.Count),(2,(Guid?)group,1),"in front, and the group");
            Check.Equal(SyncProfile.SharedOnly(saved,2).Tabs.Count,2,"never over the limit");Check.Equal(SyncProfile.SharedOnly(saved with{Tabs=[new("https://own.example/")]},500).Tabs.Count,0,"none");
        }

        [Test] internal static async Task HistoryIsSentOnceItsTitleIsKnownAndDeletedEverywhere()
        {
            var server=new FakeServer();using var mac=await Device.First(server);await using var pc=await ProfileDevice.Open(server.Connect);await pc.Join(server.Address);
            var visit=pc.Store.Old("https://a.example/","");await pc.Sync();await mac.Sync();Check.Equal(mac.Store.Data.History.Count,0,"not yet");
            pc.Store.UpdateVisitTitle(visit.Id,"A page");await Task.Delay(SyncProfile.TitleWait+TimeSpan.FromMilliseconds(100));await pc.Sync();await mac.Sync();Check.Equal(mac.Store.Data.History.Single().Title,"A page","with its title");
            pc.Store.DeleteVisit(visit.Id);await pc.Sync();await mac.Sync();Check.Equal(mac.Store.Data.History.Count,0,"deleted there");
            mac.Store.Visit("https://b.example/",DateTimeOffset.UtcNow.AddMinutes(-5));await mac.Sync();await pc.Sync();Check.Equal(pc.Store.History.Count,1,"arrives");
            pc.Store.ClearHistory();await pc.Sync();await mac.Sync();Check.Equal(mac.Store.Data.History.Count,0,"cleared there");
            var there=mac.Store.Visit("https://c.example/",DateTimeOffset.UtcNow);await Task.Delay(1100);await mac.Sync();await pc.Sync();Check.Equal(pc.Store.History.Count,1,"goes on");
            mac.Store.Edit(d=>d with{History=[]});mac.Session.HistoryDeleted([there]);await mac.Sync();await pc.Sync();Check.Equal(pc.Store.History.Count,0,"deleted here");
            await pc.Store.FlushAsync();foreach(var file in Directory.GetFiles(pc.Store.DirectoryPath,"profile.json*"))Check.That(!File.ReadAllText(file).Contains("c.example"),"not left in "+Path.GetFileName(file));
        }

        [Test] internal static async Task ARestoredProfileIsMarkedBeforeItIsSaved()
        {
            string folder=Directory.CreateTempSubdirectory("saker-sync-profile").FullName;string file=Path.Combine(folder,"profile.json"),mark=Path.Combine(folder,"sync.restored");
            async Task Open(bool notice){await using var store=await ProfileStore.OpenAsync(folder);Check.Equal(store.RecoveryNotice!=null,notice,"notice");Check.Equal(File.Exists(mark),notice&&File.Exists(Path.Combine(folder,"sync.json")),"marked");store.UpsertBookmark("One","https://one.example/");await store.FlushAsync();}
            await Open(false);File.WriteAllText(file,"{");await Open(true);
            File.WriteAllText(Path.Combine(folder,"sync.json"),"{}");await Open(false);File.WriteAllText(file,"{");await Open(true);
            // It stays until the session has dealt with it, whatever is opened meanwhile.
            await using(var again=await ProfileStore.OpenAsync(folder))Check.That(again.RecoveryNotice==null&&File.Exists(mark),"still marked");
            Directory.Delete(folder,true);
        }

        [Test] internal static async Task SettingsKeepWhatChangedWhileTheyWereOpen()
        {
            await using var pc=await ProfileDevice.Open();var shown=pc.Store.Settings;
            pc.Store.UpdateSettings(shown with{SearchProvider="Bing",HistoryRetentionDays=30},shown,pc.Store.SearchEngines);var now=pc.Store.Settings;
            pc.Store.UpdateSettings(now.Edited(shown,shown with{RestoreSession=false,HistoryRetentionDays=7}),now,pc.Store.SearchEngines);
            Check.Equal((pc.Store.Settings.SearchProvider,pc.Store.Settings.HistoryRetentionDays,pc.Store.Settings.RestoreSession),("Bing",7,false),"profile settings");
            var page=new InterfacePreferences();var synced=page with{HttpsOnly=true,AutoplaySound=true};
            Check.Equal(synced.Edited(page,page with{AutoplaySound=true,SleepTabsAfterMinutes=5}),synced with{SleepTabsAfterMinutes=5},"interface settings");
        }

        [Test] internal static async Task WhatThisProfileCantKeepIsNotADeletion()
        {
            var server=new FakeServer();using var mac=await Device.First(server);await using var pc=await ProfileDevice.Open(server.Connect);await pc.Join(server.Address);
            var id=mac.Store.Favourite("Fine","https://fine.example/");await mac.Sync();await pc.Sync();
            mac.Store.Edit(d=>d with{Favourites=[d.Favourites[0] with{Folder=new string('f',600)}]});mac.Store.Set("search.customEngines",SyncJson.Of([SyncJson.Of(("name",SyncJson.Of("E")),("template",SyncJson.Of("https://e.example/?q=%s")))]));mac.Store.Set("search.provider",SyncJson.Of("custom:https://e.example/?q=%s"));
            await mac.Sync();await pc.Sync();await pc.Sync();await mac.Sync();
            Check.Equal((pc.Store.Bookmarks.Single().Id,pc.Store.Settings.SearchProvider),(id,"DuckDuckGo"),"stays as it was here");
            Check.Equal((mac.Store.Data.Favourites.Single().Folder.Length,mac.Store.Setting("search.provider")),(600,"\"custom:https://e.example/?q=%s\""),"and there");
        }

        [Test] internal static async Task UserChangesDuringASyncStay()
        {
            await using var pc=await ProfileDevice.Open();var before=await pc.Profile.Read(default);
            var added=new SyncFavourite(Guid.NewGuid(),"Other","https://other.example/","");pc.Store.UpsertBookmark("Mine","https://mine.example/");int changes=0;pc.Store.Changed+=()=>changes++;
            await pc.Profile.Apply(before,before with{Favourites=[added]},default);
            Check.Same(pc.Store.Bookmarks.Select(b=>b.Title).Order(),["Mine","Other"],"both");Check.Equal(changes,0,"not reported as the user's");
            pc.Store.SaveSession([new("https://tab.example/")],0);Check.Equal(changes,1,"tabs are saved");long content=pc.Store.ContentRevision;pc.Store.SaveSession([new("https://tab2.example/")],0);Check.Equal(pc.Store.ContentRevision,content,"and aren't content");
        }

        private static byte[] U(string text)=>Encoding.UTF8.GetBytes(text);
        [Test] internal static async Task AddressesSyncAndKeepWhatOnlyThisPcKnows()
        {
            if(!OperatingSystem.IsWindows())return;
            var server=new FakeServer();var full=new SyncAddress(Guid.NewGuid(),"Mary Ann","van Dyke; Jr","A, B & Co","m@example.com","+31 6 1234","1 High Street","Flat 2","Utrecht","UT","3511 AA","NL");
            using var mac=await Device.First(server,s=>s.Edit(d=>d with{Addresses=[full]}));await using var pc=await ProfileDevice.Open(server.Connect);await pc.Join(server.Address);
            Check.Equal((await pc.Profile.Read(default)).Addresses!.Single(),full,"the same after saving");Check.Equal((await pc.Sync()).Sent,0,"nothing to send");
            Check.Equal(pc.Store.SecureDataSnapshot.Addresses.Single().Label,"Mary Ann van Dyke; Jr","label");await pc.Store.FlushAsync();
            foreach(var file in Directory.GetFiles(pc.Store.DirectoryPath))if(Path.GetFileName(file)!="profile.lock")Check.That(!File.ReadAllText(file).Contains("High Street"),"encrypted in "+Path.GetFileName(file));
            // A contact with more than Sync carries, as the editor or an import makes it.
            AddressPropertyInput P(string name,string value,AddressValueKind kind=AddressValueKind.Text)=>new("",name,[],U(value),kind);
            using(var record=new AddressRecordInput("This-browser",[P("FN","Jo Bloggs"),P("ADR",";Unit 5;2 Low Road;Leeds;;LS1;UK",AddressValueKind.StructuredText),P("EMAIL","jo@example.com"),P("EMAIL","second@example.com"),P("NOTE","private")]))
            using(var input=new VaultAddressInput("Jo",record)){var start=pc.Store.SecureDataSnapshot;await pc.Store.CommitSecureDataAsync(start,await start.PrepareAddressUpsertAsync(input));}
            await pc.Sync();await mac.Sync();var jo=mac.Store.Data.Addresses!.Single(a=>a.Id!=full.Id);
            Check.Equal(jo with{Id=default},new SyncAddress(default,"Jo","Bloggs","","jo@example.com","","2 Low Road","Unit 5","Leeds","","LS1","UK"),"there");
            mac.Store.Edit(d=>d with{Addresses=[jo with{City="York",Email="new@example.com",FamilyName="Smith",Phone="123"}]});await mac.Sync();await pc.Sync();
            var entry=pc.Store.SecureDataSnapshot.Addresses.Single();Check.Equal((entry.Id,entry.Label),(jo.Id,"Jo"),"edited, and the other deleted");
            using(var lease=await pc.Store.SecureDataSnapshot.ReadAddressAsync(entry.Id))Check.Same(lease.Properties.Select(p=>p.Name+":"+Encoding.UTF8.GetString(p.RawValue)),["FN:Jo Smith","ADR:;Unit 5;2 Low Road;York;;LS1;UK","EMAIL:new@example.com","EMAIL:second@example.com","NOTE:private","N:Smith;Jo;;;","TEL:123"],"only those fields");
            Check.Equal((await pc.Sync()).Sent,0,"settled");
        }

        [Test] internal static async Task ProfilesSyncLiveThroughARealServer()
        {
            if(RealServer.Binary==null){Console.WriteLine("      needs --server");return;}
            await using var server=await RealServer.Start();await using var a=await ProfileDevice.Open();await using var b=await ProfileDevice.Open();
            await a.Session.CreateAccount(server.Address,"alex",await server.Invite(),Device.Passphrase,"PC 1","PC",default);await a.Session.CommitFirstSync(await a.Session.PrepareFirstSync(default),default);await b.Join(server.Address);
            a.Live.Start();b.Live.Start();await Task.Delay(1500);var watch=System.Diagnostics.Stopwatch.StartNew();var times=new List<string>();
            async Task Arrives(Func<bool> there,string what){watch.Restart();while(!there()){if(watch.Elapsed.TotalSeconds>15)throw new InvalidOperationException("waited too long: "+what);await Task.Delay(10);}times.Add($"{what} {watch.Elapsed.TotalSeconds:0.0} s");await Task.Delay(1500);}
            a.Store.UpsertBookmark("One","https://one.example/");await Arrives(()=>b.Store.Bookmarks.Count==1,"favourite");
            b.Store.UpsertReadingList("R","https://r.example/");await Arrives(()=>a.Store.ReadingList.Count==1,"Reading List");
            var visit=a.Store.AddVisit("https://v.example/","V")!;await Arrives(()=>b.Store.History.Count==1,"visit");b.Store.DeleteVisit(visit.Id);await Arrives(()=>a.Store.History.Count==0,"its deletion");
            b.Store.UpdateSettings(b.Store.Settings with{SearchProvider="Brave"},b.Store.Settings,b.Store.SearchEngines);await Arrives(()=>a.Store.Settings.SearchProvider=="Brave","setting");
            Console.WriteLine("      "+string.Join(", ",times));Check.That(a.Live.Problem==null&&b.Live.Problem==null,"no problems");
        }
    }
}
