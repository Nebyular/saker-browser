using System.Net.Security;
using System.Security.Cryptography.X509Certificates;

namespace SakerBrowser;

// Says in plain words why a page didn't open. The engine reports libcurl's codes.
internal sealed partial class WebKitHost
{
    private const int CertificateRefused=60;
    private static string LoadErrorText(string domain,int code,string address,string engineText)
    {
        var known=domain.Contains("curl",StringComparison.OrdinalIgnoreCase);
        var host=Uri.TryCreate(address,UriKind.Absolute,out var url) && url.IdnHost.Length!=0?url.IdnHost:"this website";
        return (known?code:0) switch{
            6=>"Saker couldn't find "+host+". Check the address and your internet connection.",
            7=>host+" refused the connection or isn't running.",
            28=>host+" took too long to answer.",
            35=>host+" couldn't make a secure connection.",
            52 or 56=>host+" closed the connection before the page arrived.",
            CertificateRefused=>"The certificate of "+host+" can't be trusted, so someone could be pretending to be this website. Saker didn't open the page.",
            _=>engineText}+" ("+code+")";
    }
    // Adds what is wrong with the certificate. The handshake here is always
    // refused too: no request is sent, and nothing is trusted because of it.
    private async void ExplainCertificate(EngineTab tab,string domain,int code)
    {
        if(code!=CertificateRefused || !domain.Contains("curl",StringComparison.OrdinalIgnoreCase)
            || !Uri.TryCreate(tab.FailedUrl,UriKind.Absolute,out var url) || url.Scheme!="https")return;
        var message=tab.Error;var failed=tab.FailedUrl;
        try{
            var problem=await Task.Run(()=>CertificateProblemAsync(url));
            if(problem==null || disposed || tab.Closed || tab.Error!=message || tab.FailedUrl!=failed)return;
            tab.Error=message+Environment.NewLine+problem;changed(tab);
        }catch(Exception error){Log.Write("Certificate explanation: "+error.GetType().Name);}
    }
    // Checks a certificate without fetching anything from addresses written in it.
    private static SslClientAuthenticationOptions QuietTls()=>new(){CertificateChainPolicy=new X509ChainPolicy{DisableCertificateDownloads=true,RevocationMode=X509RevocationMode.NoCheck}};
    private static async Task<string?> CertificateProblemAsync(Uri url)
    {
        string? problem=null;
        using var handler=new SocketsHttpHandler{UseCookies=false,AllowAutoRedirect=false,Credentials=null};
        handler.SslOptions=QuietTls();
        handler.SslOptions.RemoteCertificateValidationCallback=(_,certificate,chain,errors)=>{
            problem=DescribeCertificate(certificate as X509Certificate2,chain?.ChainStatus.Aggregate(X509ChainStatusFlags.NoError,(all,value)=>all|value.Status)??X509ChainStatusFlags.NoError,errors,url.IdnHost,DateTime.Now);
            return false;
        };
        using var client=new HttpClient(handler){Timeout=TimeSpan.FromSeconds(30)};
        try{using var _=await client.SendAsync(new HttpRequestMessage(HttpMethod.Head,url.GetLeftPart(UriPartial.Authority)+"/")).ConfigureAwait(false);}
        catch(Exception error) when(error is HttpRequestException or OperationCanceledException){ }
        return problem;
    }
    internal static string? DescribeCertificate(X509Certificate2? certificate,X509ChainStatusFlags chain,SslPolicyErrors errors,string host,DateTime now)
    {
        if(certificate==null || errors.HasFlag(SslPolicyErrors.RemoteCertificateNotAvailable))return "The website sent no certificate.";
        if(chain.HasFlag(X509ChainStatusFlags.Revoked))return "The certificate has been revoked by its issuer.";
        if(now>certificate.NotAfter)return "The certificate expired on "+certificate.NotAfter.ToString("d")+".";
        if(now<certificate.NotBefore)return "The certificate isn't valid until "+certificate.NotBefore.ToString("d")+". Check this PC's date and time.";
        if(errors.HasFlag(SslPolicyErrors.RemoteCertificateNameMismatch))return "The certificate belongs to another website, not "+host+".";
        if(certificate.SubjectName.RawData.AsSpan().SequenceEqual(certificate.IssuerName.RawData))return "The website made this certificate itself (self-signed).";
        if(errors.HasFlag(SslPolicyErrors.RemoteCertificateChainErrors))return "The certificate comes from an issuer Windows doesn't trust.";
        return null;
    }
}
