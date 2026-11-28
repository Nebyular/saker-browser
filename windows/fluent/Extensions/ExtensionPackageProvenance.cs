using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SakerBrowser.Extensions;

// Only InstallFromStore consumes a downloader-minted package and reaches Write.
// Neither a deserialized tier nor a SourceId creates manager native authority.
internal sealed record ExtensionStoreDownloadProof(string SourceId,string Version,long FileId,Uri Listing,Uri Package,Uri FinalPackage,string SHA256,long Bytes,byte[] Metadata);

internal static class ExtensionPackageProvenance
{
    internal const string VerifiedDescription="Verified Firefox Add-ons download; package bytes match the retained AMO download. Independent XPI signature-chain verification is not implemented.";
    internal const string DeniedDescription="Desktop connection unavailable. Restart Saker. If this continues and Firefox Add-ons offers this extension, remove this extension, then install it again from Firefox Add-ons to verify its package. Removing it deletes its saved data.";
    private const int MaximumReceiptBytes=4*1024*1024,MaximumMetadataBytes=2*1024*1024,MaximumFiles=2048,MaximumDirectories=8192;
    // Match the manager's aggregate extraction budget. Archive/member caps stay
    // unchanged; official packages may contain substantial uncompressed maps.
    private const long MaximumArchiveBytes=32L*1024*1024,MaximumExtractedBytes=128L*1024*1024,MaximumEntryBytes=16L*1024*1024;
    private static readonly JsonSerializerOptions Json=new(){UnmappedMemberHandling=JsonUnmappedMemberHandling.Disallow};
    private sealed record FileEntry(string Path,long Bytes,string SHA256);
    private sealed record Receipt(int Version,string Tier,string InternalId,string ProfileBinding,string SourceId,string Release,long FileId,
        string Listing,string Package,string FinalPackage,string ArchiveSHA256,long ArchiveBytes,string MetadataSHA256,string InventorySHA256,int FileCount);
    internal sealed class Verified : IDisposable
    {
        internal string Fingerprint {get;}
        internal string ArchiveSHA256 {get;}
        private List<FileStream>? leases;
        internal Verified(string fingerprint,string archiveSHA256,List<FileStream> leases){Fingerprint=fingerprint;ArchiveSHA256=archiveSHA256;this.leases=leases;}
        public void Dispose(){var owned=Interlocked.Exchange(ref leases,null);if(owned!=null)foreach(var file in owned)file.Dispose();}
    }
    internal static string DirectoryFor(string root,string id)
    {
        if(id.Length!=32 || id.Any(c=>c is not (>= '0' and <= '9') and not (>= 'a' and <= 'f')))throw new InvalidDataException("Invalid provenance identity.");
        var parent=Path.GetFullPath(Path.Combine(root,"package-provenance"));var result=Path.GetFullPath(Path.Combine(parent,id));
        if(!result.StartsWith(parent+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("Invalid provenance path.");return result;
    }
    private static byte[] Entropy(string root,string id)=>SHA256.HashData(Encoding.UTF8.GetBytes("WebKitForWindows.ExtensionPackageReceipt.CurrentUser.v1\n"+Path.GetFullPath(root).TrimEnd('\\','/').ToUpperInvariant()+"\n"+id));
    private static string ProfileBinding(string root)=>Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(root).TrimEnd('\\','/').ToUpperInvariant()))).ToLowerInvariant();
    private static string Digest(byte[] bytes)=>Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    private static string Hash(Stream input,CancellationToken cancellation)
    {
        using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);var buffer=new byte[65536];int read;
        while((read=input.Read(buffer))!=0){cancellation.ThrowIfCancellationRequested();hash.AppendData(buffer,0,read);}return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }
    // Opt-in acquisition-local cancellation ownership; default null for all
    // unrelated native verification. AsyncLocal flows only with its async scope.
    private static readonly AsyncLocal<Action<FileStream>?> verificationReads=new();
    private sealed class ReadTracking(Action<FileStream>? previous) : IDisposable
    {
        private int ended;
        public void Dispose(){if(Interlocked.Exchange(ref ended,1)==0)verificationReads.Value=previous;}
    }
    internal static IDisposable TrackVerificationReads(Action<FileStream> track)
    {
        ArgumentNullException.ThrowIfNull(track);var previous=verificationReads.Value;verificationReads.Value=track;return new ReadTracking(previous);
    }
    private static FileStream Open(string path,long maximum,List<FileStream> leases)
    {
        ExtensionStoreService.PlainPath(path);var input=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read,65536,FileOptions.SequentialScan);
        try{verificationReads.Value?.Invoke(input);}catch{input.Dispose();throw;}
        if(input.Length>maximum){input.Dispose();throw new InvalidDataException("Provenance file exceeds its bound.");}leases.Add(input);return input;
    }
    private static byte[] Read(string path,int maximum,List<FileStream> leases)
    {
        var input=Open(path,maximum,leases);var bytes=new byte[checked((int)input.Length)];input.ReadExactly(bytes);if(input.ReadByte()!=-1)throw new InvalidDataException("Provenance file changed.");return bytes;
    }
    private static string SafeRelative(string name)
    {
        if(name.Length is 0 or >2048 || name.StartsWith('/') || name.Contains('\\') || name.Any(c=>c<' ' || "<>:\"|?*".Contains(c)))throw new InvalidDataException("Unsafe package member.");
        foreach(var part in name.Split('/')){
            if(part is "" or "." or ".." || part.EndsWith(' ') || part.EndsWith('.'))throw new InvalidDataException("Unsafe package member.");
            var stem=part.Split('.')[0];if(stem.Equals("CON",StringComparison.OrdinalIgnoreCase) || stem.Equals("PRN",StringComparison.OrdinalIgnoreCase) || stem.Equals("AUX",StringComparison.OrdinalIgnoreCase) || stem.Equals("NUL",StringComparison.OrdinalIgnoreCase)
                || stem.Length==4 && (stem.StartsWith("COM",StringComparison.OrdinalIgnoreCase) || stem.StartsWith("LPT",StringComparison.OrdinalIgnoreCase)) && stem[3] is >= '1' and <= '9')throw new InvalidDataException("Aliased package member.");
        }
        return name;
    }
    private static FileEntry[] Inventory(FileStream archiveStream,CancellationToken cancellation)
    {
        archiveStream.Position=0;using var archive=new ZipArchive(archiveStream,ZipArchiveMode.Read,true);
        if(archive.Entries.Count>MaximumFiles)throw new InvalidDataException("Too many package members.");
        var seen=new HashSet<string>(StringComparer.OrdinalIgnoreCase);var files=new List<FileEntry>();long total=0;
        foreach(var entry in archive.Entries){
            cancellation.ThrowIfCancellationRequested();var directory=entry.FullName.EndsWith('/');var path=SafeRelative(directory?entry.FullName[..^1]:entry.FullName);
            if(!seen.Add(path) || ((entry.ExternalAttributes>>16)&0xF000)==0xA000)throw new InvalidDataException("Ambiguous or linked package member.");
            if(directory)continue;
            if(entry.Length<0 || entry.Length>MaximumEntryBytes || (total=checked(total+entry.Length))>MaximumExtractedBytes)throw new InvalidDataException("Package inventory exceeds its limits.");
            using var input=entry.Open();using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);var buffer=new byte[65536];long readTotal=0;int count;
            while((count=input.Read(buffer))!=0){cancellation.ThrowIfCancellationRequested();if((readTotal+=count)>entry.Length)throw new InvalidDataException("Package member exceeds its length.");hash.AppendData(buffer,0,count);}
            if(readTotal!=entry.Length)throw new InvalidDataException("Truncated package member.");files.Add(new(path,entry.Length,Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant()));
        }
        if(files.Count==0 || !files.Any(file=>file.Path=="manifest.json"))throw new InvalidDataException("Missing package manifest.");
        return files.OrderBy(file=>file.Path,StringComparer.Ordinal).ToArray();
    }
    private static void VerifyExtracted(string package,FileEntry[] inventory,List<FileStream> leases,CancellationToken cancellation)
    {
        ExtensionStoreService.PlainPath(package);var expected=inventory.ToDictionary(entry=>entry.Path,StringComparer.OrdinalIgnoreCase);
        var directories=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach(var file in inventory){var index=file.Path.LastIndexOf('/');while(index>0){directories.Add(file.Path[..index]);index=file.Path.LastIndexOf('/',index-1);}}
        if(directories.Count>MaximumDirectories)throw new InvalidDataException("Too many package directories.");
        var actual=new HashSet<string>(StringComparer.OrdinalIgnoreCase);var visited=new HashSet<string>(StringComparer.OrdinalIgnoreCase);var queue=new Stack<string>();queue.Push(package);int entries=0;
        while(queue.TryPop(out var current))foreach(var path in Directory.EnumerateFileSystemEntries(current)){
            cancellation.ThrowIfCancellationRequested();if(++entries>MaximumFiles+MaximumDirectories)throw new InvalidDataException("Too many installed members.");
            var relative=SafeRelative(Path.GetRelativePath(package,path).Replace('\\','/'));var attributes=File.GetAttributes(path);
            if((attributes&FileAttributes.ReparsePoint)!=0)throw new InvalidDataException("Linked installed member.");
            if((attributes&FileAttributes.Directory)!=0){if(!directories.Contains(relative) || !visited.Add(relative))throw new InvalidDataException("Unexpected installed directory.");queue.Push(path);continue;}
            if(!actual.Add(relative) || !expected.TryGetValue(relative,out var member) || relative!=member.Path)throw new InvalidDataException("Unexpected installed file.");
            var input=Open(path,MaximumEntryBytes,leases);if(input.Length!=member.Bytes || Hash(input,cancellation)!=member.SHA256)throw new InvalidDataException("Installed package bytes differ.");
        }
        if(actual.Count!=expected.Count || !visited.SetEquals(directories))throw new InvalidDataException("Incomplete installed package.");
    }
    private static JsonDocument Strict(byte[] bytes)
    {
        var document=JsonDocument.Parse(bytes,new(){MaxDepth=32});
        try{void Unique(JsonElement value){if(value.ValueKind==JsonValueKind.Object){var seen=new HashSet<string>(StringComparer.Ordinal);foreach(var field in value.EnumerateObject()){if(!seen.Add(field.Name))throw new InvalidDataException("Duplicate provenance field.");Unique(field.Value);}}else if(value.ValueKind==JsonValueKind.Array)foreach(var entry in value.EnumerateArray())Unique(entry);}Unique(document.RootElement);return document;}catch{document.Dispose();throw;}
    }
    private static void ValidateMetadata(Receipt receipt,byte[] metadata)
    {
        using var json=Strict(metadata);var root=json.RootElement;var version=root.GetProperty("current_version");var file=version.GetProperty("file");
        if(root.GetProperty("guid").GetString()!=receipt.SourceId || root.GetProperty("type").GetString()!="extension" || root.GetProperty("status").GetString()!="public"
            || version.GetProperty("version").GetString()!=receipt.Release || file.GetProperty("id").GetInt64()!=receipt.FileId || file.GetProperty("size").GetInt64()!=receipt.ArchiveBytes
            || file.GetProperty("url").GetString()!=receipt.Package || file.GetProperty("hash").GetString()?.ToLowerInvariant()!="sha256:"+receipt.ArchiveSHA256 || file.GetProperty("status").GetString()!="public")throw new InvalidDataException("Retained store metadata differs.");
        if(!ExtensionStoreService.TryGetListing(receipt.Listing,out var listing) || listing.Segments[^1].TrimEnd('/')!=root.GetProperty("slug").GetString()
            || !ExtensionStoreService.IsOfficialPackageUrl(receipt.Package) || !ExtensionStoreService.IsOfficialFinalPackageUrl(receipt.FinalPackage))throw new InvalidDataException("Invalid store channel receipt.");
        var package=new Uri(receipt.Package);if(package.Segments[^2].TrimEnd('/')!=receipt.FileId.ToString(System.Globalization.CultureInfo.InvariantCulture))throw new InvalidDataException("Invalid store file identity.");
    }
    // Caller is the manager's sole Store install path after one-shot CWT consume.
    internal static void Write(string root,string id,string package,string sourceId,string release,ExtensionStorePackage downloaded,ExtensionStoreDownloadProof proof)
    {
        if(sourceId!=proof.SourceId || release!=proof.Version)throw new InvalidDataException("Reviewed package identity changed.");
        var directory=DirectoryFor(root,id);if(Directory.Exists(directory) || File.Exists(directory))throw new IOException("Provenance identity already exists.");
        Directory.CreateDirectory(Path.GetDirectoryName(directory)!);ExtensionStoreService.PlainPath(Path.GetDirectoryName(directory)!);Directory.CreateDirectory(directory);
        var leases=new List<FileStream>();
        try{
            using(var output=new FileStream(Path.Combine(directory,"original.xpi"),FileMode.CreateNew,FileAccess.Write,FileShare.None)){downloaded.CopyOriginalForInstall(output);output.Flush(true);}
            var original=Open(Path.Combine(directory,"original.xpi"),MaximumArchiveBytes,leases);
            if(original.Length!=proof.Bytes || Hash(original,default)!=proof.SHA256)throw new InvalidDataException("Retained archive differs.");
            var inventory=Inventory(original,default);VerifyExtracted(package,inventory,leases,default);var inventoryBytes=JsonSerializer.SerializeToUtf8Bytes(inventory,Json);
            if(proof.Metadata.Length>MaximumMetadataBytes || inventoryBytes.Length>MaximumReceiptBytes)throw new InvalidDataException("Provenance metadata exceeds its limits.");
            var receipt=new Receipt(1,"AmoVerifiedChannel",id,ProfileBinding(root),sourceId,release,proof.FileId,proof.Listing.AbsoluteUri,proof.Package.AbsoluteUri,proof.FinalPackage.AbsoluteUri,proof.SHA256,proof.Bytes,Digest(proof.Metadata),Digest(inventoryBytes),inventory.Length);
            ValidateMetadata(receipt,proof.Metadata);
            File.WriteAllBytes(Path.Combine(directory,"metadata.json"),proof.Metadata);File.WriteAllBytes(Path.Combine(directory,"inventory.json"),inventoryBytes);
            var plaintext=JsonSerializer.SerializeToUtf8Bytes(receipt,Json);byte[] protectedBytes;
            try{protectedBytes=WindowsDpapi.Protect(plaintext,Entropy(root,id));}finally{CryptographicOperations.ZeroMemory(plaintext);}
            using var outputReceipt=new FileStream(Path.Combine(directory,"receipt.dpapi"),FileMode.CreateNew,FileAccess.Write,FileShare.None);outputReceipt.Write(protectedBytes);outputReceipt.Flush(true);
        }finally{foreach(var input in leases)input.Dispose();}
    }
    // Trusted per-member digests for verified reads (D108). Built from the same
    // receipt/metadata/archive chain as Verify, without hashing the extracted
    // tree: each extracted member is hashed when it is actually read instead.
    internal sealed record TrustedMember(string Path,long Bytes,string SHA256);
    internal sealed class TrustedInventory
    {
        internal string Fingerprint {get;}
        internal string SourceId {get;}
        internal string Release {get;}
        internal IReadOnlyDictionary<string,TrustedMember> Members {get;}
        internal TrustedInventory(string fingerprint,string sourceId,string release,IReadOnlyDictionary<string,TrustedMember> members)
            {Fingerprint=fingerprint;SourceId=sourceId;Release=release;Members=members;}
    }
    internal static bool HasReceipt(string root,string id)=>File.Exists(Path.Combine(DirectoryFor(root,id),"receipt.dpapi"));
    // sourceId/release are unknown before the manifest is parsed; the caller
    // compares the returned receipt identity with the parsed manifest instead.
    internal static TrustedInventory LoadTrustedInventory(string root,string id,CancellationToken cancellation=default)
    {
        var directory=DirectoryFor(root,id);ExtensionStoreService.PlainPath(directory);var leases=new List<FileStream>();
        try{
            var (fingerprint,receipt,inventory)=LoadSealed(root,id,directory,null,null,null,leases,cancellation);
            var members=new Dictionary<string,TrustedMember>(StringComparer.OrdinalIgnoreCase);
            foreach(var entry in inventory)if(!members.TryAdd(entry.Path,new(entry.Path,entry.Bytes,entry.SHA256)))throw new InvalidDataException("Ambiguous package inventory.");
            return new(fingerprint,receipt.SourceId,receipt.Release,members);
        }finally{foreach(var input in leases)input.Dispose();}
    }
    // Fresh install and explicit developer activation: also hashes every
    // extracted member.
    internal static Verified Verify(string root,string id,string package,string sourceId,string release,CancellationToken cancellation=default)
        =>Acquire(root,id,package,sourceId,release,null,cancellation);
    // Native launch and startup contracts: receipt/metadata/archive only. Every
    // extracted member is checked by the verified reader when it is used.
    internal static Verified VerifySealed(string root,string id,string sourceId,string release,string expectedFingerprint,CancellationToken cancellation)
        =>Acquire(root,id,null,sourceId,release,expectedFingerprint,cancellation);
    private static Verified Acquire(string root,string id,string? package,string sourceId,string release,string? expectedFingerprint,CancellationToken cancellation)
    {
        var directory=DirectoryFor(root,id);ExtensionStoreService.PlainPath(directory);var leases=new List<FileStream>();
        try{
            var (fingerprint,receipt,inventory)=LoadSealed(root,id,directory,sourceId,release,expectedFingerprint,leases,cancellation);
            if(package!=null)using(StartupWorkDiagnostics.MeasureRegistry(StartupWorkDiagnostics.RegistryStep.ExtractedVerify,inventory.Length))
                VerifyExtracted(package,inventory,leases,cancellation);
            cancellation.ThrowIfCancellationRequested();return new(fingerprint,receipt.ArchiveSHA256,leases);
        }catch{foreach(var input in leases)input.Dispose();cancellation.ThrowIfCancellationRequested();throw;}
    }
    // Shared receipt -> metadata -> archive -> inventory chain, unchanged from
    // the original Verify body. A null sourceId/release skips only those two
    // equality checks. Opened files join the caller's leases.
    private static (string Fingerprint,Receipt Receipt,FileEntry[] Inventory) LoadSealed(string root,string id,string directory,string? sourceId,string? release,
        string? expectedFingerprint,List<FileStream> leases,CancellationToken cancellation)
    {
        var names=Directory.EnumerateFileSystemEntries(directory).Select(Path.GetFileName).OrderBy(value=>value,StringComparer.Ordinal).ToArray();
        if(!names.SequenceEqual(new[]{"inventory.json","metadata.json","original.xpi","receipt.dpapi"},StringComparer.Ordinal))throw new InvalidDataException("Unexpected provenance files.");
        byte[] sealedReceipt;string fingerprint;
        using(StartupWorkDiagnostics.MeasureRegistry(StartupWorkDiagnostics.RegistryStep.ReceiptRead)){
            sealedReceipt=Read(Path.Combine(directory,"receipt.dpapi"),MaximumReceiptBytes,leases);fingerprint=Digest(sealedReceipt);
        }
        if(expectedFingerprint!=null && fingerprint!=expectedFingerprint)throw new UnauthorizedAccessException("Provenance incarnation changed.");
        using var unprotectTiming=StartupWorkDiagnostics.MeasureRegistry(StartupWorkDiagnostics.RegistryStep.ReceiptUnprotect);
        var plaintext=WindowsDpapi.Unprotect(sealedReceipt,Entropy(root,id));Receipt receipt;
        try{
            // End telemetry inside the existing plaintext-erasure try/finally.
            unprotectTiming?.Dispose();
            using var strict=Strict(plaintext);receipt=JsonSerializer.Deserialize<Receipt>(strict.RootElement,Json)??throw new InvalidDataException();
        }finally{CryptographicOperations.ZeroMemory(plaintext);}
        if(receipt.Version!=1 || receipt.Tier!="AmoVerifiedChannel" || receipt.InternalId!=id || receipt.ProfileBinding!=ProfileBinding(root)
            || sourceId!=null && receipt.SourceId!=sourceId || release!=null && receipt.Release!=release
            || receipt.FileId<=0 || receipt.ArchiveBytes<=0 || receipt.ArchiveBytes>MaximumArchiveBytes || receipt.FileCount is <=0 or >MaximumFiles)throw new UnauthorizedAccessException("Provenance binding differs.");
        byte[] metadata,inventoryBytes;
        using(StartupWorkDiagnostics.MeasureRegistry(StartupWorkDiagnostics.RegistryStep.ReceiptMetadata)){
            metadata=Read(Path.Combine(directory,"metadata.json"),MaximumMetadataBytes,leases);inventoryBytes=Read(Path.Combine(directory,"inventory.json"),MaximumReceiptBytes,leases);
            if(Digest(metadata)!=receipt.MetadataSHA256 || Digest(inventoryBytes)!=receipt.InventorySHA256)throw new InvalidDataException("Retained metadata changed.");ValidateMetadata(receipt,metadata);
        }
        FileStream archive;
        using(StartupWorkDiagnostics.MeasureRegistry(StartupWorkDiagnostics.RegistryStep.ArchiveHash,bytes:receipt.ArchiveBytes)){
            archive=Open(Path.Combine(directory,"original.xpi"),MaximumArchiveBytes,leases);if(archive.Length!=receipt.ArchiveBytes || Hash(archive,cancellation)!=receipt.ArchiveSHA256)throw new InvalidDataException("Original archive changed.");
        }
        FileEntry[] inventory;
        using(StartupWorkDiagnostics.MeasureRegistry(StartupWorkDiagnostics.RegistryStep.ArchiveInventory,receipt.FileCount,receipt.ArchiveBytes)){
            inventory=Inventory(archive,cancellation);if(inventory.Length!=receipt.FileCount || !JsonSerializer.SerializeToUtf8Bytes(inventory,Json).AsSpan().SequenceEqual(inventoryBytes))throw new InvalidDataException("Original archive inventory differs.");
        }
        cancellation.ThrowIfCancellationRequested();return (fingerprint,receipt,inventory);
    }
    internal static void RemoveOwned(string root,string id)
    {
        var directory=DirectoryFor(root,id);if(!Directory.Exists(directory))return;ExtensionStoreService.PlainPath(directory);
        // Only fixed retained artifact names, never recursive user-path cleanup.
        foreach(var name in new[]{"receipt.dpapi","inventory.json","metadata.json","original.xpi"}){var path=Path.Combine(directory,name);if(File.Exists(path)){ExtensionStoreService.PlainPath(path);File.Delete(path);}}
        Directory.Delete(directory,false);
    }
}
