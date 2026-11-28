using System.Text;
using System.Text.Json;

namespace Saker.Release;

internal sealed record LedgerEntry(string Tag, string Version, string MsiSha256, string LegacySha256, string StageManifestSha256, string ToolSha256,
    string KeyId, DateTimeOffset SignedUtc, string ManifestSha256);

// Append-only record of local (DPAPI) signing runs, so a tag is never signed twice
// on this machine even before its manifest reaches GitHub. Held exclusively for the
// whole run, which also stops two local runs at once. CI relies on its workflow
// concurrency group instead.
internal sealed class SigningLedger : IDisposable
{
    private readonly FileStream file;
    internal IReadOnlyList<LedgerEntry> Entries { get; }
    internal static string DefaultPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SakerReleaseSigner", "signed-versions.jsonl");

    internal SigningLedger(string path)
    {
        path = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        LegacyBundle.PlainPath(Path.GetDirectoryName(path)!);
        file = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        try
        {
            using var reader = new StreamReader(file, new UTF8Encoding(false, true), false, 4096, true);
            var entries = new List<LedgerEntry>();
            string? line;
            while ((line = reader.ReadLine()) != null)
                if (line.Length > 0) entries.Add(JsonSerializer.Deserialize<LedgerEntry>(line) ?? throw new InvalidDataException("Invalid signing ledger line."));
            Entries = entries;
        }
        catch { file.Dispose(); throw; }
    }

    internal void RefuseSigned(IEnumerable<string> tags)
    {
        foreach (var tag in tags)
        {
            var prior = Entries.FirstOrDefault(entry => string.Equals(entry.Tag, tag, StringComparison.OrdinalIgnoreCase));
            if (prior != null)
                throw new InvalidDataException("Tag " + tag + " was already signed on this machine at " + prior.SignedUtc.ToString("u", System.Globalization.CultureInfo.InvariantCulture) +
                    " (manifest SHA-256 " + prior.ManifestSha256 + "). Upload that manifest, or sign a new version; a tag is never signed twice.");
        }
    }

    internal void Append(IEnumerable<LedgerEntry> entries)
    {
        file.Seek(0, SeekOrigin.End);
        foreach (var entry in entries) file.Write(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(entry) + "\n"));
        file.Flush(true);
    }

    public void Dispose() => file.Dispose();
}
