using System.Net.Http;
using System.Text.Json.Nodes;

namespace SakerBrowser.SyncTests;

// Version 2's rules for sessions, keys and hostile servers, against a server in memory.
internal static class SessionTests
{
    private static async Task<(FakeServer Server,Device A,Device B)> Two(Action<TestStore>? a=null)
    {
        var server=new FakeServer();var first=await Device.First(server,a);return (server,first,await Device.Joined(server));
    }
    private static async Task Round(params Device[] devices){foreach(var d in devices)await d.Sync();}
    // Runs a test for stop 1, 2, 3…, several at a time, until one says it wasn't stopped any more.
    private static async Task EveryStop(Func<int,Task<bool>> test)
    {
        for(int first=1;;first+=8){
            var stopped=await Task.WhenAll(Enumerable.Range(first,8).Select(stop=>Task.Run(()=>test(stop))));
            if(!stopped.All(s=>s)){Console.WriteLine($"      {first+stopped.TakeWhile(s=>s).Count()-1} places to stop");return;}
        }
    }
    // Another device's keys, for forging what a device with them could write.
    private static SyncSpaceKeys Keys(Device d)=>SyncKeyBundle.Read(d.Secrets.Load()!.Bundle).Spaces[d.Space];
    private static SyncKeyBundle Bundle(Device d)=>SyncKeyBundle.Read(d.Secrets.Load()!.Bundle);
    private static void Put(FakeServer server,string space,SyncSpaceKeys keys,string collection,string id,SyncJson payload,bool? deleted=null)
    {
        var e=keys.Seal(space,collection,id,payload.Canonical(),deleted??payload["deleted"]?.Flag==true);
        server.Records[$"{space}/{collection}/{id}"]=new(space,collection,id,e.Nonce!,e.Ciphertext!,e.Deleted,++server.Cursor);
    }
    private static string Stamp(long millis,string device="0a1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d")=>new SyncStamp(millis,0,device).ToString();
    private static SyncJson Favourite(string title,string changed)=>SyncJson.Of(("v",SyncJson.Of(2)),("changed",SyncJson.Of(changed)),("title",SyncJson.Of(title)),("url",SyncJson.Of("https://x.example/")),("folder",SyncJson.Of("")),("position",SyncJson.Of("V")));
    private static SyncJson Payload(FakeServer server,SyncSpaceKeys keys,Func<FakeServer.Stored,bool> which)
    {
        var r=server.Records.Values.Single(which);return SyncJson.Parse(keys.Open(new(r.Space,r.Collection,r.Id,r.Nonce,r.Ciphertext,r.Deleted))!)!;
    }

    [Test] internal static async Task AProfileThatWasReplacedDeletesNothing()
    {
        var server=new FakeServer();using var first=await Device.First(server,s=>{s.Favourite("One","https://one.example");s.Visit("https://v.example",DateTimeOffset.UtcNow.AddHours(-1),"V");});
        using var second=await Device.Joined(server);Check.Equal(second.Store.Data.Favourites.Count,1,"synced");
        // Opened empty after its file was damaged.
        second.Store.Edit(d=>d with{Favourites=[],History=[],ReadingList=[]});await second.Session.StartAgain(default);
        Check.That(second.Session.Status is {NeedsFirstSync:true,SignedIn:true},"asks again");
        var plan=await second.Session.PrepareFirstSync(default);Check.Equal((plan.Downloads.GetValueOrDefault("favourites"),plan.Downloads.GetValueOrDefault("history")),(1,1),"the summary");
        await second.Session.CommitFirstSync(plan,default);await first.Sync();
        Check.Equal((first.Store.Data.Favourites.Count,first.Store.Data.History.Count,second.Store.Data.Favourites.Count,second.Store.Data.History.Count),(1,1,1,1),"all still there");
        // Nothing to forget before the first sync.
        await second.Session.StartAgain(default);await second.Session.StartAgain(default);Check.That(second.Session.Status.NeedsFirstSync,"again");
    }

    [Test] internal static async Task ARestartKeepsEverything()
    {
        var (_,a,b)=await Two(s=>s.Favourite("One","https://one.example/"));
        a.Store.Favourite("Two","https://two.example/");await a.Session.Flush(default);a.Restart();a.Store.Edit(d=>d with{Favourites=d.Favourites.Where(f=>f.Title!="One").ToArray()});
        a.Restart();await Round(a,b);Check.Equal(b.Store.Favourites,"Two","an addition before and a deletion after a restart");
        Check.That(a.Session.Status is {SignedIn:true,NeedsFirstSync:false,LastSync:not null},"status");
        // A damaged state file is set aside; the first sync runs again and loses nothing.
        var text=File.ReadAllText(a.File);File.WriteAllText(a.File,text.Replace("\"state\":\"","\"state\":\"AAAA"));a.Restart();
        await Check.Fails(SyncError.NotSignedIn,a.Sync,"needs its first sync");Check.That(a.Session.Status.NeedsFirstSync,"first sync again");await a.Merge();Check.Equal(a.Store.Favourites,"Two","still there");
        Check.That(Directory.GetFiles(Path.GetDirectoryName(a.File)!,Path.GetFileNameWithoutExtension(a.File)+".damaged-*").Length==1,"set aside");
    }

    [Test] internal static async Task TurningOffDuringASyncWritesNothingBack()
    {
        var (server,a,_)=await Two(s=>s.Favourite("One","https://one.example/"));var reached=new TaskCompletionSource();var go=new TaskCompletionSource();
        server.Intercept=async (what,_)=>{if(what.StartsWith("GET /v2/records",StringComparison.Ordinal)){reached.TrySetResult();await go.Task;}return null;};
        var sync=a.Sync();await reached.Task;var queued=a.Sync();var off=a.Session.TurnOff();go.SetResult();
        foreach(var task in (Task[])[sync,queued])try{await task;Check.That(false,"should be stopped");}catch(OperationCanceledException){}
        await off;Check.That(!File.Exists(a.File)&&a.Secrets.Load()==null&&a.Session.Status.Link==null,"nothing left");Check.Equal(a.Store.Favourites,"One","local data stays");
    }

    [Test] internal static async Task HostileServersAreStopped()
    {
        var (server,a,_)=await Two(s=>s.Favourite("One","https://one.example/"));
        JsonObject Page(int count,long cursor,bool more)=>new(){["records"]=new JsonArray([..Enumerable.Range(0,count).Select(i=>(JsonNode)new JsonObject{["space"]="s",["collection"]="c",["id"]="i"+i,["nonce"]="",["ciphertext"]="",["deleted"]=false,["cursor"]=cursor})]),["cursor"]=cursor,["more"]=more,["bundleRevision"]=server.Revision,["oldest"]=0};
        void Answer(Func<string,JsonNode?> answer)=>server.Intercept=(what,_)=>Task.FromResult(what.StartsWith("GET /v2/records",StringComparison.Ordinal)&&answer(what) is {} page?FakeServer.Reply(200,page):null);
        long c=server.Cursor;
        Answer(_=>Page(0,++c,true));await Check.Fails(SyncError.BadResponse,a.Sync,"empty pages without end");
        Answer(_=>Page(1,server.Cursor,true));await Check.Fails(SyncError.BadResponse,a.Sync,"a cursor that stands still");
        Answer(_=>{var p=Page(1,server.Cursor+1,false);p["records"]![0]!["collection"]=new string('x',33);return p;});await Check.Fails(SyncError.BadResponse,a.Sync,"an overlong name");
        Answer(_=>new JsonObject{["records"]=5});await Check.Fails(SyncError.BadResponse,a.Sync,"another shape");
        Answer(_=>{var p=Page(0,server.Cursor,false);p["bundleRevision"]=server.Revision-1;return p;});if(server.Revision>1)await Check.Fails(SyncError.BundleRollback,a.Sync,"older keys");
        int asked=0;server.Intercept=(what,_)=>Task.FromResult(what=="POST /v2/records"?FakeServer.Reply(409,new JsonObject{["error"]="conflict",["bundleRevision"]=++asked}):null);
        a.Store.Favourite("Two","https://two.example/");await Check.Fails(SyncError.StaleBundle,a.Sync,"refusing the keys for ever");Check.That(asked<10,$"{asked} attempts");
        server.Intercept=(what,_)=>Task.FromResult(what=="POST /v2/records"?FakeServer.Error(507,"insufficient-storage","Full\u202E\n<b>"+new string('x',500)):null);
        var full=await Check.Fails(SyncError.Server,a.Sync,"full disk");Check.That(full.Message.Contains("out of space")&&full.Detail.Length<=160&&!full.Detail.Contains('\u202E')&&!full.LogText.Contains("xxx"),full.Message);
        server.Intercept=null;await a.Sync();Check.Equal(a.Store.Favourites,"One Two","unharmed");
        var limit=new SyncReadLimit(5);limit.Take(new([new("s","c","i",null,null,false)],1,true,1,0),0);
        await Check.Fails(SyncError.TooMuchData,()=>{limit.Take(new(Enumerable.Repeat(new SyncEnvelope("s","c","i",null,null,false),5).ToArray(),2,false,1,0),1);return Task.CompletedTask;},"too many records");
    }

    [Test] internal static async Task AServerCantDeleteReplayOrForge()
    {
        var (server,a,b)=await Two(s=>{s.Favourite("One","https://one.example/");s.Visit("https://v.example/",DateTimeOffset.UtcNow);s.Pin("https://p.example/");});
        var old=server.Records.ToDictionary();
        // Marked deleted, damaged, moved to another id or collection: nothing changes here.
        foreach(var (name,r) in old){
            server.Records[name]=r with{Deleted=true,Cursor=++server.Cursor};
            server.Records[name+"x"]=r with{Id=r.Id+"x",Cursor=++server.Cursor};
            server.Records[name+"y"]=r with{Collection="addresses",Id=Guid.NewGuid().ToString("D"),Cursor=++server.Cursor};
        }
        await b.Sync();Check.That(b.Session.Status.Skipped>=old.Count*3-3,$"{b.Session.Status.Skipped} refused");
        Check.Equal((b.Store.Favourites,b.Store.Data.History.Count,b.Store.Shared),("One",1,"*p.example"),"unchanged");
        // An older copy played back loses, and the newer one is sent again.
        foreach(var (name,r) in old)server.Records[name]=r with{Cursor=++server.Cursor};foreach(string name in server.Records.Keys.Except(old.Keys).ToArray())server.Records.Remove(name);
        b.Store.Edit(d=>d with{Favourites=[d.Favourites[0] with{Title="New"}]});var visit=b.Store.Data.History[0].Id;b.Store.Edit(d=>d with{History=[]});b.Session.HistoryDeleted([visit]);b.Store.Tabs(_=>[]);await Round(b,a);
        foreach(var (name,r) in old)if(r.Collection!="tabs")server.Records[name]=r with{Cursor=++server.Cursor};
        await Round(b,a,b);Check.Equal((a.Store.Favourites,a.Store.Data.History.Count,a.Store.Shared),("New",0,""),"replayed on a");Check.Equal((b.Store.Favourites,b.Store.Data.History.Count,b.Store.Shared),("New",0,""),"replayed on b");
        // Everything hidden, as after a restore from an empty backup: a full read deletes nothing and sends all of it again.
        server.Records.Clear();server.Oldest=server.Cursor+1000;server.Cursor+=1000;await Round(a,b);Check.Equal(a.Store.Favourites+b.Store.Favourites,"NewNew","kept");
        Check.That(server.Records.Values.Any(r=>r.Collection=="favourites"&&!r.Deleted)&&server.Records.Values.Any(r=>r.Collection=="history"&&r.Deleted),"sent again, deletions too");
    }

    [Test] internal static async Task StampsFarAheadAreRefusedAndTriedAgain()
    {
        var (server,a,b)=await Two();var keys=Keys(a);string id=Guid.NewGuid().ToString("D");
        Put(server,a.Space,keys,"favourites",id,Favourite("Future",Stamp(server.Now+48*3_600_000)));
        await a.Sync();Check.Equal((a.Store.Favourites,a.Session.Status.Skipped),("",1),"refused");
        a.Store.Favourite("Mine","https://mine.example/");await Round(a,b);
        var mine=Payload(server,keys,r=>r.Collection=="favourites"&&r.Id!=id);Check.That(SyncStamp.Parse(mine["changed"]!.Text)!.Value.Millis<server.Now+1000,"the clock didn't follow it");
        int before=server.Log.Count(l=>l.Contains("since=0"));await Round(a,a);int one=server.Log.Count(l=>l.Contains("since=0&limit=1000&space="))-before;Check.That(one<=1,"not a full read every time");
        // Two days later it is fine.
        server.Offset+=30*3_600_000;await a.Sync();Check.That(a.Store.Favourites.Contains("Future"),"taken once its time is near");
        Check.Equal(new SyncClock("d",Stamp(server.Now+48*3_600_000)).Tick(server.Now),new SyncStamp(server.Now,0,"d").ToString()[..14]+"0000-d","a stamp kept from a mistake isn't carried on");
    }

    [Test] internal static async Task AWrongClockIsNoticedWhenItIsPutRight()
    {
        var (server,a,b)=await Two();
        // This device's clock is two days behind: it refuses what the other one writes, until it is put right.
        b.Offset=-48*3_600_000;a.Store.Favourite("One","https://one.example/");await Round(a,b,b);Check.Equal(b.Store.Favourites,"","refused");
        b.Offset=0;await b.Sync();Check.Equal(b.Store.Favourites,"One","at once after the clock moved, not a day later");
    }

    [Test] internal static async Task RecordsMustNameTheirKey()
    {
        var (server,a,_)=await Two();var keys=Keys(a);string changed=Stamp(server.Now);
        SyncJson Reading(string? key,string url,int v=2)=>SyncJson.Of(("v",SyncJson.Of(v)),("changed",SyncJson.Of(changed)),("title",SyncJson.Of("R")),("url",SyncJson.Of(url)),("added",SyncJson.Of("2026-12-27T00:00:00Z")),("read",SyncJson.False)).With(("key",key==null?null:SyncJson.Of(key)));
        string Id(string key)=>keys.Id("readingList",key);
        Put(server,a.Space,keys,"readingList",Id("https://a.example/"),Reading(null,"https://a.example/"));
        Put(server,a.Space,keys,"readingList",Id("https://b.example/"),Reading(null,"https://b.example/",1));
        Put(server,a.Space,keys,"readingList",Id("https://c.example/"),Reading("https://d.example/","https://d.example/"));
        Put(server,a.Space,keys,"readingList",Id("https://e.example/"),Reading("https://e.example/","https://evil.example/"));
        Put(server,a.Space,keys,"favourites",Guid.NewGuid().ToString("D"),Favourite("Keyed",changed).With(("key",SyncJson.Of("x"))));
        Put(server,a.Space,keys,"settings",keys.Id("settings","privacy.gpc"),SyncJson.Of(("v",SyncJson.Of(2)),("changed",SyncJson.Of(changed)),("key",SyncJson.Of("startup.newTabs")),("value",SyncJson.Of("blankPage"))));
        Put(server,a.Space,keys,"readingList",Id("https://ok.example/"),Reading("https://ok.example/","https://ok.example/"));
        await a.Sync();Check.Equal(a.Session.Status.Skipped,6,"refused");Check.Same(a.Store.Data.ReadingList.Select(r=>r.Url),["https://ok.example/"],"only the right one");Check.Equal(a.Store.Data.Favourites.Count,0,"no favourite");
        foreach(var collection in (string[])["readingList","settings","profile","tabs"])foreach(var r in server.Records.Values.Where(r=>r.Collection==collection&&r.Cursor<server.Cursor-7)){
            var payload=SyncJson.Parse(keys.Open(new(r.Space,r.Collection,r.Id,r.Nonce,r.Ciphertext,r.Deleted))!)!;
            Check.That(payload["v"]!.Int==2&&payload["key"]?.Text is {} key&&keys.Id(collection,key)==r.Id,collection+" written with its key");
        }
    }

    [Test] internal static async Task UnknownFieldsAndCollectionsAreKept()
    {
        var (server,a,_)=await Two();var keys=Keys(a);string id=Guid.NewGuid().ToString("D");
        Put(server,a.Space,keys,"favourites",id,Favourite("X",Stamp(server.Now-1000)).With(("v",SyncJson.Of(3)),("icon",SyncJson.Of("star"))));
        Put(server,a.Space,keys,"passwords","p1",SyncJson.Of(("v",SyncJson.Of(2)),("changed",SyncJson.Of(Stamp(server.Now))),("secret",SyncJson.True)));
        await a.Sync();a.Store.Edit(d=>d with{Favourites=[d.Favourites[0] with{Title="Y"}]});await a.Sync();
        var written=Payload(server,keys,r=>r.Id==id);Check.Equal((written["title"]!.Text,written["icon"]?.Text,written["v"]!.Int),("Y","star",3L),"unknown field and version");
        // They also survive a change of keys, with the payload unchanged.
        await a.Session.ChangePassphrase(Device.Passphrase,"another good passphrase",[],default);await a.Sync();
        Check.That(Payload(server,Keys(a),r=>r.Collection=="passwords")["secret"]!.Flag==true,"unknown collection");
    }

    [Test] internal static async Task LargeRecordsWaitAndAreCounted()
    {
        var (server,a,b)=await Two();server.RecordBytes=5000;a.Restart();
        a.Store.Favourite("Big","https://big.example/"+new string('x',6000));a.Store.Favourite("Small","https://small.example/");await Round(a,b);
        Check.Equal((a.Session.Status.TooLarge,b.Store.Favourites),(1,"Small"),"waits");server.RecordBytes=262_144;a.Restart();await Round(a,b);Check.Equal(b.Store.Data.Favourites.Count,2,"goes once it fits");
    }

    // MARK: Signing in

    [Test] internal static async Task SigningInSaysWhatWentWrong()
    {
        var server=new FakeServer();using var a=await Device.First(server);using var b=new Device(server,"B");
        var wrong=await Check.Fails(SyncError.WrongSignIn,()=>b.SignIn("not the passphrase"),"wrong passphrase");Check.That(wrong.Message.Contains("needs an update"),"mentions the update");
        server.Intercept=(what,_)=>Task.FromResult(what=="POST /v2/sessions"?FakeServer.Error(421,"wrong-address"):null);await Check.Fails(SyncError.WrongAddress,()=>b.SignIn(),"421");
        Check.Equal(server.Log.Count(l=>l=="POST /v2/sessions"),2,"no second try at a wrong address");
        // One expired challenge is tried again, two are reported.
        int refuse=1,asked=0;server.Intercept=(what,_)=>{if(what=="POST /v2/sessions"&&asked++<refuse)return Task.FromResult<HttpResponseMessage?>(FakeServer.Error(409,"challenge"));return Task.FromResult<HttpResponseMessage?>(null);};
        await b.SignIn();Check.Equal(asked,2,"tried once more");refuse=99;asked=0;using var c=new Device(server,"C");await Check.Fails(SyncError.Challenge,()=>c.SignIn(),"twice");Check.Equal(asked,2,"and no more");
        // A challenge outside 16 to 256 bytes, weak parameters, a server without version 2.
        void Prelogin(int challenge,int memory,int salt=16)=>server.Intercept=(what,_)=>Task.FromResult(what=="POST /v2/prelogin"?FakeServer.Reply(200,new JsonObject{["kdf"]=new JsonObject{["salt"]=Convert.ToBase64String(new byte[salt]),["memory"]=memory,["iterations"]=3},["challenge"]=Convert.ToBase64String(new byte[challenge])}):null);
        Prelogin(15,65536);await Check.Fails(SyncError.BadResponse,()=>c.SignIn(),"short challenge");Prelogin(257,65536);await Check.Fails(SyncError.BadResponse,()=>c.SignIn(),"long challenge");
        Prelogin(56,8);await Check.Fails(SyncError.WeakParameters,()=>c.SignIn(),"weak");Prelogin(56,65536,8);await Check.Fails(SyncError.WeakParameters,()=>c.SignIn(),"short salt");
        server.Intercept=(what,_)=>Task.FromResult(what=="GET /v1/info"?FakeServer.Reply(200,new JsonObject{["server"]="s",["version"]="1",["protocol"]=new JsonArray(1),["registration"]="open",["limits"]=new JsonObject{["recordBytes"]=1,["batchRecords"]=1,["batchBytes"]=1,["accountBytes"]=1}}):null);
        int sent=server.Log.Count;await Check.Fails(SyncError.UnsupportedServer,()=>c.SignIn(),"version 1 only");Check.Equal(server.Log.Count,sent+1,"nothing else is sent");
        // The passphrase, or anything made from it but signatures, is never sent.
        Check.That(server.Bodies.All(x=>!x.Contains(Device.Passphrase)&&!x.Contains(Convert.ToBase64String(a.Secrets.Load()!.MasterKey))),"secrets stay");
        Check.That(server.Bodies.All(x=>!x.Contains("First PC")),"the device's own name is only in the encrypted record");
    }

    [Test] internal static async Task SigningInAgainKeepsTheLink()
    {
        var (server,a,b)=await Two(s=>s.Favourite("One","https://one.example/"));
        Check.That(b.Session.Status.Link!.InstallExtensions,"on by default");await b.Session.SetInstallExtensions(false,default);
        server.Devices.Remove(b.Id);await Check.Fails(SyncError.SignedOut,b.Sync,"signed out");Check.That(b.Session.Status is {SignedIn:false,Link.Space:not null},"link kept");
        b.Store.Favourite("Offline","https://offline.example/");
        // Another salt means another server's, or a passphrase changed elsewhere: nothing is sent until the user says so.
        byte[] salt=server.Salt;server.Salt=new byte[16];int sent=server.Log.Count(l=>l=="POST /v2/sessions");await Check.Fails(SyncError.PassphraseChanged,()=>b.SignIn(),"another salt");
        Check.Equal(server.Log.Count(l=>l=="POST /v2/sessions"),sent,"no proof sent");server.Salt=salt;
        await b.SignIn();Check.That(!b.Session.Status.NeedsFirstSync,"no second first sync");b.Restart();await b.Sync();Check.That(!b.Session.Status.Link!.InstallExtensions,"the choice about extensions stays");await Round(b,a);Check.That(a.Store.Favourites.Contains("Offline"),"goes on");
        // Keys older than the ones seen.
        await a.Session.ChangePassphrase(Device.Passphrase,"another good passphrase",[],default);await a.Sync();await Check.Fails(SyncError.SignedOut,b.Sync,"other devices are signed out");
        await b.SignIn("another good passphrase",true);await Round(b,a);
        server.Revision--;await Check.Fails(SyncError.BundleRollback,a.Sync,"rolled back");
    }

    [Test] internal static async Task APassphraseChangeIsCheckedHereAndSurvivesALostAnswer()
    {
        var (server,a,b)=await Two(s=>s.Favourite("One","https://one.example/"));int sent=server.Log.Count(l=>l=="POST /v2/account/passphrase");
        await Check.Fails(SyncError.WrongPassphrase,()=>a.Session.ChangePassphrase("wrong passphrase","another good passphrase",[b.Id],default),"wrong");Check.Equal(server.Devices.Count,2,"nobody removed");
        await Check.Fails(SyncError.WeakPassphrase,()=>a.Session.ChangePassphrase(Device.Passphrase,"short",[],default),"short");Check.Equal(server.Log.Count(l=>l=="POST /v2/account/passphrase"),sent,"nothing sent");
        // The server takes it, and the answer gets lost.
        bool lost=false;server.Intercept=async (what,body)=>{
            if(what!="POST /v2/account/passphrase"||lost)return null;
            lost=true;var stored=body!;server.PublicKey=Convert.FromBase64String(stored["publicKey"]!.GetValue<string>());server.Salt=Convert.FromBase64String(stored["kdf"]!["salt"]!.GetValue<string>());
            server.BundleNonce=Convert.FromBase64String(stored["bundle"]!["nonce"]!.GetValue<string>());server.BundleCiphertext=Convert.FromBase64String(stored["bundle"]!["ciphertext"]!.GetValue<string>());server.Revision++;server.Devices.Remove(b.Id);
            await Task.Yield();throw new HttpRequestException("lost");
        };
        await Check.Fails(SyncError.Transport,()=>a.Session.ChangePassphrase(Device.Passphrase,"another good passphrase",[],default),"lost");a.Restart();a.Store.Favourite("Two","https://two.example/");
        await a.Sync();await b.SignIn("another good passphrase",true);await b.Sync();Check.Equal(b.Store.Data.Favourites.Count,2,"both go on with the new one");
        Check.That(!Keys(a).Rotating&&!Keys(b).Rotating,"and the keys changed");
    }

    // MARK: Changing the keys (3.5)

    [Test] internal static async Task RemovingADeviceChangesTheKeys()
    {
        var server=new FakeServer();using var a=await Device.First(server,s=>{s.Favourite("One","https://one.example/");s.Visit("https://v.example/",DateTimeOffset.UtcNow);s.Pin("https://p.example/");s.Edit(d=>d with{ReadingList=[new("R","https://r.example/",false,DateTimeOffset.UtcNow)]});});
        using var b=await Device.Joined(server,"B");using var c=await Device.Joined(server,"C");c.Store.Edit(d=>d with{Tabs=[[new("C","https://c.example/",false,DateTimeOffset.UtcNow)]]});await Round(c,a,b);
        a.Store.Edit(d=>d with{Favourites=[]});await Round(a,b);
        var old=Keys(a);var stolen=server.Records.ToDictionary();var stampBefore=Payload(server,old,r=>r.Collection=="readingList")["changed"]!.Text;
        await a.Session.RemoveDevice(c.Id,default);Check.That(Keys(a).Rotating&&Bundle(a).Rotation(a.Space).Device==a.Id,"started at once");
        await a.Sync();var now=Keys(a);Check.That(!now.Rotating&&!now.DataKey.SequenceEqual(old.DataKey)&&!now.IdKey.SequenceEqual(old.IdKey),"both keys are new");
        foreach(var r in server.Records.Values){var e=new SyncEnvelope(r.Space,r.Collection,r.Id,r.Nonce,r.Ciphertext,r.Deleted);Check.That(now.Open(e)!=null&&old.Open(e)==null,"everything is sealed again: "+r.Collection);}
        var reading=Payload(server,now,r=>r.Collection=="readingList"&&!r.Deleted);Check.Equal(reading["changed"]!.Text,stampBefore,"same stamp");Check.That(server.Records.Values.Any(r=>r.Collection=="readingList"&&r.Deleted),"a void record at the old id");
        // The other device moves what it has saved and doesn't send it as new.
        int records=server.Records.Count;var report=await b.Sync();Check.That(!Keys(b).Rotating,"has the keys");Check.Equal(server.Records.Count,records,"nothing twice");Check.Equal(report.Sent,0,"nothing counted as changed");
        Check.Equal((b.Store.Favourites,b.Store.Data.History.Count,b.Store.Data.ReadingList.Count,b.Store.Shared),("",1,1,"*p.example"),"nothing lost");Check.Equal((await b.Session.OtherDevices(default)).Count,0,"the removed device's tabs are gone");
        await Check.Fails(SyncError.SignedOut,c.Sync,"removed");
        // The removed device writes with the keys it had, with the server's help: refused.
        long cursor=server.Cursor;string id=Guid.NewGuid().ToString("D");Put(server,a.Space,old,"favourites",id,Favourite("Forged",Stamp(server.Now)));foreach(var (name,r) in stolen)server.Records[name]=r with{Cursor=++server.Cursor};
        await Round(a,b);Check.Equal(a.Store.Favourites+b.Store.Favourites,"","forged and old records are refused");Check.Equal(a.Store.Data.History.Count,1,"history");
        // It works on: changes still travel.
        a.Store.Favourite("After","https://after.example/");b.Store.Edit(d=>d with{ReadingList=[]});await Round(a,b,a);Check.Equal((b.Store.Favourites,a.Store.Data.ReadingList.Count),("After",0),"after");
    }

    [Test] internal static async Task ForgedRecordsAreEmptiedInARotation()
    {
        var (server,a,b)=await Two(s=>s.Favourite("One","https://one.example/"));var old=Keys(a);string forged=Guid.NewGuid().ToString("D");
        // Written with the old keys after the removal, before the records were sealed again: opens, but no device knows it.
        await a.Session.RemoveDevice(Guid.NewGuid().ToString("D"),default);
        Put(server,a.Space,old,"favourites",forged,Favourite("Forged",Stamp(server.Now)));Put(server,a.Space,old,"settings",old.Id("settings","startup.newTabs"),SyncJson.Of(("v",SyncJson.Of(2)),("changed",SyncJson.Of(Stamp(server.Now))),("key",SyncJson.Of("startup.newTabs")),("value",SyncJson.Of("blankPage"))));
        server.Records[$"{a.Space}/favourites/zz"]=new(a.Space,"favourites","zz",new byte[12],new byte[40],false,++server.Cursor);
        await a.Sync();Check.Equal(a.Store.Favourites,"One","not applied");var one=Payload(server,Keys(a),r=>r.Id==forged);Check.That(one["void"]!.Flag==true&&one["deleted"]!.Flag==true&&one["v"]!.Int==2&&one["key"]==null,"void");
        Check.That(Payload(server,Keys(a),r=>r.Id=="zz")["void"]!.Flag==true,"one that opens with no key too");
        await Round(b,a,b);Check.Equal(b.Store.Favourites+b.Store.Setting("startup.newTabs"),"One\"startPage\"","nor on the other device");
    }

    [Test] internal static async Task VoidRecordsDeleteNothing()
    {
        var (server,a,_)=await Two(s=>s.Favourite("One","https://one.example/"));var keys=Keys(a);string id=a.Store.Data.Favourites[0].Id.ToString("D");string future=Stamp(server.Now+20*3_600_000);
        Put(server,a.Space,keys,"favourites",id,SyncJson.Of(("v",SyncJson.Of(2)),("changed",SyncJson.Of(future)),("deleted",SyncJson.True),("void",SyncJson.True)));await a.Sync();Check.Equal(a.Store.Favourites,"One","kept");
        a.Store.Favourite("Two","https://two.example/");await a.Sync();Check.That(string.CompareOrdinal(Payload(server,keys,r=>r.Collection=="favourites"&&r.Id!=id)["changed"]!.Text,future)<0,"its stamp isn't learnt");
        // In a full read it counts as absent.
        server.Oldest=server.Cursor+1;server.Cursor+=2;await a.Sync();Check.Equal(Payload(server,keys,r=>r.Id==id)["title"]?.Text,"One","sent again");
    }

    [Test] internal static async Task ARestartInTheMiddleOfARotation()
    {
        // Stopped at every request in turn, the device's removal itself included: its answer may have got lost.
        await EveryStop(async stop=>{
            var (server,a,b)=await Two(s=>{s.Favourite("One","https://one.example/");s.Set("startup.newTabs",SyncJson.Of("blankPage"));s.Edit(d=>d with{ReadingList=[new("R","https://r.example/",false,DateTimeOffset.UtcNow)]});});
            server.PageSize=3;server.BatchRecords=4;var old=Keys(a);int count=0;bool stopped=false;
            server.Intercept=(what,_)=>++count==stop?throw new HttpRequestException("stopped"):Task.FromResult<HttpResponseMessage?>(null);
            try{await a.Session.RemoveDevice(Guid.NewGuid().ToString("D"),default);await a.Sync();}catch(SyncException){stopped=true;}
            server.Intercept=null;a.Restart();b.Store.Favourite("Meanwhile","https://m.example/");await Round(b,a,a,b,a);
            var keys=Keys(a);Check.That(!keys.Rotating&&!keys.DataKey.SequenceEqual(old.DataKey),$"stop {stop}: finished");
            Check.Equal((a.Store.Data.Favourites.Count,b.Store.Data.Favourites.Count,b.Store.Data.ReadingList.Count,b.Store.Setting("startup.newTabs")),(2,2,1,"\"blankPage\""),$"stop {stop}: nothing lost");
            Check.That(server.Records.Values.All(r=>keys.Open(new(r.Space,r.Collection,r.Id,r.Nonce,r.Ciphertext,r.Deleted))!=null),$"stop {stop}: all sealed again");
            if(!stopped)Check.That(stop>8,"stopped in several places");return stopped;
        });
    }

    [Test] internal static async Task WhoFinishesARotation()
    {
        var (server,a,b)=await Two(s=>s.Favourite("One","https://one.example/"));
        // `a` starts and goes away before finishing.
        await a.Session.RemoveDevice(Guid.NewGuid().ToString("D"),default);b.Store.Favourite("Two","https://two.example/");await b.Sync();Check.That(b.Session.Status.Rotating,"waits");
        var next=Keys(b);Check.That(next.Open(server.Records.Values.Where(r=>r.Collection=="favourites").Select(r=>new SyncEnvelope(r.Space,r.Collection,r.Id,r.Nonce,r.Ciphertext,r.Deleted)).Last())!=null,"its own change goes with the next key");
        server.Offset+=14*60_000;await b.Sync();Check.That(b.Session.Status.Rotating,"after 14 minutes too");server.Offset+=2*60_000;await b.Sync();Check.That(!b.Session.Status.Rotating,"after 16 it finishes");
        await Round(a,b);Check.Equal(a.Store.Data.Favourites.Count,2,"nothing lost");
        // A device that was away for more than a day lets others go first, for 24 hours.
        server.Offset+=2*86_400_000;await a.Session.RemoveDevice(Guid.NewGuid().ToString("D"),default);server.Offset+=20*60_000;await b.Sync();Check.That(b.Session.Status.Rotating,"was away");
        b.Restart();server.Offset+=60*60_000;await b.Sync();Check.That(b.Session.Status.Rotating,"still, after a restart");server.Offset+=24*3_600_000;await b.Sync();Check.That(!b.Session.Status.Rotating,"after a day");
        // The named device finishes at once when it is back.
        await a.Session.RemoveDevice(Guid.NewGuid().ToString("D"),default);await a.Sync();Check.That(!a.Session.Status.Rotating,"the named device");
    }

    [Test] internal static async Task ANewRemovalNeverReusesPendingKeys()
    {
        var (server,a,b)=await Two(s=>s.Favourite("One","https://one.example/"));await a.Session.RemoveDevice(Guid.NewGuid().ToString("D"),default);b.Store.Favourite("Two","https://two.example/");await b.Sync();var first=Keys(a);
        await a.Session.RemoveDevice(Guid.NewGuid().ToString("D"),default);var second=Keys(a);
        Check.That(!second.DataKeyNext!.SequenceEqual(first.DataKeyNext!)&&!second.IdKeyNext!.SequenceEqual(first.IdKeyNext!)&&second.DataKeysOld.Single().SequenceEqual(first.DataKeyNext!),"fresh keys, the old one kept for step 2");
        await Round(a,b,a);Check.Equal((a.Store.Data.Favourites.Count,b.Store.Data.Favourites.Count),(2,2),"nothing lost");
        var bundle=SyncKeyBundle.Empty().AddSpace(out string space);for(int i=0;i<20;i++)bundle=bundle.StartRotation("d",space,1);Check.Equal(bundle.Spaces[space].DataKeysOld.Count,16,"at most 16");
        Check.That(bundle.Rotation(space).Device=="d"&&SyncKeyBundle.Empty().AddSpace(out space).StartRotation("d",null,1).Rotation(space).Device==null,"named only in the linked space");
        var broken=SyncJson.Parse(bundle.Plaintext)!;var one=broken["spaces"]!.Fields!.Single();
        Check.Equal(SyncKeyBundle.Read(broken.With(("spaces",SyncJson.Of((one.Key,one.Value.With(("idKeyNext",null)))))).Canonical()).Spaces.Count,0,"never one next key without the other");
    }

    [Test] internal static async Task JoiningWaitsForARotation()
    {
        var (server,a,b)=await Two(s=>s.Favourite("One","https://one.example/"));await a.Session.RemoveDevice(b.Id,default);
        using var c=new Device(server,"C");await c.SignIn();var space=(await c.Session.Spaces(default)).Single();Check.Equal(space.Name,"Personal","the name shows meanwhile");await c.Session.LinkSpace(space.Id,default);
        await Check.Fails(SyncError.JoinMustWait,()=>c.Session.PrepareFirstSync(default),"waits");server.Offset+=30*86_400_000L;await Check.Fails(SyncError.JoinMustWait,()=>c.Session.PrepareFirstSync(default),"however long");
        // No other device is left, and the user says so.
        c.Restart();await c.Session.FinishAsOnlyDevice(default);await c.Merge();Check.Equal((c.Store.Favourites,c.Session.Status.Rotating),("One",false),"finished alone");
        // Between the summary and the go-ahead the keys change: the summary has to be made again.
        using var d=new Device(server,"D");await d.SignIn();await d.Session.LinkSpace(space.Id,default);var plan=await d.Session.PrepareFirstSync(default);
        await c.Session.RemoveDevice(Guid.NewGuid().ToString("D"),default);await c.Sync();await d.Session.Spaces(default);await Check.Fails(SyncError.PlanOutdated,()=>d.Session.CommitFirstSync(plan,default),"outdated");await d.Merge();Check.Equal(d.Store.Favourites,"One","again");
    }

    [Test] internal static async Task Version1RecordsGetTheirKeyInARotation()
    {
        // An account just moved from version 1, whose other devices are gone: records without `key`, sealed with the old keys.
        var (server,a,b)=await Two();var keys=Keys(a);string changed=Stamp(server.Now-5000,"old-device");
        foreach(string name in server.Records.Keys.ToArray())server.Records.Remove(name);
        SyncJson V1(params (string,SyncJson)[] fields)=>SyncJson.Of([("v",SyncJson.Of(1)),("changed",SyncJson.Of(changed)),..fields]);
        Put(server,a.Space,keys,"readingList",keys.Id("readingList","https://r.example/"),V1(("title",SyncJson.Of("R")),("url",SyncJson.Of("https://r.example")),("added",SyncJson.Of("2026-12-13T03:15:00Z")),("read",SyncJson.True)));
        Put(server,a.Space,keys,"settings",keys.Id("settings","startup.newTabs"),V1(("value",SyncJson.Of("blankPage"))));Put(server,a.Space,keys,"settings",keys.Id("settings","unheard.of"),V1(("value",SyncJson.True)));
        Put(server,a.Space,keys,"profile",keys.Id("profile","profile"),V1(("name",SyncJson.Of("Old"))));Put(server,a.Space,keys,"favourites",Guid.NewGuid().ToString("D"),V1(("title",SyncJson.Of("F")),("url",SyncJson.Of("https://f.example/")),("folder",SyncJson.Of("")),("position",SyncJson.Of("V"))));
        Put(server,a.Space,keys,"readingList",keys.Id("readingList","https://gone.example/"),V1(("deleted",SyncJson.True)));
        await a.Session.RemoveDevice(b.Id,default);
        using var c=new Device(server,"C");await c.SignIn();await c.Session.LinkSpace(a.Space,default);await c.Session.FinishAsOnlyDevice(default);
        var now=Keys(c);var setting=Payload(server,now,r=>r.Id==now.Id("settings","startup.newTabs"));Check.Equal((setting["v"]!.Int,setting["key"]!.Text,setting["changed"]!.Text),(2L,"startup.newTabs",changed),"a setting");
        var reading=Payload(server,now,r=>r.Id==now.Id("readingList","https://r.example/"));Check.Equal((reading["key"]!.Text,reading["read"]!.Flag),("https://r.example/",true),"a Reading List item");
        Check.That(Payload(server,now,r=>r.Id==keys.Id("settings","unheard.of"))["void"]!.Flag==true,"an unknown setting is emptied");
        var gone=Payload(server,now,r=>r.Id==keys.Id("readingList","https://gone.example/"));Check.That(gone["void"]==null&&gone["deleted"]!.Flag==true&&gone["v"]!.Int==1,"a deletion that can't say what stays where it is");
        await c.Merge();Check.Equal((c.Store.Favourites,c.Store.Data.ReadingList.Count,c.Store.Setting("startup.newTabs"),c.Store.Data.ProfileName),("F",1,"\"blankPage\"","Old"),"first sync");
    }

    [Test] internal static async Task DeletionsLeftAtOldIdsApplyAfterARotation()
    {
        var (server,a,b)=await Two(s=>s.Edit(d=>d with{ReadingList=[new("R","https://r.example/",false,DateTimeOffset.UtcNow)]}));var old=Keys(a);string id=old.Id("readingList","https://r.example/");
        await a.Session.RemoveDevice(Guid.NewGuid().ToString("D"),default);await a.Sync();
        // As a device that knew only a version 1 tombstone leaves it (step 2), read by `b` in the full resync it owes (step 4).
        Put(server,a.Space,Keys(a),"readingList",id,SyncJson.Of(("v",SyncJson.Of(1)),("changed",SyncJson.Of(Stamp(server.Now+1000))),("deleted",SyncJson.True)));
        await b.Sync();Check.Equal(b.Store.Data.ReadingList.Count,0,"applied to the item's new id");
    }

    [Test] internal static async Task AFailingOrOversizedRotationHoldsNothingUp()
    {
        var (server,a,b)=await Two(s=>{s.Favourite("One","https://one.example/");s.Favourite("Big","https://big.example/"+new string('x',3000));});
        await a.Session.RemoveDevice(Guid.NewGuid().ToString("D"),default);a.Store.Favourite("Two","https://two.example/");
        server.Intercept=(what,_)=>Task.FromResult(what=="PUT /v2/bundle"?FakeServer.Error(503,"unavailable"):null);await Check.Fails(SyncError.RotationUnfinished,a.Sync,"said afterwards");server.Intercept=null;
        await b.Sync();Check.That(b.Store.Favourites.Contains("Two"),"the change went out");
        // The server lowered its limit: the record is emptied there, kept here and counted.
        server.RecordBytes=2000;a.Restart();await a.Session.RemoveDevice(Guid.NewGuid().ToString("D"),default);await a.Sync();Check.That(!a.Session.Status.Rotating&&a.Store.Favourites.Contains("Big")&&a.Session.Status.TooLarge==1,"kept and counted");
        await b.Sync();Check.That(b.Store.Favourites.Contains("Big"),"and on the other device");
        // A write by another device while sealing again is never replaced.
        server.RecordBytes=262_144;await Round(a,b);bool once=false;server.Offset+=1000;
        server.Intercept=async (what,body)=>{if(what=="POST /v2/records"&&!once&&body!["records"]!.AsArray().Any(r=>r!["ifCursor"]!=null)){once=true;b.Store.Edit(d=>d with{Favourites=d.Favourites.Select(f=>f.Title=="One"?f with{Title="Renamed"}:f).ToArray()});await b.Sync();}return null;};
        a.Restart();await a.Session.RemoveDevice(Guid.NewGuid().ToString("D"),default);await a.Sync();server.Intercept=null;await Round(a,b);Check.That(once&&a.Store.Favourites.Contains("Renamed")&&b.Store.Favourites.Contains("Renamed"),"kept: "+a.Store.Favourites);
    }

    [Test] internal static async Task KnownRecordsAreOnlyTheLatestOnes()
    {
        var (server,a,_)=await Two(s=>s.Favourite("One","https://one.example/"));var old=Keys(a);string id=a.Store.Data.Favourites[0].Id.ToString("D");var before=server.Records[$"{a.Space}/favourites/{id}"];
        a.Store.Edit(d=>d with{Favourites=[d.Favourites[0] with{Title="Two"}]});await a.Sync();
        // The server puts the earlier version back before the keys change: it isn't known any more.
        server.Records[$"{a.Space}/favourites/{id}"]=before with{Cursor=++server.Cursor};long limit=server.Cursor;server.Shows=r=>r.Cursor!=limit;
        await a.Session.RemoveDevice(Guid.NewGuid().ToString("D"),default);server.Shows=_=>true;await a.Sync();
        Check.Equal(Payload(server,Keys(a),r=>r.Id==id)["title"]?.Text,"Two","the latest one is back");Check.That(old.IdKey.Length==32,"");
    }

    [Test] internal static async Task TheHelloToTheServerIsAProperProof()
    {
        // The fake server checks address, challenge and signature; here that they are what the connection says.
        var server=new FakeServer();JsonNode? proof=null;server.Intercept=(what,body)=>{if(what=="POST /v2/accounts")proof=body!["proof"]!.DeepClone();return Task.FromResult<HttpResponseMessage?>(null);};using var a=await Device.First(server);
        Check.Equal((proof!["host"]!.GetValue<string>(),proof["spki"]!.GetValue<string>()),("sync.test:8443",Convert.ToBase64String(FakeServer.Spki)),"proof");
        Check.That(server.Challenges==1,"one challenge");
    }

    [Test] internal static async Task TwoSpacesNeverMix()
    {
        var server=new FakeServer();using var a=await Device.First(server,s=>s.Favourite("Home","https://home.example/"));using var b=new Device(server,"B");b.Store.Favourite("Work","https://work.example/");
        await b.SignIn();await b.Session.LinkNewSpace(default);await b.Merge();await Round(a,b);Check.Equal((a.Store.Favourites,b.Store.Favourites),("Home","Work"),"apart");Check.Equal((await a.Session.Spaces(default)).Count,2,"two spaces");
        a.Session.SpacesLinkedElsewhere=()=>new HashSet<string>{b.Space};await Check.Fails(SyncError.SpaceInUse,()=>a.Session.LinkSpace(b.Space,default),"one profile per space");
        // A passphrase change by `a` changes the keys of both; `b` goes on at once with its own, since none is named there.
        await a.Session.ChangePassphrase(Device.Passphrase,"another good passphrase",[],default);await a.Sync();await b.SignIn("another good passphrase",true);await b.Sync();Check.That(!b.Session.Status.Rotating&&b.Store.Favourites=="Work","finished without waiting");
    }

    [Test] internal static async Task AWaitingSyncCanBeCancelled()
    {
        var (server,a,_)=await Two();var go=new TaskCompletionSource();server.Intercept=async (_,_)=>{await go.Task;return null;};var first=a.Sync();using var stop=new CancellationTokenSource();
        var second=a.Session.Sync(true,stop.Token);stop.Cancel();try{await second;Check.That(false,"cancelled");}catch(OperationCanceledException){}
        go.SetResult();await first;
    }

    // MARK: Defects a review found in Saker for macOS

    [Test] internal static async Task ARemovalWhoseAnswerIsLostStillChangesTheKeys()
    {
        var (server,a,b)=await Two();var old=Keys(a);
        server.Intercept=(what,_)=>{if(!what.StartsWith("DELETE /v2/devices",StringComparison.Ordinal))return Task.FromResult<HttpResponseMessage?>(null);server.Devices.Remove(b.Id);throw new HttpRequestException("lost");};
        await Check.Fails(SyncError.Transport,()=>a.Session.RemoveDevice(b.Id,default),"lost");server.Intercept=null;a.Restart();await a.Sync();
        Check.That(!Keys(a).Rotating&&!Keys(a).DataKey.SequenceEqual(old.DataKey)&&!Keys(a).IdKey.SequenceEqual(old.IdKey),"changed all the same");
        // One the server refused changes nothing.
        old=Keys(a);server.Intercept=(what,_)=>Task.FromResult(what.StartsWith("DELETE /v2/devices",StringComparison.Ordinal)?FakeServer.Error(429,"rate-limited"):null);
        await Check.Fails(SyncError.Server,()=>a.Session.RemoveDevice(Guid.NewGuid().ToString("D"),default),"refused");server.Intercept=null;Check.That(!a.Session.Status.Link!.RotationPending,"not pending");
        await a.Sync();Check.That(Keys(a).DataKey.SequenceEqual(old.DataKey),"the keys stay");
    }

    [Test] internal static async Task APassphraseChangeDuringARotation()
    {
        // The first rotation is stopped at each request in turn, then the passphrase changes, and with it the keys once more.
        await EveryStop(async stop=>{
            var (server,a,b)=await Two(s=>{s.Favourite("One","https://one.example/");s.Set("startup.newTabs",SyncJson.Of("blankPage"));s.Edit(d=>d with{ReadingList=[new("R","https://r.example/",false,DateTimeOffset.UtcNow)]});});
            server.PageSize=3;server.BatchRecords=4;await a.Session.RemoveDevice(Guid.NewGuid().ToString("D"),default);var first=Keys(a);
            // The other device's change goes with the keys of the unfinished rotation.
            b.Store.Favourite("Between","https://b.example/");await b.Sync();
            int count=0;bool stopped=false;server.Intercept=(_,_)=>++count==stop?throw new HttpRequestException("stopped"):Task.FromResult<HttpResponseMessage?>(null);
            try{await a.Sync();}catch(SyncException){stopped=true;}
            server.Intercept=null;a.Restart();await a.Session.ChangePassphrase(Device.Passphrase,"another good passphrase",[],default);a.Restart();
            await a.Sync();await b.SignIn("another good passphrase",true);await Round(b,a,b);
            var keys=Keys(a);Check.That(!keys.Rotating&&!keys.DataKey.SequenceEqual(first.DataKeyNext!)&&!keys.IdKey.SequenceEqual(first.IdKeyNext!),$"stop {stop}: newer keys than the unfinished ones");
            foreach(var d in (Device[])[a,b])Check.Equal((d.Store.Data.Favourites.Count,d.Store.Data.ReadingList.Count,d.Store.Setting("startup.newTabs")),(2,1,"\"blankPage\""),$"stop {stop}: nothing lost");
            Check.That(server.Records.Values.All(r=>keys.Open(new(r.Space,r.Collection,r.Id,r.Nonce,r.Ciphertext,r.Deleted))!=null),$"stop {stop}: all sealed again");
            if(!stopped)Check.That(stop>5,"stopped in several places");return stopped;
        });
    }

    [Test] internal static async Task ADamagedCopyIsReplacedByAGoodOne()
    {
        var now=DateTimeOffset.UtcNow;var (server,a,_)=await Two(s=>{s.Favourite("One","https://one.example/");s.Visit("https://v.example/",now);s.Edit(d=>d with{ReadingList=[new("R","https://r.example/",false,now)]});});
        var keys=Keys(a);string favourite=a.Store.Data.Favourites[0].Id.ToString("D"),visit=a.Store.Data.History[0].Id.ToString("D"),reading=keys.Id("readingList","https://r.example/"),newer=Guid.NewGuid().ToString("D");
        // Sealed properly, but not to the rules: no stamp, a key that isn't its own, a time that isn't one.
        Put(server,a.Space,keys,"favourites",favourite,SyncJson.Of(("v",SyncJson.Of(2)),("title",SyncJson.Of("Bad"))));
        Put(server,a.Space,keys,"readingList",reading,SyncJson.Of(("v",SyncJson.Of(2)),("changed",SyncJson.Of(Stamp(server.Now))),("key",SyncJson.Of("https://x.example/")),("url",SyncJson.Of("https://x.example/"))));
        Put(server,a.Space,keys,"history",visit,SyncJson.Of(("v",SyncJson.Of(2)),("changed",SyncJson.Of(Stamp(server.Now))),("url",SyncJson.Of("https://v.example/")),("visited",SyncJson.Of("never"))));
        // In a format of the future: left alone, however often everything is read.
        string profile=keys.Id("profile","profile");Put(server,a.Space,keys,"profile",profile,SyncJson.Of(("v",SyncJson.Of(9)),("changed",SyncJson.Of("some other kind of stamp"))));long untouched=server.Cursor;
        for(int i=0;i<3;i++){server.Oldest=server.Cursor+1;server.Cursor+=2;await a.Sync();}
        Check.Equal(Payload(server,keys,r=>r.Id==favourite)["title"]?.Text,"One","the favourite");Check.Equal(Payload(server,keys,r=>r.Id==reading)["url"]?.Text,"https://r.example/","the Reading List item");
        Check.That(SyncText.Date(Payload(server,keys,r=>r.Id==visit)["visited"]?.Text)!=null,"the visit");Check.Equal(server.Records[$"{a.Space}/profile/{profile}"].Cursor,untouched,"a newer format stays");
        Check.Equal((a.Store.Favourites,a.Store.Data.History.Count,a.Store.Data.ReadingList.Count),("One",1,1),"unharmed here");server.Oldest=server.Cursor+1;server.Cursor+=2;Check.Equal((await a.Sync()).Sent,0,"and it ends there");
        Check.That(newer!=favourite,"");
    }

    [Test] internal static async Task ChangesWhileSignedOutCount()
    {
        foreach(string how in (string[])["at once","saved","restarted"]){
            var (server,a,b)=await Two(s=>{s.Pin("https://one.example/");s.Pin("https://two.example/");});
            server.Devices.Remove(b.Id);await Check.Fails(SyncError.SignedOut,b.Sync,"signed out");
            if(how=="restarted"){b.Restart();await Check.Fails(SyncError.SignedOut,b.Sync,"still");}
            b.Store.Tabs(t=>[t[1]]);
            // The app tries, saves on closing, or has no time for either before the user signs in.
            if(how=="saved")await b.Session.Flush(default);if(how=="restarted"){await Check.Fails(SyncError.SignedOut,b.Sync,"tries");b.Restart();}
            await b.SignIn();await Round(b,a);Check.Equal(a.Store.Shared+b.Store.Shared,"*two.example*two.example",how);
        }
    }

    [Test] internal static async Task AnotherVersionsAccountIsSignedOut()
    {
        var (server,a,_)=await Two();server.Intercept=(_,_)=>Task.FromResult<HttpResponseMessage?>(FakeServer.Error(403,"wrong-version"));
        await Check.Fails(SyncError.SignedOut,a.Sync,"signed out");Check.That(a.Session.Status is {SignedIn:false,Link.Space:not null},"the link is kept");
    }
}
