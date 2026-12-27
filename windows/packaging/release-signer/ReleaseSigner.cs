using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SakerBrowser;

namespace Saker.Release;

internal sealed record ListedRelease(string Tag, byte[]? Manifest);
internal sealed record SignedArtifact(string Sha256, long Bytes);
internal sealed record SigningPlan(Version Version, string[] Channels);
internal sealed record SigningInput(SignedArtifact Msi, SignedArtifact Legacy, string StageManifestSha256, string ToolSha256,
    string Notes, int ExpiryDays, int ProfileSchema, string EngineCompatibility);

// Signs schema-2 Saker-update-x64.json manifests that the browser's own
// GitHubUpdateProtocol accepts. It never tags, publishes or uploads.
internal static class ReleaseSigner
{
    internal const string MsiAsset = "Saker-x64.msi";
    internal const string LegacyAsset = "Saker-legacy-x64.zip";
    // The first public build is dev-v0.1.0 (project decision, 28 Nov 2026): an empty repository
    // starts at 0.1.0; after that every version is strictly above the highest
    // authentic release, so a published version is never reused or gone below.
    internal static readonly Version ProtocolFloor = new(0, 1, 0);
    private static readonly Type[] Ignorable = [typeof(InvalidDataException), typeof(CryptographicException), typeof(JsonException), typeof(FormatException), typeof(InvalidOperationException), typeof(OverflowException), typeof(KeyNotFoundException), typeof(ArgumentException)];

    // The exact trust file shipped in the browser is compiled in.
    internal static GitHubUpdateTrust ShippedTrust()
    {
        using var stream = typeof(ReleaseSigner).Assembly.GetManifestResourceStream("SakerUpdates.json") ?? throw new InvalidDataException("Shipped SakerUpdates.json missing from this build.");
        using var bytes = new MemoryStream();
        stream.CopyTo(bytes);
        return GitHubUpdateProtocol.ReadTrust(bytes.ToArray());
    }

    // Signs with whichever key the shipped SakerUpdates.json trusts (primary or
    // backup). Trust comes only from that file; any other key is refused.
    internal static GitHubUpdateKey TrustedKey(RSA key, GitHubUpdateTrust shipped)
    {
        GitHubUpdateProtocol.Need(key.KeySize == 3072, "RSA-3072 signing key required.");
        var spki = key.ExportSubjectPublicKeyInfo();
        var keyId = Convert.ToHexStringLower(SHA256.HashData(spki));
        return shipped.Keys.SingleOrDefault(trusted => trusted.KeyId == keyId && trusted.SigningSpki.AsSpan().SequenceEqual(spki)) ?? throw new InvalidDataException(
            "The private signing key (keyId " + keyId + ") is not trusted by the shipped SakerUpdates.json (" + string.Join(", ", shipped.Keys.Select(trusted => trusted.Role + " " + trusted.KeyId)) +
            "); installed browsers would reject every release. Nothing was signed.");
    }

    internal static string[] Channels(string text) => text switch
    {
        "release" => ["release"],
        "development" => ["development"],
        "both" => ["release", "development"],
        _ => throw new InvalidDataException("Channel must be release, development or both.")
    };
    internal static string ChannelOf(string tag) => tag.StartsWith("dev-v", StringComparison.Ordinal) ? "development" : tag.StartsWith('v') ? "release" : throw new InvalidDataException("Not a Saker Windows tag: " + tag);
    internal static string Tag(string channel, Version version) => (channel == "release" ? "v" : "dev-v") + version.ToString(3);

    // Authentic means the signature and every signed field verify. Expiry is not a
    // reason to forget a version: installed browsers may still run it.
    internal static SakerRelease VerifyAnyTime(GitHubUpdateTrust trust, byte[] manifest, string channel, string tag)
    {
        using var envelope = GitHubUpdateProtocol.Document(manifest, 131072);
        using var payload = GitHubUpdateProtocol.Document(Convert.FromBase64String(GitHubUpdateProtocol.Text(envelope.RootElement, "payload", 100000)), 65536);
        var published = DateTimeOffset.Parse(GitHubUpdateProtocol.Text(payload.RootElement, "publishedUtc", 40), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
        return GitHubUpdateProtocol.Verify(trust, manifest, channel, tag, published);
    }


    // The client's comparison: randomized signature bytes and the signing key are not metadata.
    internal static bool SameRelease(SakerRelease a, SakerRelease b) => (a with { Envelope = b.Envelope, KeyId = b.KeyId }) == b;
    internal static bool SameBuild(SakerRelease release, SigningInput build) => release.Msi.Sha256 == build.Msi.Sha256 && release.Msi.Bytes == build.Msi.Bytes &&
        release.Legacy.Sha256 == build.Legacy.Sha256 && release.Legacy.Bytes == build.Legacy.Bytes && release.StageManifestSha256 == build.StageManifestSha256 && release.ToolSha256 == build.ToolSha256;

    internal static Dictionary<(string Channel, Version Version), SakerRelease> Authentic(GitHubUpdateTrust trust, IEnumerable<ListedRelease> releases)
    {
        var authentic = new Dictionary<(string, Version), SakerRelease>();
        foreach (var release in releases)
        {
            string channel;
            try { channel = ChannelOf(release.Tag); } catch (InvalidDataException) { continue; }
            if (release.Manifest == null) continue;
            SakerRelease candidate;
            try { candidate = VerifyAnyTime(trust, release.Manifest, channel, release.Tag); }
            catch (Exception error) when (Ignorable.Any(type => type.IsInstanceOfType(error))) { continue; } // unauthenticated or malformed: ignored, as the client does
            // The client's conflict rule: differing authenticated metadata for one
            // channel and version stops everything rather than picking either.
            if (authentic.TryGetValue((channel, candidate.Version), out var prior))
                GitHubUpdateProtocol.Need(SameRelease(prior, candidate), "Conflicting authenticated release metadata for " + release.Tag + "; resolve the repository before signing.");
            else authentic.Add((channel, candidate.Version), candidate);
        }
        return authentic;
    }

    // The version in a Saker Windows tag, or null for any other tag.
    private static Version? TagVersion(string channel, string tag)
    {
        try
        {
            if (ChannelOf(tag) != channel) return null;
            var version = GitHubUpdateProtocol.Version3(tag[(channel == "release" ? 1 : 5)..]);
            return Tag(channel, version) == tag ? version : null;
        }
        catch (InvalidDataException) { return null; }
    }

    // Tags on a channel above a version (null: any), signed or not. An older release must not be
    // signed again while one of these exists: a removed or damaged manifest would otherwise make
    // the release before it look like the newest.
    internal static string[] Above(string channel, Version? version, IEnumerable<ListedRelease> releases, IEnumerable<string> tags) =>
        [.. releases.Select(release => release.Tag).Concat(tags).Distinct(StringComparer.Ordinal).Where(tag => TagVersion(channel, tag) is { } found && (version == null || found > version)).Order(StringComparer.Ordinal)];

    internal static void RequireNewest(string tag, IEnumerable<ListedRelease> releases, IEnumerable<string> tags)
    {
        var channel = ChannelOf(tag);
        var version = TagVersion(channel, tag) ?? throw new InvalidDataException("Not a Saker Windows tag: " + tag);
        var above = Above(channel, version, releases, tags);
        GitHubUpdateProtocol.Need(above.Length == 0, tag + " is not the newest version on its channel; " + string.Join(", ", above) + " exists. Check that release by hand. Nothing was signed.");
    }

    // build: the digests being signed. When that exact build is already authentic at the
    // highest version on some channels (a "both" run that stopped half-way), the plan
    // completes the remaining channels at that version instead of refusing it.
    internal static SigningPlan Next(GitHubUpdateTrust trust, IReadOnlyCollection<ListedRelease> releases, IEnumerable<string> tags, string? requested, string[] channels, SigningInput? build = null)
    {
        var existing = new HashSet<string>(tags, StringComparer.OrdinalIgnoreCase);
        foreach (var release in releases) existing.Add(release.Tag);
        var authentic = Authentic(trust, releases);
        Version? highest = authentic.Count == 0 ? null : authentic.Keys.Max(key => key.Version);
        Version? asked = requested == null ? null : GitHubUpdateProtocol.Version3(requested);
        if (build != null && highest != null && (asked == null || asked == highest))
        {
            var atHighest = authentic.Where(row => row.Key.Version == highest).Select(row => row.Value).ToArray();
            if (atHighest.All(release => SameBuild(release, build)))
            {
                var done = atHighest.Select(release => release.Channel).ToHashSet();
                var remaining = channels.Where(channel => !done.Contains(channel)).ToArray();
                GitHubUpdateProtocol.Need(remaining.Length > 0, "This build is already signed as " + string.Join(" and ", atHighest.Select(release => release.Tag)) + "; nothing is left to sign.");
                foreach (var channel in remaining) GitHubUpdateProtocol.Need(!existing.Contains(Tag(channel, highest)), "Tag " + Tag(channel, highest) + " already exists.");
                return new SigningPlan(highest, remaining);
            }
        }
        Version version;
        if (asked != null)
        {
            version = asked;
            GitHubUpdateProtocol.Need(version >= ProtocolFloor, "GitHub releases require version 0.1.0 or later.");
            GitHubUpdateProtocol.Need(highest == null || version > highest, "Version " + requested + " is not strictly higher than the highest authentic release " + highest + ".");
        }
        else
        {
            version = highest == null ? ProtocolFloor : new Version(highest.Major, highest.Minor, highest.Build + 1);
            // Skip versions whose tag is already taken by an unauthenticated release or bare tag.
            while (channels.Any(channel => existing.Contains(Tag(channel, version)))) version = new Version(version.Major, version.Minor, version.Build + 1);
            version = GitHubUpdateProtocol.Version3(version.ToString(3));
        }
        foreach (var channel in channels) GitHubUpdateProtocol.Need(!existing.Contains(Tag(channel, version)), "Tag " + Tag(channel, version) + " already exists.");
        return new SigningPlan(version, channels);
    }

    // Strict UTF-8, LF line ends, no control characters other than \n and \t, no bidi controls.
    internal static string Notes(byte[] bytes)
    {
        string text;
        try { text = new UTF8Encoding(false, true).GetString(bytes); } catch (DecoderFallbackException) { throw new InvalidDataException("Release notes must be valid UTF-8."); }
        if (text.StartsWith((char)0xFEFF)) text = text[1..];
        text = text.Replace("\r\n", "\n", StringComparison.Ordinal);
        foreach (var c in text)
            GitHubUpdateProtocol.Need((!char.IsControl(c) || c is '\n' or '\t') && c is not (>= (char)0x202A and <= (char)0x202E) and not (>= (char)0x2066 and <= (char)0x2069) && c != (char)0xFEFF,
                "Release notes contain a control or bidirectional-override character (U+" + ((int)c).ToString("X4", CultureInfo.InvariantCulture) + ").");
        GitHubUpdateProtocol.Need(text.Length <= 8000, "Release notes exceed 8000 characters.");
        return text;
    }


    internal static List<(string Tag, byte[] Manifest)> Sign(RSA key, GitHubUpdateTrust trust, Version version, string[] channels, SigningInput input, DateTimeOffset now)
    {
        var signer = TrustedKey(key, trust);
        GitHubUpdateProtocol.Need(input.ExpiryDays is >= 1 and <= 120, "Manifest expiry must be 1-120 days.");
        GitHubUpdateProtocol.Need(Notes(Encoding.UTF8.GetBytes(input.Notes)) == input.Notes, "Release notes must be normalized.");
        GitHubUpdateProtocol.Need(input.ProfileSchema is > 0 and <= 10000, "Invalid target profile schema.");
        GitHubUpdateProtocol.Compatibility(input.EngineCompatibility);
        GitHubUpdateProtocol.Digest(input.StageManifestSha256); GitHubUpdateProtocol.Digest(input.ToolSha256);
        var published = new DateTimeOffset(now.UtcDateTime.Ticks - now.UtcDateTime.Ticks % TimeSpan.TicksPerSecond, TimeSpan.Zero);
        JsonObject File(SignedArtifact file, string name) => new() { ["path"] = "/api/releases/" + file.Sha256 + "/" + name, ["assetName"] = name, ["sha256"] = file.Sha256, ["bytes"] = file.Bytes };
        var results = new List<(string, byte[])>();
        foreach (var channel in channels)
        {
            var legacy = File(input.Legacy, LegacyAsset);
            legacy["stageManifestSha256"] = input.StageManifestSha256;
            legacy["toolSha256"] = input.ToolSha256;
            var payload = Encoding.UTF8.GetBytes(new JsonObject
            {
                ["schemaVersion"] = 2, ["product"] = "Saker", ["repository"] = GitHubUpdateProtocol.Repository, ["channel"] = channel,
                ["tag"] = Tag(channel, version), ["version"] = version.ToString(3), ["architecture"] = "x64",
                ["publishedUtc"] = published.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
                ["expiresUtc"] = published.AddDays(input.ExpiryDays).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
                ["releaseNotes"] = input.Notes, ["profileSchema"] = input.ProfileSchema, ["engineCompatibility"] = input.EngineCompatibility,
                ["msi"] = File(input.Msi, MsiAsset), ["legacy"] = legacy
            }.ToJsonString());
            var envelope = Encoding.UTF8.GetBytes(new JsonObject
            {
                ["schemaVersion"] = 1, ["keyId"] = signer.KeyId, ["payload"] = Convert.ToBase64String(payload),
                ["signature"] = Convert.ToBase64String(key.SignData(payload, HashAlgorithmName.SHA256, RSASignaturePadding.Pss))
            }.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            Check(trust, envelope, channel, version, input, now, signer.KeyId);
            results.Add((Tag(channel, version), envelope));
        }
        return results;
    }

    // Re-signs one authentic manifest with fresh dates and nothing else changed. The new
    // signer may be either trusted key; the release metadata stays identical.
    internal static byte[] Resign(RSA key, GitHubUpdateTrust trust, byte[] manifest, string tag, int expiryDays, DateTimeOffset now)
    {
        var channel = ChannelOf(tag);
        var old = VerifyAnyTime(trust, manifest, channel, tag);
        var input = new SigningInput(new(old.Msi.Sha256, old.Msi.Bytes), new(old.Legacy.Sha256, old.Legacy.Bytes), old.StageManifestSha256, old.ToolSha256, old.Notes, expiryDays, old.ProfileSchema, old.EngineCompatibility);
        var fresh = Sign(key, trust, old.Version, [channel], input, now).Single().Manifest;
        VerifyReplacement(trust, fresh, tag, manifest, now);
        return fresh;
    }

    // Resolves an interrupted re-sign swap (GS16, GS17). Candidates are the release's
    // manifest, ".old" and ".new" copies (null when absent). Copies that are not authentic
    // for this tag are dropped; the authentic ones must be one release; the one with the
    // latest expiry is kept. A lone ".new" is promoted only when it is current with at
    // least 30 days left and not older than the newest authentic manifest of any other
    // release (less one day, for the other channel's copy from the same run), so a stale
    // authentic copy is never put back. Anything else is refused for a manual check.
    internal static string ChooseManifest(GitHubUpdateTrust trust, string tag, byte[]? manifest, byte[]? old, byte[]? fresh, DateTimeOffset? newestElsewhere, DateTimeOffset now)
    {
        var channel = ChannelOf(tag);
        var authentic = new List<(string Slot, SakerRelease Release)>();
        foreach (var (slot, bytes) in new[] { ("manifest", manifest), ("old", old), ("new", fresh) })
        {
            if (bytes == null) continue;
            try { authentic.Add((slot, VerifyAnyTime(trust, bytes, channel, tag))); }
            catch (Exception error) when (Ignorable.Any(type => type.IsInstanceOfType(error))) { }
        }
        GitHubUpdateProtocol.Need(authentic.Count > 0, "No authentic manifest for " + tag + " among the copies; check the release by hand.");
        foreach (var (_, release) in authentic)
            GitHubUpdateProtocol.Need(SameRelease(release with { PublishedUtc = authentic[0].Release.PublishedUtc, ExpiresUtc = authentic[0].Release.ExpiresUtc }, authentic[0].Release),
                "The copies of " + tag + " are different releases; check the release by hand.");
        var best = authentic.OrderByDescending(row => row.Release.ExpiresUtc).ThenByDescending(row => row.Release.PublishedUtc).First();
        if (authentic.Count == 1 && best.Slot == "new")
        {
            GitHubUpdateProtocol.Need(best.Release.ExpiresUtc - now >= TimeSpan.FromDays(30), "The only copy of " + tag + " is a pending manifest with under 30 days left; check the release by hand.");
            GitHubUpdateProtocol.Need(newestElsewhere == null || best.Release.PublishedUtc >= newestElsewhere.Value.AddDays(-1),
                "The only copy of " + tag + " is older than manifests published since; check the release by hand.");
        }
        return best.Slot;
    }

    // Keyless check of a manifest about to be put in place: currently valid for its tag
    // and, with sameAs, the same release as the manifest it replaces (dates and key aside).
    internal static SakerRelease VerifyReplacement(GitHubUpdateTrust trust, byte[] manifest, string tag, byte[]? sameAs, DateTimeOffset now)
    {
        var release = GitHubUpdateProtocol.Verify(trust, manifest, ChannelOf(tag), tag, now);
        if (sameAs != null)
        {
            var old = VerifyAnyTime(trust, sameAs, ChannelOf(tag), tag);
            GitHubUpdateProtocol.Need(SameRelease(release with { PublishedUtc = old.PublishedUtc, ExpiresUtc = old.ExpiresUtc }, old) && release.ExpiresUtc >= old.ExpiresUtc,
                "Replacement manifest is not the same release with a later expiry.");
        }
        return release;
    }

    // The browser's own verifier is the acceptance test for every output.
    internal static void Check(GitHubUpdateTrust trust, byte[] manifest, string channel, Version version, SigningInput input, DateTimeOffset now, string keyId)
    {
        var release = GitHubUpdateProtocol.Verify(trust, manifest, channel, Tag(channel, version), now);
        GitHubUpdateProtocol.Need(release.KeyId == keyId && release.Version == version && release.Msi.Sha256 == input.Msi.Sha256 && release.Msi.Bytes == input.Msi.Bytes &&
            release.Legacy.Sha256 == input.Legacy.Sha256 && release.Legacy.Bytes == input.Legacy.Bytes && release.StageManifestSha256 == input.StageManifestSha256 &&
            release.ToolSha256 == input.ToolSha256 && release.Notes == input.Notes && release.ProfileSchema == input.ProfileSchema &&
            release.EngineCompatibility == input.EngineCompatibility && release.ExpiresUtc - release.PublishedUtc == TimeSpan.FromDays(input.ExpiryDays), "Verified manifest differs from the signing input.");
    }

    internal static async Task<(List<ListedRelease> Releases, List<string> Tags)> ReadRepositoryAsync(CancellationToken cancellation)
    {
        // Public, unauthenticated reads only, with the client's headers; no token or cookie is sent.
        using var http = new HttpClient(new HttpClientHandler { UseCookies = false, AutomaticDecompression = System.Net.DecompressionMethods.None }) { Timeout = TimeSpan.FromSeconds(60) };
        async Task<byte[]> Get(Uri uri, bool api, int limit)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.UserAgent.ParseAdd("Saker-release-signer/1");
            request.Headers.Accept.ParseAdd(api ? "application/vnd.github+json" : "application/octet-stream");
            if (api) request.Headers.Add("X-GitHub-Api-Version", "2026-03-10");
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation);
            response.EnsureSuccessStatusCode();
            var bytes = await response.Content.ReadAsByteArrayAsync(cancellation);
            GitHubUpdateProtocol.Need(bytes.Length <= limit, "GitHub response exceeds its limit.");
            return bytes;
        }
        var releases = new List<ListedRelease>();
        var tags = new List<string>();
        foreach (var kind in new[] { "releases", "tags" })
            for (var page = 1; ; page++)
            {
                GitHubUpdateProtocol.Need(page <= 10, "More than 1,000 GitHub " + kind + "; review the repository before signing.");
                using var document = GitHubUpdateProtocol.Document(await Get(new Uri("https://api.github.com/repos/" + GitHubUpdateProtocol.Repository + "/" + kind + "?per_page=100&page=" + page), true, 2097152), 2097152);
                GitHubUpdateProtocol.Need(document.RootElement.ValueKind == JsonValueKind.Array, "Invalid GitHub " + kind + " listing.");
                foreach (var item in document.RootElement.EnumerateArray())
                {
                    if (kind == "tags") { tags.Add(item.GetProperty("name").GetString()!); continue; }
                    var tag = item.GetProperty("tag_name").GetString()!;
                    byte[]? manifest = null;
                    var manifests = item.GetProperty("assets").EnumerateArray().Count(a => a.GetProperty("name").GetString() == GitHubUpdateProtocol.ManifestAsset && a.GetProperty("state").GetString() == "uploaded");
                    Uri? location = null;
                    try { location = GitHubUpdateProtocol.AssetUri(tag, GitHubUpdateProtocol.ManifestAsset); } catch (InvalidDataException) { }
                    if (!item.GetProperty("draft").GetBoolean() && manifests == 1 && location != null) manifest = await Get(location, false, 131072);
                    releases.Add(new(tag, manifest));
                }
                if (document.RootElement.GetArrayLength() < 100) break;
            }
        return (releases, tags);
    }
}
