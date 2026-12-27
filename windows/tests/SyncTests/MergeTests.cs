namespace SakerBrowser.SyncTests;

// Merging between devices through a server in memory.
internal static class MergeTests
{
    private static async Task<(FakeServer Server,Device A,Device B)> Two(Action<TestStore>? a=null,Action<TestStore>? b=null)
    {
        var server=new FakeServer();var first=await Device.First(server,a);return (server,first,await Device.Joined(server,"Second",b));
    }
    private static async Task Round(params Device[] devices){foreach(var d in devices)await d.Sync();}

    [Test] internal static async Task FavouritesTravelInOrder()
    {
        var (_,a,b)=await Two(s=>{s.Favourite("One","https://one.example/");s.Favourite("Two","https://two.example/");s.Favourite("Three","https://three.example/","News");});
        static string Sorted(Device d)=>string.Join(" ",d.Store.Data.Favourites.OrderBy(f=>f.Folder,StringComparer.Ordinal).Select(f=>f.Title));
        Check.Equal(Sorted(b),"One Two Three","first sync");
        // A move sends only what moved.
        b.Store.Edit(d=>d with{Favourites=d.Favourites.Reverse().ToArray()});
        Check.Equal((await b.Sync()).Sent,1,"one record for a move");await a.Sync();
        Check.Equal(Sorted(a),"Two One Three","moved");
        a.Store.Favourite("Between","https://between.example/","",1);await Round(a,b);
        Check.Equal(Sorted(b),"Two Between One Three","between");
        a.Store.Edit(d=>d with{Favourites=d.Favourites.Where(f=>f.Title!="Two").ToArray()});await Round(a,b);
        Check.That(!b.Store.Favourites.Contains("Two"),"deleted");
        Check.Equal((await a.Sync()).Sent+(await b.Sync()).Sent,0,"nothing more to send");
    }

    [Test] internal static async Task TheLaterChangeWinsWhicheverSyncsLast()
    {
        var (server,a,b)=await Two(s=>s.Favourite("Old","https://one.example/"));
        SyncLocalData Rename(SyncLocalData d,string title)=>d with{Favourites=[d.Favourites[0] with{Title=title}]};
        a.Store.Edit(d=>Rename(d,"Earlier"));await a.Session.Flush(default);server.Offset+=1000;
        b.Store.Edit(d=>Rename(d,"Later"));await b.Sync();await Round(a,b);
        Check.Equal(a.Store.Favourites+b.Store.Favourites,"LaterLater","later wins");
        // A deletion loses to a later edit that wasn't sent yet.
        a.Store.Edit(d=>d with{Favourites=[]});await a.Session.Flush(default);server.Offset+=1000;
        b.Store.Edit(d=>Rename(d,"Edited"));await b.Session.Flush(default);await Round(a,b,a);
        Check.Equal(a.Store.Favourites+b.Store.Favourites,"EditedEdited","edit after deletion");
        // And an edit loses to a later deletion.
        b.Store.Edit(d=>Rename(d,"Lost"));await b.Session.Flush(default);server.Offset+=1000;
        a.Store.Edit(d=>d with{Favourites=[]});await Round(a,b,a);
        Check.Equal(a.Store.Favourites+b.Store.Favourites,"","deletion after edit");
    }

    [Test] internal static async Task FirstSyncMergesWithoutDuplicates()
    {
        var server=new FakeServer();
        using var a=await Device.First(server,s=>{s.Favourite("WebKit","https://webkit.org/");s.Favourite("Mine","https://a.example/");s.Set("startup.newTabs",SyncJson.Of("blankPage"));s.Edit(d=>d with{ReadingList=[new("Read","https://Read.example",true,DateTimeOffset.UnixEpoch)]});});
        using var b=new Device(server,"Second");
        b.Store.Favourite("Webkit engine","https://webkit.org/");b.Store.Favourite("Other folder","https://webkit.org/","X");b.Store.Set("startup.newTabs",SyncJson.Of("homePage"));
        b.Store.Edit(d=>d with{ReadingList=[new("Again","https://read.example/#top",false,DateTimeOffset.UtcNow)]});
        await b.SignIn();await b.Session.LinkSpace((await b.Session.Spaces(default)).Single().Id,default);var plan=await b.Merge();
        Check.Equal(plan.Uploads.GetValueOrDefault("favourites"),1,"uploads");Check.Equal(plan.Downloads.GetValueOrDefault("favourites"),1,"downloads");
        Check.That(!plan.Uploads.ContainsKey("readingList")&&!plan.Downloads.ContainsKey("readingList"),"the page both have");
        await a.Sync();
        Check.Same(a.Store.Data.Favourites.OrderBy(f=>f.Id),b.Store.Data.Favourites.OrderBy(f=>f.Id),"same favourites");Check.Equal(a.Store.Data.Favourites.Count,3,"no duplicate");
        Check.Equal(b.Store.Setting("startup.newTabs"),"\"blankPage\"","the space's setting wins");
        Check.Same(b.Store.Data.ReadingList.Select(r=>(r.Title,r.Read)),[("Read",true)],"one Reading List item");
    }

    [Test] internal static async Task SettingsMergeOneByOneAndRefuseBadValues()
    {
        var (_,a,b)=await Two();
        var engine=SyncJson.Of([SyncJson.Of(("name",SyncJson.Of("Kagi")),("template",SyncJson.Of("https://kagi.com/search?q=%s")))]);
        a.Store.Set(SyncSettings.Engines,engine);a.Store.Set(SyncSettings.Provider,SyncJson.Of("custom:https://kagi.com/search?q=%s"));b.Store.Set("privacy.httpsOnly",SyncJson.True);
        await Round(a,b,a);
        Check.Equal(b.Store.Setting(SyncSettings.Provider),"\"custom:https://kagi.com/search?q=%s\"","custom engine");Check.Equal(a.Store.Setting("privacy.httpsOnly"),"true","the other setting");
        // One this device refuses stays as it is here and isn't sent back.
        a.Store.Set(SyncSettings.HomePage,SyncJson.Of("javascript:alert(1)"));a.Store.Set(SyncSettings.Retention,SyncJson.Of(99_999L));a.Store.Set(SyncSettings.Provider,SyncJson.Of("Evil"));
        await Round(a,b);Check.Equal((await b.Sync()).Sent,0,"nothing sent back");
        Check.Equal(b.Store.Setting(SyncSettings.HomePage)+b.Store.Setting(SyncSettings.Retention)+b.Store.Setting(SyncSettings.Provider),"\"\"365\"custom:https://kagi.com/search?q=%s\"","kept");
        b.Store.Set(SyncSettings.HomePage,SyncJson.Of("https://home.example/"));await Round(b,a);Check.Equal(a.Store.Setting(SyncSettings.HomePage),"\"https://home.example/\"","a change here goes out");
    }

    [Test] internal static async Task ANewDevicesDefaultsNeverReplaceAChoice()
    {
        var server=new FakeServer();using var a=await Device.First(server,s=>s.Set("startup.newTabs",SyncJson.Of("blankPage")));
        // The server hides the settings from the new device.
        server.Shows=r=>r.Collection!="settings";using var b=await Device.Joined(server);server.Shows=_=>true;
        await Round(a,b,a);
        Check.Equal(a.Store.Setting("startup.newTabs")+a.Store.Setting(SyncSettings.Retention),"\"blankPage\"365","choice kept");
    }

    [Test] internal static async Task ARefusedProfileNameIsNotSentBack()
    {
        var (_,a,b)=await Two();b.Store.Refuse=d=>d with{ProfileName="Personal"};
        a.Store.Edit(d=>d with{ProfileName="Work",ProfileColour="red"});await Round(a,b);Check.Equal((await b.Sync()).Sent,0,"not sent back");await a.Sync();
        Check.Equal(a.Store.Data.ProfileName+b.Store.Data.ProfileColour,"Workred","kept there");
        b.Store.Refuse=null;b.Store.Edit(d=>d with{ProfileName="Home"});await Round(b,a);Check.Equal(a.Store.Data.ProfileName,"Home","a change here goes out");
    }

    [Test] internal static async Task HistoryAddsDeletesAndClears()
    {
        var now=DateTimeOffset.UtcNow;var (_,a,b)=await Two(s=>{for(int i=0;i<5;i++)s.Visit($"https://{i}.example/",now.AddHours(-i));});
        Check.Equal(b.Store.Data.History.Count,5,"all visits");Check.That(b.Store.Data.History.Zip(b.Store.Data.History.Skip(1)).All(p=>p.First.Visited<=p.Second.Visited),"oldest first");
        var gone=a.Store.Data.History[4];a.Store.Edit(d=>d with{History=d.History.Where(v=>v.Id!=gone.Id).ToArray()});a.Session.HistoryDeleted([gone.Id]);
        // One that is still loading waits for its title.
        var loading=Guid.NewGuid();a.Store.Edit(d=>d with{History=[..d.History,new(loading,"https://new.example/","",now,false)]});
        await Round(a,b);Check.That(b.Store.Data.History.All(v=>v.Id!=gone.Id&&v.Id!=loading),"deleted, and unsettled held");
        a.Store.Edit(d=>d with{History=d.History.Select(v=>v with{Settled=true}).ToArray()});await Round(a,b);Check.That(b.Store.Data.History.Any(v=>v.Id==loading),"settled");
        // Clearing reaches a visit only the other device has.
        b.Store.Visit("https://local.example/",now.AddMinutes(-90));var from=now.AddHours(-2).AddMinutes(-10);
        a.Store.Edit(d=>d with{History=d.History.Where(v=>v.Visited<from).ToArray()});a.Session.HistoryCleared(from,now.AddSeconds(5));
        await Round(a,b,a);Check.Same(b.Store.Data.History.Select(v=>v.Id),a.Store.Data.History.Select(v=>v.Id),"cleared on both");Check.That(b.Store.Data.History.All(v=>v.Visited<from),"range");
    }

    [Test] internal static async Task RetentionPrunesOnlyWithTheSpacesOwnValue()
    {
        var old=DateTimeOffset.UtcNow.AddDays(-100);var server=new FakeServer();
        using var a=await Device.First(server,s=>s.Visit("https://old.example/",old));
        // The new device's own, shorter default isn't the space's.
        using var b=new Device(server,"Second");b.Store.Edit(d=>{var short_=new Dictionary<string,SyncJson>(d.Settings){[SyncSettings.Retention]=SyncJson.Of(30L)};return d with{Settings=short_,DefaultSettings=short_};});
        server.Shows=r=>r.Collection!="settings";await b.SignIn();await b.Session.LinkSpace((await b.Session.Spaces(default))[0].Id,default);await b.Merge();await Round(a,a);
        Check.Equal(a.Store.Data.History.Count,1,"a default deletes nothing");server.Shows=_=>true;
        b.Store.Set(SyncSettings.Retention,SyncJson.Of(60L));await Round(b,a,a);
        Check.Equal(a.Store.Data.History.Count,0,"a chosen limit applies");
        Check.That(server.Records.Values.Any(r=>r.Collection=="history"&&r.Deleted),"and prunes sync");
    }

    [Test] internal static async Task TheFirstSyncSaysWhatItRemoves()
    {
        var server=new FakeServer();var now=DateTimeOffset.UtcNow;
        using var a=await Device.First(server,s=>s.Set(SyncSettings.Retention,SyncJson.Of(30L)));a.Session.HistoryCleared(now.AddHours(-3),now);await a.Sync();
        using var b=new Device(server,"Second");b.Store.Visit("https://old.example/",now.AddDays(-40));b.Store.Visit("https://cleared.example/",now.AddHours(-1));b.Store.Visit("https://kept.example/",now.AddDays(-2));
        await b.SignIn();await b.Session.LinkSpace((await b.Session.Spaces(default))[0].Id,default);
        var plan=await b.Session.PrepareFirstSync(default);
        Check.Equal((plan.RemovedVisits,plan.PrunedVisits,plan.RetentionDays),(1,1,30L),"summary");Check.Equal(b.Store.Data.History.Count,3,"nothing changed yet");
        await b.Session.CommitFirstSync(plan,default);Check.Same(b.Store.Data.History.Select(v=>v.Url),["https://kept.example/"],"after");
    }

    [Test] internal static async Task LateHistoryRemovalsAreAsked()
    {
        foreach(bool clear in (bool[])[true,false])foreach(bool keep in (bool[])[true,false]){
            var server=new FakeServer();var now=DateTimeOffset.UtcNow;
            using var a=await Device.First(server);
            if(clear)a.Session.HistoryCleared(now.AddDays(-3),now);else a.Store.Set(SyncSettings.Retention,SyncJson.Of(1L));
            await a.Sync();server.Offset+=10_000;
            // The server holds the command back until the first sync is done.
            var held=server.Records.Where(r=>r.Value.Collection=="settings").ToArray();server.Shows=r=>r.Collection!="settings";
            using var b=await Device.Joined(server,"Second",s=>s.Visit("https://mine.example/",now.AddDays(-2)));server.Shows=_=>true;
            foreach(var (name,r) in held)server.Records[name]=r with{Cursor=++server.Cursor};
            SyncLateRemoval? late=null;try{await b.Sync();}catch(SyncLateRemoval asked){late=asked;}
            string what=$"clear {clear}, keep {keep}";
            Check.That(late is {Visits:1}&&b.Store.Data.History.Count==1,what+": asked");
            b.Restart();try{await b.Sync();Check.That(false,what+": still asks after a restart");}catch(SyncLateRemoval){}
            var old=b.Store.Data.History[0].Id;await b.Session.Answer(late!,keep,default);b.Restart();
            // Another device deletes the visit by its old id before it hears of the answer.
            a.Session.HistoryDeleted([old]);await a.Sync();await b.Sync();await b.Sync();
            Check.Equal(b.Store.Data.History.Count,keep?1:0,what);
            if(keep){await a.Sync();Check.Equal(a.Store.Setting(SyncSettings.Retention),"365",what+": this device's own limit is the space's now");Check.Equal(a.Store.Data.History.Count,1,what+": and the visit is on the other device");Check.That(b.Store.Data.History[0].Id!=old&&a.Store.Data.History[0].Id==b.Store.Data.History[0].Id,what+": under a new id");}
        }
    }

    [Test] internal static async Task OpenTabsAreOneRecordPerDevice()
    {
        var (server,a,b)=await Two();
        a.Store.Edit(d=>d with{Tabs=[[new("One","https://one.example/",false,DateTimeOffset.UtcNow),new("File","file:///c:/x",false,DateTimeOffset.UtcNow)],[new("Two","https://two.example/",true,DateTimeOffset.UtcNow)]]});
        await Round(a,b);var devices=await b.Session.OtherDevices(default);
        Check.Equal(devices.Count,1,"one device");Check.Equal((devices[0].Name,devices[0].Platform),("First PC","windows"),"name");
        Check.Same(devices[0].Windows.Select(w=>string.Join(",",w.Select(t=>t.Title))),["One","Two"],"windows");Check.Equal((await a.Session.OtherDevices(default)).Count,0,"not itself");
        // A very long list is cut, not refused.
        a.Store.Edit(d=>d with{Tabs=[Enumerable.Range(0,5000).Select(i=>new SyncTab("T","https://"+i+".example/"+new string('x',100),false,DateTimeOffset.UtcNow)).ToArray()]});
        await Round(a,b);int shown=(await b.Session.OtherDevices(default))[0].Windows[0].Count;Check.That(shown is >100 and <=1000,$"{shown} tabs");
        // Turning sync off takes them away.
        await a.Session.TurnOff();await b.Sync();Check.Equal((await b.Session.OtherDevices(default)).Count,0,"gone");
        Check.That(!File.Exists(a.File)&&a.Secrets.Load()==null&&server.Devices.Count==1,"forgotten here and there");
    }

    [Test] internal static async Task AddressesSyncAndUnsendableOnesStay()
    {
        var (_,a,b)=await Two();var card=new SyncAddress(Guid.NewGuid(),GivenName:"می\u200Cخواهم",City:"Utrecht");var long_=new SyncAddress(Guid.NewGuid(),City:new string('x',1025));
        a.Store.Edit(d=>d with{Addresses=[card,long_]});await Round(a,b);Check.Same(b.Store.Data.Addresses!,[card],"one arrives");
        // The other book can't be read: nothing is deleted for it.
        b.Store.Edit(d=>d with{Addresses=null});await Round(b,a);Check.Equal(a.Store.Data.Addresses!.Count,2,"unreadable book");
        b.Store.Edit(d=>d with{Addresses=[card]});a.Store.Edit(d=>d with{Addresses=[card with{City=new string('y',1025)},long_]});await Round(a,b);
        Check.Same(b.Store.Data.Addresses!,[card],"one that grew too long is held, not deleted");
        a.Store.Edit(d=>d with{Addresses=[]});await Round(a,b);Check.Equal(b.Store.Data.Addresses!.Count,0,"deleted");
        Check.That(!File.ReadAllText(b.File).Contains("Utrecht"),"not readable on disk");
    }

    [Test] internal static async Task AddOnsAreOfferedWithWhatWasApproved()
    {
        var (server,a,b)=await Two();const string id="{d634138d-c276-4fc8-924b-40a0ea21d284}";
        a.Store.Edit(d=>d with{Extensions=[new(id,"1Password",true,["tabs","storage","<all_urls>"]),new("off@x.y","Off",false,[]),new("local","Not an id",true,null)]});await Round(a,b);
        var offers=await b.Session.Offers(default);Check.Same(offers.Select(o=>o.Name),["1Password"],"offers");Check.Same(offers[0].Permissions!,["<all_urls>","storage","tabs"],"sorted permissions");
        Check.That(offers[0].Covers(["tabs"])&&!offers[0].Covers(["bookmarks"]),"covers");
        // Installed here: nothing more to offer, and what was approved stays.
        b.Store.Edit(d=>d with{Extensions=[new(id,"1Password",true,["storage","bookmarks"])]});await Round(b,a);Check.Equal((await b.Session.Offers(default)).Count,0,"installed");
        using(var c=await Device.Joined(server,"Third"))Check.Same((await c.Session.Offers(default))[0].Permissions!,["<all_urls>","bookmarks","storage","tabs"],"both devices' permissions");
        // Removing it on one device doesn't remove it on the other, nor send it back.
        a.Store.Edit(d=>d with{Extensions=[]});await Round(a,b);Check.Equal(b.Store.Data.Extensions!.Count,1,"stays there");Check.Equal((await b.Sync()).Sent,0,"not sent back");
        await a.Sync();Check.Equal((await a.Session.Offers(default)).Count,0,"not offered where it was removed");
        b.Store.Edit(d=>d with{Extensions=[new("new@x.y","New",true,null)]});await Round(b,a);offers=await a.Session.Offers(default);
        Check.That(offers.Single() is {Name:"New",Permissions:null} offer&&!offer.Covers([]),"without permissions it is only offered");
        a.Session.Dismiss(offers.Single());Check.Equal((await a.Session.Offers(default)).Count,0,"dismissed");await a.Sync();a.Restart();Check.Equal((await a.Session.Offers(default)).Count,0,"also after a restart");
    }

    [Test] internal static async Task AnAddOnKeptHereIsSentBackOnlyByTheUser()
    {
        var (_,a,b)=await Two(s=>s.Edit(d=>d with{Extensions=[new("a@b.c","Old",true,["tabs"])]}));
        b.Store.Edit(d=>d with{Extensions=[new("a@b.c","Old",true,["tabs"])]});await Round(b,a);a.Store.Edit(d=>d with{Extensions=[]});await Round(a,b);
        // An update, and the list still loading after a restart.
        b.Store.Edit(d=>d with{Extensions=[new("a@b.c","New name",true,["tabs","storage"])]});Check.Equal((await b.Sync()).Sent,0,"an update");
        var list=b.Store.Data.Extensions;b.Restart();b.Store.Edit(d=>d with{Extensions=null});await b.Sync();b.Store.Edit(d=>d with{Extensions=list});Check.Equal((await b.Sync()).Sent,0,"a restart");
        b.Store.Edit(d=>d with{Extensions=[new("a@b.c","New name",false,["tabs","storage"])]});Check.Equal((await b.Sync()).Sent,1,"the user turned it off");
        b.Store.Edit(d=>d with{Extensions=[new("a@b.c","New name",true,["tabs","storage"])]});await b.Sync();
        // It was removed on the first device: not offered there again. Not installing it there deletes nothing either.
        await Round(a,a);Check.Equal((await a.Session.Offers(default)).Count,0,"removed there");Check.Equal((await b.Sync()).Sent,0,"still in the space");
        // Removed while this device's list wasn't loaded.
        a.Store.Edit(d=>d with{Extensions=[new("a@b.c","New name",true,["tabs"])]});await Round(a,b);b.Store.Edit(d=>d with{Extensions=null});a.Store.Edit(d=>d with{Extensions=[]});await Round(a,b);
        b.Store.Edit(d=>d with{Extensions=[new("a@b.c","Newer name",true,["tabs"])]});Check.Equal((await b.Sync()).Sent,0,"removed before the list was loaded");
    }

    [Test] internal static async Task OnlyAddOnsTheUserWasToldAboutInstallThemselves()
    {
        var server=new FakeServer();using var a=await Device.First(server,s=>s.Edit(d=>d with{Extensions=[new("a@b.c","A",true,["tabs"])]}));
        using var b=await Device.Joined(server,"Second",s=>s.Edit(d=>d with{Extensions=null}));
        b.Store.Edit(d=>d with{Extensions=[]});await b.Sync();Check.That((await b.Session.Offers(default)).Single() is {Permissions:null},"the list wasn't loaded for the summary: only offered");
        a.Store.Edit(d=>d with{Extensions=[new("a@b.c","A2",true,["tabs"]),new("later@b.c","L",true,["tabs"])]});await Round(a,b);b.Restart();
        Check.Same((await b.Session.Offers(default)).Select(o=>(o.Name,o.Permissions!=null)),[("A2",false),("L",true)],"also after it changed; one added since is fine");
        // The server left it out of the summary.
        server.Shows=r=>r.Collection!="extensions";using var c=new Device(server,"Third");await c.SignIn();await c.Session.LinkSpace((await c.Session.Spaces(default))[0].Id,default);Check.Equal((await c.Merge()).Extensions.Count,0,"hidden");server.Shows=_=>true;
        foreach(var (name,r) in server.Records.ToArray())if(r.Collection=="extensions")server.Records[name]=r with{Cursor=++server.Cursor};
        await c.Sync();Check.That((await c.Session.Offers(default)) is {Count:2} hidden&&hidden.All(o=>o.Permissions==null),"held back by the server");
        // Named in the summary.
        using var e=new Device(server,"Fourth");await e.SignIn();await e.Session.LinkSpace((await e.Session.Spaces(default))[0].Id,default);var plan=await e.Merge();
        Check.Equal(plan.Extensions.Count(o=>o.Permissions!=null),2,"named");Check.That((await e.Session.Offers(default)).All(o=>o.Permissions!=null),"install");
        // Nothing says it is on, too many characters of permissions: offered only.
        var keys=SyncKeyBundle.Read(a.Secrets.Load()!.Bundle).Spaces[a.Space];
        void Put(string id,params (string,SyncJson)[] more){
            string key="firefox:"+id;var payload=SyncJson.Of([("v",SyncJson.Of(2)),("changed",SyncJson.Of(new SyncStamp(server.Now+1000,0,"x").ToString())),("key",SyncJson.Of(key)),("kind",SyncJson.Of("firefox")),("id",SyncJson.Of(id)),("name",SyncJson.Of(id)),..more]);
            var sealed_=keys.Seal(a.Space,"extensions",keys.Id("extensions",key),payload.Canonical(),false);server.Records[id]=new(a.Space,"extensions",sealed_.Id,sealed_.Nonce!,sealed_.Ciphertext!,false,++server.Cursor);
        }
        SyncJson Many(int count,int length)=>SyncJson.Of(Enumerable.Range(0,count).Select(i=>SyncJson.Of(i.ToString("D4")+new string('x',length-4))).ToArray());
        Put("silent@x.y",("permissions",Many(1,10)));Put("large@x.y",("enabled",SyncJson.True),("permissions",Many(65,1010)));Put("fits@x.y",("enabled",SyncJson.True),("permissions",Many(64,1024)));Put("off@x.y",("enabled",SyncJson.False),("permissions",Many(1,10)));
        await e.Sync();Check.Same((await e.Session.Offers(default)).Where(o=>o.Id.EndsWith("x.y")).Select(o=>(o.Id,o.Permissions!=null)),[("fits@x.y",true),("large@x.y",false),("silent@x.y",false)],"offers");
        // And what this device sends keeps to the same limit.
        b.Store.Edit(d=>d with{Extensions=[new("own@x.y","own",true,Many(65,1010).Items!.Select(i=>i.Text!).ToArray())]});await Round(b,e);Check.That((await e.Session.Offers(default)).Single(o=>o.Name=="own").Permissions==null,"left out");
    }

    [Test] internal static async Task ADeletedSharedTabNeverComesBackFromAnOldSession()
    {
        var (_,a,b)=await Two(s=>{s.Pin("https://one.example/");s.Group("Trip","https://two.example/");s.Pin("https://stays.example/");});var session=b.Store.Data.SharedTabs!;
        a.Store.Tabs(t=>t.Where(x=>x.Url.Contains("stays")).ToArray());await Round(a,b);
        // A window that couldn't close it yet, and whose page changes its title meanwhile.
        a.Store.Pin("https://late.example/");await Round(a,b);var before=b.Store.Data.SharedTabs!;b.Store.Refuse=d=>d with{SharedTabs=before};a.Store.Tabs(t=>t.Where(x=>!x.Url.Contains("late")).ToArray());await Round(a,b);
        b.Store.Tabs(t=>t.Select(x=>x.Url.Contains("late")?x with{Title="New title"}:x).ToArray());b.Store.Refuse=null;await Round(b,a);Check.Equal(a.Store.Shared+"|"+b.Store.Shared,"*stays.example|*stays.example","closed late");
        foreach(bool restart in (bool[])[true,false]){
            // A window opens from the old session file, with other titles, or the user reopens the closed tab under its old id.
            if(restart)b.Restart();b.Store.Edit(d=>d with{SharedTabs=session with{Tabs=session.Tabs.Select(t=>t with{Title="Old"}).ToArray()}});
            var deleted=await b.Session.DeletedSharedTabs(default);Check.That(deleted.IsSupersetOf(session.Tabs.Where(t=>!t.Url.Contains("stays")).Select(t=>t.Id).Concat(session.Groups.Select(g=>g.Id)))&&deleted.All(id=>b.Store.Data.SharedTabs!.Tabs.Where(t=>t.Url.Contains("stays")).All(t=>t.Id!=id)),"the app can tell which");
            await Round(b,a,b);Check.Equal(a.Store.Shared+"|"+b.Store.Shared,"*stays.example|*stays.example",$"restart {restart}");
        }
    }

    [Test] internal static async Task ATabWhoseGroupWasDeletedBecomesOrdinary()
    {
        var (server,a,b)=await Two(s=>s.Group("Trip","https://one.example/"));var group=a.Store.Data.SharedTabs!.Groups[0].Id;
        // One device closes the group's last tab while the other adds one.
        var added=Guid.NewGuid();b.Store.Tabs(t=>[..t,new(added,"New","https://new.example/",false,group,null)]);await b.Session.Flush(default);a.Store.Tabs(_=>[]);await a.Sync();
        await Round(b,a,b);Check.That(b.Store.Ordinary.Contains(added)&&b.Store.Shared==""&&a.Store.Shared=="","an ordinary tab where it is open");
        Check.That(server.Records.Values.Single(r=>r.Id==added.ToString("D")).Deleted,"its record is deleted");Check.Equal((await a.Sync()).Sent+(await b.Sync()).Sent,0,"settled");
        // Where it wasn't open, its record is only kept.
        a.Store.Group("Two","https://x.example/");await Round(a,b);string name=server.Records.Single(r=>r.Value.Collection=="tabGroups"&&!r.Value.Deleted).Key;Check.That(name!="","");
    }

    [Test] internal static async Task PinnedAndGroupedTabsAreTheSameTabs()
    {
        var (_,a,b)=await Two();
        a.Store.Pin("https://mail.example/","#d93025");var chat=a.Store.Pin("https://chat.example/");var group=a.Store.Group("Trip","https://hotel.example/","https://train.example/");await Round(a,b);
        Check.Equal(b.Store.Shared,"*mail.example *chat.example Trip:hotel.example Trip:train.example","arrive");Check.Equal(b.Store.Data.SharedTabs!.Tabs[0].Colour,"#d93025","colour");
        Check.Equal((await b.Sync()).Sent,0,"nothing sent back");
        // Order, name, membership, address, collapsed.
        b.Store.Edit(d=>{var s=d.SharedTabs!;return d with{SharedTabs=new([s.Groups[0] with{Name="Holiday",Collapsed=true}],[s.Tabs[1],s.Tabs[0],s.Tabs[3],s.Tabs[2] with{Url="https://hotel.example/room",Title="Room"}])};});
        await Round(b,a);Check.Equal(a.Store.Shared,"*chat.example *mail.example Holiday:train.example Holiday:hotel.example/room","changes");Check.That(!a.Store.Data.SharedTabs!.Groups[0].Collapsed,"collapsed isn't synced");
        // Closed on one, closed on the other.
        a.Store.Tabs(t=>t.Where(x=>x.Id!=chat).ToArray());await Round(a,b);Check.Equal(b.Store.Shared,"*mail.example Holiday:train.example Holiday:hotel.example/room","closed");Check.Equal(b.Store.Ordinary.Count,0,"not kept");
        // Unpinned: it stays open on both, as an ordinary tab.
        var mail=a.Store.Data.SharedTabs.Tabs.First(t=>t.Pinned).Id;a.Store.Edit(d=>d with{KeptTabs=new HashSet<Guid>{mail}});a.Store.Tabs(t=>t.Where(x=>x.Id!=mail).ToArray());await Round(a,b);
        Check.That(b.Store.Ordinary.Contains(mail)&&!b.Store.Shared.Contains("mail"),"kept open");
        // The last tab of a group takes the group with it.
        b.Store.Tabs(t=>[]);await Round(b,a);Check.Equal(a.Store.Data.SharedTabs!.Groups.Count,0,"group gone");
        Check.Equal((await a.Sync()).Sent+(await b.Sync()).Sent,0,"settled");Check.That(group!=Guid.Empty,"");
    }

    [Test] internal static async Task ClosingAWindowOrQuittingClosesNoSharedTab()
    {
        var (_,a,b)=await Two(s=>{s.Pin("https://mail.example/");s.Group("Trip","https://hotel.example/");});
        // No window.
        a.Store.Edit(d=>d with{SharedTabs=null});await Round(a,b);Check.Equal(b.Store.Shared,"*mail.example Trip:hotel.example","window closed");
        // Meanwhile one changes, one is closed and one is added elsewhere.
        b.Store.Tabs(t=>[t[0] with{Url="https://mail.example/inbox"}]);b.Store.Pin("https://new.example/");await Round(b,a);
        // A new window that restored its old session: it catches up and sends nothing.
        a.Restart();Check.That(b.Store.Shared=="*mail.example/inbox *new.example","before");
        a.Store.Edit(d=>d with{SharedTabs=new([],[])});await a.Sync();Check.Equal(a.Store.Shared,"*mail.example/inbox *new.example","an empty window gets them back");
        a.Restart();var stale=a.Store.Data.SharedTabs!.Tabs[0] with{Url="https://mail.example/",Title="Old"};b.Store.Tabs(t=>[t[0] with{Url="https://mail.example/sent"},t[1]]);await b.Sync();
        a.Store.Edit(d=>d with{SharedTabs=null});await a.Sync();a.Store.Edit(d=>d with{SharedTabs=new([],[stale])});await Round(a,b);
        Check.Equal(a.Store.Shared+"|"+b.Store.Shared,"*mail.example/sent *new.example|*mail.example/sent *new.example","an old session doesn't win");
        // Closed after the restart: that is the user.
        a.Store.Tabs(t=>[t[1]]);await Round(a,b);Check.Equal(b.Store.Shared,"*new.example","closed by the user");
    }

    [Test] internal static async Task AWindowThatCantTakeSharedTabsNeverSendsItsOldOnes()
    {
        var (_,a,b)=await Two(s=>s.Pin("https://mail.example/"));
        b.Store.Failing=new InvalidOperationException("dragging");a.Store.Tabs(t=>[t[0] with{Url="https://mail.example/2"}]);await a.Sync();
        try{await b.Sync();Check.That(false,"should fail");}catch(InvalidOperationException){}
        b.Store.Failing=null;await Round(b,a);Check.Equal(a.Store.Shared+b.Store.Shared,"*mail.example/2*mail.example/2","tried again");
        // The window refuses the change without an error: also not sent back, and tried again.
        var before=b.Store.Data.SharedTabs;b.Store.Refuse=d=>d with{SharedTabs=before};a.Store.Tabs(t=>[t[0] with{Url="https://mail.example/3"}]);a.Store.Pin("https://x.example/");await Round(a,b,b,a);
        Check.Equal(a.Store.Shared,"*mail.example/3 *x.example","not overwritten");Check.Equal(b.Store.Shared,"*mail.example/2","refused");
        b.Store.Refuse=null;a.Store.Pin("https://y.example/");await Round(a,b);Check.Equal(b.Store.Shared,"*mail.example/3 *x.example *y.example","caught up");
    }

    [Test] internal static async Task FirstSyncMatchesPinnedTabsAndGroups()
    {
        var server=new FakeServer();using var a=await Device.First(server,s=>{s.Pin("https://mail.example/");s.Group("Trip","https://hotel.example/");});
        using var b=await Device.Joined(server,"Second",s=>{s.Pin("https://mail.example/");s.Pin("https://mine.example/");s.Group("Trip","https://hotel.example/","https://train.example/");s.Group("Other","https://z.example/");});await a.Sync();
        Check.Equal(b.Store.Shared,"*mail.example *mine.example Trip:hotel.example Trip:train.example Other:z.example","merged");Check.Equal(a.Store.Shared,b.Store.Shared,"same on both");
        Check.Same(a.Store.Data.SharedTabs!.Tabs.Select(t=>t.Id),b.Store.Data.SharedTabs!.Tabs.Select(t=>t.Id),"same ids");
    }

    [Test] internal static async Task SharedTabsPastTheLimitAreHeld()
    {
        var (server,a,b)=await Two();a.Store.Edit(d=>d with{SharedTabs=new([],Enumerable.Range(0,505).Select(i=>new SharedTabInfo(Guid.NewGuid(),"T",$"https://{i}.example/",true,null,null)).ToArray())});await Round(a,b);
        Check.Equal(b.Store.Data.SharedTabs!.Tabs.Count,500,"shown");await Round(b,b);Check.Equal(server.Records.Values.Count(r=>r.Collection=="sharedTabs"&&!r.Deleted),505,"none deleted");
    }

    [Test] internal static void PositionsStayBetweenAndShort()
    {
        var random=new Random(7);var keys=new List<string>();
        for(int i=0;i<3000;i++){
            int at=random.Next(keys.Count+1);string? low=at>0?keys[at-1]:null,high=at<keys.Count?keys[at]:null;
            var key=SyncPositions.Between(low,high)??throw new InvalidOperationException($"nothing between {low} and {high}");
            Check.That(SyncPositions.Valid(key)&&(low==null||string.CompareOrdinal(low,key)<0)&&(high==null||string.CompareOrdinal(key,high)<0),$"{low} < {key} < {high}");keys.Insert(at,key);
        }
        string first="V";for(int i=0;i<300;i++){var next=SyncPositions.Between(null,first)!;Check.That(string.CompareOrdinal(next,first)<0,"before the first");first=next;}
        Check.Equal(SyncPositions.Between("a","a"),null,"no room");Check.Equal(SyncPositions.Between("b","a"),null,"wrong way round");
        var assigned=SyncPositions.Assign(Enumerable.Range(0,1000).Select(i=>(i.ToString(),"")).ToArray(),true);
        Check.That(assigned.Zip(assigned.Skip(1)).All(p=>string.CompareOrdinal(p.First,p.Second)<0)&&assigned.Max(p=>p.Length)<=3,"many at once stay short");
        var appended=SyncPositions.Assign([("a","V"),..Enumerable.Range(0,1000).Select(i=>("n"+i,""))],true);
        Check.That(appended[0]=="V"&&appended.Zip(appended.Skip(1)).All(p=>string.CompareOrdinal(p.First,p.Second)<0)&&appended.Max(p=>p.Length)<20,"also after a known one");
    }

    [Test] internal static async Task ALargeSpaceSyncsQuickly()
    {
        var now=DateTimeOffset.UtcNow;var watch=System.Diagnostics.Stopwatch.StartNew();
        var (server,a,b)=await Two(s=>s.Edit(d=>d with{History=Enumerable.Range(0,20_000).Select(i=>new SyncVisit(Guid.NewGuid(),$"https://{i%500}.example/{i}","Title "+i,now.AddMinutes(i-20_000))).ToArray(),
            ReadingList=Enumerable.Range(0,3000).Select(i=>new SyncReadingItem("R",$"https://r.example/{i}",false,now)).ToArray()}));
        Check.Equal((b.Store.Data.History.Count,b.Store.Data.ReadingList.Count),(20_000,3000),"all there");
        Check.That(server.Log.Count(l=>l=="POST /v2/records")<=100,"in batches");Check.That(watch.Elapsed<TimeSpan.FromSeconds(40),$"{watch.Elapsed}");
        a.Restart();Check.Equal((await a.Sync()).Sent,0,"the state survives a restart");
    }
}
