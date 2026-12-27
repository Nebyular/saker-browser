using System.Formats.Asn1;
using System.Net;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SakerBrowser;

// Offline checks for the two-key update trust (schema 3) and its schema 2 compatibility.
// They compile the actual shared protocol, the actual GitHub client and the helper's
// Protocol.Verify. Every signing key is a throwaway in-memory RSA key; no network,
// installer, browser or profile participates.
if(args.Length!=2)throw new ArgumentException("Usage: UpdateTrustChecks <branch SakerUpdates.json> <schema-2 SakerUpdates.json>");
int passed=0;
void Need(bool value,string name){if(!value)throw new InvalidOperationException("Check failed: "+name);passed++;}
void Reject(string name,Action action)
{
    try{action();}
    catch(Exception error) when(error is InvalidDataException or CryptographicException or FormatException or JsonException or KeyNotFoundException){passed++;return;}
    throw new InvalidOperationException("Invalid input was accepted: "+name);
}

using RSA primary=RSA.Create(3072),backup=RSA.Create(3072),stranger=RSA.Create(3072),weak=RSA.Create(2048);
const string Engine="webkit-325461-profile8-v1";
string Id(RSA key)=>Convert.ToHexStringLower(SHA256.HashData(key.ExportSubjectPublicKeyInfo()));
string Spki(RSA key)=>Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());
byte[] Bytes(JsonNode value)=>Encoding.UTF8.GetBytes(value.ToJsonString());
JsonObject Entry(RSA key,string role)=>new(){["keyId"]=Id(key),["signingSpkiBase64"]=Spki(key),["role"]=role};
JsonObject Config3(params JsonNode[] keys)=>new(){["schemaVersion"]=3,["repository"]=GitHubUpdateProtocol.Repository,["keys"]=new JsonArray(keys),["installedChannel"]="release",["profileSchema"]=8,["engineCompatibility"]=Engine};
JsonObject Config2(RSA key)=>new(){["schemaVersion"]=2,["repository"]=GitHubUpdateProtocol.Repository,["keyId"]=Id(key),["signingSpkiBase64"]=Spki(key),["installedChannel"]="release",["profileSchema"]=8,["engineCompatibility"]=Engine};
GitHubUpdateTrust Trust(JsonNode value)=>GitHubUpdateProtocol.ReadTrust(Bytes(value));
JsonObject With(JsonObject value,string name,JsonNode? replacement){var copy=(JsonObject)value.DeepClone();copy[name]=replacement;return copy;}

// Trust configuration: the real files first.
var branch=GitHubUpdateProtocol.ReadTrust(File.ReadAllBytes(args[0]));
var installed=GitHubUpdateProtocol.ReadTrust(File.ReadAllBytes(args[1]));
const string ReleaseKey="4f52f0d2218dca83e714ad066865f87bb02172313bab68d44473dadced8212a3";
// Since 28 Nov 2026 the shipped file also trusts the offline backup key, and its channel is set per build.
const string BackupKey="fadb7253b867b0cbd388dd570d1b3fb274e4836de759bc05a9835c9d47d6ca10";
Need(branch.Keys.Count is 1 or 2&&branch.Keys[0].KeyId==ReleaseKey&&branch.Keys[0].Role=="primary"&&(branch.Keys.Count==1||branch.Keys[1].KeyId==BackupKey&&branch.Keys[1].Role=="backup"),"branch schema 3 file trusts the release key as primary and only the known backup key besides");
Need(installed.Keys.Count==1&&installed.Keys[0].KeyId==ReleaseKey&&installed.Keys[0].Role=="primary","schema 2 file is still accepted unchanged");
Need(branch.Keys[0].SigningSpki.AsSpan().SequenceEqual(installed.Keys[0].SigningSpki)&&branch.InstalledChannel is "release" or "development"&&branch.ProfileSchema==installed.ProfileSchema&&branch.EngineCompatibility==installed.EngineCompatibility,"schema 3 conversion keeps every trusted value");
if(branch.Keys.Count==1){
// The planned data change: one backup entry line added after the primary entry.
string text=File.ReadAllText(args[0]),primaryEnd="\"role\": \"primary\" }";
Need(text.Split(primaryEnd).Length==2,"branch file has exactly one primary entry line");
string withBackup=text.Replace(primaryEnd,primaryEnd+",\r\n    { \"keyId\": \""+Id(backup)+"\", \"signingSpkiBase64\": \""+Spki(backup)+"\", \"role\": \"backup\" }",StringComparison.Ordinal);
var planned=GitHubUpdateProtocol.ReadTrust(Encoding.UTF8.GetBytes(withBackup));
Need(planned.Keys.Count==2&&planned.Keys[0].KeyId==ReleaseKey&&planned.Keys[1].KeyId==Id(backup)&&planned.Keys[1].Role=="backup","adding one backup entry line yields a two-key trust");
}

var one=Trust(Config3(Entry(primary,"primary")));
Need(one.Keys.Count==1&&one.Keys[0].KeyId==Id(primary),"schema 3 with one key");
var two=Trust(Config3(Entry(primary,"primary"),Entry(backup,"backup")));
Need(two.Keys.Count==2&&two.Keys[0].Role=="primary"&&two.Keys[1].Role=="backup"&&two.Keys[1].KeyId==Id(backup),"schema 3 with primary and backup");
var reversed=Trust(Config3(Entry(backup,"backup"),Entry(primary,"primary")));
Need(reversed.Keys.Count==2,"schema 3 key order is not significant");
var legacy=Trust(Config2(primary));
Need(legacy.Keys.Count==1&&legacy.Keys[0].KeyId==Id(primary)&&legacy.Keys[0].Role=="primary","schema 2 with a throwaway key");

Reject("schema 1",()=>Trust(With(Config2(primary),"schemaVersion",1)));
Reject("schema 4",()=>Trust(With(Config3(Entry(primary,"primary")),"schemaVersion",4)));
Reject("schema 2 carrying a key list",()=>Trust(With(Config2(primary),"keys",new JsonArray(Entry(backup,"backup")))));
Reject("schema 3 carrying a top-level key",()=>Trust(With(Config3(Entry(primary,"primary")),"keyId",Id(primary))));
Reject("schema 3 keys not an array",()=>Trust(With(Config3(Entry(primary,"primary")),"keys",Entry(primary,"primary"))));
Reject("schema 3 without keys",()=>Trust(Config3()));
Reject("three keys",()=>Trust(Config3(Entry(primary,"primary"),Entry(backup,"backup"),Entry(stranger,"backup"))));
Reject("duplicate keyId under two roles",()=>Trust(Config3(Entry(primary,"primary"),Entry(primary,"backup"))));
Reject("duplicate identical entry",()=>Trust(Config3(Entry(primary,"primary"),Entry(primary,"primary"))));
Reject("two primaries",()=>Trust(Config3(Entry(primary,"primary"),Entry(backup,"primary"))));
Reject("two backups",()=>Trust(Config3(Entry(primary,"backup"),Entry(backup,"backup"))));
Reject("backup without primary",()=>Trust(Config3(Entry(backup,"backup"))));
Reject("unknown role",()=>Trust(Config3(Entry(primary,"primary"),Entry(backup,"offline"))));
Reject("role differs in case",()=>Trust(Config3(Entry(primary,"Primary"))));
Reject("key entry with an extra field",()=>Trust(Config3(Entry(primary,"primary"),With(Entry(backup,"backup"),"comment","x"))));
Reject("key entry without role",()=>{var entry=Entry(backup,"backup");entry.Remove("role");Trust(Config3(Entry(primary,"primary"),entry));});
Reject("keyId differs from the SPKI hash",()=>Trust(Config3(Entry(primary,"primary"),With(Entry(backup,"backup"),"keyId",Id(stranger)))));
Reject("uppercase keyId",()=>Trust(Config3(With(Entry(primary,"primary"),"keyId",Id(primary).ToUpperInvariant()))));
Reject("weak RSA-2048 backup key",()=>Trust(Config3(Entry(primary,"primary"),Entry(weak,"backup"))));
Reject("weak RSA-2048 primary key",()=>Trust(Config3(Entry(weak,"primary"))));
Reject("weak RSA-2048 schema 2 key",()=>Trust(Config2(weak)));
Reject("SPKI with trailing bytes",()=>{byte[] spki=[..backup.ExportSubjectPublicKeyInfo(),0];Trust(Config3(Entry(primary,"primary"),new JsonObject{["keyId"]=Convert.ToHexStringLower(SHA256.HashData(spki)),["signingSpkiBase64"]=Convert.ToBase64String(spki),["role"]="backup"}));});
// TK2/TK3 (review k1): hand-built SPKIs for the same modulus, valid keyId for each.
byte[] RawSpki(RSA key,BigInteger exponent,bool nullParameters)
{
    var p=key.ExportParameters(false);var inner=new AsnWriter(AsnEncodingRules.DER);
    using(inner.PushSequence()){inner.WriteIntegerUnsigned(p.Modulus??throw new InvalidOperationException("modulus"));inner.WriteIntegerUnsigned(exponent.ToByteArray(true,true));}
    var writer=new AsnWriter(AsnEncodingRules.DER);
    using(writer.PushSequence()){using(writer.PushSequence()){writer.WriteObjectIdentifier("1.2.840.113549.1.1.1");if(nullParameters)writer.WriteNull();}writer.WriteBitString(inner.Encode());}
    return writer.Encode();
}
JsonObject RawEntry(byte[] spki,string role)=>new(){["keyId"]=Convert.ToHexStringLower(SHA256.HashData(spki)),["signingSpkiBase64"]=Convert.ToBase64String(spki),["role"]=role};
JsonObject RawConfig2(byte[] spki){var entry=RawEntry(spki,"primary");var config=Config2(primary);config["keyId"]=entry["keyId"]!.GetValue<string>();config["signingSpkiBase64"]=entry["signingSpkiBase64"]!.GetValue<string>();return config;}
Need(RawSpki(primary,65537,true).AsSpan().SequenceEqual(primary.ExportSubjectPublicKeyInfo()),"hand-built SPKI with NULL parameters is the canonical .NET encoding");
Need(Trust(Config3(RawEntry(RawSpki(primary,65537,true),"primary"))).Keys.Count==1,"hand-built canonical e=65537 SPKI is accepted");
Reject("TK2 one key as primary and, re-encoded without NULL parameters, as backup",()=>Trust(Config3(Entry(primary,"primary"),RawEntry(RawSpki(primary,65537,false),"backup"))));
Reject("TK2 non-canonical SPKI as the only key",()=>Trust(Config3(RawEntry(RawSpki(primary,65537,false),"primary"))));
Reject("TK2 non-canonical SPKI in schema 2",()=>Trust(RawConfig2(RawSpki(primary,65537,false))));
Reject("TK2 same modulus as backup with another exponent",()=>Trust(Config3(Entry(primary,"primary"),RawEntry(RawSpki(primary,3,true),"backup"))));
foreach(int exponent in new[]{1,3,17,65539}){
    Reject("TK3 schema 3 exponent "+exponent,()=>Trust(Config3(RawEntry(RawSpki(primary,exponent,true),"primary"))));
    Reject("TK3 schema 2 exponent "+exponent,()=>Trust(RawConfig2(RawSpki(primary,exponent,true))));
}
Reject("wrong repository",()=>Trust(With(Config3(Entry(primary,"primary")),"repository","other/saker-browser")));
Reject("duplicate keys field",()=>GitHubUpdateProtocol.ReadTrust(Encoding.UTF8.GetBytes(Config3(Entry(primary,"primary")).ToJsonString().Replace("\"keys\":","\"keys\":[],\"keys\":",StringComparison.Ordinal))));

// Signed release verification.
var now=DateTimeOffset.UtcNow;string sha=new('a',64);
JsonObject Payload(string version="0.2.0",string notes="Invented offline fixture")=>new(){
    ["schemaVersion"]=2,["product"]="Saker",["repository"]=GitHubUpdateProtocol.Repository,["channel"]="release",["tag"]="v"+version,["version"]=version,["architecture"]="x64",
    ["publishedUtc"]=now.AddMinutes(-1).ToString("o"),["expiresUtc"]=now.AddDays(30).ToString("o"),["releaseNotes"]=notes,["profileSchema"]=8,["engineCompatibility"]=Engine,
    ["msi"]=new JsonObject{["path"]="/api/releases/"+sha+"/Saker-x64.msi",["assetName"]="Saker-x64.msi",["sha256"]=sha,["bytes"]=12345},
    ["legacy"]=new JsonObject{["path"]="/api/releases/"+sha+"/Saker-legacy-x64.zip",["assetName"]="Saker-legacy-x64.zip",["sha256"]=sha,["bytes"]=23456,["stageManifestSha256"]=new string('b',64),["toolSha256"]=new string('c',64)}};
byte[] Envelope(JsonNode payload,RSA signer,string? keyId=null)
{
    byte[] data=Bytes(payload);
    return Bytes(new JsonObject{["schemaVersion"]=1,["keyId"]=keyId??Id(signer),["payload"]=Convert.ToBase64String(data),["signature"]=Convert.ToBase64String(signer.SignData(data,HashAlgorithmName.SHA256,RSASignaturePadding.Pss))});
}
SakerRelease Verify(GitHubUpdateTrust trust,byte[] envelope)=>GitHubUpdateProtocol.Verify(trust,envelope,"release");

var byPrimary=Verify(two,Envelope(Payload(),primary));
Need(byPrimary.Version==new Version(0,2,0)&&byPrimary.KeyId==Id(primary),"primary-signed release accepted under two keys");
var byBackup=Verify(two,Envelope(Payload(),backup));
Need(byBackup.Version==new Version(0,2,0)&&byBackup.KeyId==Id(backup)&&byBackup.Legacy.Bytes==23456,"backup-signed release accepted under two keys");
Need(Verify(reversed,Envelope(Payload(),backup)).KeyId==Id(backup),"backup-signed release accepted with backup listed first");
Need(Verify(legacy,Envelope(Payload(),primary)).KeyId==Id(primary),"schema 2 trust still verifies its single key");
Need((byPrimary with{Envelope=byBackup.Envelope,KeyId=byBackup.KeyId})==byBackup,"identical metadata signed by either key decodes identically");
Reject("backup-signed under schema 2 primary-only trust",()=>Verify(legacy,Envelope(Payload(),backup)));
Reject("backup-signed under schema 3 primary-only trust",()=>Verify(one,Envelope(Payload(),backup)));
Reject("unknown key",()=>Verify(two,Envelope(Payload(),stranger)));
Reject("primary keyId with backup signature",()=>Verify(two,Envelope(Payload(),backup,Id(primary))));
Reject("backup keyId with primary signature",()=>Verify(two,Envelope(Payload(),primary,Id(backup))));
Reject("uppercase envelope keyId",()=>Verify(two,Envelope(Payload(),backup,Id(backup).ToUpperInvariant())));
Reject("tampered backup-signed payload",()=>{
    var envelope=JsonNode.Parse(Envelope(Payload(),backup))!.AsObject();byte[] raw=Convert.FromBase64String(envelope["payload"]!.GetValue<string>());raw[20]^=1;
    envelope["payload"]=Convert.ToBase64String(raw);Verify(two,Bytes(envelope));});
Reject("envelope schema 2",()=>Verify(two,Bytes(With(JsonNode.Parse(Envelope(Payload(),backup))!.AsObject(),"schemaVersion",2))));
Reject("envelope extra field",()=>Verify(two,Bytes(With(JsonNode.Parse(Envelope(Payload(),backup))!.AsObject(),"role","backup"))));
// The unchanged payload rules still apply to a backup-signed release.
void Payloads(string name,string field,JsonNode? value)=>Reject("backup-signed "+name,()=>Verify(two,Envelope(With(Payload(),field,value),backup)));
Payloads("development channel","channel","development");
Payloads("foreign tag","tag","v0.2.1");
Payloads("pre-baseline version","version","0.0.9");
// The 0.1.0 floor (first public build dev-v0.1.0): 0.1.0 accepted, 0.0.9 refused, also with a matching tag.
Need(Verify(two,Envelope(Payload("0.1.0"),backup)).Version==new Version(0,1,0),"version 0.1.0 (tag v0.1.0) accepted at the floor");
Reject("version 0.0.9 (tag v0.0.9) refused below the floor",()=>Verify(two,Envelope(Payload("0.0.9"),backup)));
Payloads("non-canonical version","version","01.2.0");
Payloads("expired metadata","expiresUtc",now.AddMinutes(-1).ToString("o"));
Payloads("future publication","publishedUtc",now.AddMinutes(10).ToString("o"));
Payloads("lifetime over 120 days","expiresUtc",now.AddDays(121).ToString("o"));
Payloads("arm64 architecture","architecture","arm64");
Payloads("foreign product","product","Other");
Payloads("unknown field","unexpected",true);
Payloads("foreign MSI path","msi",new JsonObject{["path"]="https://other.example/update.msi",["assetName"]="Saker-x64.msi",["sha256"]=sha,["bytes"]=12345});
Payloads("oversize legacy artifact","legacy",new JsonObject{["path"]="/api/releases/"+sha+"/Saker-legacy-x64.zip",["assetName"]="Saker-legacy-x64.zip",["sha256"]=sha,["bytes"]=1073741825,["stageManifestSha256"]=new string('b',64),["toolSha256"]=new string('c',64)});

// The helper's own entry point (Protocol.Verify) over the same bytes.
byte[] twoKeyConfig=Bytes(Config3(Entry(primary,"primary"),Entry(backup,"backup")));
var helper=Protocol.Verify(twoKeyConfig,Envelope(Payload(),backup),new Version(0,1,1),"release","v0.2.0");
Need(helper.Version==new Version(0,2,0)&&helper.KeyId==Id(backup)&&helper.StageSHA256==new string('b',64),"helper accepts a backup-signed newer release and reports its key");
Reject("helper refuses an equal version",()=>Protocol.Verify(twoKeyConfig,Envelope(Payload(),backup),new Version(0,2,0),"release","v0.2.0"));
Reject("helper refuses the wrong tag",()=>Protocol.Verify(twoKeyConfig,Envelope(Payload(),backup),new Version(0,1,1),"release","v0.3.0"));
Reject("helper refuses a throwaway key under the real configuration",()=>Protocol.Verify(File.ReadAllBytes(args[0]),Envelope(Payload(),primary),new Version(0,1,1),"release","v0.2.0"));

// Discovery conflict rule through the actual GitHub client and a fake transport.
JsonObject Asset(string name,long size)=>new(){["name"]=name,["state"]="uploaded",["size"]=size};
JsonObject Release(string version)=>new(){["tag_name"]="v"+version,["draft"]=false,["prerelease"]=true,["assets"]=new JsonArray(Asset(GitHubUpdateProtocol.ManifestAsset,1000),Asset("Saker-x64.msi",12345),Asset("Saker-legacy-x64.zip",23456))};
async Task<SakerRelease?> Discover(GitHubUpdateTrust trust,string[] versions,byte[][] manifests)
{
    using var client=new GitHubUpdateClient(trust,new FakeGitHub(Bytes(new JsonArray(versions.Select(v=>(JsonNode)Release(v)).ToArray())),new Queue<byte[]>(manifests)));
    return await client.CheckAsync("release",CancellationToken.None);
}
async Task Conflict(string name,GitHubUpdateTrust trust,string[] versions,params byte[][] manifests)
{
    try{await Discover(trust,versions,manifests);}
    catch(InvalidDataException error) when(error.Message=="Conflicting authenticated release metadata."){passed++;return;}
    throw new InvalidOperationException("Conflict was not detected: "+name);
}
await Conflict("primary then backup with different notes",two,["0.2.0","0.2.0"],Envelope(Payload(notes:"A"),primary),Envelope(Payload(notes:"B"),backup));
await Conflict("backup then primary with different notes",two,["0.2.0","0.2.0"],Envelope(Payload(notes:"A"),backup),Envelope(Payload(notes:"B"),primary));
await Conflict("same key with different notes",two,["0.2.0","0.2.0"],Envelope(Payload(notes:"A"),backup),Envelope(Payload(notes:"B"),backup));
await Conflict("cross-key conflict below the newest release",two,["0.3.0","0.2.0","0.2.0"],Envelope(Payload("0.3.0"),primary),Envelope(Payload(notes:"A"),primary),Envelope(Payload(notes:"B"),backup));
var duplicate=await Discover(two,["0.2.0","0.2.0"],[Envelope(Payload(),primary),Envelope(Payload(),backup)]);
Need(duplicate!=null&&duplicate.Version==new Version(0,2,0)&&duplicate.KeyId==Id(primary),"identical metadata signed by both keys is a duplicate, not a conflict");
var newest=await Discover(two,["0.3.0","0.2.0"],[Envelope(Payload("0.3.0"),backup),Envelope(Payload(),primary)]);
Need(newest!=null&&newest.Version==new Version(0,3,0)&&newest.KeyId==Id(backup),"newest release selected across keys");
var ignored=await Discover(two,["0.2.0","0.2.0"],[Envelope(Payload(notes:"A"),primary),Envelope(Payload(notes:"B"),stranger)]);
Need(ignored!=null&&ignored.Notes=="A","an unknown-key manifest is ignored, not a conflict");
var untrustedBackup=await Discover(legacy,["0.2.0","0.2.0"],[Envelope(Payload(notes:"A"),primary),Envelope(Payload(notes:"B"),backup)]);
Need(untrustedBackup!=null&&untrustedBackup.Notes=="A","under schema 2 a backup-signed manifest is unauthenticated and ignored");

// An unsigned manifest that is not UTF-8, or a release with an overlong tag, cannot stop the check.
Reject("manifest that is not UTF-8",()=>Verify(two,[0xff,0xfe,0x00]));
var badBytes=await Discover(two,["0.3.0","0.2.0"],[[0xff],Envelope(Payload(),primary)]);
Need(badBytes!=null&&badBytes.Version==new Version(0,2,0),"a manifest that is not UTF-8 is ignored beside an authentic release");
var longTag=await Discover(two,["0.3.0"+new string('0',80),"0.2.0"],[Envelope(Payload(),primary)]);
Need(longTag!=null&&longTag.Version==new Version(0,2,0),"a release with an overlong tag is ignored");

// TK5: a lost primary can be replaced only if a backup is already trusted. Warn, do not fail,
// until the maintainer supplies the backup public key.
if(!branch.Keys.Any(k=>k.Role=="backup"))Console.WriteLine("WARNING: "+args[0]+" trusts no backup key; a lost primary would strand installations.");
Console.WriteLine($"Two-key update trust checks passed: {passed}");
return 0;

sealed class FakeGitHub(byte[] listing,Queue<byte[]> manifests):HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken cancellationToken)
    {
        byte[] body=request.RequestUri!.Host=="api.github.com"?listing:manifests.Dequeue();
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=new ByteArrayContent(body)});
    }
}
