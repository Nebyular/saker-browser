using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

namespace Saker.Release;

internal sealed record StageMember(string Path, long Bytes, string Sha256);

// The legacy bundle is the reviewed stage closure under stage/ plus the native
// tool. One member rule serves building from a stage directory and verifying a
// finished ZIP, so a signed ZIP always holds exactly what was reviewed.
// Shared by Saker.ReleaseSigner and the private Saker.Services publisher.
internal static class LegacyBundle
{
    internal const string ToolEntry = "tools/WebKitDevelopment.exe";
    internal const long MemberLimit = 268435456;

    // open(relative stage path) returns a readable stream, or throws when the member is missing.
    internal static List<StageMember> Members(Func<string, Stream> open, string expectedManifestSha256)
    {
        (long Bytes, string Sha256) Measure(string relative)
        {
            using var input = open(relative);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[65536]; long total = 0; int read;
            while ((read = input.Read(buffer)) != 0) { total = checked(total + read); Need(total <= MemberLimit, "Stage member exceeds 256 MiB."); hash.AppendData(buffer, 0, read); }
            return (total, Convert.ToHexStringLower(hash.GetHashAndReset()));
        }
        JsonDocument Json(string relative)
        {
            using var input = open(relative);
            using var copy = new MemoryStream();
            input.CopyTo(copy);
            return JsonDocument.Parse(copy.ToArray());
        }
        var manifestMeasure = Measure("_evidence/manifest.json");
        Need(manifestMeasure.Sha256 == expectedManifestSha256, "Reviewed stage differs.");
        using var manifest = Json("_evidence/manifest.json");
        var root = manifest.RootElement;
        Need(root.GetProperty("Kind").GetString() == "compiled-firefox-extensions-developer" &&
            root.GetProperty("Architecture").GetString() == "x64" && root.GetProperty("Configuration").GetString() == "Release" &&
            // Current Saker stages use SakerBrowser.exe; FluentWebKit.exe is the pre-rename name of older stages.
            root.GetProperty("EntryPoint").GetString() is "SakerBrowser.exe" or "FluentWebKit.exe" && !root.GetProperty("ProductionAdmissionCreated").GetBoolean() &&
            root.GetProperty("NativeExtensionCreationABI").GetInt32() == 2 && root.GetProperty("PackagingRecipeChange").ValueKind == JsonValueKind.Null,
            "Exact test-admitted x64 stage required.");
        foreach (var flag in new[] { "runtimeTested", "initialStaticPreparation", "nativeGenerationDispatch", "retirementBarrier" })
            Need(!root.GetProperty("AllRuntimeEvidence").GetProperty(flag).GetBoolean(), "Broad runtime flags must remain false.");
        var members = new List<StageMember>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string relative, long bytes, string hash)
        {
            Need(CanonicalRelative(relative) && seen.Add(relative) && IsDigest(hash) && bytes >= 0 && bytes <= MemberLimit, "Invalid or duplicate stage member.");
            var actual = Measure(relative);
            Need(actual.Bytes == bytes && actual.Sha256 == hash, "Stage member does not match its manifest.");
            members.Add(new StageMember(relative, bytes, hash));
        }
        foreach (var row in new (string Name, string? Binding)[]
        {
            ("manifest.json", null), ("payload.json", "PayloadSHA256"), ("native-creator-first-runtime-test.json", "TestAdmissionSHA256"),
            ("prebuild-source.json", "SourceManifestSHA256"), ("creator-build-manifest.json", "EngineManifestSHA256"),
            ("native-adapter-build.json", "NativeAdapterBuildReceiptSHA256"), ("ide-build-evidence.txt", "BuildEvidenceSHA256")
        })
        {
            var measured = Measure("_evidence/" + row.Name);
            Need(row.Binding is null || measured.Sha256 == root.GetProperty(row.Binding).GetString(), "Stage evidence binding differs.");
            Add("_evidence/" + row.Name, measured.Bytes, measured.Sha256);
        }
        using var payload = Json("_evidence/payload.json");
        long payloadBytes = 0;
        var count = 0;
        foreach (var item in payload.RootElement.EnumerateArray())
        {
            var relative = item.GetProperty("Path").GetString()!;
            Need(!relative.StartsWith("_evidence/", StringComparison.OrdinalIgnoreCase) && !relative.StartsWith("_development/", StringComparison.OrdinalIgnoreCase), "Reserved payload path.");
            var size = item.GetProperty("Bytes").GetInt64();
            Add(relative, size, item.GetProperty("SHA256").GetString()!);
            payloadBytes = checked(payloadBytes + size); count++;
        }
        Need(count == root.GetProperty("PayloadFiles").GetInt32() && payloadBytes == root.GetProperty("PayloadBytes").GetInt64(), "Stage payload totals differ.");
        using var snapshot = Json("_evidence/prebuild-source.json");
        count = 0;
        foreach (var item in snapshot.RootElement.GetProperty("Files").EnumerateArray())
        {
            Add("_evidence/source/" + item.GetProperty("Path").GetString()!, item.GetProperty("Bytes").GetInt64(), item.GetProperty("SHA256").GetString()!); count++;
        }
        Need(count == root.GetProperty("SourceCopies").GetInt32(), "Stage source count differs.");
        return members;
    }

    // Builds the bundle from a reviewed stage directory and native tool into a new file.
    internal static void Build(string stageDirectory, string stageManifestSha256, string toolPath, string toolSha256, string zipPath)
    {
        stageDirectory = Path.GetFullPath(stageDirectory);
        Need(IsDigest(stageManifestSha256) && IsDigest(toolSha256), "Explicit reviewed SHA256 values required.");
        Stream Open(string relative)
        {
            var path = Path.Combine(stageDirectory, relative.Replace('/', Path.DirectorySeparatorChar));
            PlainPath(path);
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        }
        var members = Members(Open, stageManifestSha256);
        using var stream = new FileStream(zipPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        using var zip = new ZipArchive(stream, ZipArchiveMode.Create);
        foreach (var row in members.OrderBy(row => row.Path, StringComparer.Ordinal)) AddZip(zip, "stage/" + row.Path, Open(row.Path), row.Bytes, row.Sha256);
        PlainPath(toolPath);
        AddZip(zip, ToolEntry, new FileStream(toolPath, FileMode.Open, FileAccess.Read, FileShare.Read), new FileInfo(toolPath).Length, toolSha256);
    }

    // Verifies a finished bundle as the helper will extract it: canonical unique
    // entries, exactly the stage closure plus the tool, each size and digest equal.
    internal static void Verify(Stream zipStream, string stageManifestSha256, string toolSha256)
    {
        Need(IsDigest(stageManifestSha256) && IsDigest(toolSha256), "Explicit reviewed SHA256 values required.");
        zipStream.Position = 0;
        using var zip = new ZipArchive(zipStream, ZipArchiveMode.Read, true);
        Need(zip.Entries.Count is > 0 and <= 10000, "Bounded legacy ZIP entries required.");
        var entries = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in zip.Entries)
        {
            var name = entry.FullName;
            Need(CanonicalRelative(name) && (name == ToolEntry || name.StartsWith("stage/", StringComparison.Ordinal)), "Legacy ZIP entry outside the closed stage/tool topology: " + name);
            Need(((entry.ExternalAttributes >> 16) & 0xf000) != 0xa000 && entry.Length is >= 0 and <= MemberLimit, "Linked or oversized legacy ZIP entry refused.");
            Need(entries.TryAdd(name, entry), "Duplicate legacy ZIP entry (case-insensitive): " + name);
        }
        Stream Open(string relative)
        {
            Need(entries.TryGetValue("stage/" + relative, out var entry) && entry!.FullName == "stage/" + relative, "Legacy ZIP misses stage member " + relative + ".");
            return entry!.Open();
        }
        var members = Members(Open, stageManifestSha256);
        Need(entries.TryGetValue(ToolEntry, out var tool) && tool!.FullName == ToolEntry, "Legacy ZIP misses the native tool.");
        using (var data = tool!.Open()) Need(Convert.ToHexStringLower(SHA256.HashData(data)) == toolSha256, "Legacy ZIP native tool differs from its reviewed SHA-256.");
        Need(entries.Count == members.Count + 1, "Legacy ZIP holds files outside the reviewed stage closure.");
        foreach (var member in members) Need(entries["stage/" + member.Path].Length == member.Bytes, "Legacy ZIP entry length differs.");
    }

    private static void AddZip(ZipArchive zip, string name, Stream input, long bytes, string hash)
    {
        using (input)
        {
            Need(input.Length == bytes && Convert.ToHexStringLower(SHA256.HashData(input)) == hash, "Archive input differs.");
            input.Position = 0;
            var entry = zip.CreateEntry(name, CompressionLevel.Fastest);
            using var output = entry.Open();
            input.CopyTo(output);
        }
    }
    internal static bool IsDigest(string value) => value.Length == 64 && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
    internal static bool CanonicalRelative(string path) => path.Length > 0 && !Path.IsPathRooted(path) && !path.Contains('\\') && !path.Contains(':') &&
        path.Split('/').All(component => component.Length > 0 && component != "." && component != ".." && !component.EndsWith('.') && !component.EndsWith(' '));
    internal static void PlainPath(string path)
    {
        var current = Path.GetFullPath(path);
        while (!string.IsNullOrEmpty(current))
        {
            Need((File.GetAttributes(current) & FileAttributes.ReparsePoint) == 0, "Linked publication input refused.");
            current = Path.GetDirectoryName(current);
        }
    }
    private static void Need(bool condition, string message) { if (!condition) throw new InvalidDataException(message); }
}
