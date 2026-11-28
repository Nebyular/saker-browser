using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SakerBrowser;

internal enum FeedbackKind { Bug, FeatureRequest }
internal sealed record FeedbackSubmission(FeedbackKind Kind,string Title,string Description,string Version,string OperatingSystem,string ProcessArchitecture,byte[]? ScreenshotPng);
internal sealed record FeedbackSendResult(bool Success,string Message,string? ReportId=null);

// Optional development feedback only. It receives explicit user configuration;
// public GitHub updates never read this endpoint, TLS pin or report data.
internal sealed class SakerServiceClient : IDisposable
{
    internal Uri Endpoint {get;}
    private readonly HttpClient http;
    internal SakerServiceClient(Uri endpoint,string tlsSpkiSha256)
    {
        Need(endpoint.IsAbsoluteUri&&endpoint.Scheme=="https"&&endpoint.UserInfo==""&&endpoint.AbsolutePath=="/"&&endpoint.Query==""&&endpoint.Fragment=="","Choose an HTTPS feedback server origin.");Endpoint=endpoint;
        Need(Regex.IsMatch(tlsSpkiSha256,"^[a-f0-9]{64}$",RegexOptions.CultureInvariant),"A canonical feedback TLS public-key digest is required.");
        var handler=new HttpClientHandler{AllowAutoRedirect=false,UseCookies=false,UseProxy=false,AutomaticDecompression=DecompressionMethods.None};
        handler.ServerCertificateCustomValidationCallback=(_,certificate,_,errors)=>{
            if(certificate==null||(errors&(SslPolicyErrors.RemoteCertificateNameMismatch|SslPolicyErrors.RemoteCertificateNotAvailable))!=0)return false;
            using var key=certificate.GetRSAPublicKey();return key!=null&&Convert.ToHexStringLower(SHA256.HashData(key.ExportSubjectPublicKeyInfo()))==tlsSpkiSha256&&DateTime.UtcNow>=certificate.NotBefore.ToUniversalTime()&&DateTime.UtcNow<=certificate.NotAfter.ToUniversalTime();
        };
        http=new(handler){Timeout=TimeSpan.FromSeconds(45)};http.DefaultRequestHeaders.UserAgent.ParseAdd("Saker/"+SakerBrand.Version);
    }
    internal async Task<FeedbackSendResult> SendAsync(FeedbackSubmission submission,CancellationToken cancellation)
    {
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(cancellation);deadline.CancelAfter(TimeSpan.FromSeconds(45));
        Need(submission.Title.Trim().Length is >0 and <=160&&Encoding.UTF8.GetByteCount(submission.Description) is >0 and <=65536,"Please shorten the feedback text.");Need(submission.ScreenshotPng==null||submission.Kind==FeedbackKind.Bug&&submission.ScreenshotPng.Length<=8*1024*1024,"Screenshot is too large.");
        var body=new{schemaVersion=1,kind=submission.Kind==FeedbackKind.Bug?"bug":"feature",title=submission.Title.Trim(),body=submission.Description,version=submission.Version,osVersion=submission.OperatingSystem,architecture=submission.ProcessArchitecture,screenshotPngBase64=submission.ScreenshotPng==null?null:Convert.ToBase64String(submission.ScreenshotPng)};
        using var request=new HttpRequestMessage(HttpMethod.Post,new Uri(Endpoint,"api/feedback")){Content=new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(body))};request.Content.Headers.ContentType=new("application/json");
        using var response=await http.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,deadline.Token).ConfigureAwait(false);response.EnsureSuccessStatusCode();using var document=GitHubUpdateProtocol.Document(await GitHubUpdateClient.ReadBoundedAsync(response.Content,4096,deadline.Token).ConfigureAwait(false),4096);var result=document.RootElement;
        Fields(result,"id","receivedUtc");string id=result.GetProperty("id").GetString()??"";Need(Regex.IsMatch(id,"^[a-f0-9]{32}$",RegexOptions.CultureInvariant),"Feedback acknowledgement is invalid.");_=result.GetProperty("receivedUtc").GetDateTimeOffset();return new(true,"Your feedback was sent. Thank you.",id);
    }
    internal static void Fields(JsonElement value,params string[] fields)=>GitHubUpdateProtocol.Fields(value,fields);
    private static void Need(bool condition,string message){if(!condition)throw new InvalidDataException(message);}
    public void Dispose()=>http.Dispose();
}
