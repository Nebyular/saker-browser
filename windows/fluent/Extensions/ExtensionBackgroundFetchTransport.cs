using System.Net;
using System.Net.Http;
using System.Text;

namespace SakerBrowser.Extensions;

// No browser profile, cookies, credential cache or page-origin/CSP state enters
// this client. System proxy routing and normal TLS verification remain intact.
// The coordinator's asynchronous native-document admission runs at every hop.
internal sealed partial class ExtensionBackgroundFetchTransport : IDisposable
{
    internal const int MaximumBodyBytes=1024*1024;
    internal const int MaximumRequestBodyBytes=512*1024;
    internal const int MaximumRedirects=5;
    internal static readonly TimeSpan MaximumDuration=TimeSpan.FromSeconds(20);
    internal sealed record Result(int Status,string StatusText,string Url,bool Redirected,string[][] Headers,string BodyBase64,bool Bodyless=false);
    internal sealed record Request(string Method,string[][] Headers,byte[]? Body);
    private static readonly HashSet<string> Methods=new(StringComparer.Ordinal){"GET","HEAD","POST","PUT","PATCH","DELETE","OPTIONS"};
    private static readonly HashSet<string> ForbiddenHeaders=new(StringComparer.OrdinalIgnoreCase){"accept-charset","accept-encoding","access-control-request-headers","access-control-request-method","connection","content-length","cookie","cookie2","date","dnt","expect","host","keep-alive","origin","permissions-policy","proxy-authorization","referer","set-cookie","set-cookie2","te","trailer","transfer-encoding","upgrade","user-agent","via"};
    private static readonly HashSet<string> BodyHeaders=new(StringComparer.OrdinalIgnoreCase){"content-encoding","content-language","content-location","content-type"};
    private readonly HttpClient client;
    internal ExtensionBackgroundFetchTransport()
    {
        var handler=new SocketsHttpHandler {
            AllowAutoRedirect=false,UseCookies=false,Credentials=null,UseProxy=true,Proxy=null,
            DefaultProxyCredentials=null,PreAuthenticate=false,
            AutomaticDecompression=DecompressionMethods.GZip|DecompressionMethods.Deflate|DecompressionMethods.Brotli,
            MaxResponseHeadersLength=16,MaxConnectionsPerServer=4,
            ConnectTimeout=TimeSpan.FromSeconds(8),PooledConnectionLifetime=TimeSpan.FromMinutes(2)
        };
        // An empty certificate collection prevents any automatic client-cert
        // selection. Neither origin nor proxy authentication is retried here.
        handler.SslOptions.ClientCertificates=new();
        client=new(handler){Timeout=Timeout.InfiniteTimeSpan,MaxResponseContentBufferSize=MaximumBodyBytes};
    }
    internal static Uri ValidateUrl(string value)
    {
        if(value.Length is 0 or >8192 || value.Any(c=>char.IsControl(c)) || !Uri.TryCreate(value,UriKind.Absolute,out var uri)
            || uri.Scheme is not ("http" or "https") || uri.UserInfo!="" || uri.Host=="" || uri.Fragment!="" || uri.AbsoluteUri.Length>8192)
            throw new ArgumentException("Only absolute HTTP(S) URLs without credentials or fragments are supported.");
        return uri;
    }
    internal static void ValidateCache(string cache)
    {if(cache is not ("default" or "force-cache" or "no-cache" or "no-store" or "reload"))throw new ArgumentException("Unsupported fetch cache policy.");}
    internal static Request PrepareRequest(string method,string[][] headers,string? bodyBase64)
    {
        method=method.ToUpperInvariant();if(!Methods.Contains(method))throw new ArgumentException("Unsupported extension HTTP method.");
        if(headers.Length>64)throw new ArgumentException("Too many extension request headers.");
        var seen=new HashSet<string>(StringComparer.OrdinalIgnoreCase);var copies=new List<string[]>();int headerBytes=0;
        foreach(var pair in headers){
            if(pair.Length!=2)throw new ArgumentException("Invalid extension request header.");
            var name=pair[0];var value=pair[1];
            if(name.Length is 0 or >256 || name.Any(symbol=>!char.IsAsciiLetterOrDigit(symbol) && !"!#$%&'*+-.^_`|~".Contains(symbol))
                || !seen.Add(name) || ForbiddenHeaders.Contains(name) || name.StartsWith("sec-",StringComparison.OrdinalIgnoreCase) || name.StartsWith("proxy-",StringComparison.OrdinalIgnoreCase)
                || value.Length>8192 || value.Any(symbol=>symbol<' ' || symbol>'~'))throw new ArgumentException("An extension request header is forbidden or invalid.");
            if((headerBytes+=name.Length+value.Length+4)>16*1024)throw new ArgumentException("Extension request headers exceed the limit.");
            copies.Add([name.ToLowerInvariant(),value]);
        }
        byte[]? body=null;
        if(bodyBase64!=null){
            if(method is "GET" or "HEAD" || bodyBase64.Length>699052)throw new ArgumentException("GET/HEAD cannot have a body, and request bodies are limited to 512 KiB.");
            try{body=Convert.FromBase64String(bodyBase64);}catch(FormatException){throw new ArgumentException("Invalid extension request body encoding.");}
            if(body.Length>MaximumRequestBodyBytes || Convert.ToBase64String(body)!=bodyBase64)throw new ArgumentException("Invalid or oversized extension request body.");
        }
        return new(method,copies.ToArray(),body);
    }

    // Retain the original GET helper signature for its callers; new requests
    // carry a detached validated method/header/body snapshot across workers.
    internal Task<Result> FetchAsync(Uri initial,string redirect,string cache,Func<Uri,CancellationToken,Task> authorize,CancellationToken token)
        =>FetchAsync(initial,new("GET",[],null),redirect,cache,authorize,token);
    internal async Task<Result> FetchAsync(Uri initial,Request original,string redirect,string cache,Func<Uri,CancellationToken,Task> authorize,CancellationToken token,DnrManagedHeaderHooks? declarative=null,Func<Uri,bool,CancellationToken,Task>? connectPolicy=null)
    {
        if(redirect is not ("follow" or "error"))throw new ArgumentException("Unsupported redirect policy.");
        ValidateCache(cache);
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(token);timeout.CancelAfter(MaximumDuration);
        var ct=timeout.Token;var current=ValidateUrl(initial.AbsoluteUri);bool redirected=false;
        var method=original.Method;var requestBody=original.Body;var requestHeaders=original.Headers;
        for(int hop=0;;hop++) {
            ct.ThrowIfCancellationRequested();await authorize(current,ct).ConfigureAwait(false);ct.ThrowIfCancellationRequested();
            if(connectPolicy!=null)await connectPolicy(current,hop!=0,ct).ConfigureAwait(false);ct.ThrowIfCancellationRequested();
            using var request=new HttpRequestMessage(new HttpMethod(method),current);
            if(requestBody!=null)request.Content=new ByteArrayContent(requestBody);
            foreach(var pair in requestHeaders){
                // HttpClient keeps content headers on HttpContent, including
                // a legal Content-Type on a bodyless SponsorBlock GET.
                if(!request.Headers.TryAddWithoutValidation(pair[0],pair[1])){
                    request.Content??=new ByteArrayContent([]);
                    if(!request.Content.Headers.TryAddWithoutValidation(pair[0],pair[1]))throw new ArgumentException("Unsupported extension HTTP header.");
                }
            }
            // This broker has no response cache. Reload supplies Fetch's default
            // no-cache request directives without replacing explicit extension
            // headers or changing any admission check.
            if(cache=="reload"){
                if(!request.Headers.Contains("Pragma"))request.Headers.Pragma.ParseAdd("no-cache");
                if(!request.Headers.Contains("Cache-Control"))request.Headers.CacheControl=new(){NoCache=true};
            }
            else if(cache is "no-cache" or "no-store")request.Headers.CacheControl=new(){NoCache=true,NoStore=cache=="no-store"};
            // .NET prefers proxy.Credentials over DefaultProxyCredentials.
            // Preserve its normal routing/PAC/failover object and refuse an
            // authenticated proxy configuration; never bypass it or mutate it.
            if(HttpClient.DefaultProxy.Credentials!=null)throw new NotSupportedException("Credential-bearing system proxy configurations are not supported by the cookie-less broker.");
            // No browser Cookie/Authorization/referrer or ambient credentials
            // enter this client. Explicit extension-owned Authorization may be
            // supplied, but is removed on a cross-origin redirect below.
            // force-cache is an empty-cache miss; no response cache is kept.
            await ApplyDeclarativeRequest(declarative,request,ct).ConfigureAwait(false);
            // Header hooks can await UI work; repeat current policy immediately
            // before the actual network send, preserving this hop's redirect bit.
            if(connectPolicy!=null)await connectPolicy(current,hop!=0,ct).ConfigureAwait(false);ct.ThrowIfCancellationRequested();
            using var response=await client.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            var status=(int)response.StatusCode;
            if(status<200 || status>599)throw new HttpRequestException("Unsupported HTTP response status.");
            await ApplyDeclarativeResponse(declarative,response,ct).ConfigureAwait(false);
            if(status is 301 or 302 or 303 or 307 or 308 && response.Headers.Location is {} location) {
                if(redirect=="error")throw new HttpRequestException("Redirect refused by the fetch redirect policy.");
                if(hop>=MaximumRedirects)throw new HttpRequestException("Too many extension fetch redirects.");
                var next=ValidateUrl(new Uri(current,location).AbsoluteUri);
                // Fetch's POST301/302 and non-GET/HEAD303 rewrite removes the
                // body and its representation headers. 307/308 replay the
                // bounded immutable body, preserving its original method.
                if((status is 301 or 302 && method=="POST") || status==303 && method is not ("GET" or "HEAD")){
                    method="GET";requestBody=null;requestHeaders=requestHeaders.Where(pair=>!BodyHeaders.Contains(pair[0])).ToArray();
                }
                if(current.Scheme!=next.Scheme || current.IdnHost!=next.IdnHost || current.Port!=next.Port)
                    requestHeaders=requestHeaders.Where(pair=>!pair[0].Equals("authorization",StringComparison.OrdinalIgnoreCase)).ToArray();
                current=next;redirected=true;continue;
            }
            // Header bytes/count include filtered values too, so filtering
            // cannot turn an oversized adversarial response into an admission.
            var headers=new List<string[]>();int headerBytes=0,headerCount=0;
            foreach(var pair in response.Headers.Concat(response.Content.Headers))foreach(var value in pair.Value) {
                if(++headerCount>128 || (headerBytes+=Encoding.UTF8.GetByteCount(pair.Key)+Encoding.UTF8.GetByteCount(value)+4)>16*1024)
                    throw new HttpRequestException("Extension response headers exceed the limit.");
                if(!pair.Key.Equals("Set-Cookie",StringComparison.OrdinalIgnoreCase) && !pair.Key.Equals("Set-Cookie2",StringComparison.OrdinalIgnoreCase))headers.Add([pair.Key,value]);
            }
            var bodyless=method=="HEAD" || status is 204 or 205 or 304;
            if(!bodyless && response.Content.Headers.ContentLength>MaximumBodyBytes)throw new HttpRequestException("Extension response body exceeds the limit.");
            using var stream=await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var body=new MemoryStream();var buffer=new byte[16384];
            while(!bodyless) {
                int count=await stream.ReadAsync(buffer,ct).ConfigureAwait(false);if(count==0)break;
                if(body.Length+count>MaximumBodyBytes)throw new HttpRequestException("Extension response body exceeds the limit.");
                body.Write(buffer,0,count);
            }
            ct.ThrowIfCancellationRequested();await authorize(current,ct).ConfigureAwait(false);ct.ThrowIfCancellationRequested();
            // Null-body HTTP statuses are reconstructed with null by the shim.
            return new(status,response.ReasonPhrase??"",current.AbsoluteUri,redirected,headers.ToArray(),Convert.ToBase64String(body.GetBuffer(),0,(int)body.Length),bodyless);
        }
    }
    public void Dispose()=>client.Dispose();
}
