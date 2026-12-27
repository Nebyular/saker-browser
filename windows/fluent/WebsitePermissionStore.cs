using System.Text.Json;

namespace SakerBrowser;

internal enum WebsiteCapability { Notifications, Location }
internal enum WebsitePermissionDecision { Ask, Allow, Block }

// Separate from extension grants. The ordinary profile's exclusive owner lock
// also owns this bounded sidecar. Publish a decision only after atomic save.
internal sealed class WebsitePermissionStore
{
    private sealed record Entry(string Origin,string Capability,string Decision);
    private sealed record Document(int Version,Entry[] Entries);
    private readonly string path;
    private readonly SemaphoreSlim gate=new(1,1);
    private Dictionary<string,WebsitePermissionDecision> decisions=new(StringComparer.Ordinal);
    internal bool Available {get;private set;}=true;
    internal string Error {get;private set;}="";
    private WebsitePermissionStore(string directory)=>path=Path.Combine(directory,"website-permissions-v1.json");
    internal static async Task<WebsitePermissionStore> OpenAsync(string directory)
    {
        var store=new WebsitePermissionStore(directory);
        try {
            if(!File.Exists(store.path))return store;
            var info=new FileInfo(store.path);if(info.Length>256*1024)throw new InvalidDataException();
            var data=await File.ReadAllBytesAsync(store.path);
            var doc=JsonSerializer.Deserialize<Document>(data)??throw new InvalidDataException();
            if(doc.Version!=1 || doc.Entries==null || doc.Entries.Length>1024)throw new InvalidDataException();
            foreach(var item in doc.Entries){
                if(item==null || item.Origin==null || item.Capability==null || item.Decision==null || NormalizeOrigin(item.Origin)!=item.Origin || !Enum.TryParse<WebsiteCapability>(item.Capability,out var capability) || !Enum.IsDefined(capability) || !Enum.TryParse<WebsitePermissionDecision>(item.Decision,out var decision) || decision==WebsitePermissionDecision.Ask || !Enum.IsDefined(decision) || !store.decisions.TryAdd(Key(item.Origin,capability),decision))throw new InvalidDataException();
            }
        }catch(Exception error)when(error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or ArgumentException){store.Available=false;store.Error="Your saved website permissions couldn't be read, so requests are blocked. The original file was kept.";}
        return store;
    }
    internal static string? NormalizeOrigin(string value)
    {
        if(value.Length>2048 || !Uri.TryCreate(value,UriKind.Absolute,out var uri) || uri.UserInfo!="" || uri.Scheme is not ("https" or "http") || uri.AbsolutePath!="/" || uri.Query!="" || uri.Fragment!="")return null;
        var host=uri.IdnHost.ToLowerInvariant();if(host.Contains(':'))host="["+host.Trim('[',']')+"]";
        return uri.Scheme.ToLowerInvariant()+"://"+host+(uri.IsDefaultPort?"":":"+uri.Port);
    }
    internal static string? OriginFromUrl(string value)=>Uri.TryCreate(value,UriKind.Absolute,out var uri)?NormalizeOrigin(uri.GetLeftPart(UriPartial.Authority)):null;
    internal static bool IsSecureOrigin(string value)=>Uri.TryCreate(value,UriKind.Absolute,out var uri) && (uri.Scheme=="https" || uri.Scheme=="http" && uri.IsLoopback);
    private static string Key(string origin,WebsiteCapability capability)=>origin+"\n"+capability;
    internal WebsitePermissionDecision Get(string origin,WebsiteCapability capability)=>!Available?WebsitePermissionDecision.Block:decisions.GetValueOrDefault(Key(origin,capability),WebsitePermissionDecision.Ask);
    internal (string Origin,bool Allowed)[] NotificationSnapshot()=>!Available?[]:decisions.Where(value=>value.Key.EndsWith("\n"+WebsiteCapability.Notifications,StringComparison.Ordinal)).Select(value=>(value.Key[..value.Key.IndexOf('\n')],value.Value==WebsitePermissionDecision.Allow)).ToArray();
    internal async Task SetAsync(string origin,WebsiteCapability capability,WebsitePermissionDecision decision,Func<bool>? stillCurrent=null)
    {
        if(!Available || NormalizeOrigin(origin)!=origin || !Enum.IsDefined(capability) || !Enum.IsDefined(decision))throw new InvalidOperationException("Website permission storage is unavailable.");
        await gate.WaitAsync();
        try {
            if(stillCurrent!=null && !stillCurrent())throw new OperationCanceledException();
            var next=new Dictionary<string,WebsitePermissionDecision>(decisions,StringComparer.Ordinal);var key=Key(origin,capability);
            if(decision==WebsitePermissionDecision.Ask)next.Remove(key);else next[key]=decision;
            if(next.Count>1024)throw new InvalidOperationException("The website permission limit has been reached.");
            var rows=next.OrderBy(value=>value.Key,StringComparer.Ordinal).Select(value=>{var split=value.Key.Split('\n');return new Entry(split[0],split[1],value.Value.ToString());}).ToArray();
            var bytes=JsonSerializer.SerializeToUtf8Bytes(new Document(1,rows));
            if(bytes.Length>256*1024)throw new InvalidOperationException("The website permission storage limit has been reached.");
            var temporary=path+"."+Guid.NewGuid().ToString("N")+".tmp";
            try {
                await using(var writer=new FileStream(temporary,FileMode.CreateNew,FileAccess.Write,FileShare.None,4096,FileOptions.Asynchronous|FileOptions.WriteThrough)){await writer.WriteAsync(bytes);await writer.FlushAsync();writer.Flush(true);}
                if(stillCurrent!=null && !stillCurrent())throw new OperationCanceledException();
                File.Move(temporary,path,true);decisions=next;
            }finally{try{File.Delete(temporary);}catch{}}
        }finally{gate.Release();}
    }
}
