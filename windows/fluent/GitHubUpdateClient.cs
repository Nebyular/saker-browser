using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;

namespace SakerBrowser;

// No credentials, cookies, profile-derived headers, custom TLS callback or
// system proxy credentials cross this boundary. Redirects are checked manually.
internal sealed class GitHubUpdateClient : IDisposable
{
    private readonly HttpClient http;
    internal GitHubUpdateTrust Trust {get;}
    internal GitHubUpdateClient():this(GitHubUpdateProtocol.ReadTrust(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory,"Assets","SakerUpdates.json")))){}
    internal GitHubUpdateClient(GitHubUpdateTrust trust,HttpMessageHandler? handler=null)
    {
        Trust=trust;http=new(handler??new HttpClientHandler{AllowAutoRedirect=false,UseCookies=false,UseProxy=false,AutomaticDecompression=DecompressionMethods.None}){Timeout=TimeSpan.FromMinutes(10)};
    }
    internal static bool Allowed(Uri uri,bool api)
    {
        if(!uri.IsAbsoluteUri||uri.Scheme!="https"||uri.Port!=443||uri.UserInfo!=""||uri.Fragment!=""||uri.AbsoluteUri.Length>16384)return false;
        if(api)return uri.Host=="api.github.com"&&uri.AbsolutePath=="/repos/"+GitHubUpdateProtocol.Repository+"/releases";
        if(uri.Host is "release-assets.githubusercontent.com" or "objects.githubusercontent.com")return true;
        return uri.Host=="github.com"&&uri.Query==""&&uri.AbsolutePath.StartsWith("/"+GitHubUpdateProtocol.Repository+"/releases/download/",StringComparison.Ordinal);
    }
    private async Task<HttpResponseMessage> GetAsync(Uri location,bool api,CancellationToken cancellation)
    {
        for(int hop=0;hop<=4;hop++){
            GitHubUpdateProtocol.Need(Allowed(location,api),"Update redirect destination refused.");
            using var request=new HttpRequestMessage(HttpMethod.Get,location);
            request.Headers.UserAgent.ParseAdd("Saker-update-client/1");request.Headers.Accept.ParseAdd(api?"application/vnd.github+json":"application/octet-stream");
            if(api)request.Headers.Add("X-GitHub-Api-Version","2026-03-10");
            var response=await http.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,cancellation).ConfigureAwait(false);
            if(response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Found or HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect){
                Uri? next=response.Headers.Location;response.Dispose();GitHubUpdateProtocol.Need(!api&&next!=null&&hop<4,"Unexpected update redirect.");
                location=next!.IsAbsoluteUri?next:new Uri(location,next);continue;
            }
            return response;
        }
        throw new InvalidDataException("Too many update redirects.");
    }
    internal async Task<SakerRelease?> CheckAsync(string channel,CancellationToken cancellation)
    {
        GitHubUpdateProtocol.Channel(channel);using var deadline=CancellationTokenSource.CreateLinkedTokenSource(cancellation);deadline.CancelAfter(TimeSpan.FromSeconds(60));
        SakerRelease? selected=null;bool invalid=false;var authenticated=new Dictionary<Version,SakerRelease>();
        // A finite three-page window prevents an unbounded feed. Public release
        // publication keeps the newest signed channel candidates in this window.
        for(int page=1;page<=3;page++){
            using var response=await GetAsync(new("https://api.github.com/repos/"+GitHubUpdateProtocol.Repository+"/releases?per_page=100&page="+page),true,deadline.Token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();using var document=GitHubUpdateProtocol.Document(await ReadBoundedAsync(response.Content,2097152,deadline.Token).ConfigureAwait(false),2097152);
            GitHubUpdateProtocol.Need(document.RootElement.ValueKind==JsonValueKind.Array&&document.RootElement.GetArrayLength()<=100,"Invalid release listing.");
            foreach(var release in document.RootElement.EnumerateArray()){
                if(release.GetProperty("draft").GetBoolean())continue;
                // An overlong tag is not one of ours; it must not stop the check.
                if(release.GetProperty("tag_name").GetString() is not {Length:<=64} tag||!tag.StartsWith(channel=="development"?"dev-v":"v",StringComparison.Ordinal))continue;
                var assets=release.GetProperty("assets");if(assets.ValueKind!=JsonValueKind.Array||assets.GetArrayLength()>100)continue;
                var manifests=assets.EnumerateArray().Where(a=>a.GetProperty("name").GetString()==GitHubUpdateProtocol.ManifestAsset&&a.GetProperty("state").GetString()=="uploaded").ToArray();
                if(manifests.Length!=1)continue;
                SakerRelease? candidate=null;
                try{
                    using var manifest=await GetAsync(GitHubUpdateProtocol.AssetUri(tag,GitHubUpdateProtocol.ManifestAsset),false,deadline.Token).ConfigureAwait(false);manifest.EnsureSuccessStatusCode();
                    var verified=GitHubUpdateProtocol.Verify(Trust,await ReadBoundedAsync(manifest.Content,131072,deadline.Token).ConfigureAwait(false),channel,tag);
                    foreach(var file in new[]{verified.Msi,verified.Legacy}){
                        var matching=assets.EnumerateArray().Where(a=>a.GetProperty("name").GetString()==file.AssetName&&a.GetProperty("state").GetString()=="uploaded").ToArray();
                        GitHubUpdateProtocol.Need(matching.Length==1&&matching[0].GetProperty("size").GetInt64()==file.Bytes,"Signed release asset missing or size differs.");
                        if(matching[0].TryGetProperty("digest",out var digest)&&digest.ValueKind==JsonValueKind.String)GitHubUpdateProtocol.Need(digest.GetString()=="sha256:"+file.Sha256,"GitHub asset digest differs from signed metadata.");
                    }
                    candidate=verified;
                }catch(Exception error) when(error is InvalidDataException or CryptographicException or JsonException or FormatException or InvalidOperationException or OverflowException or KeyNotFoundException or ArgumentException){
                    // An unrelated malformed/unauthenticated candidate cannot
                    // displace an authenticated release. Network/cancellation
                    // failures still stop the check rather than imply success.
                    invalid=true;
                }
                if(candidate!=null){
                    // Check every authenticated version, even one below the
                    // selected newest release. A conflict aborts discovery;
                    // never catch it as an ignorable malformed candidate. All
                    // decoded signed metadata must agree. Envelope bytes are
                    // excluded because RSA-PSS signatures are randomized; the
                    // signing key is excluded so the rule holds across keys.
                    if(authenticated.TryGetValue(candidate.Version,out var prior))GitHubUpdateProtocol.Need((prior with{Envelope=candidate.Envelope,KeyId=candidate.KeyId})==candidate,"Conflicting authenticated release metadata.");
                    else authenticated.Add(candidate.Version,candidate);
                    if(selected==null||candidate.Version>selected.Version)selected=candidate;
                }
            }
            if(document.RootElement.GetArrayLength()<100)break;
        }
        if(selected==null&&invalid)throw new InvalidDataException("No authentic current release was found.");return selected;
    }
    internal async Task DownloadAsync(SakerRelease release,SakerReleaseFile file,string destination,IProgress<double>? progress,CancellationToken cancellation)
    {
        GitHubUpdateProtocol.Need(release.ExpiresUtc>DateTimeOffset.UtcNow&&(file==release.Msi||file==release.Legacy),"Update selection expired or artifact differs.");
        using var response=await GetAsync(GitHubUpdateProtocol.AssetUri(release.Tag,file.AssetName),false,cancellation).ConfigureAwait(false);response.EnsureSuccessStatusCode();
        GitHubUpdateProtocol.Need(response.Content.Headers.ContentLength is null||response.Content.Headers.ContentLength==file.Bytes,"Update download length differs.");
        await using var input=await response.Content.ReadAsStreamAsync(cancellation).ConfigureAwait(false);
        await using var output=new FileStream(destination,FileMode.CreateNew,FileAccess.Write,FileShare.None,65536,FileOptions.Asynchronous|FileOptions.SequentialScan);
        using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);byte[] buffer=new byte[65536];long total=0;int count;
        while((count=await input.ReadAsync(buffer,cancellation).ConfigureAwait(false))!=0){total=checked(total+count);GitHubUpdateProtocol.Need(total<=file.Bytes,"Update exceeds signed size.");hash.AppendData(buffer,0,count);await output.WriteAsync(buffer.AsMemory(0,count),cancellation).ConfigureAwait(false);progress?.Report((double)total/file.Bytes);}
        GitHubUpdateProtocol.Need(total==file.Bytes&&Convert.ToHexStringLower(hash.GetHashAndReset())==file.Sha256,"Update digest or size differs.");await output.FlushAsync(cancellation).ConfigureAwait(false);output.Flush(true);
    }
    internal static async Task<byte[]> ReadBoundedAsync(HttpContent content,int limit,CancellationToken cancellation)
    {
        GitHubUpdateProtocol.Need(content.Headers.ContentLength is null||content.Headers.ContentLength<=limit,"Update response exceeds its limit.");
        await using var input=await content.ReadAsStreamAsync(cancellation).ConfigureAwait(false);using var output=new MemoryStream();byte[] buffer=new byte[8192];int count;
        while((count=await input.ReadAsync(buffer,cancellation).ConfigureAwait(false))!=0){GitHubUpdateProtocol.Need(output.Length+count<=limit,"Update response exceeds its limit.");output.Write(buffer,0,count);}return output.ToArray();
    }
    public void Dispose()=>http.Dispose();
}
