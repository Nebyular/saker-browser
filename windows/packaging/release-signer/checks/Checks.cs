using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Saker.Release;
using SakerBrowser;

// Offline checks for Saker.ReleaseSigner. Every key is a throwaway RSA-3072 key;
// every file is an invented fixture under the given fresh directory.
if (args.Length != 1) throw new InvalidDataException("Usage: Saker.ReleaseSigner.Checks <fresh fixture directory>");
var fixtures = Path.GetFullPath(args[0]);
if (Directory.Exists(fixtures) || File.Exists(fixtures)) throw new IOException("Use a fresh fixture directory.");
Directory.CreateDirectory(fixtures);

int passed = 0;
void Need(bool value, string name) { if (!value) throw new Exception("FAILED: " + name); passed++; }
void Reject(string name, Action action, string? message = null)
{
    try { action(); }
    catch (InvalidDataException error) { if (message != null && !error.Message.Contains(message, StringComparison.Ordinal)) throw new Exception("FAILED (wrong reason " + error.Message + "): " + name); passed++; return; }
    throw new Exception("FAILED (accepted): " + name);
}

using var key = RSA.Create(3072);
using var other = RSA.Create(3072);
var spki = key.ExportSubjectPublicKeyInfo();
var trust = new GitHubUpdateTrust([new GitHubUpdateKey(Convert.ToHexStringLower(SHA256.HashData(spki)), spki, "primary")], "release", 8, "webkit-325461-profile8-v1");
var now = DateTimeOffset.UtcNow;
string H(char c) => new(c, 64);
var input = new SigningInput(new SignedArtifact(H('a'), 1234), new SignedArtifact(H('b'), 5678), H('c'), H('d'), "Invented notes " + (char)0xE9, 30, 8, "webkit-325461-profile8-v1");
string[] Release = ["release"], Development = ["development"], Both = ["release", "development"];

// ---- Shipped trust and the real key identity.
var shipped = ReleaseSigner.ShippedTrust();
// Since 28 Nov 2026 the shipped trust also lists the offline backup key fadb7253.
Need(shipped.Keys.Count is 1 or 2 && shipped.Keys[0].Role == "primary" && shipped.Keys[0].KeyId == "4f52f0d2218dca83e714ad066865f87bb02172313bab68d44473dadced8212a3" && (shipped.Keys.Count == 1 || shipped.Keys[1].Role == "backup" && shipped.Keys[1].KeyId == "fadb7253b867b0cbd388dd570d1b3fb274e4836de759bc05a9835c9d47d6ca10") && shipped.ProfileSchema == 8 && shipped.EngineCompatibility == "webkit-325461-profile8-v1", "shipped trust is SakerUpdates.json");

// ---- Payload fields, tag formats and Verify acceptance.
var one = ReleaseSigner.Sign(key, trust, new Version(0, 1, 2), Release, input, now).Single();
Need(one.Tag == "v0.1.2", "release tag vN.N.N");
using (var envelope = JsonDocument.Parse(one.Manifest))
{
    Need(string.Join(",", envelope.RootElement.EnumerateObject().Select(p => p.Name)) == "schemaVersion,keyId,payload,signature", "envelope fields");
    using var payload = JsonDocument.Parse(Convert.FromBase64String(envelope.RootElement.GetProperty("payload").GetString()!));
    var p = payload.RootElement;
    Need(string.Join(",", p.EnumerateObject().Select(x => x.Name)) == "schemaVersion,product,repository,channel,tag,version,architecture,publishedUtc,expiresUtc,releaseNotes,profileSchema,engineCompatibility,msi,legacy", "payload fields");
    Need(p.GetProperty("msi").GetProperty("path").GetString() == "/api/releases/" + H('a') + "/Saker-x64.msi" && p.GetProperty("msi").GetProperty("assetName").GetString() == "Saker-x64.msi", "msi path and asset");
    Need(p.GetProperty("legacy").GetProperty("path").GetString() == "/api/releases/" + H('b') + "/Saker-legacy-x64.zip" && p.GetProperty("legacy").GetProperty("toolSha256").GetString() == H('d') && p.GetProperty("legacy").GetProperty("stageManifestSha256").GetString() == H('c'), "legacy path and bindings");
    Need(p.GetProperty("repository").GetString() == "Nebyular/saker-browser" && p.GetProperty("architecture").GetString() == "x64" && p.GetProperty("product").GetString() == "Saker", "fixed identity");
}
var verified = GitHubUpdateProtocol.Verify(trust, one.Manifest, "release", "v0.1.2", now);
Need(verified.Version == new Version(0, 1, 2) && verified.Notes == input.Notes && verified.ExpiresUtc - verified.PublishedUtc == TimeSpan.FromDays(30), "Verify accepts release output");
Reject("release manifest refused as development", () => GitHubUpdateProtocol.Verify(trust, one.Manifest, "development"));
Reject("release manifest refused under another tag", () => GitHubUpdateProtocol.Verify(trust, one.Manifest, "release", "v0.1.3"));
var dev = ReleaseSigner.Sign(key, trust, new Version(0, 1, 2), Development, input, now).Single();
Need(dev.Tag == "dev-v0.1.2" && GitHubUpdateProtocol.Verify(trust, dev.Manifest, "development", "dev-v0.1.2", now).Channel == "development", "development tag dev-vN.N.N verifies");

// ---- Both channels: one build, two manifests.
var both = ReleaseSigner.Sign(key, trust, new Version(0, 2, 0), Both, input, now);
Need(both.Select(r => r.Tag).SequenceEqual(["v0.2.0", "dev-v0.2.0"]), "both channels write v and dev-v");
var r0 = GitHubUpdateProtocol.Verify(trust, both[0].Manifest, "release", "v0.2.0", now);
var r1 = GitHubUpdateProtocol.Verify(trust, both[1].Manifest, "development", "dev-v0.2.0", now);
Need(r0.Msi == r1.Msi && r0.Legacy == r1.Legacy && r0.PublishedUtc == r1.PublishedUtc && r0.Version == r1.Version, "both channels carry the same build");

// ---- Expiry, schema, compatibility and key bounds.
foreach (var days in new[] { 1, 120 }) Need(GitHubUpdateProtocol.Verify(trust, ReleaseSigner.Sign(key, trust, new Version(0, 1, 2), Release, input with { ExpiryDays = days }, now).Single().Manifest, "release", null, now).Version.Build == 2, "expiry " + days + " days verifies");
foreach (var days in new[] { 0, 121, -1 }) Reject("expiry " + days + " refused", () => ReleaseSigner.Sign(key, trust, new Version(0, 1, 2), Release, input with { ExpiryDays = days }, now));
Reject("profile schema 0 refused", () => ReleaseSigner.Sign(key, trust, new Version(0, 1, 2), Release, input with { ProfileSchema = 0 }, now));
Reject("bad engine compatibility refused", () => ReleaseSigner.Sign(key, trust, new Version(0, 1, 2), Release, input with { EngineCompatibility = "bad value" }, now));
Reject("non-canonical digest refused", () => ReleaseSigner.Sign(key, trust, new Version(0, 1, 2), Release, input with { ToolSha256 = H('D') }, now));
Reject("un-normalized notes refused by Sign", () => ReleaseSigner.Sign(key, trust, new Version(0, 1, 2), Release, input with { Notes = "a\r\nb" }, now));
Reject("wrong private key refused before signing", () => ReleaseSigner.Sign(other, trust, new Version(0, 1, 2), Release, input, now), "installed browsers would reject every release");
Reject("wrong key refused against the shipped trust", () => ReleaseSigner.Sign(key, shipped, new Version(0, 1, 2), Release, input, now), "not trusted by the shipped SakerUpdates.json");

// ---- Trusted keys come only from the shipped schema 3 trust (TK1): primary or backup.
using var stranger = RSA.Create(3072);
string Id(RSA rsa) => Convert.ToHexStringLower(SHA256.HashData(rsa.ExportSubjectPublicKeyInfo()));
// The two-key fixture: a schema 3 SakerUpdates.json with a throwaway primary and backup, read by the browser's ReadTrust.
var twoKeyJson = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
{
    schemaVersion = 3, repository = GitHubUpdateProtocol.Repository,
    keys = new[] { new { keyId = Id(key), signingSpkiBase64 = Convert.ToBase64String(spki), role = "primary" }, new { keyId = Id(other), signingSpkiBase64 = Convert.ToBase64String(other.ExportSubjectPublicKeyInfo()), role = "backup" } },
    installedChannel = "release", profileSchema = 8, engineCompatibility = "webkit-325461-profile8-v1"
}));
var trust2 = GitHubUpdateProtocol.ReadTrust(twoKeyJson);
Need(trust2.Keys.Count == 2 && ReleaseSigner.TrustedKey(key, trust2).Role == "primary" && ReleaseSigner.TrustedKey(other, trust2).Role == "backup", "two-key fixture: both keys are trusted with their roles");
Reject("a key outside the shipped trust is refused", () => ReleaseSigner.TrustedKey(stranger, trust2), "not trusted by the shipped SakerUpdates.json");
Reject("the backup key is refused while the trust lists only the primary", () => ReleaseSigner.TrustedKey(other, trust), "not trusted");
Reject("signing with an untrusted key refused", () => ReleaseSigner.Sign(stranger, trust2, new Version(0, 1, 2), Release, input, now), "installed browsers would reject every release");
var backupSigned = ReleaseSigner.Sign(other, trust2, new Version(0, 1, 2), Release, input, now).Single().Manifest;
using (var envelope = JsonDocument.Parse(backupSigned)) Need(envelope.RootElement.GetProperty("keyId").GetString() == Id(other), "the envelope names the key that signed it");
Need(GitHubUpdateProtocol.Verify(trust2, backupSigned, "release", "v0.1.2", now).KeyId == Id(other), "backup-signed manifest verifies with the two-key trust");
Reject("backup-signed manifest is refused by a primary-only trust", () => GitHubUpdateProtocol.Verify(trust, backupSigned, "release", "v0.1.2", now));
var primarySigned = ReleaseSigner.Sign(key, trust2, new Version(0, 1, 2), Release, input, now).Single().Manifest;
Need(ReleaseSigner.SameRelease(GitHubUpdateProtocol.Verify(trust2, primarySigned, "release", "v0.1.2", now), GitHubUpdateProtocol.Verify(trust2, backupSigned, "release", "v0.1.2", now)), "the same payload under either key is the same release");
Need(ReleaseSigner.Authentic(trust2, [new ListedRelease("v0.1.2", primarySigned), new ListedRelease("v0.1.2", backupSigned)]).Count == 1, "primary and backup duplicates are not a conflict (KeyId excluded, as the client does)");
var backupDifferent = ReleaseSigner.Sign(other, trust2, new Version(0, 1, 2), Release, input with { Notes = "other" }, now).Single().Manifest;
Reject("different payloads under the two keys are a conflict", () => ReleaseSigner.Authentic(trust2, [new ListedRelease("v0.1.2", primarySigned), new ListedRelease("v0.1.2", backupDifferent)]), "Conflicting");
Need(shipped.Keys.All(trusted => trusted.KeyId != Id(key) && trusted.KeyId != Id(other)), "throwaway keys are not in the shipped trust");

// ---- Key source: environment PEM (CI) is read once and cleared.
Environment.SetEnvironmentVariable(KeySource.EnvironmentName, new string(PemEncoding.Write("PRIVATE KEY", key.ExportPkcs8PrivateKey())));
using (var loaded = KeySource.Load("env", null)) Need(loaded.ExportSubjectPublicKeyInfo().SequenceEqual(spki), "env PEM key loads");
Need(Environment.GetEnvironmentVariable(KeySource.EnvironmentName) == null, "env key is cleared after loading");
Reject("missing env key refused", () => KeySource.Load("env", null), "not set");
Environment.SetEnvironmentVariable(KeySource.EnvironmentName, new string(PemEncoding.Write("RSA PRIVATE KEY", key.ExportRSAPrivateKey())));
Reject("PKCS#1 env key refused", () => KeySource.Load("env", null), "PKCS#8");
using (var small = RSA.Create(2048)) { Environment.SetEnvironmentVariable(KeySource.EnvironmentName, new string(PemEncoding.Write("PRIVATE KEY", small.ExportPkcs8PrivateKey()))); try { KeySource.Load("env", null).Dispose(); throw new Exception("FAILED: RSA-2048 env key accepted"); } catch (CryptographicException) { passed++; } }
Reject("unknown key source refused", () => KeySource.Load("file", null), "dpapi or env");

// ---- Version selection, as the client reads releases.
ListedRelease Listed(string tag, string channel, Version version, RSA? signer = null, DateTimeOffset? at = null, SigningInput? with = null)
{
    var signerTrust = signer == null ? trust : trust with { Keys = [new GitHubUpdateKey(Id(signer), signer.ExportSubjectPublicKeyInfo(), "primary")] };
    var manifest = ReleaseSigner.Sign(signer ?? key, signerTrust, version, [channel], with ?? input, at ?? now).Single().Manifest;
    return new ListedRelease(tag, manifest);
}
Version Next(IReadOnlyCollection<ListedRelease> list, string[] channels, string? requested = null, IEnumerable<string>? tags = null) => ReleaseSigner.Next(trust, list, tags ?? [], requested, channels).Version;
// Before the renumbering (28 Nov): an empty repository started above the installed 0.1.1 baseline, at 0.1.2.
Need(Next([], Release) == new Version(0, 1, 0) && Next([], Development) == new Version(0, 1, 0) && Next([], Both) == new Version(0, 1, 0), "GS3: an empty repository starts at the first public version 0.1.0");
Need(Next([], Release, tags: ["v0.1.0"]) == new Version(0, 1, 1) && Next([], Development, tags: ["dev-v0.1.0", "dev-v0.1.1"]) == new Version(0, 1, 2), "GS3: the first version still skips taken tags");
Need(Next([Listed("dev-v0.1.0", "development", new(0, 1, 0))], Development) == new Version(0, 1, 1) && Next([Listed("dev-v0.1.0", "development", new(0, 1, 0))], Release) == new Version(0, 1, 1), "after dev-v0.1.0 the next version is 0.1.1 on either channel, never 0.1.0 again");
Reject("an explicit 0.1.0 after dev-v0.1.0 is refused (never reused)", () => Next([Listed("dev-v0.1.0", "development", new(0, 1, 0))], Development, "0.1.0"), "not strictly higher");
Need(Next([Listed("v0.1.1", "release", new(0, 1, 1))], Release) == new Version(0, 1, 2), "an authentic 0.1.1 baseline release gives 0.1.2");
Need(Next([], Both, "0.1.5") == new Version(0, 1, 5) && Next([], Release, "0.1.0") == new Version(0, 1, 0), "explicit versions on an empty repository, from the 0.1.0 floor");
var releaseOnly = new[] { Listed("v0.1.3", "release", new(0, 1, 3)), Listed("v0.1.2", "release", new(0, 1, 2)) };
Need(Next(releaseOnly, Release) == new Version(0, 1, 4) && Next(releaseOnly, Development) == new Version(0, 1, 4), "release-only: next above highest for either channel");
var devOnly = new[] { Listed("dev-v0.2.0", "development", new(0, 2, 0)) };
Need(Next(devOnly, Release) == new Version(0, 2, 1) && Next(devOnly, Both) == new Version(0, 2, 1), "dev-only: release goes above development");
var mixed = releaseOnly.Append(Listed("dev-v0.1.7", "development", new(0, 1, 7))).ToArray();
Need(Next(mixed, Both) == new Version(0, 1, 8), "both channels: above highest of either");
var expired = Listed("v0.3.0", "release", new(0, 3, 0), at: now.AddDays(-200));
Reject("expired manifest is not current for the client", () => GitHubUpdateProtocol.Verify(trust, expired.Manifest!, "release"));
Need(Next([.. mixed, expired], Release) == new Version(0, 3, 1), "expired authentic release still raises the floor");
var ignored = new[]
{
    Listed("v9.0.0", "release", new(9, 0, 0), signer: other), // signed by another key
    new ListedRelease("v8.0.0", Encoding.UTF8.GetBytes("{\"not\":\"a manifest\"}")),
    new ListedRelease("v7.0.0", [0xff, 0xfe, 0x00]),
    new ListedRelease("v6.0.0", null), // release without a manifest asset
    new ListedRelease("v5.0.0", Listed("v0.5.0", "release", new(0, 5, 0)).Manifest), // signed tag differs from GitHub tag
    new ListedRelease("v4.0.0", Listed("dev-v4.0.0", "development", new(4, 0, 0)).Manifest), // development manifest under a release tag
    new ListedRelease("nightly-1", Listed("v3.0.0", "release", new(3, 0, 0)).Manifest),
    new ListedRelease("macos-v2.0.0", Listed("v2.0.0", "release", new(2, 0, 0)).Manifest),
};
Need(Next([.. releaseOnly, .. ignored], Release) == new Version(0, 1, 4), "unauthenticated and foreign entries are ignored");
var tampered = JsonDocument.Parse(Listed("v2.0.0", "release", new(2, 0, 0)).Manifest!).RootElement;
var raw = Convert.FromBase64String(tampered.GetProperty("payload").GetString()!); raw[20] ^= 1;
var tamperedBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { schemaVersion = 1, keyId = Id(key), payload = Convert.ToBase64String(raw), signature = tampered.GetProperty("signature").GetString() }));
Need(Next([.. releaseOnly, new ListedRelease("v2.0.0", tamperedBytes)], Release) == new Version(0, 1, 4), "tampered payload is ignored");
Need(Next([.. releaseOnly, new ListedRelease("v0.1.4", null)], Release) == new Version(0, 1, 5), "auto version skips an existing unauthenticated tag");
Need(Next(releaseOnly, Release, tags: ["v0.1.4", "v0.1.5"]) == new Version(0, 1, 6), "auto version skips existing bare tags");
Need(Next(releaseOnly, Both, tags: ["dev-v0.1.4"]) == new Version(0, 1, 5), "both channels skip when either tag exists");
var duplicate = Listed("v0.1.3", "release", new(0, 1, 3)); // same metadata, new randomized signature
Need(Next([.. releaseOnly, duplicate], Release) == new Version(0, 1, 4), "identical authenticated duplicate is not a conflict");
Reject("conflicting authenticated metadata aborts", () => Next([.. releaseOnly, Listed("v0.1.2", "release", new(0, 1, 2), with: input with { Notes = "different" })], Release), "Conflicting authenticated release metadata");
Reject("conflict below the newest also aborts", () => Next([Listed("v0.1.9", "release", new(0, 1, 9)), Listed("v0.1.2", "release", new(0, 1, 2)), Listed("v0.1.2", "release", new(0, 1, 2), with: input with { ExpiryDays = 31 })], Release), "Conflicting");

// Explicit versions: only strictly higher, never an existing tag.
Need(Next(releaseOnly, Release, "0.1.9") == new Version(0, 1, 9) && Next(mixed, Both, "1.0.0") == new Version(1, 0, 0), "explicit strictly higher version accepted");
Reject("explicit equal version refused", () => Next(releaseOnly, Release, "0.1.3"), "not strictly higher");
Reject("explicit lower version refused", () => Next(mixed, Release, "0.1.6"), "not strictly higher");
Reject("explicit version on the other channel's highest refused", () => Next(devOnly, Release, "0.2.0"), "not strictly higher");
Reject("explicit existing release tag refused", () => Next(releaseOnly, Release, "0.1.9", ["v0.1.9"]), "already exists");
Reject("explicit existing development tag refused for both", () => Next(releaseOnly, Both, "0.1.9", ["dev-v0.1.9"]), "already exists");
Reject("explicit tag of an unauthenticated release refused", () => Next([.. releaseOnly, .. ignored], Release, "9.0.0"), "already exists");
Reject("below the 0.1.0 floor refused", () => Next([], Release, "0.0.9"));
foreach (var text in new[] { "01.2.3", "1.2", "1.2.3.4", "256.0.0", "v1.2.3", "" }) Reject("non-MSI version " + text + " refused", () => Next([], Release, text));
Reject("unknown channel refused", () => ReleaseSigner.Channels("stable"));
// ---- GS9: a "both" run that stopped after dev-vX completes vX at the same version.
SigningPlan Plan(IReadOnlyCollection<ListedRelease> list, string[] channels, string? requested = null, IEnumerable<string>? tags = null, SigningInput? build = null) => ReleaseSigner.Next(trust, list, tags ?? [], requested, channels, build ?? input);
ListedRelease[] devHalf = [.. releaseOnly, Listed("dev-v0.1.4", "development", new(0, 1, 4))];
var resumed = Plan(devHalf, Both);
Need(resumed.Version == new Version(0, 1, 4) && resumed.Channels.SequenceEqual(Release), "both: dev-v0.1.4 done, plan signs only v0.1.4");
Need(Plan(devHalf, Release).Channels.SequenceEqual(Release) && Plan(devHalf, Release, "0.1.4").Version == new Version(0, 1, 4), "release run (automatic or explicit 0.1.4) completes the same build");
Need(Next(devHalf, Release) == new Version(0, 1, 5), "without the build identity the normal rule still applies");
var differentBuild = input with { Msi = new SignedArtifact(H('9'), 1234) };
Need(Plan(devHalf, Both, build: differentBuild).Version == new Version(0, 1, 5), "a different build is a new version, not a resume");
Reject("a different build cannot take the same version", () => Plan(devHalf, Release, "0.1.4", build: differentBuild), "not strictly higher");
Reject("a finished build has nothing left to sign", () => Plan([.. devHalf, Listed("v0.1.4", "release", new(0, 1, 4))], Both), "nothing is left to sign");
Reject("re-signing the finished channel is refused", () => Plan(devHalf, Development), "nothing is left to sign");
Reject("resume refuses a taken tag", () => Plan(devHalf, Both, tags: ["v0.1.4"]), "already exists");
ListedRelease[] devHalfBackup = [.. releaseOnly, new ListedRelease("dev-v0.1.4", ReleaseSigner.Sign(other, trust2, new(0, 1, 4), Development, input, now).Single().Manifest)];
Need(ReleaseSigner.Next(trust2, devHalfBackup, [], null, Both, input).Channels.SequenceEqual(Release), "resume works when the first half was signed by the backup key");
Need(Plan(releaseOnly, Both, build: differentBuild).Channels.SequenceEqual(Both) && Plan(releaseOnly, Both, build: differentBuild).Version == new Version(0, 1, 4), "an ordinary run of a new build plans every requested channel");
Need(Plan(releaseOnly, Both).Version == new Version(0, 1, 3) && Plan(releaseOnly, Both).Channels.SequenceEqual(Development), "the build already released as v0.1.3 is completed as dev-v0.1.3 at the same version");

// ---- Re-signing: same release, fresh dates, nothing else.
var old = Listed("v0.1.3", "release", new(0, 1, 3), at: now.AddDays(-100), with: input with { ExpiryDays = 120 }).Manifest!;
var fresh = ReleaseSigner.Resign(key, trust, old, "v0.1.3", 120, now);
var oldRelease = ReleaseSigner.VerifyAnyTime(trust, old, "release", "v0.1.3"); var freshRelease = GitHubUpdateProtocol.Verify(trust, fresh, "release", "v0.1.3", now);
Need(freshRelease.ExpiresUtc > oldRelease.ExpiresUtc && freshRelease.Msi == oldRelease.Msi && freshRelease.Legacy == oldRelease.Legacy && freshRelease.Notes == oldRelease.Notes, "re-signed manifest keeps the release and moves only its dates");
Need(Next([new ListedRelease("v0.1.3", fresh), releaseOnly[1]], Release) == new Version(0, 1, 4), "an in-place replaced manifest is not a conflict");
Reject("two different manifests for one version would trip the conflict rule", () => Next([new ListedRelease("v0.1.3", fresh), new ListedRelease("v0.1.3", old)], Release), "Conflicting");
Reject("re-signing under another tag refused", () => ReleaseSigner.Resign(key, trust, old, "v0.1.4", 120, now));
Reject("re-signing a tampered manifest refused", () => ReleaseSigner.Resign(key, trust, tamperedBytes, "v2.0.0", 120, now));
Need(ReleaseSigner.VerifyAnyTime(trust2, ReleaseSigner.Resign(other, trust2, old, "v0.1.3", 120, now), "release", "v0.1.3").KeyId == Id(other), "a primary-signed release can be re-signed by the backup key");
Reject("re-signing with an untrusted key refused", () => ReleaseSigner.Resign(stranger, trust2, old, "v0.1.3", 120, now), "not trusted");
// An older release is not re-signed while a higher tag exists on its channel, whatever that tag holds.
Need(ReleaseSigner.Above("release", new(0, 1, 3), releaseOnly, ["v0.1.3", "dev-v0.2.0", "macos-v9.0.0", "v0.1.4-rc", "v00.2.0"]).Length == 0, "the newest release has nothing above it on its channel");
Need(ReleaseSigner.Above("release", new(0, 1, 3), [.. releaseOnly, new ListedRelease("v0.1.10", null)], ["v0.1.9"]).SequenceEqual(["v0.1.10", "v0.1.9"]), "a higher release without a manifest and a higher bare tag are both found");
Need(ReleaseSigner.Above("development", null, [], ["dev-v0.1.0"]).SequenceEqual(["dev-v0.1.0"]), "a channel whose only release is not authentic is reported");
ReleaseSigner.RequireNewest("v0.1.3", releaseOnly, ["v0.1.3"]); passed++;
Reject("re-signing below a release whose manifest was removed", () => ReleaseSigner.RequireNewest("v0.1.3", [.. releaseOnly, new ListedRelease("v0.1.4", null)], []), "not the newest");
Reject("re-signing below a release whose manifest was damaged", () => ReleaseSigner.RequireNewest("v0.1.3", [.. releaseOnly, new ListedRelease("v0.1.4", [0xff])], []), "not the newest");
Reject("re-signing below an authentic newer release", () => ReleaseSigner.RequireNewest("v0.1.2", releaseOnly, []), "not the newest");
// GS10: the keyless replacement check used before a re-signed manifest is put in place.
Need(ReleaseSigner.VerifyReplacement(trust, fresh, "v0.1.3", old, now).ExpiresUtc == freshRelease.ExpiresUtc, "replacement check accepts the re-signed manifest");
Reject("replacement check refuses a different release", () => ReleaseSigner.VerifyReplacement(trust, Listed("v0.1.3", "release", new(0, 1, 3), with: input with { Notes = "x" }).Manifest!, "v0.1.3", old, now), "not the same release");
Reject("replacement check refuses an earlier expiry", () => ReleaseSigner.VerifyReplacement(trust, Listed("v0.1.3", "release", new(0, 1, 3), at: now.AddDays(-110), with: input with { ExpiryDays = 115 }).Manifest!, "v0.1.3", fresh, now), "later expiry");
Reject("replacement check refuses an expired manifest", () => ReleaseSigner.VerifyReplacement(trust, expired.Manifest!, "v0.3.0", null, now));

// ---- GS16, GS17: choosing the copy an interrupted swap keeps.
string Choose(byte[]? manifest, byte[]? oldCopy, byte[]? newCopy, DateTimeOffset? elsewhere = null, GitHubUpdateTrust? with = null) => ReleaseSigner.ChooseManifest(with ?? trust, "v0.1.3", manifest, oldCopy, newCopy, elsewhere, now);
var otherRelease = Listed("v0.1.3", "release", new(0, 1, 3), with: input with { Notes = "a different release" }).Manifest!;
var foreignCopy = Listed("v0.1.2", "release", new(0, 1, 2)).Manifest!;
Need(Choose(old, null, fresh) == "new", "swap: the fresh .new beside the manifest is kept");
Need(Choose(old, old, fresh) == "new", "GS16: manifest, .old and .new present: the newest (.new) is kept");
Need(Choose(fresh, old, old) == "manifest", "GS16: manifest, .old and .new present: the newest (manifest) is kept");
Need(Choose(null, old, fresh) == "new" && Choose(null, old, null) == "old", "interrupted between the renames: .new kept, or .old restored");
Need(Choose(fresh, null, old) == "manifest", "an older .new beside a newer manifest is not kept");
Need(Choose(old, null, foreignCopy) == "manifest", "a .new from another release is not kept");
Need(Choose(fresh, null, null, with: trust2) == "manifest" && Choose(old, null, ReleaseSigner.Resign(other, trust2, old, "v0.1.3", 120, now), with: trust2) == "new", "copies signed by either trusted key are compared by date only");
Reject("copies that are different releases need a manual check", () => Choose(old, null, otherRelease), "different releases");
Reject("no authentic copy needs a manual check", () => Choose(foreignCopy, null, tamperedBytes), "No authentic manifest");
Need(Choose(null, null, fresh) == "new" && Choose(null, null, fresh, now.AddHours(12)) == "new", "GS17: a lone current .new is promoted (other channel's copy from the same run tolerated)");
Reject("GS17: a lone stale .new (under 30 days left) is not promoted", () => Choose(null, null, old), "under 30 days");
Reject("GS17: a lone .new older than manifests published since is not promoted", () => Choose(null, null, fresh, now.AddDays(5)), "older than manifests published since");

// ---- GS2: the local signing ledger.
var ledgerPath = Path.Combine(fixtures, "ledger", "signed-versions.jsonl");
using (var ledger = new SigningLedger(ledgerPath))
{
    Need(ledger.Entries.Count == 0, "new ledger is empty");
    ledger.RefuseSigned(["v0.1.2"]); passed++;
    try { using var second = new SigningLedger(ledgerPath); throw new Exception("FAILED: a second local run opened the held ledger"); } catch (IOException) { passed++; }
    ledger.Append([new LedgerEntry("v0.1.2", "0.1.2", H('a'), H('b'), H('c'), H('d'), Id(key), now, H('e')), new LedgerEntry("dev-v0.1.2", "0.1.2", H('a'), H('b'), H('c'), H('d'), Id(key), now, H('f'))]);
}
using (var ledger = new SigningLedger(ledgerPath))
{
    Need(ledger.Entries.Count == 2 && ledger.Entries[1].Tag == "dev-v0.1.2", "ledger entries persist");
    Reject("a locally signed tag is refused", () => ledger.RefuseSigned(["v0.1.3", "V0.1.2"]), "already signed on this machine");
    ledger.RefuseSigned(["v0.1.3"]); passed++;
}
File.AppendAllText(ledgerPath, "not json\n");
try { new SigningLedger(ledgerPath).Dispose(); throw new Exception("FAILED: corrupt ledger accepted"); } catch (JsonException) { passed++; }

// ---- GS5: release notes.
Need(ReleaseSigner.Notes(Encoding.UTF8.GetBytes("Line one\r\nLine\ttwo\n")) == "Line one\nLine\ttwo\n", "notes: CRLF normalized, tab kept");
Need(ReleaseSigner.Notes([0xEF, 0xBB, 0xBF, (byte)'o', (byte)'k']) == "ok", "notes: UTF-8 BOM stripped");
Need(ReleaseSigner.Notes(Encoding.UTF8.GetBytes("Caf" + (char)0xE9 + " " + (char)0x05D0)) == "Caf" + (char)0xE9 + " " + (char)0x05D0, "notes: non-ASCII text kept");
foreach (var (bad, label) in new[] { ("a" + (char)0x1B + "[31mred", "ESC"), ("x" + (char)0x202E + "evil", "U+202E"), ("x" + (char)0x2066 + "y", "U+2066"), ("x" + (char)0x202A + "y", "U+202A"),
    ("a\rb", "lone CR"), ("a" + (char)0x85 + "b", "C1 NEL"), ("a" + (char)0x7F + "b", "DEL"), ("a" + (char)0 + "b", "NUL"), ("a" + (char)0xFEFF + "b", "inner BOM") })
    Reject("notes with " + label + " refused", () => ReleaseSigner.Notes(Encoding.UTF8.GetBytes(bad)), "character");
Reject("notes with invalid UTF-8 refused", () => ReleaseSigner.Notes([(byte)'a', 0xC3, 0x28]), "UTF-8");
Reject("notes over 8000 characters refused", () => ReleaseSigner.Notes(Encoding.UTF8.GetBytes(new string('x', 8001))), "8000");

// ---- GS1: the legacy bundle, built from a stage and verified as the helper extracts it.
string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
var stageDir = Path.Combine(fixtures, "stage");
var stageFiles = new Dictionary<string, byte[]>(StringComparer.Ordinal);
void StageFile(string relative, byte[] bytes) { var path = Path.Combine(stageDir, relative.Replace('/', Path.DirectorySeparatorChar)); Directory.CreateDirectory(Path.GetDirectoryName(path)!); File.WriteAllBytes(path, bytes); stageFiles[relative] = bytes; }
byte[] Utf8(string text) => Encoding.UTF8.GetBytes(text);
byte[] exe = Utf8("invented browser"), extra = Utf8("genuine"), sourceCopy = Utf8("// invented source");
StageFile("FluentWebKit.exe", exe); StageFile("lib/a.txt", extra);
StageFile("_evidence/source/fluent/App.cs", sourceCopy);
var payloadJson = Utf8(JsonSerializer.Serialize(new[] { new { Path = "FluentWebKit.exe", Bytes = exe.Length, SHA256 = Hash(exe) }, new { Path = "lib/a.txt", Bytes = extra.Length, SHA256 = Hash(extra) } }));
var sourceJson = Utf8(JsonSerializer.Serialize(new { Files = new[] { new { Path = "fluent/App.cs", Bytes = sourceCopy.Length, SHA256 = Hash(sourceCopy) } } }));
byte[] admission = Utf8("{\"admission\":1}"), engine = Utf8("{\"engine\":1}"), adapter = Utf8("{\"adapter\":1}"), ide = Utf8("Build succeeded.");
StageFile("_evidence/payload.json", payloadJson); StageFile("_evidence/prebuild-source.json", sourceJson); StageFile("_evidence/native-creator-first-runtime-test.json", admission);
StageFile("_evidence/creator-build-manifest.json", engine); StageFile("_evidence/native-adapter-build.json", adapter); StageFile("_evidence/ide-build-evidence.txt", ide);
var stageManifest = Utf8(JsonSerializer.Serialize(new
{
    Kind = "compiled-firefox-extensions-developer", Architecture = "x64", Configuration = "Release", EntryPoint = "FluentWebKit.exe", ProductionAdmissionCreated = false,
    NativeExtensionCreationABI = 2, PackagingRecipeChange = (string?)null, AllRuntimeEvidence = new { runtimeTested = false, initialStaticPreparation = false, nativeGenerationDispatch = false, retirementBarrier = false },
    PayloadSHA256 = Hash(payloadJson), TestAdmissionSHA256 = Hash(admission), SourceManifestSHA256 = Hash(sourceJson), EngineManifestSHA256 = Hash(engine),
    NativeAdapterBuildReceiptSHA256 = Hash(adapter), BuildEvidenceSHA256 = Hash(ide), PayloadFiles = 2, PayloadBytes = exe.Length + extra.Length, SourceCopies = 1
}));
StageFile("_evidence/manifest.json", stageManifest);
var stageHash = Hash(stageManifest);
byte[] toolBytes = Utf8("invented native tool");
var toolPath = Path.Combine(fixtures, "WebKitDevelopment.exe"); File.WriteAllBytes(toolPath, toolBytes);
var toolHash = Hash(toolBytes);
var builtZip = Path.Combine(fixtures, "built.zip");
LegacyBundle.Build(stageDir, stageHash, toolPath, toolHash, builtZip);
void VerifyZip(string path, string? stage = null, string? tool = null) { using var held = new HeldArtifact(path); LegacyBundle.Verify(held.Stream, stage ?? stageHash, tool ?? toolHash); }
VerifyZip(builtZip); passed++;
using (var zip = ZipFile.OpenRead(builtZip)) Need(zip.Entries.Count == stageFiles.Count + 1 && zip.Entries.All(e => e.FullName == LegacyBundle.ToolEntry || stageFiles.ContainsKey(e.FullName[6..])), "built bundle holds exactly the stage closure and the tool");
Reject("build refuses a different reviewed stage manifest", () => LegacyBundle.Build(stageDir, H('f'), toolPath, toolHash, Path.Combine(fixtures, "never1.zip")), "Reviewed stage differs");
Reject("build refuses a different reviewed tool", () => LegacyBundle.Build(stageDir, stageHash, toolPath, H('f'), Path.Combine(fixtures, "never2.zip")), "Archive input differs");
File.WriteAllBytes(Path.Combine(stageDir, "lib", "a.txt"), Utf8("tampered"));
Reject("build refuses a stage file that differs from the stage manifest", () => LegacyBundle.Build(stageDir, stageHash, toolPath, toolHash, Path.Combine(fixtures, "never3.zip")), "does not match its manifest");
File.WriteAllBytes(Path.Combine(stageDir, "lib", "a.txt"), extra);
int zips = 0;
(string, byte[])[] Genuine() => [.. stageFiles.Select(row => ("stage/" + row.Key, row.Value)), (LegacyBundle.ToolEntry, toolBytes)];
string Zip(IEnumerable<(string Entry, byte[] Bytes)> entries)
{
    var path = Path.Combine(fixtures, "z" + (++zips) + ".zip");
    using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
    foreach (var (entry, bytes) in entries) using (var stream = zip.CreateEntry(entry).Open()) stream.Write(bytes);
    return path;
}
VerifyZip(Zip(Genuine())); passed++;
// Reviewer RvSign ZIP cases (review-s1), now against a genuine stage closure.
Reject("RvSign: stage file differs from the stage manifest", () => VerifyZip(Zip(Genuine().Select(e => e.Item1 == "stage/lib/a.txt" ? (e.Item1, Utf8("tampered")) : e))), "does not match its manifest");
Reject("RvSign: stage file listed in the manifest is missing", () => VerifyZip(Zip(Genuine().Where(e => e.Item1 != "stage/lib/a.txt"))), "misses stage member");
Reject("RvSign: entry stage/../tools/evil.exe", () => VerifyZip(Zip([.. Genuine(), ("stage/../tools/evil.exe", toolBytes)])), "closed stage/tool topology");
Reject("RvSign: entry stage/..\\..\\evil.exe", () => VerifyZip(Zip([.. Genuine(), ("stage/..\\..\\evil.exe", toolBytes)])), "closed stage/tool topology");
Reject("RvSign: two stage manifests, the signed one last", () => VerifyZip(Zip([("stage/_evidence/manifest.json", Utf8("{}")), .. Genuine()])), "Duplicate");
Reject("RvSign: two tools, the signed one last", () => VerifyZip(Zip([(LegacyBundle.ToolEntry, Utf8("other")), .. Genuine()])), "Duplicate");
Reject("RvSign: case-variant duplicate stage/lib/A.txt", () => VerifyZip(Zip([.. Genuine(), ("stage/lib/A.txt", Utf8("x"))])), "Duplicate");
Reject("extra unlisted stage file refused", () => VerifyZip(Zip([.. Genuine(), ("stage/lib/extra.dll", Utf8("x"))])), "outside the reviewed stage closure");
Reject("entry outside stage/ refused", () => VerifyZip(Zip([.. Genuine(), ("other/file", Utf8("x"))])), "closed stage/tool topology");
Reject("directory entry refused", () => VerifyZip(Zip([.. Genuine(), ("stage/lib/", [])])), "closed stage/tool topology");
Reject("absolute and drive entries refused", () => VerifyZip(Zip([.. Genuine(), ("C:/evil.exe", toolBytes)])), "closed stage/tool topology");
Reject("dot-suffixed entry refused", () => VerifyZip(Zip([.. Genuine(), ("stage/lib/a.txt.", extra)])), "closed stage/tool topology");
Reject("tool differing from its reviewed hash refused", () => VerifyZip(builtZip, tool: H('f')), "native tool differs");
Reject("missing tool refused", () => VerifyZip(Zip(Genuine().Where(e => e.Item1 != LegacyBundle.ToolEntry))), "misses the native tool");
Reject("stage manifest differing from its reviewed hash refused", () => VerifyZip(builtZip, stage: H('f')), "Reviewed stage differs");
Reject("non-ZIP refused", () => { try { VerifyZip(toolPath); } catch (InvalidDataException) { throw; } });

// ---- GS4: MSI identity, from one held, write-denied handle.
string Msi(string name, params (string Property, string Value)[] properties)
{
    var path = Path.Combine(fixtures, name);
    FixtureMsi.Create(path, properties);
    return path;
}
(string, string)[] Saker(string version) => [("ProductVersion", version), ("UpgradeCode", SakerMsi.UpgradeCode), ("Manufacturer", "Saker"), ("ProductName", "Saker " + version + " Alpha")];
var goodMsi = Msi("good.msi", Saker("0.1.2"));
using (var held = new HeldArtifact(goodMsi, Hash(File.ReadAllBytes(goodMsi))))
{
    SakerMsi.CheckIdentity(held, new Version(0, 1, 2)); passed++;
    try { using var writer = new FileStream(goodMsi, FileMode.Open, FileAccess.Write, FileShare.ReadWrite); throw new Exception("FAILED: held MSI was writable"); } catch (IOException) { passed++; }
    try { File.Delete(goodMsi); throw new Exception("FAILED: held MSI was deletable"); } catch (IOException) { passed++; } catch (UnauthorizedAccessException) { passed++; }
    Reject("MSI for another version refused", () => SakerMsi.CheckIdentity(held, new Version(0, 1, 3)));
}
void BadMsi(string label, (string, string)[] properties, string reason) { var path = Msi("bad" + (++zips) + ".msi", properties); using var held = new HeldArtifact(path); Reject(label, () => SakerMsi.CheckIdentity(held, new Version(0, 1, 2)), reason); }
BadMsi("RvSign: a non-Saker MSI (other UpgradeCode) with ProductVersion 0.1.2 refused", [("ProductVersion", "0.1.2"), ("UpgradeCode", "{00000000-0000-0000-0000-000000000000}"), ("Manufacturer", "Saker"), ("ProductName", "Saker 0.1.2 Alpha")], "Not a Saker MSI");
BadMsi("MSI from another manufacturer refused", [.. Saker("0.1.2").Where(p => p.Item1 != "Manufacturer"), ("Manufacturer", "Other")], "Not a Saker MSI");
BadMsi("MSI with another product name refused", [.. Saker("0.1.2").Where(p => p.Item1 != "ProductName"), ("ProductName", "Other 0.1.2")], "Not a Saker MSI");
BadMsi("RvSign: MSI ProductVersion 0.1.2.0 refused", [.. Saker("0.1.2").Where(p => p.Item1 != "ProductVersion"), ("ProductVersion", "0.1.2.0")], "ProductVersion 0.1.2.0 differs");
BadMsi("RvSign: MSI without ProductVersion refused", [.. Saker("0.1.2").Where(p => p.Item1 != "ProductVersion")], "Windows Installer");
BadMsi("MSI without UpgradeCode refused", [.. Saker("0.1.2").Where(p => p.Item1 != "UpgradeCode")], "Windows Installer");
BadMsi("RvSign: MSI with a 300-character ProductVersion refused", [.. Saker("0.1.2").Where(p => p.Item1 != "ProductVersion"), ("ProductVersion", new string('9', 300))], "Windows Installer");
using (var held = new HeldArtifact(toolPath)) Reject("non-MSI file refused", () => SakerMsi.CheckIdentity(held, new Version(0, 1, 2)), "Windows Installer");
Reject("artifact differing from its reviewed hash refused", () => new HeldArtifact(toolPath, H('e')).Dispose(), "differs from its reviewed SHA-256");
var empty = Path.Combine(fixtures, "empty.bin"); File.WriteAllBytes(empty, []);
Reject("empty artifact refused", () => new HeldArtifact(empty).Dispose(), "1 byte to 1 GiB");

Console.WriteLine("Saker.ReleaseSigner.Checks passed " + passed + " assertions.");
return 0;

// Fixture-only MSI author: a Property table and the given rows, nothing else.
static class FixtureMsi
{
    internal static void Create(string path, (string Property, string Value)[] properties)
    {
        Ok(MsiOpenDatabaseW(path, 3, out var database)); // MSIDBOPEN_CREATE
        try
        {
            Run(database, "CREATE TABLE `Property` (`Property` CHAR(72) NOT NULL, `Value` LONGCHAR NOT NULL PRIMARY KEY `Property`)");
            foreach (var (property, value) in properties) Run(database, "INSERT INTO `Property` (`Property`, `Value`) VALUES ('" + property + "', '" + value + "')");
            Ok(MsiDatabaseCommit(database));
        }
        finally { MsiCloseHandle(database); }
    }
    static void Run(IntPtr database, string sql) { Ok(MsiDatabaseOpenViewW(database, sql, out var view)); try { Ok(MsiViewExecute(view, IntPtr.Zero)); } finally { MsiCloseHandle(view); } }
    static void Ok(uint result) { if (result != 0) throw new IOException("Fixture MSI authoring failed: " + result); }
    [DllImport("msi.dll", CharSet = CharSet.Unicode)] static extern uint MsiOpenDatabaseW(string path, nint persist, out IntPtr database);
    [DllImport("msi.dll", CharSet = CharSet.Unicode)] static extern uint MsiDatabaseOpenViewW(IntPtr database, string query, out IntPtr view);
    [DllImport("msi.dll")] static extern uint MsiViewExecute(IntPtr view, IntPtr record);
    [DllImport("msi.dll")] static extern uint MsiDatabaseCommit(IntPtr database);
    [DllImport("msi.dll")] static extern uint MsiCloseHandle(IntPtr handle);
}
