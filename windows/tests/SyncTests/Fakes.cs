using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace SakerBrowser.SyncTests;

// A profile's data in memory, with a window that shows shared tabs the way the app does.
internal sealed class TestStore : ISyncLocalStore
{
    private readonly Lock gate=new();
    internal SyncLocalData Data=new(){
        FavouritesOrdered=true,ProfileName="Personal",ProfileColour="blue",Extensions=[],Addresses=[],SharedTabs=new([],[]),Tabs=[],
        Settings=Defaults,DefaultSettings=Defaults,
    };
    internal static readonly IReadOnlyDictionary<string,SyncJson> Defaults=new Dictionary<string,SyncJson>{
        [SyncSettings.Engines]=SyncJson.Of(Array.Empty<SyncJson>()),[SyncSettings.Provider]=SyncJson.Of("DuckDuckGo"),[SyncSettings.HomePage]=SyncJson.Of(""),
        ["startup.newTabs"]=SyncJson.Of("startPage"),["privacy.httpsOnly"]=SyncJson.Of(false),[SyncSettings.Retention]=SyncJson.Of(365L)};
    // Tabs that stopped being shared but stayed open.
    internal readonly HashSet<Guid> Ordinary=[];
    internal Func<SyncLocalData,SyncLocalData>? Refuse;
    internal Exception? Failing,FailingAfter;
    // Keeps addresses the way a Windows profile does.
    internal bool Canonical;
    internal int Applied;
    internal event Action? Changed;

    internal void Edit(Func<SyncLocalData,SyncLocalData> change){lock(gate)Data=change(Data);Changed?.Invoke();}
    public Task<SyncLocalData> Read(CancellationToken cancellation){lock(gate)return Task.FromResult(Data);}
    public Task Apply(SyncLocalData before,SyncLocalData after,CancellationToken cancellation)
    {
        lock(gate){
            if(Failing!=null)throw Failing;
            Applied++;var next=SyncMerge.Combine(before,after,Data);
            foreach(var tab in Data.SharedTabs?.Tabs??[])if(next.SharedTabs!.Tabs.All(t=>t.Id!=tab.Id)&&after.KeptTabs.Contains(tab.Id))Ordinary.Add(tab.Id);
            Data=Saved=Refuse?.Invoke(next)??next;
            if(Canonical)Data=Saved=Data with{Favourites=[..Data.Favourites.Select(f=>f with{Url=new Uri(f.Url).AbsoluteUri})],ReadingList=[..Data.ReadingList.Select(r=>r with{Url=new Uri(r.Url).AbsoluteUri})],
                SharedTabs=Data.SharedTabs==null?null:Data.SharedTabs with{Tabs=[..Data.SharedTabs.Tabs.Select(t=>t with{Url=new Uri(t.Url).AbsoluteUri})]}};
            if(FailingAfter!=null)throw FailingAfter;
        }
        return Task.CompletedTask;
    }
    // What a crash leaves: the data as of the last Persist or Apply.
    internal SyncLocalData? Saved;
    public Task Persist(CancellationToken cancellation){lock(gate)Saved=Data;return Task.CompletedTask;}
    internal void Crash(){lock(gate)Data=Saved??Data;}
    public bool AcceptsSetting(string name,SyncJson value)=>name!=SyncSettings.HomePage||value.Text is ""||SyncText.ValidUrl(value.Text);

    internal string Setting(string name)=>Data.Settings[name].ToString();
    internal void Set(string name,SyncJson value)=>Edit(d=>d with{Settings=new Dictionary<string,SyncJson>(d.Settings){[name]=value}});
    internal Guid Favourite(string title,string url,string folder="",int at=-1)
    {
        var id=Guid.NewGuid();Edit(d=>{var list=d.Favourites.ToList();list.Insert(at<0?list.Count:at,new(id,title,url,folder));return d with{Favourites=list};});return id;
    }
    internal Guid Visit(string url,DateTimeOffset when,string title="T"){var id=Guid.NewGuid();Edit(d=>d with{History=SyncMerge.Merge(d.History,[new(id,url,title,when)])});return id;}
    internal Guid Pin(string url,string? colour=null){var id=Guid.NewGuid();Tabs(t=>[..t,new(id,url,url,true,null,colour)]);return id;}
    internal Guid Group(string name,params string[] urls)
    {
        var group=Guid.NewGuid();
        Edit(d=>d with{SharedTabs=new([..d.SharedTabs!.Groups,new(group,name,"#1a73e8",false)],[..d.SharedTabs.Tabs,..urls.Select(u=>new SharedTabInfo(Guid.NewGuid(),u,u,false,group,null))])});
        return group;
    }
    // Changes the shared tabs as the strip does: a group without tabs goes.
    internal void Tabs(Func<IReadOnlyList<SharedTabInfo>,IReadOnlyList<SharedTabInfo>> change)=>Edit(d=>{
        var tabs=change(d.SharedTabs!.Tabs);return d with{SharedTabs=new(d.SharedTabs.Groups.Where(g=>tabs.Any(t=>t.Group==g.Id)).ToArray(),tabs)};
    });
    internal string Favourites=>string.Join(" ",Data.Favourites.Select(f=>(f.Folder==""?"":f.Folder+"/")+f.Title));
    internal string Shared=>string.Join(" ",Data.SharedTabs!.Tabs.Select(t=>(t.Pinned?"*":Data.SharedTabs.Groups.First(g=>g.Id==t.Group).Name+":")+t.Url[(t.Url.IndexOf("//",StringComparison.Ordinal)+2)..].TrimEnd('/')));
}

// The server's side of version 2 in memory, honest unless a test says otherwise.
internal sealed class FakeServer
{
    internal sealed record Stored(string Space,string Collection,string Id,byte[] Nonce,byte[] Ciphertext,bool Deleted,long Cursor);
    internal static readonly byte[] Spki=SHA256.HashData("the fake server's key"u8);
    internal readonly SyncServerAddress Address=new(new("https://sync.test:8443/"));
    internal readonly Dictionary<string,Stored> Records=[];
    internal readonly Dictionary<string,(string Name,string Token)> Devices=[];
    internal long Cursor,Oldest,Revision;internal byte[] BundleNonce=[],BundleCiphertext=[],PublicKey=[],Salt=[];internal string Username="";
    internal int PageSize=1000,Challenges,RecordBytes=262_144,BatchRecords=500;internal readonly List<string> Log=[];internal readonly List<string> Bodies=[];
    private readonly ConcurrentDictionary<string,bool> challenges=new();private readonly Lock gate=new();
    // Answers instead of the server when it returns something.
    internal Func<string,JsonNode?,Task<HttpResponseMessage?>>? Intercept;
    // What records a client is shown.
    internal Func<Stored,bool> Shows=_=>true;
    internal long Offset;internal long Now=>SyncStamp.Now()+Offset;

    internal SyncTransport Connect(string? pin,bool oneKey)=>new Transport(this);
    private sealed class Transport(FakeServer server) : SyncTransport
    {
        internal override HttpMessageInvoker Http {get;}=new(new Handler(server));
        internal override SyncCertificate? Presented=>new(Spki,"fake",null);
        internal override SyncException? TakeRefusal()=>null;
        public override void Dispose()=>Http.Dispose();
    }
    private sealed class Handler(FakeServer server) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            string body=request.Content==null?"":await request.Content.ReadAsStringAsync(cancellation);var json=body==""?null:JsonNode.Parse(body);
            string what=request.Method+" "+request.RequestUri!.PathAndQuery;
            lock(server.gate){server.Log.Add(what);server.Bodies.Add(body);}
            if(server.Intercept!=null&&await server.Intercept(what,json) is {} instead)return instead;
            cancellation.ThrowIfCancellationRequested();
            lock(server.gate)return server.Answer(request.Method.Method,request.RequestUri.AbsolutePath,System.Web.HttpUtility.ParseQueryString(request.RequestUri.Query),json,request.Headers.Authorization?.Parameter);
        }
    }

    internal static HttpResponseMessage Reply(int status,JsonNode? json=null)=>new((HttpStatusCode)status){Content=new StringContent(json?.ToJsonString()??"",Encoding.UTF8,"application/json")};
    internal static HttpResponseMessage Error(int status,string code,string message="No.")=>Reply(status,new JsonObject{["error"]=code,["message"]=message});
    private static byte[] B64(JsonNode? node)=>Convert.FromBase64String(node!.GetValue<string>());
    private JsonObject Bundle()=>new(){["nonce"]=Convert.ToBase64String(BundleNonce),["ciphertext"]=Convert.ToBase64String(BundleCiphertext),["revision"]=Revision};
    private void Store(JsonNode bundle){BundleNonce=B64(bundle["nonce"]);BundleCiphertext=B64(bundle["ciphertext"]);}
    private HttpResponseMessage SignIn(JsonNode body,int status)
    {
        string id=Guid.NewGuid().ToString("D"),token=Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        Devices[id]=(body["deviceName"]!.GetValue<string>(),token);return Reply(status,new JsonObject{["device"]=id,["token"]=token});
    }
    private HttpResponseMessage? BadProof(JsonNode body,string purpose,string username,byte[] key,byte[] detail)
    {
        var proof=body["proof"]!;byte[] spki=B64(proof["spki"]),challenge=B64(proof["challenge"]);string host=proof["host"]!.GetValue<string>();
        if(host!="sync.test:8443"||!spki.AsSpan().SequenceEqual(Spki))return Error(421,"wrong-address");
        if(!challenges.TryRemove(Convert.ToHexString(challenge),out _))return Error(409,"challenge");
        return SyncKeys.Verify(key,SyncCrypto.ProofMessage(purpose,username,host,spki,challenge,detail),B64(proof["signature"]))?null:Error(401,"unauthorised");
    }

    private HttpResponseMessage Answer(string method,string path,System.Collections.Specialized.NameValueCollection query,JsonNode? body,string? token)
    {
        switch(method+" "+path){
            case "GET /v1/info":return Reply(200,new JsonObject{["server"]="saker-sync",["version"]="test",["protocol"]=new JsonArray(1,2),["registration"]="invite",
                ["limits"]=new JsonObject{["recordBytes"]=RecordBytes,["batchRecords"]=BatchRecords,["batchBytes"]=4_194_304,["accountBytes"]=1L<<30}});
            case "POST /v2/prelogin":
                var challenge=RandomNumberGenerator.GetBytes(56);challenges[Convert.ToHexString(challenge)]=true;Challenges++;
                return Reply(200,new JsonObject{["kdf"]=new JsonObject{["salt"]=Convert.ToBase64String(Salt.Length==0?new byte[16]:Salt),["memory"]=65536,["iterations"]=3},["challenge"]=Convert.ToBase64String(challenge)});
            case "POST /v2/accounts":
                if(Username!="")return Error(409,"conflict");
                Username=body!["username"]!.GetValue<string>();PublicKey=B64(body["publicKey"]);
                if(BadProof(body,"create",Username,PublicKey,PublicKey) is {} refused){Username="";return refused;}
                Salt=B64(body["kdf"]!["salt"]);Store(body["bundle"]!);Revision=1;return SignIn(body,201);
            case "POST /v2/sessions":return BadProof(body!,"session",body!["username"]!.GetValue<string>(),PublicKey,[])??SignIn(body,200);
        }
        var device=Devices.FirstOrDefault(d=>d.Value.Token==token);
        if(token==null||device.Key==null)return Error(401,"unauthorised");
        switch(method+" "+path){
            case "DELETE /v2/sessions/current":Devices.Remove(device.Key);return Reply(204);
            case "GET /v2/bundle":return Reply(200,Bundle());
            case "PUT /v2/bundle":
                if(body!["revision"]!.GetValue<long>()!=Revision+1){var conflict=Bundle();conflict["error"]="conflict";return Reply(409,conflict);}
                Store(body);Revision++;return Reply(200,Bundle());
            case "POST /v2/account/passphrase":
                if(BadProof(body!,"passphrase",Username,PublicKey,B64(body!["publicKey"])) is {} bad)return bad;
                if(body["bundle"]!["revision"]!.GetValue<long>()!=Revision+1)return Reply(409,Bundle());
                PublicKey=B64(body["publicKey"]);Salt=B64(body["kdf"]!["salt"]);Store(body["bundle"]!);Revision++;
                foreach(string other in Devices.Keys.Where(d=>d!=device.Key).ToArray())Devices.Remove(other);
                return Reply(200,new JsonObject{["revision"]=Revision});
            case "GET /v2/devices":return Reply(200,new JsonArray([..Devices.Select(d=>(JsonNode)new JsonObject{["id"]=d.Key,["name"]=d.Value.Name,["platform"]="windows",["created"]="2026-12-27T00:00:00Z",["lastSeen"]="2026-12-27T00:00:00Z",["current"]=d.Key==device.Key})]));
            case "GET /v2/records":{
                long since=long.Parse(query["since"]!);var all=Records.Values.Where(r=>r.Space==query["space"]&&r.Cursor>since&&Shows(r)).OrderBy(r=>r.Cursor).Take(PageSize+1).ToArray();bool more=all.Length>PageSize;
                return Reply(200,new JsonObject{["records"]=new JsonArray([..all.Take(PageSize).Select(r=>(JsonNode)new JsonObject{["space"]=r.Space,["collection"]=r.Collection,["id"]=r.Id,["nonce"]=Convert.ToBase64String(r.Nonce),
                    ["ciphertext"]=Convert.ToBase64String(r.Ciphertext),["deleted"]=r.Deleted,["cursor"]=r.Cursor,["device"]="x"})]),["cursor"]=more?all[PageSize-1].Cursor:Math.Max(since,Cursor),["more"]=more,["bundleRevision"]=Revision,["oldest"]=Oldest});
            }
            case "POST /v2/records":
                if(body!["bundleRevision"]!.GetValue<long>()!=Revision)return Reply(409,new JsonObject{["error"]="conflict",["bundleRevision"]=Revision});
                if(body["records"]!.AsArray().Count>BatchRecords)return Error(413,"too-large");
                foreach(var r in body["records"]!.AsArray()){
                    string name=string.Join('/',r!["space"],r["collection"],r["id"]);long held=Records.TryGetValue(name,out var old)?old.Cursor:0;
                    if(r["ifCursor"] is {} only&&only.GetValue<long>()!=held)continue;
                    if(B64(r["ciphertext"]).Length>RecordBytes)return Error(413,"too-large");
                    Records[name]=new(r["space"]!.GetValue<string>(),r["collection"]!.GetValue<string>(),r["id"]!.GetValue<string>(),B64(r["nonce"]),B64(r["ciphertext"]),r["deleted"]!.GetValue<bool>(),++Cursor);
                }
                return Reply(200,new JsonObject{["cursor"]=Cursor});
        }
        if(method=="DELETE"&&path.StartsWith("/v2/devices/",StringComparison.Ordinal))return Devices.Remove(path[12..])?Reply(204):Error(404,"not-found");
        return Error(404,"not-found");
    }
}

// One profile on one device.
internal sealed class Device : IDisposable
{
    internal const string Passphrase="correct horse battery staple";
    private static readonly string Folder=Directory.CreateTempSubdirectory("saker-sync-tests").FullName;
    private readonly FakeServer? server;private readonly Func<string?,bool,SyncTransport>? connect;
    internal TestStore Store {get;}=new();
    internal MemorySyncSecretStore Secrets {get;}=new();
    internal string File {get;}=Path.Combine(Folder,Guid.NewGuid()+".json");
    internal SyncSession Session {get;private set;}
    // Added to this device's clock.
    internal long Offset;
    internal string Name;

    internal Device(FakeServer? server,string name,Func<string?,bool,SyncTransport>? connect=null)
    {
        this.server=server;this.connect=connect??(server==null?null:server.Connect);Name=name;Session=Open();
    }
    private SyncSession Open()=>new(File,Secrets,Store,connect,()=>(server?.Now??SyncStamp.Now())+Offset);
    internal void Restart(){Session.Dispose();Session=Open();}
    public void Dispose()=>Session.Dispose();

    // A new account with this device, its first sync done.
    internal static async Task<Device> First(FakeServer server,Action<TestStore>? before=null)
    {
        var device=new Device(server,"First");before?.Invoke(device.Store);
        await device.Session.CreateAccount(server.Address,"alex","ABCD",Passphrase,"First PC","PC",default);
        await device.Merge();return device;
    }
    // Another device of the same account.
    internal static async Task<Device> Joined(FakeServer server,string name="Second",Action<TestStore>? before=null,string passphrase=Passphrase)
    {
        var device=new Device(server,name);before?.Invoke(device.Store);await device.SignIn(passphrase);
        await device.Session.LinkSpace((await device.Session.Spaces(default))[0].Id,default);await device.Merge();return device;
    }
    internal Task SignIn(string passphrase=Passphrase,bool changed=false)=>Session.SignIn(server!.Address,"alex",passphrase,Name+" PC","PC",changed,default);
    internal async Task<SyncFirstSyncPlan> Merge(){var plan=await Session.PrepareFirstSync(default);await Session.CommitFirstSync(plan,default);return plan;}
    internal Task<SyncReport> Sync()=>Session.Sync(true,default);
    internal string Id=>Session.Status.Link!.DeviceId;
    internal string Space=>Session.Status.Link!.Space!;
}
