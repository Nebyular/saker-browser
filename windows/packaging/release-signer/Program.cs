using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Saker.Release;
using SakerBrowser;

// Saker.ReleaseSigner: version choice, legacy bundle, signing and verification for
// Saker's GitHub releases. Writes public files only; never tags, publishes or uploads.
try
{
    if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("The Saker release signer needs Windows (msi.dll, DPAPI).");
    if (args.Length == 0) throw new InvalidDataException("Use next-version, status, verify, choose, inspect, build-legacy, sign or resign.");
    var options = new Dictionary<string, string>(StringComparer.Ordinal);
    for (var index = 1; index < args.Length; index += 2)
        if (index + 1 >= args.Length || !args[index].StartsWith("--", StringComparison.Ordinal) || !options.TryAdd(args[index][2..], args[index + 1])) throw new InvalidDataException("Every option must be a unique --name value pair.");
    string Take(string name, string? fallback = null) => options.Remove(name, out var value) ? value : fallback ?? throw new InvalidDataException("Missing option --" + name + ".");
    string? Optional(string name) => options.Remove(name, out var value) ? value : null;
    void Complete() { if (options.Count != 0) throw new InvalidDataException("Unknown option --" + options.Keys.First() + "."); }
    int Int(string text) => int.Parse(text, NumberStyles.None, CultureInfo.InvariantCulture);
    string FreshDirectory(string path) { path = Path.GetFullPath(path); if (Directory.Exists(path) || File.Exists(path)) throw new IOException("Use a fresh output directory."); return path; }
    void Print(object value) => Console.WriteLine(JsonSerializer.Serialize(value, new JsonSerializerOptions { WriteIndented = true }));
    void WriteManifest(string file, byte[] bytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        using var stream = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        stream.Write(bytes); stream.Flush(true);
    }
    // Reads the stage-manifest and tool digests out of a bundle, then verifies the whole closure against them.
    (string Stage, string Tool) BundleDigests(HeldArtifact legacy)
    {
        string Entry(string name)
        {
            legacy.Stream.Position = 0;
            using var zip = new System.IO.Compression.ZipArchive(legacy.Stream, System.IO.Compression.ZipArchiveMode.Read, true);
            var entry = zip.GetEntry(name) ?? throw new InvalidDataException("Legacy ZIP misses " + name + ".");
            using var data = entry.Open();
            return Convert.ToHexStringLower(SHA256.HashData(data));
        }
        var stage = Entry("stage/_evidence/manifest.json"); var tool = Entry(LegacyBundle.ToolEntry);
        LegacyBundle.Verify(legacy.Stream, stage, tool);
        return (stage, tool);
    }
    var shipped = ReleaseSigner.ShippedTrust();
    switch (args[0])
    {
        case "next-version":
        {
            // With --msi and --legacy the build is identified, so a half-finished "both" run resumes at its version.
            var channels = ReleaseSigner.Channels(Take("channel")); var requested = Optional("version");
            var msiPath = Optional("msi"); var legacyPath = Optional("legacy"); Complete();
            SigningInput? build = null;
            if (msiPath != null || legacyPath != null)
            {
                using var msi = new HeldArtifact(msiPath ?? throw new InvalidDataException("--msi and --legacy go together."));
                using var legacy = new HeldArtifact(legacyPath ?? throw new InvalidDataException("--msi and --legacy go together."));
                var (stage, tool) = BundleDigests(legacy);
                build = new SigningInput(msi.Signed, legacy.Signed, stage, tool, "", 1, shipped.ProfileSchema, shipped.EngineCompatibility);
            }
            var (releases, tags) = await ReleaseSigner.ReadRepositoryAsync(CancellationToken.None);
            var plan = ReleaseSigner.Next(shipped, releases, tags, requested, channels, build);
            Print(new { version = plan.Version.ToString(3), channels = plan.Channels, tags = plan.Channels.Select(channel => ReleaseSigner.Tag(channel, plan.Version)) });
            break;
        }
        case "status":
        {
            Complete();
            var (releases, tags) = await ReleaseSigner.ReadRepositoryAsync(CancellationToken.None);
            var authentic = ReleaseSigner.Authentic(shipped, releases);
            // blocked: tags above the newest authentic manifest of their channel. Such a channel has no newest release to re-sign.
            var blocked = new List<string>();
            object? Newest(string channel)
            {
                var newest = authentic.Where(row => row.Key.Channel == channel).OrderByDescending(row => row.Key.Version).Select(row => row.Value).FirstOrDefault();
                var above = ReleaseSigner.Above(channel, newest?.Version, releases, tags);
                blocked.AddRange(above);
                return newest == null || above.Length > 0 ? null : new { tag = newest.Tag, version = newest.Version.ToString(3), keyId = newest.KeyId, expiresUtc = newest.ExpiresUtc.ToString("o", CultureInfo.InvariantCulture),
                    daysLeft = Math.Floor((newest.ExpiresUtc - DateTimeOffset.UtcNow).TotalDays), msiSha256 = newest.Msi.Sha256, manifestSha256 = Convert.ToHexStringLower(SHA256.HashData(newest.Envelope)) };
            }
            Print(new { release = Newest("release"), development = Newest("development"), blocked });
            break;
        }
        case "verify":
        {
            // No key. Checks a manifest before it is put in place (re-sign recovery).
            var tag = Take("tag"); var manifest = File.ReadAllBytes(Take("manifest")); var sameAs = Optional("same-as"); Complete();
            var release = ReleaseSigner.VerifyReplacement(shipped, manifest, tag, sameAs == null ? null : File.ReadAllBytes(sameAs), DateTimeOffset.UtcNow);
            Print(new { tag, version = release.Version.ToString(3), keyId = release.KeyId, expiresUtc = release.ExpiresUtc.ToString("o", CultureInfo.InvariantCulture), verifiedWithBrowserProtocol = true });
            break;
        }
        case "choose":
        {
            // No key. Picks which copy of a release's manifest an interrupted swap keeps.
            var tag = Take("tag");
            byte[]? Read(string name) => Optional(name) is { } file ? File.ReadAllBytes(file) : null;
            var manifest = Read("manifest"); var old = Read("old"); var fresh = Read("new"); Complete();
            DateTimeOffset? newestElsewhere = null;
            if (manifest == null && old == null)
            {
                var (releases, _) = await ReleaseSigner.ReadRepositoryAsync(CancellationToken.None);
                var others = ReleaseSigner.Authentic(shipped, releases).Values.Where(release => release.Tag != tag).Select(release => release.PublishedUtc).ToArray();
                if (others.Length > 0) newestElsewhere = others.Max();
            }
            Print(new { tag, keep = ReleaseSigner.ChooseManifest(shipped, tag, manifest, old, fresh, newestElsewhere, DateTimeOffset.UtcNow) });
            break;
        }
        case "inspect":
        {
            // No key. Derives and checks everything a reviewer approves before signing.
            using var msi = new HeldArtifact(Take("msi")); using var legacy = new HeldArtifact(Take("legacy"));
            var version = Optional("version"); var notesFile = Optional("notes-file"); Complete();
            if (notesFile != null) ReleaseSigner.Notes(File.ReadAllBytes(notesFile)); // refuses notes that signing would refuse
            var (stage, tool) = BundleDigests(legacy);
            var productVersion = SakerMsi.Property(msi.Path, "ProductVersion");
            SakerMsi.CheckIdentity(msi, GitHubUpdateProtocol.Version3(version ?? productVersion));
            Print(new { version = version ?? productVersion, msiSha256 = msi.Signed.Sha256, msiBytes = msi.Signed.Bytes, legacySha256 = legacy.Signed.Sha256, legacyBytes = legacy.Signed.Bytes,
                stageManifestSha256 = stage, toolSha256 = tool, msiUpgradeCode = SakerMsi.UpgradeCode, legacyClosureVerified = true });
            break;
        }
        case "build-legacy":
        {
            var stage = Take("stage"); var stageHash = Take("stage-manifest-sha256"); var tool = Take("tool"); var toolHash = Take("tool-sha256");
            var output = Path.GetFullPath(Take("output")); Complete();
            LegacyBundle.Build(stage, stageHash, tool, toolHash, output);
            using var built = new HeldArtifact(output);
            LegacyBundle.Verify(built.Stream, stageHash, toolHash);
            Print(new { legacy = output, legacySha256 = built.Signed.Sha256, legacyBytes = built.Signed.Bytes, stageManifestSha256 = stageHash, toolSha256 = toolHash });
            break;
        }
        case "sign":
        {
            var channels = ReleaseSigner.Channels(Take("channel")); var requested = Optional("version");
            using var msi = new HeldArtifact(Take("msi"), Take("msi-sha256"));
            using var legacy = new HeldArtifact(Take("legacy"), Take("legacy-sha256"));
            var toolHash = GitHubUpdateProtocol.Digest(Take("tool-sha256")); var stageHash = GitHubUpdateProtocol.Digest(Take("stage-manifest-sha256"));
            var notesFile = Take("notes-file");
            var expiry = Int(Take("expiry-days", "30"));
            var allowChange = Take("allow-compatibility-change", "false") switch { "true" => true, "false" => false, _ => throw new InvalidDataException("--allow-compatibility-change takes true or false.") };
            var schema = Int(Take("profile-schema", shipped.ProfileSchema.ToString(CultureInfo.InvariantCulture))); var engine = Take("engine-compatibility", shipped.EngineCompatibility);
            if ((schema != shipped.ProfileSchema || engine != shipped.EngineCompatibility) && !allowChange)
                throw new InvalidDataException("Profile schema or engine compatibility differs from the shipped SakerUpdates.json; pass --allow-compatibility-change true to sign that.");
            var keySource = Take("key"); var dpapiStore = Optional("dpapi-store"); var ledgerPath = Optional("ledger");
            var output = FreshDirectory(Take("output")); Complete();
            if (ledgerPath != null && keySource != "dpapi") throw new InvalidDataException("--ledger applies to local --key dpapi runs.");
            // Local runs keep a ledger (GS2); CI runs are serialized by the workflow's concurrency group.
            using var ledger = keySource == "dpapi" ? new SigningLedger(ledgerPath ?? SigningLedger.DefaultPath) : null;
            var notes = ReleaseSigner.Notes(File.ReadAllBytes(notesFile));
            LegacyBundle.Verify(legacy.Stream, stageHash, toolHash);
            var input = new SigningInput(msi.Signed, legacy.Signed, stageHash, toolHash, notes, expiry, schema, engine);
            var (releases, tags) = await ReleaseSigner.ReadRepositoryAsync(CancellationToken.None);
            var plan = ReleaseSigner.Next(shipped, releases, tags, requested, channels, input);
            ledger?.RefuseSigned(plan.Channels.Select(channel => ReleaseSigner.Tag(channel, plan.Version)));
            SakerMsi.CheckIdentity(msi, plan.Version);
            if (allowChange) Console.Error.WriteLine("Signing profile schema " + schema + " and engine compatibility " + engine + " (shipped: " + shipped.ProfileSchema + ", " + shipped.EngineCompatibility + ").");
            List<(string Tag, byte[] Manifest)> signed; GitHubUpdateKey signer; var now = DateTimeOffset.UtcNow;
            using (var key = KeySource.Load(keySource, dpapiStore)) // loaded only for signing
            {
                signer = ReleaseSigner.TrustedKey(key, shipped);
                signed = ReleaseSigner.Sign(key, shipped, plan.Version, plan.Channels, input, now);
            }
            var written = new List<string>();
            foreach (var (tag, manifest) in signed)
            {
                var file = Path.Combine(output, tag, GitHubUpdateProtocol.ManifestAsset);
                WriteManifest(file, manifest);
                ReleaseSigner.Check(shipped, File.ReadAllBytes(file), ReleaseSigner.ChannelOf(tag), plan.Version, input, now, signer.KeyId);
                written.Add(file);
            }
            ledger?.Append(signed.Select(row => new LedgerEntry(row.Tag, plan.Version.ToString(3), msi.Signed.Sha256, legacy.Signed.Sha256, stageHash, toolHash, signer.KeyId, now,
                Convert.ToHexStringLower(SHA256.HashData(row.Manifest)))));
            Print(new { version = plan.Version.ToString(3), tags = signed.Select(row => row.Tag), resumed = plan.Channels.Length < channels.Length, manifests = written, keyId = signer.KeyId, keyRole = signer.Role,
                msiSha256 = msi.Signed.Sha256, msiBytes = msi.Signed.Bytes, legacySha256 = legacy.Signed.Sha256, legacyBytes = legacy.Signed.Bytes, stageManifestSha256 = stageHash, toolSha256 = toolHash,
                profileSchema = schema, engineCompatibility = engine, expiryDays = expiry, verifiedWithBrowserProtocol = true, published = false });
            break;
        }
        case "resign":
        {
            // Same tag, same signed release, fresh dates: one manifest per release, so the client's conflict rule never sees two.
            var tag = Take("tag"); var manifestFile = Take("manifest"); var expiry = Int(Take("expiry-days"));
            var keySource = Take("key"); var dpapiStore = Optional("dpapi-store"); var approved = Optional("manifest-sha256");
            var output = FreshDirectory(Take("output")); Complete();
            var old = File.ReadAllBytes(manifestFile);
            GitHubUpdateProtocol.Need(approved == null || GitHubUpdateProtocol.Digest(approved) == Convert.ToHexStringLower(SHA256.HashData(old)), "The manifest of " + tag + " differs from the approved one. Nothing was signed.");
            var (releases, tags) = await ReleaseSigner.ReadRepositoryAsync(CancellationToken.None);
            ReleaseSigner.RequireNewest(tag, releases, tags);
            byte[] fresh; GitHubUpdateKey signer; var now = DateTimeOffset.UtcNow;
            using (var key = KeySource.Load(keySource, dpapiStore))
            {
                signer = ReleaseSigner.TrustedKey(key, shipped);
                fresh = ReleaseSigner.Resign(key, shipped, old, tag, expiry, now);
            }
            var file = Path.Combine(output, tag, GitHubUpdateProtocol.ManifestAsset);
            WriteManifest(file, fresh);
            var verified = ReleaseSigner.VerifyReplacement(shipped, File.ReadAllBytes(file), tag, old, now);
            Print(new { tag, version = verified.Version.ToString(3), manifest = file, keyId = signer.KeyId, keyRole = signer.Role, expiresUtc = verified.ExpiresUtc.ToString("o", CultureInfo.InvariantCulture), verifiedWithBrowserProtocol = true, published = false });
            break;
        }
        default: throw new InvalidDataException("Unknown command.");
    }
    return 0;
}
catch (Exception exception)
{
    // No message in this program contains key material.
    Console.Error.WriteLine(exception.GetType().Name + ": " + exception.Message);
    return 1;
}
