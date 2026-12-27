using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.RegularExpressions;

namespace SakerBrowser.SyncTests;

// The real server (saker-sync-server) on a free port of this device, with its own data folder.
internal sealed class RealServer : IAsyncDisposable
{
    internal static string? Binary;
    private readonly string folder=Directory.CreateTempSubdirectory("saker-sync-server").FullName;private readonly int port=FreePort();private Process? process;
    internal SyncServerAddress Address=new(new("https://invalid/"));

    private static int FreePort(){using var probe=new TcpListener(IPAddress.Loopback,0);probe.Start();return ((IPEndPoint)probe.LocalEndpoint).Port;}
    private Process Run(params string[] arguments)
    {
        var start=new ProcessStartInfo(Binary!){RedirectStandardOutput=true,RedirectStandardError=true,UseShellExecute=false};
        foreach(string a in arguments)start.ArgumentList.Add(a);
        start.Environment["SAKER_SYNC_ADDR"]="127.0.0.1:"+port;start.Environment["SAKER_SYNC_DATA"]=folder;return Process.Start(start)!;
    }
    internal static async Task<RealServer> Start(){var server=new RealServer();await server.Up();return server;}
    internal async Task Up()
    {
        process=Run("serve","--data",folder);_=process.StandardOutput.ReadToEndAsync();_=process.StandardError.ReadToEndAsync();var url=new Uri($"https://127.0.0.1:{port}/");
        for(int i=0;;i++){
            try{Address=new(url,(await SyncClient.Inspect(url,default)).Certificate.Pin);return;}catch(SyncException) when(i<100){await Task.Delay(100);}
        }
    }
    internal async Task Down(){if(process==null)return;process.Kill();await process.WaitForExitAsync();process=null;}
    internal async Task<string> Invite()
    {
        using var run=Run("invite","create","--data",folder);string text=await run.StandardOutput.ReadToEndAsync();await run.WaitForExitAsync();
        return Regex.Match(text,"[A-Z0-9]{4}(-[A-Z0-9]{4}){3}") is {Success:true} code?code.Value:throw new InvalidOperationException("no invite: "+text+await run.StandardError.ReadToEndAsync());
    }
    public async ValueTask DisposeAsync(){await Down();
        // Windows lets go of an ended process's files a moment later.
        for(int i=0;;i++)try{Directory.Delete(folder,true);return;}catch(IOException) when(i<50){await Task.Delay(100);}
    }
}

internal static class ServerTests
{
    private static async Task<Device> First(RealServer server,Action<TestStore>? before=null)
    {
        var device=new Device(null,"First");before?.Invoke(device.Store);await device.Session.CreateAccount(server.Address,"Alex",await server.Invite(),Device.Passphrase,"First PC","PC",default);await device.Merge();return device;
    }
    private static async Task<Device> Joined(RealServer server,string name,Action<TestStore>? before=null,string passphrase=Device.Passphrase)
    {
        var device=new Device(null,name);before?.Invoke(device.Store);await SignIn(server,device,passphrase);
        await device.Session.LinkSpace((await device.Session.Spaces(default))[0].Id,default);await device.Merge();return device;
    }
    private static Task SignIn(RealServer server,Device device,string passphrase=Device.Passphrase,bool changed=false)=>device.Session.SignIn(server.Address,"alex",passphrase,device.Name+" PC","PC",changed,default);
    private static async Task Round(params Device[] devices){foreach(var d in devices)await d.Sync();}

    [Test] internal static async Task ThreeDevicesEverythingAndARotation()
    {
        await using var server=await RealServer.Start();var now=DateTimeOffset.UtcNow;
        using var a=await First(server,s=>{
            s.Favourite("One","https://one.example/");s.Visit("https://v.example/",now.AddHours(-1));s.Pin("https://p.example/","#d93025");s.Group("Trip","https://t.example/");s.Set("startup.newTabs",SyncJson.Of("blankPage"));
            s.Edit(d=>d with{ProfileName="Work",ReadingList=[new("R","https://r.example/",false,now)],Addresses=[new(Guid.NewGuid(),City:"Utrecht")],Extensions=[new("a@b.c","Add-on",true,["storage"])],Tabs=[[new("T","https://tab.example/",false,now)]]});
        });
        using var b=await Joined(server,"Second");using var c=await Joined(server,"Third");await Round(a,b,c);
        foreach(var d in (Device[])[b,c]){
            Check.Equal((d.Store.Favourites,d.Store.Data.History.Count,d.Store.Shared,d.Store.Setting("startup.newTabs"),d.Store.Data.ProfileName),("One",1,"*p.example Trip:t.example","\"blankPage\"","Work"),d.Name);
            Check.Equal((d.Store.Data.ReadingList.Count,d.Store.Data.Addresses![0].City,(await d.Session.Offers(default)).Count,(await d.Session.OtherDevices(default)).Count),(1,"Utrecht",1,1),d.Name+" others");
        }
        Check.Same((await a.Session.Devices(default)).Select(d=>(d.Platform,d.Current)).OrderBy(d=>d.Current),[("windows",false),("windows",false),("windows",true)],"devices");
        // `b` misses the whole rotation, with changes of its own waiting; `c` is removed.
        b.Store.Favourite("Offline","https://offline.example/");b.Store.Tabs(t=>t.Where(x=>!x.Pinned).ToArray());await b.Session.Flush(default);
        await a.Session.RemoveDevice(c.Id,default);a.Restart();await a.Sync();Check.That(!a.Session.Status.Rotating,"finished after a restart in the middle");
        await Check.Fails(SyncError.SignedOut,c.Sync,"removed");b.Restart();await Round(b,a,b);
        Check.Equal((a.Store.Data.Favourites.Count,a.Store.Shared,b.Store.Shared,b.Store.Data.History.Count,b.Store.Data.ReadingList.Count),(2,"Trip:t.example","Trip:t.example",1,1),"both have everything");
        Check.Equal((await a.Sync()).Sent+(await b.Sync()).Sent,0,"settled");
        // A new passphrase signs `b` out until it is typed there.
        await a.Session.ChangePassphrase(Device.Passphrase,"another good passphrase",[],default);await a.Sync();await Check.Fails(SyncError.SignedOut,b.Sync,"signed out");await Check.Fails(SyncError.PassphraseChanged,()=>SignIn(server,b),"says so");
        await Check.Fails(SyncError.WrongSignIn,()=>SignIn(server,b,changed:true),"the old one");await SignIn(server,b,"another good passphrase",true);b.Store.Edit(d=>d with{Favourites=[]});await Round(b,a);Check.Equal(a.Store.Favourites,"","goes on");
        await b.Session.TurnOff();Check.Equal((await a.Session.Devices(default)).Count,1,"turned off");
        using var d2=new Device(null,"Fourth");await Check.Fails(SyncError.UsernameTaken,async ()=>await d2.Session.CreateAccount(server.Address,"alex",await server.Invite(),Device.Passphrase,"x","x",default),"taken");
        Check.Equal((await Check.Fails(SyncError.Server,()=>d2.Session.CreateAccount(server.Address,"other","WRNG-WRNG-WRNG-WRNG",Device.Passphrase,"x","x",default),"bad invite")).Status,403,"bad invite");
    }

    private static async Task<TimeSpan> Until(Func<bool> condition,string what,int seconds=20)
    {
        var watch=Stopwatch.StartNew();while(!condition()){if(watch.Elapsed.TotalSeconds>seconds)throw new InvalidOperationException("waited too long: "+what);await Task.Delay(5);}
        return watch.Elapsed;
    }

    [Test] internal static async Task ChangesArriveWithinSeconds()
    {
        await using var server=await RealServer.Start();using var a=await First(server);using var b=await Joined(server,"Second");
        using var liveA=new SyncLive(a.Session);using var liveB=new SyncLive(b.Session);a.Store.Changed+=liveA.LocalChanged;b.Store.Changed+=liveB.LocalChanged;liveA.Start();liveB.Start();await Task.Delay(1500);
        var times=new List<TimeSpan>();
        async Task Quiet(){await liveA.WhenIdle();await liveB.WhenIdle();await Task.Delay(500);await liveA.WhenIdle();await liveB.WhenIdle();}
        a.Store.Favourite("One","https://one.example/");times.Add(await Until(()=>b.Store.Favourites=="One","a favourite"));
        await Quiet();var pin=b.Store.Pin("https://p.example/");times.Add(await Until(()=>a.Store.Shared=="*p.example","a pinned tab"));
        await Quiet();a.Store.Tabs(_=>[]);times.Add(await Until(()=>b.Store.Shared=="","closing it"));
        await Quiet();a.Store.Set("privacy.httpsOnly",SyncJson.True);times.Add(await Until(()=>b.Store.Setting("privacy.httpsOnly")=="true","a setting"));
        Console.WriteLine("      delivery: "+string.Join(", ",times.Select(t=>$"{t.TotalSeconds:0.00} s")));Check.That(times.All(t=>t<TimeSpan.FromSeconds(3)),"each within 3 s");
        // Without a pause between changes, they still go within 5 seconds (and a moment) of the first.
        var watch=Stopwatch.StartNew();using var stop=new CancellationTokenSource();var typing=Task.Run(async ()=>{for(int i=0;!stop.IsCancellationRequested;i++){a.Store.Visit($"https://{i}.example/",DateTimeOffset.UtcNow);await Task.Delay(300);}});
        await Until(()=>b.Store.Data.History.Count>0,"changes without a pause");stop.Cancel();await typing;Check.That(watch.Elapsed<TimeSpan.FromSeconds(6.5),$"{watch.Elapsed}");
        // The tabs record waits longer.
        watch.Restart();a.Store.Edit(d=>d with{Tabs=[[new("T","https://tab.example/",false,DateTimeOffset.UtcNow)]]});
        // The server goes away and comes back: both go on by themselves.
        await liveA.WhenIdle();await liveB.WhenIdle();await server.Down();a.Store.Favourite("Two","https://two.example/");await Until(()=>liveA.Problem is SyncException{Error:SyncError.Transport},"says it can't reach the server");
        await server.Up();liveA.Reconnect();liveB.Reconnect();var back=await Until(()=>b.Store.Favourites=="One Two","after the server came back");Check.That(back<TimeSpan.FromSeconds(4),$"{back}");
        // A removed device stops by itself, and its live session says why.
        await a.Session.RemoveDevice(b.Id,default);liveA.SyncNow();await Until(()=>liveB.Problem is SyncException{Error:SyncError.SignedOut},"signed out");await Until(()=>!a.Session.Status.Rotating,"the keys are changed at once");
        await liveA.Stop();await liveB.Stop();Check.That(pin!=Guid.Empty,"");
    }

    [Test] internal static async Task AnotherServerCantPassOnASignIn()
    {
        await using var server=await RealServer.Start();using var a=await First(server);
        // A server in between, with a certificate the user accepted, relays everything to the real one.
        using var between=new TlsServer();using var relay=new HttpClient(new SocketsHttpHandler{SslOptions=new(){RemoteCertificateValidationCallback=(_,_,_,_)=>true}});
        between.Answer=async (head,body,stream)=>{
            var line=head.Split("\r\n")[0].Split(' ');using var request=new HttpRequestMessage(new(line[0]),new Uri(server.Address.Url,line[1]));if(body.Length>0)request.Content=new ByteArrayContent(body){Headers={ContentType=new("application/json")}};
            using var response=await relay.SendAsync(request);await TlsServer.Json(stream,(int)response.StatusCode,await response.Content.ReadAsStringAsync());
        };
        using var b=new Device(null,"Second");var refused=await Check.Fails(SyncError.WrongAddress,()=>b.Session.SignIn(new(between.Url,between.Pin),"alex",Device.Passphrase,"B","PC",false,default),"relayed");
        Check.That(refused.Message.Contains("doesn't lead directly"),refused.Message);Check.Equal((await a.Session.Devices(default)).Count,1,"no device was added");
    }
}
