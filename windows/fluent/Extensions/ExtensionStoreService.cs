using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Runtime.CompilerServices;

namespace SakerBrowser.Extensions;

// A downloaded candidate is inert. Its read lease denies writes/deletion while
// the native review dialog and actual manager inspect/install the same XPI.
// The API's hash is provenance, not independent certificate-chain validation.
internal sealed class ExtensionStorePackage : IDisposable
{
    private FileStream? lease;
    private readonly string directory;
    internal string PackagePath {get;}
    internal string Name {get;}
    internal string Version {get;}
    internal string Publisher {get;}
    internal string SourceId {get;}
    internal Uri ListingUrl {get;}
    internal Uri PackageUrl {get;}
    internal Uri FinalPackageUrl {get;}
    internal string SHA256 {get;}
    internal long Bytes {get;}
    internal string IntegrityDescription=>ExtensionPackageProvenance.VerifiedDescription;

    internal ExtensionStorePackage(string directory,string packagePath,FileStream lease,string name,string version,string publisher,string sourceId,
        Uri listing,Uri packageUrl,Uri finalPackageUrl,string sha256,long bytes)
    {
        this.directory=directory;PackagePath=packagePath;this.lease=lease;Name=name;Version=version;Publisher=publisher;SourceId=sourceId;
        ListingUrl=listing;PackageUrl=packageUrl;FinalPackageUrl=finalPackageUrl;SHA256=sha256;Bytes=bytes;
    }
    internal void VerifyForInstall()
    {
        ObjectDisposedException.ThrowIf(lease==null,this);
        ExtensionStoreService.PlainPath(PackagePath);
        if(lease!.Length!=Bytes)throw new InvalidDataException("The reviewed extension package changed.");
        lease.Position=0;
        if(!CryptographicOperations.FixedTimeEquals(System.Security.Cryptography.SHA256.HashData(lease),Convert.FromHexString(SHA256)))
            throw new InvalidDataException("The reviewed extension package changed.");
        lease.Position=0;
    }
    internal void CopyOriginalForInstall(Stream destination)
    {
        VerifyForInstall();lease!.CopyTo(destination);lease.Position=0;
    }
    public void Dispose()
    {
        ExtensionStoreService.ForgetVerifiedDownload(this);
        var owned=Interlocked.Exchange(ref lease,null);if(owned==null)return;owned.Dispose();
        ExtensionStoreService.Cleanup(directory,PackagePath);
    }
}

internal static class ExtensionStoreService
{
    // Keep inbound downloads capped at32MiB. The manager separately permits
    //128MiB extracted packages and enforces member count/per-entry quotas.
    internal const long MaximumPackageBytes=32L*1024*1024;
    private const int MaximumMetadataBytes=2*1024*1024;
    private static readonly SemaphoreSlim downloads=new(2,2);
    // Only the successful live downloader inserts this exact object key. An
    // internal constructor, arbitrary path or copied JSON has no authority.
    private static readonly ConditionalWeakTable<ExtensionStorePackage,ExtensionStoreDownloadProof> verifiedDownloads=new();
    private static readonly object proofGate=new();
    internal static void ForgetVerifiedDownload(ExtensionStorePackage package){lock(proofGate)verifiedDownloads.Remove(package);}
    internal static ExtensionStoreDownloadProof ConsumeVerifiedDownload(ExtensionStorePackage package)
    {
        ExtensionStoreDownloadProof proof;
        lock(proofGate){if(!verifiedDownloads.TryGetValue(package,out proof!))throw new ExtensionNativeProvenanceDeniedException();verifiedDownloads.Remove(package);}
        package.VerifyForInstall();return proof;
    }
    private static readonly HttpClient client=new(new SocketsHttpHandler{
        AllowAutoRedirect=false,UseCookies=false,Credentials=null,MaxConnectionsPerServer=4,
        ConnectTimeout=TimeSpan.FromSeconds(15),PooledConnectionLifetime=TimeSpan.FromMinutes(10)
    }){Timeout=Timeout.InfiniteTimeSpan};

    internal static bool TryGetListing(string text,out Uri listing)
    {
        listing=null!;
        if(!OfficialUri(text,out var uri))return false;
        var pieces=uri.AbsolutePath.Split('/',StringSplitOptions.RemoveEmptyEntries);
        var offset=pieces.Length==4 && Locale(pieces[0])?1:0;
        if(pieces.Length!=offset+3 || pieces[offset]!="firefox" || pieces[offset+1]!="addon" || !Slug(pieces[offset+2]))return false;
        // Only the main listing qualifies. Versions/reviews/other subpages must
        // not silently substitute the listing's current version for a clicked one.
        listing=new Uri("https://addons.mozilla.org/firefox/addon/"+pieces[offset+2]+"/");return true;
    }
    internal static bool IsOfficialPackageUrl(string text)=>OfficialUri(text,out var uri) && PackagePath(uri);
    private static bool OfficialUri(string text,out Uri uri)
    {
        uri=null!;
        return text is {Length:>0 and <=8192} && !text.Any(char.IsControl) && Uri.TryCreate(text,UriKind.Absolute,out uri!)
            && uri.Scheme=="https" && uri.Host.Equals("addons.mozilla.org",StringComparison.OrdinalIgnoreCase) && uri.IsDefaultPort && uri.UserInfo=="" && uri.Fragment=="";
    }
    private static bool Slug(string value)=>value.Length is >0 and <=200 && value[0] is >= 'a' and <= 'z' or >= '0' and <= '9'
        && value.All(c=>c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '_');
    private static bool Locale(string value)=>value.Length is >=2 and <=24 && value.All(c=>c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or '-');
    private static bool PackagePath(Uri uri)
    {
        var parts=uri.AbsolutePath.Split('/');
        return parts.Length==6 && parts[0]=="" && parts[1]=="firefox" && parts[2]=="downloads" && parts[3]=="file"
            && long.TryParse(parts[4],out var id) && id>0 && id.ToString(System.Globalization.CultureInfo.InvariantCulture)==parts[4]
            && parts[5].Length is >4 and <=256 && parts[5].EndsWith(".xpi",StringComparison.OrdinalIgnoreCase)
            && !parts[5].Contains('%');
    }
    private static bool DownloadRedirect(Uri uri)=>OfficialUri(uri.AbsoluteUri,out _) &&
        (PackagePath(uri) || uri.AbsolutePath.StartsWith("/user-media/addons/",StringComparison.Ordinal) && uri.AbsolutePath.EndsWith(".xpi",StringComparison.OrdinalIgnoreCase));
    internal static bool IsOfficialFinalPackageUrl(string value)=>Uri.TryCreate(value,UriKind.Absolute,out var uri) && DownloadRedirect(uri);

    // The listing of an add-on that is only known by its Firefox ID, and its current version.
    internal static async Task<Uri> FindListingAsync(string sourceId,CancellationToken cancellation)=>(await FindAsync(sourceId,cancellation).ConfigureAwait(false)).Listing;
    internal static async Task<(Uri Listing,string Version)> FindAsync(string sourceId,CancellationToken cancellation)
    {
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(cancellation);deadline.CancelAfter(TimeSpan.FromSeconds(30));
        using var response=await SendAsync(new Uri("https://addons.mozilla.org/api/v5/addons/addon/"+Uri.EscapeDataString(sourceId)+"/?lang=en-US"),false,deadline.Token).ConfigureAwait(false);
        using var document=JsonDocument.Parse(await ReadMetadataAsync(response,deadline.Token).ConfigureAwait(false),new(){MaxDepth=32});Unique(document.RootElement);
        if(Text(document.RootElement,"guid",256)!=sourceId || !TryGetListing("https://addons.mozilla.org/firefox/addon/"+Text(document.RootElement,"slug",200)+"/",out var listing))throw new InvalidDataException("The package is not the expected extension.");
        return (listing,document.RootElement.TryGetProperty("current_version",out var current)?Text(current,"version",200):throw new InvalidDataException("This listing has no public installable extension."));
    }
    internal static Task<ExtensionStorePackage> DownloadAsync(Uri listing,CancellationToken cancellation=default)=>DownloadCoreAsync(listing,null,cancellation);
    internal static Task<ExtensionStorePackage> DownloadAsync(Uri listing,Uri expectedPackage,CancellationToken cancellation=default)=>DownloadCoreAsync(listing,expectedPackage,cancellation);
    private static async Task<ExtensionStorePackage> DownloadCoreAsync(Uri input,Uri? expectedPackage,CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(input);
        if(!TryGetListing(input.AbsoluteUri,out var listing))throw new ArgumentException("Choose an official Firefox Add-ons extension listing.");
        if(expectedPackage!=null && !IsOfficialPackageUrl(expectedPackage.AbsoluteUri))throw new ArgumentException("The clicked package is not an official Firefox Add-ons download.");
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(cancellation);deadline.CancelAfter(TimeSpan.FromSeconds(90));
        var token=deadline.Token;await downloads.WaitAsync(token).ConfigureAwait(false);
        string? directory=null,path=null;FileStream? lease=null;
        try{
            var slug=listing.Segments[^1].TrimEnd('/');
            using var metadataResponse=await SendAsync(new Uri("https://addons.mozilla.org/api/v5/addons/addon/"+slug+"/?lang=en-US"),false,token).ConfigureAwait(false);
            var bytes=await ReadMetadataAsync(metadataResponse,token).ConfigureAwait(false);
            using var document=JsonDocument.Parse(bytes,new(){MaxDepth=32});Unique(document.RootElement);
            var root=document.RootElement;
            if(Text(root,"slug",200)!=slug || Text(root,"type",32)!="extension" || Text(root,"status",32)!="public" || Disabled(root))
                throw new InvalidDataException("This listing has no public installable extension.");
            if(root.TryGetProperty("has_eula",out var eula) && eula.ValueKind==JsonValueKind.True)
                throw new NotSupportedException("This extension requires an additional license agreement. Its agreement workflow is not supported yet.");
            var version=root.GetProperty("current_version");if(Disabled(version))throw new InvalidDataException("This extension version is disabled.");
            var file=version.GetProperty("file");
            if(Text(file,"status",32)!="public")throw new InvalidDataException("This extension file is not public.");
            var expectedBytes=file.GetProperty("size").GetInt64();if(expectedBytes<=0 || expectedBytes>MaximumPackageBytes)throw new InvalidDataException("The extension package exceeds the supported 32 MiB download limit.");
            var hash=Text(file,"hash",80);
            if(!hash.StartsWith("sha256:",StringComparison.OrdinalIgnoreCase) || hash.Length!=71 || !hash[7..].All(Uri.IsHexDigit))throw new InvalidDataException("Mozilla did not provide a supported package hash.");
            var expectedHash=hash[7..].ToLowerInvariant();
            var packageText=Text(file,"url",8192);
            if(!IsOfficialPackageUrl(packageText))throw new InvalidDataException("The package download address is outside the supported Mozilla host.");
            var packageUrl=new Uri(packageText);var fileId=file.GetProperty("id").GetInt64();
            if(fileId<=0 || packageUrl.Segments[^2].TrimEnd('/')!=fileId.ToString(System.Globalization.CultureInfo.InvariantCulture))throw new InvalidDataException("Mozilla package identity differs from its metadata.");
            if(expectedPackage!=null && !packageUrl.AbsolutePath.Equals(expectedPackage.AbsolutePath,StringComparison.Ordinal))
                throw new InvalidDataException("The store package changed or is not this listing's current version. Refresh the listing and try again.");
            var name=Localized(root.GetProperty("name"));var release=Text(version,"version",200);var sourceId=Text(root,"guid",256);
            var publisher=Publishers(root);
            directory=Directory.CreateTempSubdirectory("SakerBrowser-extension-store-").FullName;PlainPath(directory);
            path=Path.Combine(directory,"package.xpi");
            using(var response=await SendAsync(packageUrl,true,token).ConfigureAwait(false)){
                if(response.Content.Headers.ContentLength is {} declared && declared!=expectedBytes)throw new InvalidDataException("Mozilla package length differs from its metadata.");
                await using var inputStream=await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                await using(var output=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None,65536,FileOptions.Asynchronous|FileOptions.SequentialScan)){
                    var buffer=new byte[65536];long total=0;int count;
                    while((count=await inputStream.ReadAsync(buffer,token).ConfigureAwait(false))!=0){total=checked(total+count);if(total>expectedBytes || total>MaximumPackageBytes)throw new InvalidDataException("Extension download exceeds its expected size.");await output.WriteAsync(buffer.AsMemory(0,count),token).ConfigureAwait(false);}
                    if(total!=expectedBytes)throw new InvalidDataException("Extension download is incomplete.");
                    await output.FlushAsync(token).ConfigureAwait(false);
                }
                // Acquire the final read lease before hashing. No mutable bytes
                // observed during download are trusted by the review/install UI.
                lease=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read,65536,FileOptions.SequentialScan);PlainPath(path);
                var actual=await System.Security.Cryptography.SHA256.HashDataAsync(lease,token).ConfigureAwait(false);
                if(lease.Length!=expectedBytes || !CryptographicOperations.FixedTimeEquals(actual,Convert.FromHexString(expectedHash)))throw new InvalidDataException("Extension package verification failed.");
                lease.Position=0;token.ThrowIfCancellationRequested();
                var prepared=new ExtensionStorePackage(directory,path,lease,name,release,publisher,sourceId,listing,packageUrl,response.RequestMessage!.RequestUri!,expectedHash,expectedBytes);
                lock(proofGate)verifiedDownloads.Add(prepared,new(sourceId,release,fileId,listing,packageUrl,response.RequestMessage!.RequestUri!,expectedHash,expectedBytes,bytes.ToArray()));
                lease=null;directory=path=null;return prepared;
            }
        }finally{lease?.Dispose();if(directory!=null)Cleanup(directory,path);downloads.Release();}
    }
    private static async Task<HttpResponseMessage> SendAsync(Uri start,bool package,CancellationToken token)
    {
        var current=start;
        for(var redirects=0;redirects<=5;redirects++){
            using var request=new HttpRequestMessage(HttpMethod.Get,current);
            request.Headers.UserAgent.ParseAdd("WebKitForWindows-ExtensionInstaller/0.1");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(package?"application/x-xpinstall":"application/json"));
            var response=await client.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,token).ConfigureAwait(false);
            if((int)response.StatusCode is 301 or 302 or 303 or 307 or 308){
                var location=response.Headers.Location;response.Dispose();
                if(!package || redirects==5 || location==null)throw new HttpRequestException("The Mozilla download redirect is unsupported.");
                var next=location.IsAbsoluteUri?location:new Uri(current,location);
                if(!DownloadRedirect(next))throw new HttpRequestException("The Mozilla download redirected outside the supported HTTPS host.");
                current=next;continue;
            }
            if(response.StatusCode!=HttpStatusCode.OK){var code=(int)response.StatusCode;response.Dispose();throw new HttpRequestException("Mozilla Add-ons returned HTTP "+code+".");}
            return response;
        }
        throw new HttpRequestException("Too many Mozilla download redirects.");
    }
    private static async Task<byte[]> ReadMetadataAsync(HttpResponseMessage response,CancellationToken token)
    {
        if(response.Content.Headers.ContentLength>MaximumMetadataBytes)throw new InvalidDataException("Mozilla extension metadata is too large.");
        await using var input=await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);using var output=new MemoryStream();var buffer=new byte[32768];int count;
        while((count=await input.ReadAsync(buffer,token).ConfigureAwait(false))!=0){if(output.Length+count>MaximumMetadataBytes)throw new InvalidDataException("Mozilla extension metadata is too large.");output.Write(buffer,0,count);}
        return output.ToArray();
    }
    private static string Text(JsonElement value,string key,int maximum)
    {
        if(value.ValueKind!=JsonValueKind.Object || !value.TryGetProperty(key,out var item) || item.ValueKind!=JsonValueKind.String || item.GetString() is not {Length:>0} text || text.Length>maximum || text.Any(char.IsControl))throw new InvalidDataException("Mozilla extension metadata is missing or invalid: "+key);
        return text;
    }
    private static string Localized(JsonElement value)
    {
        if(value.ValueKind==JsonValueKind.String)return Display(value.GetString()!,200);
        if(value.ValueKind!=JsonValueKind.Object)throw new InvalidDataException("Mozilla extension name is invalid.");
        if(value.TryGetProperty("en-US",out var english) && english.ValueKind==JsonValueKind.String)return Display(english.GetString()!,200);
        foreach(var field in value.EnumerateObject())if(field.Value.ValueKind==JsonValueKind.String)return Display(field.Value.GetString()!,200);
        throw new InvalidDataException("Mozilla extension name is missing.");
    }
    private static string Publishers(JsonElement value)
    {
        if(!value.TryGetProperty("authors",out var authors) || authors.ValueKind!=JsonValueKind.Array || authors.GetArrayLength()>32)throw new InvalidDataException("Mozilla extension publisher is invalid.");
        var names=authors.EnumerateArray().Select(author=>Display(Text(author,"name",200),200)).ToArray();
        return Display(string.Join(", ",names),1024);
    }
    private static string Display(string text,int maximum)
    {var clean=new string(text.Where(c=>!char.IsControl(c) && System.Globalization.CharUnicodeInfo.GetUnicodeCategory(c)!=System.Globalization.UnicodeCategory.Format).Take(maximum).ToArray());return clean.Length==0?"Unknown":clean;}
    private static bool Disabled(JsonElement value)=>value.TryGetProperty("is_disabled",out var disabled) && disabled.ValueKind==JsonValueKind.True;
    private static void Unique(JsonElement value)
    {
        if(value.ValueKind==JsonValueKind.Object){var seen=new HashSet<string>(StringComparer.Ordinal);foreach(var property in value.EnumerateObject()){if(seen.Count>=2048 || !seen.Add(property.Name))throw new InvalidDataException("Ambiguous Mozilla extension metadata.");Unique(property.Value);}}
        else if(value.ValueKind==JsonValueKind.Array)foreach(var item in value.EnumerateArray())Unique(item);
    }
    internal static void PlainPath(string path)
    {
        for(string? current=Path.GetFullPath(path);current!=null;current=Directory.GetParent(current)?.FullName)
            if((File.Exists(current)||Directory.Exists(current)) && (File.GetAttributes(current)&FileAttributes.ReparsePoint)!=0)throw new InvalidDataException("The private extension download path is a link.");
    }
    internal static void Cleanup(string directory,string? path)
    {
        try{PlainPath(directory);if(path!=null){PlainPath(path);File.Delete(path);}Directory.Delete(directory,false);}
        catch(Exception error) when(error is IOException or UnauthorizedAccessException){Log.Write("Extension store temporary cleanup: "+error.GetType().Name);}
    }
}
