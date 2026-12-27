using System.Diagnostics;
using System.IO.Pipelines;
using System.Net;
using System.Net.Http;

namespace SakerBrowser.SyncTests;

// Crashes at bad moments, and connections that fail: nothing is deleted or stamped again, and syncing goes on by itself.
internal static class RecoveryTests
{
    private static async Task<(FakeServer Server,Device A,Device B)> Two(Action<TestStore>? before=null){var server=new FakeServer();var a=await Device.First(server,before);return (server,a,await Device.Joined(server));}
    private static async Task Round(params Device[] devices){foreach(var d in devices)await d.Sync();foreach(var d in devices)await d.Sync();}

    [Test] internal static async Task ARestoredProfileDeletesNothingAfterACrash()
    {
        var (_,a,b)=await Two(s=>{s.Favourite("One","https://one.example/");s.Visit("https://v.example/",DateTimeOffset.UtcNow.AddHours(-1));});
        // Opened from an older copy, and Saker stopped before the session heard of it.
        string mark=Path.ChangeExtension(b.File,".restored");File.WriteAllBytes(mark,[]);b.Store.Edit(d=>d with{Favourites=[],History=[]});b.Restart();
        await Check.Fails(SyncError.NotSignedIn,b.Sync,"asks first");Check.That(b.Session.Status is {NeedsFirstSync:true,SignedIn:true}&&!File.Exists(mark),"the first sync again");
        b.Restart();await Check.Fails(SyncError.NotSignedIn,b.Sync,"still after another restart");
        await b.Merge();await a.Sync();Check.Equal((a.Store.Favourites,a.Store.Data.History.Count,b.Store.Favourites,b.Store.Data.History.Count),("One",1,"One",1),"all still there");
        b.Restart();Check.Equal((await b.Sync()).Sent,0,"once");
    }

    [Test] internal static async Task TheProfileIsOnDiskBeforeTheState()
    {
        var (_,a,b)=await Two();await b.Store.Persist(default);
        b.Store.Favourite("New","https://new.example/");await b.Session.Flush(default);b.Store.Crash();b.Restart();await Round(b,a);
        Check.Equal((a.Store.Favourites,b.Store.Favourites),("New","New"),"saved when closing");
        b.Store.Favourite("Newer","https://newer.example/");await b.Sync();b.Store.Crash();b.Restart();await Round(b,a);
        Check.Equal((a.Store.Favourites,b.Store.Favourites),("New Newer","New Newer"),"and when sending");
    }

    [Test] internal static async Task WhatWasBeingAppliedIsNotTheUsersChange()
    {
        var (server,a,b)=await Two(s=>{s.Favourite("Edit","https://edit.example/");s.Favourite("Delete","https://delete.example/");s.Pin("https://pin.example/");s.Edit(d=>d with{ReadingList=[new("R","https://r.example/",false,DateTimeOffset.UtcNow.AddDays(-1))]});});
        await b.Sync();var (edit,delete)=(a.Store.Data.Favourites[0],a.Store.Data.Favourites[1]);
        a.Store.Edit(d=>d with{Favourites=[edit with{Title="Edited"}],ReadingList=[d.ReadingList[0] with{Read=true}],SharedTabs=new([],[d.SharedTabs!.Tabs[0] with{Url="https://pin2.example/"}])});
        a.Store.Favourite("Added","https://added.example/");a.Store.Set("privacy.httpsOnly",SyncJson.True);await a.Sync();
        foreach(bool restart in (bool[])[true,false]){
            var versions=server.Records.ToDictionary(r=>r.Key,r=>r.Value.Cursor);
            b.Store.FailingAfter=new IOException("stopped");try{await b.Sync();throw new InvalidOperationException("didn't stop");}catch(IOException){}
            b.Store.FailingAfter=null;Check.Equal(b.Store.Data.Favourites.Any(f=>f.Id==delete.Id),false,"was applied");
            if(restart)b.Restart();
            var report=await b.Sync();Check.Equal(report.Sent,0,"nothing is sent back");Check.That(versions.All(v=>server.Records[v.Key].Cursor==v.Value),"the server's versions stay");
            Check.Equal((b.Store.Favourites,b.Store.Data.ReadingList[0].Read,b.Store.Setting("privacy.httpsOnly"),b.Store.Shared),(a.Store.Favourites,true,"true",a.Store.Shared),"the same on both");
            // Each change afterwards still goes both ways.
            a.Store.Edit(d=>d with{Favourites=[..d.Favourites.Select(f=>f with{Title=f.Title+"+"})]});await a.Sync();if(restart)continue;
            await b.Sync();b.Store.Edit(d=>d with{Favourites=[]});await Round(b,a);Check.Equal(a.Store.Favourites,"","a deletion here");
        }
        Check.That(!File.Exists(Path.ChangeExtension(b.File,".applying")),"tidied up");
    }

    [Test] internal static async Task WhatWasNotAppliedArrivesLater()
    {
        var (_,a,b)=await Two(s=>{s.Favourite("One","https://one.example/");s.Favourite("Two","https://two.example/");});
        var list=a.Store.Data.Favourites;a.Store.Edit(d=>d with{Favourites=[list[0] with{Title="Uno"},list[1] with{Title="Dos"}]});await a.Sync();
        // Stopped before anything was saved; the user then changed one of them.
        b.Store.Failing=new IOException("stopped");try{await b.Sync();}catch(IOException){}
        b.Store.Failing=null;b.Restart();b.Store.Edit(d=>d with{Favourites=[d.Favourites[0],d.Favourites[1] with{Folder="Mine"}]});await Round(b,a);
        Check.Equal((a.Store.Favourites,b.Store.Favourites),("Uno Mine/Two","Uno Mine/Two"),"theirs arrives, and the user's own change counts");
    }

    [Test] internal static async Task AClearedHistoryIsRememberedAcrossACrash()
    {
        Guid one=default;var (_,a,b)=await Two(s=>{one=s.Visit("https://one.example/",DateTimeOffset.UtcNow.AddHours(-2));s.Visit("https://two.example/",DateTimeOffset.UtcNow.AddHours(-1));});
        b.Store.Edit(d=>d with{History=[..d.History.Where(v=>v.Id!=one)]});b.Session.HistoryDeleted([one]);b.Restart();await Round(b,a);Check.Equal(a.Store.Data.History.Count,1,"one deleted");
        // Before anything was read from the state, and with a line that was cut off.
        b.Restart();File.WriteAllText(Path.ChangeExtension(b.File,".notes"),"\n{\"after\":0,\"bef");
        b.Store.Edit(d=>d with{History=[]});b.Session.HistoryCleared(DateTimeOffset.UnixEpoch,DateTimeOffset.UtcNow);b.Restart();await Round(b,a);Check.Equal(a.Store.Data.History.Count,0,"all cleared");
        Check.That(!File.Exists(Path.ChangeExtension(b.File,".notes")),"and not kept for longer");
        a.Store.Visit("https://three.example/",DateTimeOffset.UtcNow.AddSeconds(2));await Round(a,b);b.Restart();await Round(b,a);Check.Equal((a.Store.Data.History.Count,b.Store.Data.History.Count),(1,1),"cleared once");
    }

    [Test] internal static async Task AnotherFormOfAnAddressIsNoChange()
    {
        var server=new FakeServer();var when=DateTimeOffset.UtcNow.AddDays(-1);
        using var a=await Device.First(server,s=>{s.Favourite("One","https://one.example");s.Favourite("Both","HTTPS://Both.example/%7Eme");s.Pin("https://pin.example");s.Edit(d=>d with{ReadingList=[new("R","https://r.example/%7Eme",false,when),new("S","https://s.example/%7Eme",false,when)]});});
        using var b=await Device.Joined(server,"Second",s=>{s.Canonical=true;s.Favourite("Both","https://both.example/~me");s.Edit(d=>d with{ReadingList=[new("S","https://s.example/~me",false,when)]});});
        await a.Sync();Check.Equal((b.Store.Data.Favourites.Count,b.Store.Data.ReadingList.Count,a.Store.Data.Favourites.Count,a.Store.Data.ReadingList.Count),(2,2,2,2),"no duplicates");
        Check.Equal((await b.Sync()).Sent+(await a.Sync()).Sent,0,"nothing to send");Check.Equal(b.Store.Data.Favourites[0].Url,"https://one.example/","kept in its own form");
        int applied=b.Store.Applied;await b.Sync();Check.Equal(b.Store.Applied,applied,"nothing to apply either");
        // A real change keeps the address as it was written.
        b.Store.Edit(d=>d with{Favourites=[d.Favourites[0] with{Title="Uno"},d.Favourites[1]],ReadingList=[..d.ReadingList.Select(r=>r with{Read=true})]});await Round(b,a);
        Check.Equal((a.Store.Data.Favourites[0].Title,a.Store.Data.Favourites[0].Url),("Uno","https://one.example"),"changed there");Check.That(a.Store.Data.ReadingList.Count==2&&a.Store.Data.ReadingList.All(r=>r.Read),"read there");
        a.Store.Edit(d=>d with{Favourites=[d.Favourites[0] with{Title="Eins"},d.Favourites[1]],ReadingList=[d.ReadingList[0]]});await Round(a,b);
        Check.Equal((b.Store.Data.Favourites[0].Title,b.Store.Data.ReadingList.Count),("Eins",1),"and back");
    }

    [Test] internal static async Task AFavouriteThatOpensAFileIsNotDeletedElsewhere()
    {
        var (_,a,b)=await Two(s=>s.Favourite("One","https://one.example/"));
        b.Store.Edit(d=>d with{Favourites=[d.Favourites[0] with{Url="file:///C:/page.html"}]});await Round(b,a);Check.Equal((a.Store.Favourites,b.Store.Data.Favourites[0].Url),("One","file:///C:/page.html"),"stays on both");
        b.Store.Edit(d=>d with{Favourites=[d.Favourites[0] with{Url="https://two.example/"}]});await Round(b,a);Check.Equal(a.Store.Data.Favourites[0].Url,"https://two.example/","an address again");
        b.Store.Edit(d=>d with{Favourites=[]});await Round(b,a);Check.Equal(a.Store.Favourites,"","deleted");
    }

    [Test] internal static async Task ASearchEngineTheAppHasIsAccepted()
    {
        const string custom="custom:https://e.example/?q=%s";
        var (_,a,b)=await Two();a.Store.Set(SyncSettings.Engines,SyncJson.Of([SyncJson.Of(("name",SyncJson.Of("E")),("template",SyncJson.Of(custom[7..])))]));a.Store.Set(SyncSettings.Provider,SyncJson.Of(custom));
        // Where the engines themselves don't sync, as on Windows, the app says whether it has it.
        b.Store.Edit(d=>d with{Settings=new Dictionary<string,SyncJson>(d.Settings.Where(s=>s.Key!=SyncSettings.Engines))});await Round(a,b);
        Check.Equal(b.Store.Setting(SyncSettings.Provider),SyncJson.Of(custom).ToString(),"chosen here too");
    }

    [Test] internal static void PositionsStayShortAfterManyAdditions()
    {
        var items=new List<(string Id,string Known)>();int renumbered=0;
        for(int i=0;i<2500;i++){
            items.Insert(i%2==0?0:items.Count,($"{i:D5}",""));var positions=SyncPositions.Assign(items,false);
            if(items.Where((item,at)=>item.Known!=""&&item.Known!=positions[at]).Any())renumbered++;
            for(int at=0;at<items.Count;at++)items[at]=(items[at].Id,positions[at]);
        }
        Check.That(items.All(i=>SyncPositions.Valid(i.Known)),"all valid");Check.Same(items.OrderBy(i=>i.Known,StringComparer.Ordinal).Select(i=>i.Id),Enumerable.Range(0,2500).Select(i=>$"{i:D5}"),"in the order they were added");
        Check.That(renumbered is >0 and <5,$"numbered again {renumbered} times");
    }

    [Test] internal static async Task UnreadableKeysAreSaid()
    {
        var (server,a,_)=await Two();using var session=new SyncSession(a.File,new Broken(),a.Store,server.Connect);
        await Check.Fails(SyncError.SecretStore,()=>session.Sync(true,default),"can't be read");Check.That(session.Status is {KeysUnreadable:true,Link:not null},"said");
        await session.TurnOff();Check.That(session.Status is {KeysUnreadable:false,Link:null}&&!File.Exists(a.File),"set up again from the start");
    }
    private sealed class Broken : ISyncSecretStore{public SyncSecrets? Load()=>throw new SyncException(SyncError.SecretStore);public void Save(SyncSecrets secrets){}public void Delete(){}}

    [Test] internal static async Task TheSummaryNamesTheProfileAndTabGroups()
    {
        var server=new FakeServer();using var a=await Device.First(server,s=>{s.Edit(d=>d with{ProfileName="Work"});s.Group("Trip","https://t.example/");});
        using var b=new Device(server,"Second");await b.SignIn();await b.Session.LinkSpace((await b.Session.Spaces(default))[0].Id,default);
        var plan=await b.Session.PrepareFirstSync(default);Check.Equal((plan.ProfileName,plan.Downloads.GetValueOrDefault(SyncEngine.TabGroups)),("Work",1),"named");
        await b.Session.CommitFirstSync(plan,default);Check.Equal((await b.Session.PrepareFirstSync(default)).ProfileName,null,"the same afterwards");
    }

    [Test] internal static void ARefusedAddOnIsTriedWhenSomethingChanged()
    {
        var now=DateTimeOffset.UtcNow;var asks=new SyncExtensionOffer("a@b.c","A",["tabs"]);var more=asks with{Permissions=["storage","tabs"]};
        bool Due(SyncAddonTry? tried,SyncExtensionOffer offer,double hours,string saker="1")=>SyncAddonTry.Due(tried,offer,now.AddHours(hours),saker);
        Check.That(Due(null,asks,0),"never tried");var failed=new SyncAddonTry(now,null,"x");Check.That(!Due(failed,asks,1)&&Due(failed,more,25)&&!Due(failed,more,1),"a failed download, once a day");
        var refused=new SyncAddonTry(now,"1.0","x",["tabs"]);Check.That(!Due(refused,asks,1)&&Due(refused,asks,25)&&refused.StillRefuses(asks,"1"),"looks for a new version once a day");
        Check.That(Due(refused,more,1)&&!refused.StillRefuses(more,"1"),"at once when the user allowed more elsewhere");
        var lacking=new SyncAddonTry(now,"1.0","x",null,"1");Check.That(!Due(lacking,more,1)&&lacking.StillRefuses(more,"1")&&Due(lacking,asks,1,"2")&&!lacking.StillRefuses(asks,"2"),"what Saker lacks waits for a new version of either");
        // Written by the version before.
        Check.That(System.Text.Json.JsonSerializer.Deserialize<SyncAddonTry>("{\"When\":\"2026-12-27T00:00:00+00:00\",\"Version\":\"1.0\",\"Reason\":\"x\"}") is {Version:"1.0",Permissions:null} old&&old.StillRefuses(more,"1"),"an older file");
    }

    [Test] internal static async Task RemovingADeviceWithANewPassphrase()
    {
        var (server,a,b)=await Two(s=>s.Favourite("One","https://one.example/"));using var c=await Device.Joined(server,"Third");string gone=b.Id;
        // Nothing is removed when the current passphrase is wrong.
        await Check.Fails(SyncError.WrongPassphrase,()=>a.Session.ChangePassphrase("not the passphrase","another good passphrase",[gone],default),"wrong passphrase");Check.That(server.Devices.ContainsKey(gone),"still there");
        await a.Session.ChangePassphrase(Device.Passphrase,"another good passphrase",[gone],default);Check.That(!server.Devices.ContainsKey(gone)&&server.Log.Contains("DELETE /v2/devices/"+gone),"removed by itself, not only signed out by the change");
        await Check.Fails(SyncError.SignedOut,b.Sync,"signed out");await Check.Fails(SyncError.PassphraseChanged,()=>b.SignIn(),"the old passphrase is no use");
        await a.Sync();Check.Equal(a.Store.Favourites,"One","goes on");
    }

    [Test] internal static void MessagesNameNoVersionOfSync()
    {
        foreach(var error in Enum.GetValues<SyncError>()){string text=new SyncException(error).Message;Check.That(!text.Contains("version",StringComparison.OrdinalIgnoreCase)&&!text.Contains("Mac",StringComparison.Ordinal),error+": "+text);}
    }

    // MARK: Live

    private static async Task Until(Func<bool> condition,string what,double seconds=8){var watch=Stopwatch.StartNew();while(!condition()){if(watch.Elapsed.TotalSeconds>seconds)throw new InvalidOperationException("waited too long: "+what);await Task.Delay(5);}}
    private static HttpResponseMessage Events()=>new(HttpStatusCode.OK){Content=new StreamContent(new Pipe().Reader.AsStream()){Headers={ContentType=new("text/event-stream")}}};

    [Test] internal static async Task ListeningComesBackAfterAnError()
    {
        var (server,a,_)=await Two();Exception? failure=new SyncException(SyncError.CertificateChanged);bool all=true;int listened=0;
        server.Intercept=(what,_)=>{
            bool events=what=="GET /v2/events";if(events)Interlocked.Increment(ref listened);
            if((events||all)&&failure is {} error)throw error;
            return Task.FromResult(events?Events():null);
        };
        using var live=new SyncLive(a.Session);live.Start();await Until(()=>live.Problem is SyncException{Error:SyncError.CertificateChanged}&&listened>0,"the error");await Task.Delay(300);
        Check.That(listened<=2,$"doesn't keep trying: {listened}");failure=null;live.SyncNow();await Until(()=>live.Connected,"after a sync that worked");
        // Anything else that goes wrong while listening, too.
        failure=new InvalidOperationException("unexpected");all=false;live.Reconnect();await Until(()=>!live.Connected,"lost");await Task.Delay(300);failure=null;await Until(()=>live.Connected,"after another error");
        // One that only listening runs into: no storm of attempts.
        failure=new SyncException(SyncError.CertificateChanged);live.Reconnect();await Until(()=>!live.Connected,"lost again");listened=0;server.Log.Clear();await Task.Delay(2500);
        Check.That(listened<=3&&server.Log.Count<30,$"at most a few attempts: {listened}, {server.Log.Count}");failure=null;live.Reconnect();await Until(()=>live.Connected,"with the network");
        await live.Stop();
    }

    [Test] internal static async Task ReconnectingNeverThrows()
    {
        var (server,a,_)=await Two();server.Intercept=(what,_)=>Task.FromResult(what=="GET /v2/events"?FakeServer.Error(500,"x"):null);
        using var live=new SyncLive(a.Session);live.Start();var watch=Stopwatch.StartNew();
        await Task.WhenAll(Enumerable.Range(0,4).Select(_=>Task.Run(()=>{while(watch.Elapsed.TotalSeconds<2)live.Reconnect();})));
        await live.Stop();live.Reconnect();
    }

    [Test] internal static async Task TheServersWaitIsKept()
    {
        var (server,a,_)=await Two();bool busy=false;int asked=0;
        server.Intercept=(what,_)=>{
            if(what=="GET /v2/events")return Task.FromResult<HttpResponseMessage?>(Events());
            if(!busy)return Task.FromResult<HttpResponseMessage?>(null);
            asked++;var no=FakeServer.Error(429,"slow-down");no.Headers.TryAddWithoutValidation("Retry-After","6");return Task.FromResult<HttpResponseMessage?>(no);
        };
        using var live=new SyncLive(a.Session);a.Store.Changed+=live.LocalChanged;live.Start();await Until(()=>live.Connected,"connected");await live.WhenIdle();
        busy=true;a.Store.Favourite("One","https://one.example/");await Until(()=>asked>0,"asked");await Until(()=>!live.Syncing,"refused");int first=asked;
        a.Store.Favourite("Two","https://two.example/");await Task.Delay(2500);Check.Equal(asked,first,"not before the time it named");
        busy=false;live.SyncNow();await Until(()=>live.Problem==null&&!live.Syncing,"at once when the user asks",2);await live.Stop();
    }
}
