using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace SakerBrowser.Extensions;

// Private documents and public assets use different ports/web origins. A public
// URL can serve declared package bytes, never native extension API authority.
internal sealed class ExtensionResourceServer : IDisposable
{
    private readonly ExtensionManager manager;
    private readonly InstalledExtension extension;
    private readonly TcpListener listener=new(IPAddress.Loopback,0),publicListener=new(IPAddress.Loopback,0);
    private readonly CancellationTokenSource stop=new();
    private readonly SemaphoreSlim connections=new(8);
    private readonly string token=Secret(),publicToken=Secret();
    private readonly object publicGate=new();
    private readonly Dictionary<string,string> websiteTokens=new(StringComparer.Ordinal),tokenWebsites=new(StringComparer.Ordinal);
    private string? publicBaseUrl;
    private const string PrivateRootCookie="FluentPrivatePackageRootV1";
    private string? privateRootCapability;
    internal string BaseUrl {get;}
    internal bool NativePrivateOrigin {get;}
    // Empty getURL identifies the real private document origin; package paths
    // still use the protected prefix and public assets the native scheme.
    internal string OriginRootUrl=>new Uri(BaseUrl).GetLeftPart(UriPartial.Authority)+"/";
    internal string BackgroundUrl=>BaseUrl+(extension.Background?.Page is {} page?EscapePath(page):"__fluent_background__.html");
    private static string Secret()=>Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
    internal ExtensionResourceServer(ExtensionManager manager,InstalledExtension extension,string? nativeBaseUrl=null)
    {
        this.manager=manager;this.extension=extension;
        if(nativeBaseUrl!=null){
            if(!Uri.TryCreate(nativeBaseUrl,UriKind.Absolute,out var native) || native.Scheme!="moz-extension" || native.Host!=extension.Id || !native.IsDefaultPort
                || native.UserInfo.Length!=0 || native.AbsolutePath!="/" || native.Query.Length!=0 || native.Fragment.Length!=0 || nativeBaseUrl!="moz-extension://"+extension.Id+"/")throw new ArgumentException("An exact native extension origin root is required.");
            BaseUrl=nativeBaseUrl;NativePrivateOrigin=true;return; // No loopback listener/origin in native mode.
        }
        listener.Start(16);
        BaseUrl=$"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/{token}/";
        _=AcceptAsync(listener,false);
    }
    private static (string Resource,string Suffix) ResourceParts(string path)
    {
        if(path.Length>8192 || path.Any(char.IsControl))throw new InvalidDataException("Invalid extension resource URL.");
        var suffixAt=path.IndexOfAny(['?','#']);
        return (ExtensionManager.NormalizeResourcePath(suffixAt<0?path:path[..suffixAt]),suffixAt<0?"":path[suffixAt..]);
    }
    internal string ResourceUrl(string path){var parts=ResourceParts(path);return BaseUrl+EscapePath(parts.Resource)+parts.Suffix;}

    // Content scripts never learn the private document prefix, even for an
    // unknown or undeclared path. Native action/options/background creation and
    // privileged getURL keep the private origin, with their existing identity.
    internal string ApiResourceUrl(string path,string? websiteUrl=null)
    {
        if(websiteUrl==null)return ResourceUrl(path);
        if(NativePrivateOrigin)throw new NotSupportedException("Native public resources require the page-bound scheme transport.");
        var parts=ResourceParts(path);var origin=WebsiteOrigin(websiteUrl)??throw new UnauthorizedAccessException("The content resource origin is unavailable.");
        lock(publicGate){
            if(stop.IsCancellationRequested)throw new ObjectDisposedException(nameof(ExtensionResourceServer));
            if(publicBaseUrl==null){publicListener.Start(16);publicBaseUrl=$"http://127.0.0.1:{((IPEndPoint)publicListener.LocalEndpoint).Port}/{publicToken}/";_=AcceptAsync(publicListener,true);}
            if(!websiteTokens.TryGetValue(origin,out var key)){
                if(websiteTokens.Count>=256)throw new InvalidOperationException("Too many public extension resource origins; restart the browser.");
                websiteTokens[origin]=key=Secret();tokenWebsites[key]=origin;
            }
            // The route is minted from an authenticated native content origin.
            // Relative CSS/font/iframe URLs retain this website scope even when
            // the browser suppresses the Referer header. Every read still checks
            // the exact current manifest declaration and enabled package.
            return publicBaseUrl+key+"/"+EscapePath(parts.Resource)+parts.Suffix;
        }
    }
    private static string? WebsiteOrigin(string? address)
    {
        if(address==null || address.Length>8192 || address.Any(char.IsControl) || !Uri.TryCreate(address,UriKind.Absolute,out var uri) || uri.Scheme is not ("http" or "https") || uri.UserInfo!="")return null;
        return uri.GetLeftPart(UriPartial.Authority);
    }
    private static string EscapePath(string path)=>string.Join('/',path.Replace('\\','/').Split('/').Select(Uri.EscapeDataString));
    private string PrivateRootCookieValue()
    {
        lock(publicGate)return privateRootCapability??=Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    }
    private bool AuthorizePrivateRootAsset(IReadOnlyDictionary<string,string> fields,string origin)
    {
        // This is a static-byte capability only. Native page/API authority still
        // requires the registered private prefix and exact current native page.
        // Cookies are host-scoped, not port-scoped: the independent extension
        // website stores and these origin/referrer checks must both remain.
        if(!fields.TryGetValue("Referer",out var referrer) || WebsiteOrigin(referrer)!=origin
            || fields.TryGetValue("Origin",out var sentOrigin) && sentOrigin!=origin
            || fields.TryGetValue("Sec-Fetch-Site",out var site) && site!="same-origin"
            || !fields.TryGetValue("Cookie",out var cookies))return false;
        string? expected;lock(publicGate)expected=privateRootCapability;
        if(expected==null)return false;
        string? supplied=null;
        foreach(var cookie in cookies.Split(';')){
            var field=cookie.Trim();var equals=field.IndexOf('=');
            if(equals<0 || field[..equals]!=PrivateRootCookie)continue;
            if(supplied!=null)return false; // Reject ambiguous duplicate cookies.
            supplied=field[(equals+1)..];
        }
        return supplied!=null && supplied.Length==expected.Length && CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(supplied),Encoding.ASCII.GetBytes(expected));
    }
    private async Task AcceptAsync(TcpListener source,bool publicRequest)
    {
        try{
            while(!stop.IsCancellationRequested){
                var client=await source.AcceptTcpClientAsync(stop.Token);
                if(!connections.Wait(0)){client.Dispose();continue;}
                _=ServeAsync(client,publicRequest);
            }
        }catch(OperationCanceledException){}catch(SocketException) when(stop.IsCancellationRequested){}
        catch(Exception error){Log.Write("Extension resource listener: "+error.GetType().Name);}
    }
    private async Task ServeAsync(TcpClient client,bool publicRequest)
    {
        using(client)using(var timeout=CancellationTokenSource.CreateLinkedTokenSource(stop.Token)){
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            try{
                var stream=client.GetStream();var header=new List<byte>();var one=new byte[1];
                while(header.Count<16384){
                    if(await stream.ReadAsync(one,timeout.Token)==0)return;header.Add(one[0]);
                    if(header.Count>=4 && header[^4]==13 && header[^3]==10 && header[^2]==13 && header[^1]==10)break;
                }
                if(header.Count<4 || header[^4]!=13 || header[^3]!=10 || header[^2]!=13 || header[^1]!=10){await Reply(400,"text/plain",[],stream,timeout.Token,publicRequest:publicRequest);return;}
                var lines=Encoding.ASCII.GetString(header.ToArray()).Split("\r\n");var first=lines[0].Split(' ');
                if(first.Length!=3 || first[0] is not ("GET" or "HEAD" or "OPTIONS") || first[1].Length>4096 || !first[1].StartsWith('/') || first[1].StartsWith("//",StringComparison.Ordinal)){await Reply(400,"text/plain",[],stream,timeout.Token,publicRequest:publicRequest);return;}
                var fields=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
                foreach(var line in lines.Skip(1)){
                    if(line.Length==0)continue;var colon=line.IndexOf(':');
                    if(colon<=0 || !fields.TryAdd(line[..colon],line[(colon+1)..].Trim())){await Reply(400,"text/plain",[],stream,timeout.Token,publicRequest:publicRequest);return;}
                }
                string baseUrl;lock(publicGate)baseUrl=publicRequest?publicBaseUrl??"":BaseUrl;
                var origin=new Uri(baseUrl).GetLeftPart(UriPartial.Authority);
                if(!fields.TryGetValue("Host",out var host) || !StringComparer.Ordinal.Equals("http://"+host,origin)){
                    await Reply(403,"text/plain",[],stream,timeout.Token,publicRequest:publicRequest);return;
                }
                if(!publicRequest && (first[0]=="OPTIONS" || fields.TryGetValue("Origin",out var sentOrigin) && sentOrigin!=origin || fields.TryGetValue("Sec-Fetch-Site",out var site) && site=="cross-site")){
                    await Reply(403,"text/plain",[],stream,timeout.Token,publicRequest:publicRequest);return;
                }
                var path=Uri.UnescapeDataString(first[1].Split('?',2)[0]);var prefix="/"+(publicRequest?publicToken:token)+"/";
                var privateRootAsset=!publicRequest && !path.StartsWith(prefix,StringComparison.Ordinal);
                if(privateRootAsset){
                    // Absolute module/XHR paths from an authenticated private
                    // package keep their real origin. Never alias HTML/root or
                    // admit a page using this asset capability.
                    if(first[0] is not ("GET" or "HEAD") || path=="/" || !AuthorizePrivateRootAsset(fields,origin)){
                        await Reply(403,"text/plain",[],stream,timeout.Token,publicRequest:publicRequest);return;
                    }
                    path=path[1..];
                    if(Mime(path).StartsWith("text/html",StringComparison.Ordinal)){
                        await Reply(403,"text/plain",[],stream,timeout.Token,publicRequest:publicRequest);return;
                    }
                }else{
                    if(!path.StartsWith(prefix,StringComparison.Ordinal)){await Reply(404,"text/plain",[],stream,timeout.Token,publicRequest:publicRequest);return;}
                    path=path[prefix.Length..];
                }
                if(!manager.Installed.Any(value=>value.Id==extension.Id && value.Enabled && value.Unsupported.Length==0)){await Reply(403,"text/plain",[],stream,timeout.Token,publicRequest:publicRequest);return;}
                string? cors=null;
                if(publicRequest){
                    var slash=path.IndexOf('/');if(slash<0){await Reply(404,"text/plain",[],stream,timeout.Token,publicRequest:publicRequest);return;}
                    string? admittedOrigin;lock(publicGate)tokenWebsites.TryGetValue(path[..slash],out admittedOrigin);
                    if(admittedOrigin==null){await Reply(404,"text/plain",[],stream,timeout.Token,publicRequest:publicRequest);return;}
                    path=path[(slash+1)..];
                    var requestOrigin=fields.TryGetValue("Origin",out var claimed)?WebsiteOrigin(claimed):null;
                    if(fields.ContainsKey("Origin") && requestOrigin==null){await Reply(403,"text/plain",[],stream,timeout.Token,publicRequest:publicRequest);return;}
                    var referrerOrigin=fields.TryGetValue("Referer",out var referrer)?WebsiteOrigin(referrer):null;
                    // Header evidence can restrict, never widen, a route that
                    // was minted for an authenticated content-script origin.
                    var requester=requestOrigin==origin?null:requestOrigin??(referrerOrigin==origin?null:referrerOrigin);
                    if(requester!=null && requester!=admittedOrigin || !manager.CanReadWebAccessibleResource(extension.Id,path,admittedOrigin)){
                        await Reply(403,"text/plain",[],stream,timeout.Token,publicRequest:publicRequest);return;
                    }
                    cors=requestOrigin??"*";
                    if(first[0]=="OPTIONS"){
                        if(fields.TryGetValue("Access-Control-Request-Method",out var method) && method is not ("GET" or "HEAD") || fields.TryGetValue("Access-Control-Request-Headers",out var requestedHeaders) && requestedHeaders.Length!=0){await Reply(403,"text/plain",[],stream,timeout.Token,publicRequest:publicRequest);return;}
                        await Reply(204,"text/plain",[],stream,timeout.Token,publicRequest:true,cors:cors);return;
                    }
                }
                byte[] bytes;string mime;
                if(!publicRequest && path=="__fluent_background__.html" && extension.Background is {Page:null} background){
                    var scripts=string.Concat(background.Scripts.Select(script=>"<script src=\""+WebUtility.HtmlEncode(EscapePath(script))+"\"></script>"));
                    bytes=Encoding.UTF8.GetBytes("<!doctype html><meta charset=utf-8><title>Extension background</title>"+scripts);mime="text/html; charset=utf-8";
                }else{
                    try{bytes=manager.ReadResource(extension.Id,path);mime=Mime(path);}
                    catch(InvalidDataException){await Reply(404,"text/plain",[],stream,timeout.Token,publicRequest:publicRequest);return;}
                    catch(UnauthorizedAccessException){await Reply(403,"text/plain",[],stream,timeout.Token,publicRequest:publicRequest);return;}
                }
                // Only a successful prefixed private HTML response issues the
                // session capability. HttpOnly keeps it out of extension/page JS.
                // Same-origin referrers allow authenticated module-import chains;
                // missing/foreign referrers never authorize an absolute alias.
                var capabilityCookie=!publicRequest && !privateRootAsset && mime.StartsWith("text/html",StringComparison.Ordinal)?PrivateRootCookieValue():null;
                await Reply(200,mime,bytes,stream,timeout.Token,first[0]=="HEAD",publicRequest,cors,capabilityCookie);
            }catch(OperationCanceledException){}
            catch(Exception error) when(error is IOException or SocketException or UnauthorizedAccessException or InvalidDataException or ArgumentException){}
            finally{connections.Release();}
        }
    }
    private static async Task Reply(int status,string mime,byte[] bytes,Stream stream,CancellationToken cancellation,bool head=false,bool publicRequest=false,string? cors=null,string? privateCapabilityCookie=null)
    {
        // Public HTML remains unprivileged; it can load declared siblings on
        // this separate origin, not private documents or arbitrary remote hosts.
        // A private dashboard may embed its own packaged panels. Distinct
        // extensions retain distinct origins, and native child API admission
        // additionally requires the exact registered package URL prefix.
        var policy="default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; connect-src 'self'; img-src 'self' data:; font-src 'self'; media-src 'self'; frame-src "+(publicRequest?"'none'":"'self'")+"; object-src 'none'; base-uri 'none'; form-action 'none'; frame-ancestors "+(publicRequest?"http: https:":"'self'");
        var crossOrigin=publicRequest && cors!=null?$"Access-Control-Allow-Origin: {cors}\r\nAccess-Control-Allow-Methods: GET, HEAD\r\nVary: Origin\r\nCross-Origin-Resource-Policy: cross-origin\r\n":"";
        var cookie=!publicRequest && privateCapabilityCookie!=null?$"Set-Cookie: {PrivateRootCookie}={privateCapabilityCookie}; HttpOnly; SameSite=Strict; Path=/\r\n":"";
        var referrerPolicy=publicRequest?"no-referrer":"same-origin";
        var headers=$"HTTP/1.1 {status} {(status==200?"OK":status==204?"No Content":"Denied")}\r\nContent-Type: {mime}\r\nContent-Length: {bytes.Length}\r\nConnection: close\r\nCache-Control: no-store\r\nX-Content-Type-Options: nosniff\r\nReferrer-Policy: {referrerPolicy}\r\nContent-Security-Policy: {policy}\r\n{cookie}{crossOrigin}\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(headers),cancellation);if(!head)await stream.WriteAsync(bytes,cancellation);
    }
    internal static string Mime(string path)=>Path.GetExtension(path).ToLowerInvariant() switch{
        ".wasm"=>"application/wasm",
        ".html" or ".htm"=>"text/html; charset=utf-8", ".js" or ".mjs"=>"text/javascript; charset=utf-8", ".css"=>"text/css; charset=utf-8", ".json"=>"application/json", ".txt"=>"text/plain; charset=utf-8", ".png"=>"image/png", ".jpg" or ".jpeg"=>"image/jpeg", ".svg"=>"image/svg+xml", ".gif"=>"image/gif", ".webp"=>"image/webp", ".woff"=>"font/woff", ".woff2"=>"font/woff2", ".oga" or ".ogg"=>"audio/ogg", ".mp3"=>"audio/mpeg", _=>"application/octet-stream"};
    public void Dispose(){lock(publicGate){stop.Cancel();listener.Stop();publicListener.Stop();}/* Connections drain under cancellation before releasing their semaphore. */}
}
