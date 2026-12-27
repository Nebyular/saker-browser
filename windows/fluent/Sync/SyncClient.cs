using System.Buffers;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;

namespace SakerBrowser;

// How a client reaches its server, and the certificate that server presented. Tests replace it.
internal abstract class SyncTransport : IDisposable
{
    internal abstract HttpMessageInvoker Http {get;}
    internal abstract SyncCertificate? Presented {get;}
    // Why the last connection was refused, once.
    internal abstract SyncException? TakeRefusal();
    public abstract void Dispose();
}

// HTTPS with the system's own check of the certificate or, when a pin is set, the pinned key only. No redirects, cookies or stored
// credentials: the token only ever goes to the server's own address.
internal sealed class SyncTlsTransport : SyncTransport
{
    private readonly string? pin;private readonly bool oneKey;private readonly Lock gate=new();
    private SyncCertificate? presented;private SyncException? refusal;
    internal override HttpMessageInvoker Http {get;}

    // `oneKey`: every connection must present the key the first one did, so a proof goes where its challenge came from (spec 7.3).
    internal SyncTlsTransport(string? pin,bool oneKey)
    {
        this.pin=pin;this.oneKey=oneKey;
        Http=new(new SocketsHttpHandler{
            AllowAutoRedirect=false,UseCookies=false,Credentials=null,DefaultProxyCredentials=null,PreAuthenticate=false,
            AutomaticDecompression=DecompressionMethods.None,ConnectTimeout=TimeSpan.FromSeconds(20),MaxResponseHeadersLength=32,
            SslOptions=new(){RemoteCertificateValidationCallback=Check},
        });
    }

    internal override SyncCertificate? Presented {get{lock(gate)return presented;}}
    internal override SyncException? TakeRefusal(){lock(gate){var taken=refusal;refusal=null;return taken;}}

    private bool Check(object sender,X509Certificate? certificate,X509Chain? chain,SslPolicyErrors errors)
    {
        if(certificate==null)return false;
        SyncCertificate seen;
        try{seen=SyncCertificate.From(certificate);}catch(Exception error) when(error is System.Security.Cryptography.CryptographicException or System.Formats.Asn1.AsnContentException){return false;}
        return Accept(seen,errors==SslPolicyErrors.None);
    }

    internal bool Accept(SyncCertificate seen,bool trusted)
    {
        lock(gate){
            if(pin!=null&&seen.Pin!=pin){refusal=new(SyncError.CertificateChanged){Certificate=seen};return false;}
            if(pin==null&&!trusted){refusal=new(SyncError.UntrustedCertificate){Certificate=seen};return false;}
            if(oneKey&&presented!=null&&seen.Pin!=presented.Pin){refusal=new(SyncError.CertificateSwitched);return false;}
            presented=seen;return true;
        }
    }

    public override void Dispose()=>Http.Dispose();
}

// The Saker Sync Server's HTTP API, version 2 (spec section 7).
internal sealed class SyncClient : IDisposable
{
    // The most Saker reads of a response: a page of records (at most the server's batch limit, 64 MiB, of ciphertext in base64, plus
    // envelopes), the key bundle (at most a record's 16 MiB), anything else, and an error's body, read only for a short message.
    internal const int RecordsLimit=96<<20,BundleLimit=24<<20,ResponseLimit=1<<20,ErrorLimit=16<<10;
    // The longest line of the change notification stream; its events are a few dozen bytes.
    internal const int EventLineLimit=4096;
    internal static string AppVersion {get;set;}="0.1.3";
    internal const string Platform="windows";
    // No bytes for this long ends a request; the stream has a comment every 30 seconds.
    internal static readonly TimeSpan Silence=TimeSpan.FromSeconds(60),StreamSilence=TimeSpan.FromSeconds(90);

    private readonly SyncTransport transport;private readonly string? token;
    internal SyncServerAddress Server {get;}
    internal SyncClient(SyncServerAddress server,string? token=null,SyncTransport? transport=null)
    {
        if(server.Url.Scheme!="https")throw new SyncException(SyncError.InsecureAddress);
        Server=server;this.token=token;this.transport=transport??new SyncTlsTransport(server.Pin,false);
    }
    internal bool HasToken=>token!=null;
    internal SyncCertificate? Presented=>transport.Presented;
    public void Dispose()=>transport.Dispose();

    // MARK: Requests

    private HttpRequestMessage Request(HttpMethod method,string path,byte[]? body,bool authorised)
    {
        var request=new HttpRequestMessage(method,new Uri(Server.Url,path)){Version=HttpVersion.Version11,VersionPolicy=HttpVersionPolicy.RequestVersionOrLower};
        request.Headers.UserAgent.ParseAdd($"Saker/{AppVersion} ({Platform})");request.Headers.Accept.ParseAdd("application/json");
        if(body!=null){request.Content=new ByteArrayContent(body);request.Content.Headers.ContentType=new("application/json"){CharSet="utf-8"};}
        if(authorised){
            // A token from the server goes into a header: only plain characters.
            if(token==null||!token.All(c=>c is >'!' and <='~'))throw new SyncException(SyncError.SignedOut);
            request.Headers.Authorization=new AuthenticationHeaderValue("Bearer",token);
        }
        return request;
    }

    private async Task<T> Send<T>(HttpRequestMessage request,Func<JsonElement,T> read,int limit,CancellationToken cancellation)
    {
        using(request){
            using var patience=CancellationTokenSource.CreateLinkedTokenSource(cancellation);patience.CancelAfter(Silence+TimeSpan.FromSeconds(60));
            try{
                using var response=await transport.Http.SendAsync(request,patience.Token).ConfigureAwait(false);
                bool success=response.StatusCode is HttpStatusCode.OK or HttpStatusCode.Created or HttpStatusCode.NoContent;
                var body=await ReadBounded(response,success?limit:ErrorLimit,!success,patience).ConfigureAwait(false);
                if(!success)throw Failure(response,body);
                return Decode(body,read);
            }catch(Exception error) when(error is not SyncException){throw Translate(error,cancellation);}
        }
    }

    private static T Decode<T>(ReadOnlyMemory<byte> body,Func<JsonElement,T> read)
    {
        try{
            using var document=JsonDocument.Parse(body.Length==0?"null"u8.ToArray():body);
            return read(document.RootElement);
        }catch(Exception error) when(error is JsonException or InvalidOperationException or FormatException or KeyNotFoundException or OverflowException){throw new SyncException(SyncError.BadResponse,error);}
    }

    private static async Task<ReadOnlyMemory<byte>> ReadBounded(HttpResponseMessage response,int limit,bool truncate,CancellationTokenSource patience)
    {
        if(!truncate&&response.Content.Headers.ContentLength>limit)throw new SyncException(SyncError.TooMuchData);
        using var stream=await response.Content.ReadAsStreamAsync(patience.Token).ConfigureAwait(false);
        using var output=new MemoryStream((int)Math.Min(response.Content.Headers.ContentLength??0,limit));var buffer=new byte[81920];
        while(true){
            patience.CancelAfter(Silence);
            int count=await stream.ReadAsync(buffer,patience.Token).ConfigureAwait(false);
            if(count==0)break;
            if(output.Length+count>limit){if(!truncate)throw new SyncException(SyncError.TooMuchData);break;}
            output.Write(buffer,0,count);
        }
        return output.GetBuffer().AsMemory(0,(int)output.Length);
    }

    private Exception Translate(Exception error,CancellationToken cancellation)
    {
        if(cancellation.IsCancellationRequested)return new OperationCanceledException(cancellation);
        if(transport.TakeRefusal() is {} refused)return refused;
        if(error is OperationCanceledException)return new SyncException(SyncError.Transport,error){Detail="it didn't answer in time."};
        return error is HttpRequestException or IOException or ObjectDisposedException?new SyncException(SyncError.Transport,error){Detail=SyncText.Clean(error.Message,160)??""}:error;
    }

    private static SyncException Failure(HttpResponseMessage response,ReadOnlyMemory<byte> body)
    {
        int status=(int)response.StatusCode;string code="",message="";SyncWrappedBundle? bundle=null;bool stale=false;
        var json=SyncJson.Parse(body.Span);
        // An error code is a few lower-case letters and hyphens, or nothing. A message is shown only in a short, clean form.
        if(json?["error"]?.Text is {Length:>=1 and <=32} given&&given.All(c=>char.IsAsciiLetterLower(c)||c=='-'))code=given;
        message=SyncText.Clean(json?["message"]?.Text,160)??"";
        if(json?["bundleRevision"]?.Int!=null)stale=true;
        if(json?["revision"]?.Int is {} revision&&Bytes(json["nonce"]) is {} nonce&&Bytes(json["ciphertext"]) is {} ciphertext)bundle=new(nonce,ciphertext,revision);
        var error=status switch{
            401=>SyncError.SignedOut,
            // The account speaks another version now: its tokens for this one are of no use (spec 7.1).
            403 when code=="wrong-version"=>SyncError.SignedOut,
            421=>SyncError.WrongAddress,
            409 when code=="challenge"=>SyncError.Challenge,
            409 when stale=>SyncError.StaleBundle,
            // The server's bundle beside the error may be cut off here (ErrorLimit); it is then read again.
            409 when bundle!=null||code==""=>SyncError.BundleConflict,
            _=>SyncError.Server,
        };
        TimeSpan? retry=response.Headers.TryGetValues("Retry-After",out var values)&&int.TryParse(values.First(),NumberStyles.None,CultureInfo.InvariantCulture,out int seconds)?TimeSpan.FromSeconds(Math.Min(seconds,86_400)):null;
        return new(error){Status=status,Code=code,Detail=message,Bundle=bundle,RetryAfter=retry};
    }
    private static byte[]? Bytes(SyncJson? value){try{return value?.Text is {} text?Convert.FromBase64String(text):null;}catch(FormatException){return null;}}

    private Task<T> Get<T>(string path,Func<JsonElement,T> read,CancellationToken cancellation,int limit=ResponseLimit)=>Send(Request(HttpMethod.Get,path,null,true),read,limit,cancellation);
    private Task<T> Post<T>(HttpMethod method,string path,Action<Utf8JsonWriter> write,Func<JsonElement,T> read,CancellationToken cancellation,bool authorised=true,int limit=ResponseLimit)=>
        Send(Request(method,path,Body(write),authorised),read,limit,cancellation);
    private Task Delete(string path,CancellationToken cancellation)=>Send(Request(HttpMethod.Delete,path,null,true),_=>true,ResponseLimit,cancellation);

    private static byte[] Body(Action<Utf8JsonWriter> write)
    {
        var output=new ArrayBufferWriter<byte>();
        using(var writer=new Utf8JsonWriter(output)){writer.WriteStartObject();write(writer);writer.WriteEndObject();}
        return output.WrittenSpan.ToArray();
    }

    // MARK: API

    // Refuses a server that doesn't speak version 2 (section 7.2).
    internal async Task<SyncInfo> Info(CancellationToken cancellation)
    {
        var info=await Send(Request(HttpMethod.Get,"v1/info",null,false),root=>{
            var limits=root.GetProperty("limits");
            // The server's numbers are used in arithmetic and to size batches, so they are kept to what a server may be set to.
            long Limit(string name,long most){long value=limits.GetProperty(name).GetInt64();return value>0?Math.Min(value,most):throw new FormatException();}
            return new SyncInfo(root.GetProperty("server").GetString()??"",root.GetProperty("version").GetString()??"",
                root.GetProperty("protocol").EnumerateArray().Select(v=>v.GetInt32()).ToArray(),root.GetProperty("registration").GetString()??"",
                new((int)Limit("recordBytes",16<<20),(int)Limit("batchRecords",5000),(int)Limit("batchBytes",64<<20),Limit("accountBytes",1L<<40)));
        },ResponseLimit,cancellation).ConfigureAwait(false);
        return info.Protocol.Contains(2)?info:throw new SyncException(SyncError.UnsupportedServer);
    }

    internal Task<(SyncKdf Kdf,byte[] Challenge)> Prelogin(string username,CancellationToken cancellation)=>
        Post(HttpMethod.Post,"v2/prelogin",w=>w.WriteString("username",username),root=>{
            var kdf=root.GetProperty("kdf");var challenge=root.GetProperty("challenge").GetBytesFromBase64();
            if(challenge.Length is <16 or >256)throw new FormatException();
            return (new SyncKdf(kdf.GetProperty("salt").GetBytesFromBase64(),kdf.GetProperty("memory").GetInt32(),kdf.GetProperty("iterations").GetInt32()),challenge);
        },cancellation,false);

    // Signs a challenge for the address the user gave and the certificate this client's own connection presented (section 7.3).
    internal SyncProof Prove(SyncKeys keys,string purpose,string username,byte[] challenge,byte[] detail)
    {
        var spki=(Presented??throw new SyncException(SyncError.BadResponse)).Spki;string host=SyncCrypto.ProofHost(Server.Url);
        return new(challenge,host,spki,keys.Sign(SyncCrypto.ProofMessage(purpose,username,host,spki,challenge,detail)));
    }

    private static void Write(Utf8JsonWriter w,SyncProof proof)
    {
        w.WriteStartObject("proof");w.WriteBase64String("challenge",proof.Challenge);w.WriteString("host",proof.Host);
        w.WriteBase64String("spki",proof.Spki);w.WriteBase64String("signature",proof.Signature);w.WriteEndObject();
    }
    private static void Write(Utf8JsonWriter w,SyncKdf kdf)
    {
        w.WriteStartObject("kdf");w.WriteBase64String("salt",kdf.Salt);w.WriteNumber("memory",kdf.Memory);w.WriteNumber("iterations",kdf.Iterations);w.WriteEndObject();
    }
    private static void Write(Utf8JsonWriter w,SyncWrappedBundle bundle,bool revision)
    {
        w.WriteBase64String("nonce",bundle.Nonce);w.WriteBase64String("ciphertext",bundle.Ciphertext);if(revision)w.WriteNumber("revision",bundle.Revision);
    }
    private static SyncSignedIn SignedIn(JsonElement root)=>new(Name(root,"device",64),Name(root,"token",512));
    private static string Name(JsonElement root,string field,int most)=>root.GetProperty(field).GetString() is {Length:>0} text&&text.Length<=most?text:throw new FormatException();

    internal Task<SyncSignedIn> CreateAccount(string username,string? invite,byte[] publicKey,SyncKdf kdf,SyncWrappedBundle bundle,SyncProof proof,string deviceName,CancellationToken cancellation)=>
        Post(HttpMethod.Post,"v2/accounts",w=>{
            w.WriteString("username",username);if(!string.IsNullOrEmpty(invite))w.WriteString("invite",invite);w.WriteBase64String("publicKey",publicKey);Write(w,kdf);
            // The server stores the first bundle as revision 1 without being told.
            w.WriteStartObject("bundle");Write(w,bundle,false);w.WriteEndObject();
            Write(w,proof);w.WriteString("deviceName",deviceName);w.WriteString("platform",Platform);
        },SignedIn,cancellation,false);

    internal Task<SyncSignedIn> SignIn(string username,SyncProof proof,string deviceName,CancellationToken cancellation)=>
        Post(HttpMethod.Post,"v2/sessions",w=>{w.WriteString("username",username);Write(w,proof);w.WriteString("deviceName",deviceName);w.WriteString("platform",Platform);},SignedIn,cancellation,false);

    internal Task SignOut(CancellationToken cancellation)=>Delete("v2/sessions/current",cancellation);

    internal Task<long> ChangePassphrase(SyncProof proof,byte[] publicKey,SyncKdf kdf,SyncWrappedBundle bundle,CancellationToken cancellation)=>
        Post(HttpMethod.Post,"v2/account/passphrase",w=>{
            Write(w,proof);w.WriteBase64String("publicKey",publicKey);Write(w,kdf);w.WriteStartObject("bundle");Write(w,bundle,true);w.WriteEndObject();
        },root=>root.GetProperty("revision").GetInt64(),cancellation);

    internal Task<IReadOnlyList<SyncDevice>> Devices(CancellationToken cancellation)=>Get<IReadOnlyList<SyncDevice>>("v2/devices",root=>
        root.EnumerateArray().Take(1000).Select(d=>new SyncDevice(Name(d,"id",64),SyncText.Clean(d.GetProperty("name").GetString(),64)??"Unnamed device",
            d.GetProperty("platform").GetString() is {} platform&&SyncText.ValidPlatform(platform)?platform:"",SyncText.Date(d.GetProperty("created").GetString()),
            SyncText.Date(d.GetProperty("lastSeen").GetString()),d.GetProperty("current").GetBoolean())).ToArray(),cancellation);

    internal Task RemoveDevice(string id,CancellationToken cancellation)=>
        id.Length is >0 and <=64&&id.All(c=>char.IsAsciiLetterOrDigit(c)||c=='-')?Delete("v2/devices/"+id,cancellation):throw new SyncException(SyncError.BadResponse);

    private static SyncWrappedBundle Bundle(JsonElement root)=>new(root.GetProperty("nonce").GetBytesFromBase64(),root.GetProperty("ciphertext").GetBytesFromBase64(),root.GetProperty("revision").GetInt64());
    internal Task<SyncWrappedBundle> Bundle(CancellationToken cancellation)=>Get("v2/bundle",Bundle,cancellation,BundleLimit);
    // Stores the bundle as its revision (the current one plus 1), or fails with BundleConflict.
    internal Task PutBundle(SyncWrappedBundle bundle,CancellationToken cancellation)=>Post(HttpMethod.Put,"v2/bundle",w=>Write(w,bundle,true),Bundle,cancellation,limit:BundleLimit);

    internal Task<SyncPage> Records(long since,string space,CancellationToken cancellation)=>
        Get(string.Create(CultureInfo.InvariantCulture,$"v2/records?since={since}&limit=1000&space={Uri.EscapeDataString(space)}"),root=>new SyncPage(
            root.GetProperty("records").EnumerateArray().Select(r=>{
                // The lengths the server itself allows: names are kept in memory before anything is decrypted.
                string Part(string name,int most)=>r.GetProperty(name).GetString() is {} text&&text.Length<=most?text:throw new FormatException();
                byte[]? Blob(string name)=>r.TryGetProperty(name,out var value)&&value.ValueKind!=JsonValueKind.Null?value.GetBytesFromBase64():null;
                var nonce=Blob("nonce");if(nonce?.Length>64)throw new FormatException();
                return new SyncEnvelope(Part("space",64),Part("collection",32),Part("id",64),nonce,Blob("ciphertext"),r.TryGetProperty("deleted",out var deleted)&&deleted.GetBoolean(),r.GetProperty("cursor").GetInt64());
            }).ToArray(),root.GetProperty("cursor").GetInt64(),root.GetProperty("more").GetBoolean(),root.GetProperty("bundleRevision").GetInt64(),root.GetProperty("oldest").GetInt64()),cancellation,RecordsLimit);

    // Sends records encrypted with the keys of bundle `revision`. If the bundle has changed since, nothing is stored (StaleBundle).
    internal Task<long> Send(IReadOnlyCollection<SyncEnvelope> records,long revision,CancellationToken cancellation)=>Post(HttpMethod.Post,"v2/records",w=>{
        w.WriteStartArray("records");
        foreach(var r in records){
            w.WriteStartObject();w.WriteString("space",r.Space);w.WriteString("collection",r.Collection);w.WriteString("id",r.Id);
            w.WriteBase64String("nonce",r.Nonce);w.WriteBase64String("ciphertext",r.Ciphertext);w.WriteBoolean("deleted",r.Deleted);
            if(r.IfCursor is {} cursor)w.WriteNumber("ifCursor",cursor);
            w.WriteEndObject();
        }
        w.WriteEndArray();w.WriteNumber("bundleRevision",revision);
    },root=>root.GetProperty("cursor").GetInt64(),cancellation);

    // Section 7.8: reports each change's cursor until the stream ends (the server closes it after an hour).
    internal async Task Listen(Action connected,Action<long> changed,CancellationToken cancellation)
    {
        using var request=Request(HttpMethod.Get,"v2/events",null,true);request.Headers.Accept.Clear();request.Headers.Accept.ParseAdd("text/event-stream");
        using var patience=CancellationTokenSource.CreateLinkedTokenSource(cancellation);patience.CancelAfter(Silence);
        try{
            using var response=await transport.Http.SendAsync(request,patience.Token).ConfigureAwait(false);
            if(response.StatusCode!=HttpStatusCode.OK)throw Failure(response,await ReadBounded(response,ErrorLimit,true,patience).ConfigureAwait(false));
            connected();
            using var stream=await response.Content.ReadAsStreamAsync(patience.Token).ConfigureAwait(false);
            // Lines are read by hand, so a server can't send one without end.
            var line=new byte[EventLineLimit];int length=0;var buffer=new byte[EventLineLimit];
            while(true){
                patience.CancelAfter(StreamSilence);
                int count=await stream.ReadAsync(buffer,patience.Token).ConfigureAwait(false);
                if(count==0)return;
                for(int i=0;i<count;i++){
                    if(buffer[i]=='\n'){
                        if(line.AsSpan(0,length).StartsWith("data:"u8)&&SyncJson.Parse(line.AsSpan(5,length-5))?["cursor"]?.Int is {} cursor)changed(cursor);
                        length=0;
                    }else if(buffer[i]!='\r'){
                        if(length==line.Length)throw new SyncException(SyncError.BadResponse);
                        line[length++]=buffer[i];
                    }
                }
            }
        }catch(Exception error) when(error is not SyncException){throw Translate(error,cancellation);}
    }

    // MARK: Certificate

    // Connects once and reports the certificate the server presents and whether Windows trusts it, for the user to confirm before
    // pinning. Never sends anything but GET /v1/info.
    internal static async Task<(SyncCertificate Certificate,bool Trusted,SyncInfo? Info)> Inspect(Uri url,CancellationToken cancellation)
    {
        using var probe=new SyncClient(new(url));
        try{
            var info=await probe.Info(cancellation).ConfigureAwait(false);
            return (probe.Presented??throw new SyncException(SyncError.BadResponse),true,info);
        }catch(SyncException error) when(error.Error==SyncError.UntrustedCertificate&&error.Certificate!=null){return (error.Certificate,false,null);}
    }
}
