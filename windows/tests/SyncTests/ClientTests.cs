using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace SakerBrowser.SyncTests;

// A bare TLS server on this device that answers each request as told.
internal sealed class TlsServer : IDisposable
{
    private readonly TcpListener listener=new(IPAddress.Loopback,0);private readonly CancellationTokenSource stop=new();
    internal X509Certificate2 Certificate;internal readonly ConcurrentQueue<string> Requests=new();
    internal Func<string,byte[],Stream,Task> Answer=(_,_,_)=>Task.CompletedTask;
    internal Uri Url=>new($"https://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/");
    internal string Pin=>SyncCertificate.From(Certificate).Pin;

    internal TlsServer(){Certificate=NewCertificate();listener.Start();_=Accept();}
    internal static X509Certificate2 NewCertificate()
    {
        using var key=ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var made=new CertificateRequest("CN=Test\u202Eserver",key,HashAlgorithmName.SHA256).CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1),DateTimeOffset.UtcNow.AddDays(1));
        return X509CertificateLoader.LoadPkcs12(made.Export(X509ContentType.Pfx),null);
    }
    private async Task Accept(){try{while(true)_=Serve(await listener.AcceptTcpClientAsync(stop.Token));}catch(Exception error) when(error is OperationCanceledException or SocketException or ObjectDisposedException){}}
    private async Task Serve(TcpClient client)
    {
        try{
            using(client){
                using var tls=new SslStream(client.GetStream());await tls.AuthenticateAsServerAsync(Certificate);
                while(await ReadRequest(tls) is var (head,body)){Requests.Enqueue(head);await Answer(head,body,tls);await tls.FlushAsync();}
            }
        }catch(Exception error) when(error is IOException or System.Security.Authentication.AuthenticationException or SocketException or ObjectDisposedException){}
    }
    internal static async Task<(string Head,byte[] Body)?> ReadRequest(Stream stream)
    {
        var head=new List<byte>();var one=new byte[1];
        while(!(head.Count>4&&head[^1]=='\n'&&head[^3]=='\n')){if(await stream.ReadAsync(one)==0)return null;head.Add(one[0]);}
        string text=Encoding.ASCII.GetString(head.ToArray());int length=text.Split("\r\n").Where(l=>l.StartsWith("Content-Length:",StringComparison.OrdinalIgnoreCase)).Select(l=>int.Parse(l[15..])).FirstOrDefault();
        var body=new byte[length];await stream.ReadExactlyAsync(body);return (text,body);
    }
    internal static Task Text(Stream stream,string text)=>stream.WriteAsync(Encoding.UTF8.GetBytes(text)).AsTask();
    internal static Task Json(Stream stream,int status,string json,string headers="")=>Text(stream,$"HTTP/1.1 {status} X\r\nContent-Type: application/json\r\n{headers}Content-Length: {Encoding.UTF8.GetByteCount(json)}\r\n\r\n{json}");
    public void Dispose(){stop.Cancel();listener.Stop();Certificate.Dispose();}
}

// The client over real TLS.
internal static class ClientTests
{
    private const string Info="{\"server\":\"saker-sync\",\"version\":\"9\",\"protocol\":[1,2],\"registration\":\"open\",\"limits\":{\"recordBytes\":99999999999,\"batchRecords\":999999,\"batchBytes\":99999999999,\"accountBytes\":1}}";
    private static SyncClient Client(TlsServer server,string? token="token")=>new(new(server.Url,server.Pin),token);

    [Test] internal static async Task CertificatesArePinnedOrTrusted()
    {
        using var server=new TlsServer();server.Answer=(_,_,s)=>TlsServer.Json(s,200,Info);
        var (certificate,trusted,info)=await SyncClient.Inspect(server.Url,default);
        Check.That(!trusted&&info==null&&certificate.Pin==server.Pin&&certificate.Subject=="Testserver"&&certificate.Grouped.Length==79,"inspected: "+certificate);
        Check.Equal(server.Requests.Count,0,"nothing is sent before it is trusted");
        using(var client=new SyncClient(new(server.Url),"token")){var refused=await Check.Fails(SyncError.UntrustedCertificate,()=>client.Info(default),"untrusted");Check.Equal(refused.Certificate?.Pin,server.Pin,"which one");}
        using(var client=Client(server)){
            var limits=(await client.Info(default)).Limits;Check.Equal(client.Presented?.Pin,server.Pin,"what the proof is bound to");
            Check.Equal(limits,new SyncLimits(16<<20,5000,64<<20,1),"limits are clamped");
        }
        string old=server.Pin;server.Certificate=TlsServer.NewCertificate();
        using(var client=new SyncClient(new(server.Url,old),"token")){var changed=await Check.Fails(SyncError.CertificateChanged,()=>client.Info(default),"another key");Check.That(changed.Message.Contains(changed.Certificate!.Grouped)&&changed.Certificate.Pin==server.Pin,"the new one is shown");}
        Check.Equal(server.Requests.Count,1,"and nothing was sent to it");
    }

    [Test] internal static void AProofNeedsOneKeyThroughout()
    {
        SyncCertificate one=new(new byte[32],"a",null),two=new([1,..new byte[31]],"a",null);
        using var prover=new SyncTlsTransport(null,true);Check.That(prover.Accept(one,true)&&prover.Accept(one,true)&&!prover.Accept(two,true),"a second key");
        Check.Equal(prover.TakeRefusal()?.Error,SyncError.CertificateSwitched,"start again");Check.Equal(prover.TakeRefusal()?.Error,null,"once");Check.Equal(prover.Presented,one,"the first stays");
        using var usual=new SyncTlsTransport(null,false);Check.That(usual.Accept(one,true)&&usual.Accept(two,true),"a renewed certificate is fine otherwise");
        using var pinned=new SyncTlsTransport(one.Pin,true);Check.That(pinned.Accept(one,false)&&!pinned.Accept(two,true),"a pin counts even for a trusted certificate");
    }

    [Test] internal static async Task NoRedirectsCookiesOrCompression()
    {
        using var server=new TlsServer();using var elsewhere=new TlsServer();
        server.Answer=(_,_,s)=>TlsServer.Json(s,302,"","Location: "+elsewhere.Url+"v1/info\r\nSet-Cookie: a=b; Path=/\r\n");using var client=Client(server);
        for(int i=0;i<2;i++)Check.Equal((await Check.Fails(SyncError.Server,()=>client.Devices(default),"redirect")).Status,302,"status");
        Check.Equal(elsewhere.Requests.Count,0,"not followed");Check.That(server.Requests.All(r=>!r.Contains("Cookie:")&&!r.Contains("Accept-Encoding")&&r.Contains("Authorization: Bearer token")&&r.Contains("User-Agent: Saker/")&&r.Contains("(windows)")),string.Join("",server.Requests));
    }

    [Test] internal static async Task ResponsesAreCapped()
    {
        using var server=new TlsServer();using var client=Client(server);long sent=0;
        server.Answer=(_,_,s)=>TlsServer.Text(s,"HTTP/1.1 200 OK\r\nContent-Length: 99999999999\r\n\r\n[");await Check.Fails(SyncError.TooMuchData,()=>client.Devices(default),"a long announcement");
        server.Answer=async (_,_,s)=>{await TlsServer.Text(s,"HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n");string chunk="10000\r\n"+new string(' ',65536)+"\r\n";while(true){await TlsServer.Text(s,chunk);sent+=65536;}};
        await Check.Fails(SyncError.TooMuchData,()=>client.Devices(default),"without end");Check.That(sent<40<<20,$"{sent} bytes");
        server.Answer=async (_,_,s)=>{await TlsServer.Text(s,"HTTP/1.1 500 X\r\nTransfer-Encoding: chunked\r\n\r\n");string chunk="10000\r\n"+new string('x',65536)+"\r\n";while(true)await TlsServer.Text(s,chunk);};
        Check.Equal((await Check.Fails(SyncError.Server,()=>client.Devices(default),"an endless error")).Detail,"","no text from it");
        server.Answer=(_,_,s)=>TlsServer.Json(s,429,"{\"error\":\"rate-limited\",\"message\":\"Slow\"}","Retry-After: 120\r\n");Check.Equal((await Check.Fails(SyncError.Server,()=>client.Devices(default),"limited")).RetryAfter,TimeSpan.FromSeconds(120),"Retry-After");
    }

    [Test] internal static async Task TheEventStreamHasALineLimit()
    {
        using var server=new TlsServer();using var client=Client(server);var seen=new List<long>();bool connected=false;
        server.Answer=async (_,_,s)=>{await TlsServer.Text(s,"HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nConnection: close\r\n\r\n: hello\n\nevent: changed\ndata: {\"cursor\": 7}\n\ndata: nonsense\n\nevent: changed\r\ndata:{\"cursor\":9}\r\n\r\n");s.Close();};
        await client.Listen(()=>connected=true,seen.Add,default);Check.That(connected,"connected");Check.Same(seen,[7L,9L],"cursors");
        server.Answer=async (_,_,s)=>{await TlsServer.Text(s,"HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\n\r\ndata: ");while(true)await TlsServer.Text(s,new string('x',4096));};
        await Check.Fails(SyncError.BadResponse,()=>client.Listen(()=>{},_=>{},default),"a line without end");
        using var stop=new CancellationTokenSource(300);server.Answer=(_,_,s)=>TlsServer.Text(s,"HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\n\r\n");
        try{await client.Listen(()=>{},_=>{},stop.Token);Check.That(false,"cancelled");}catch(OperationCanceledException){}
    }
}
