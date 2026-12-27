using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SakerBrowser;

internal sealed record SakerReleaseFile(string Path,string Sha256,long Bytes,string AssetName);
internal sealed record SakerRelease(Version Version,string Notes,DateTimeOffset PublishedUtc,DateTimeOffset ExpiresUtc,SakerReleaseFile Msi,SakerReleaseFile Legacy,string StageManifestSha256,string ToolSha256,byte[] Envelope,string Channel,string Tag,int ProfileSchema,string EngineCompatibility,string KeyId);
internal sealed record GitHubUpdateKey(string KeyId,byte[] SigningSpki,string Role);
internal sealed record GitHubUpdateTrust(IReadOnlyList<GitHubUpdateKey> Keys,string InstalledChannel,int ProfileSchema,string EngineCompatibility);

// Compiled into both the browser and its detached helper. GitHub is a locator,
// never the authority for a version, channel, compatibility or artifact digest.
internal static class GitHubUpdateProtocol
{
    internal const string Repository="Nebyular/saker-browser";
    internal const string ManifestAsset="Saker-update-x64.json";
    internal static void Need(bool condition,string message){if(!condition)throw new InvalidDataException(message);}
    internal static void Fields(JsonElement value,params string[] expected)
    {
        Need(value.ValueKind==JsonValueKind.Object,"Update object required.");
        var names=value.EnumerateObject().Select(x=>x.Name).ToArray();
        Need(names.Length==expected.Length&&names.Distinct(StringComparer.OrdinalIgnoreCase).Count()==names.Length&&new HashSet<string>(names,StringComparer.Ordinal).SetEquals(expected),"Update fields differ.");
    }
    internal static JsonDocument Document(byte[] bytes,int limit)
    {
        Need(bytes.Length is >0&&bytes.Length<=limit,"Update metadata exceeds its limit.");
        try{_=new UTF8Encoding(false,true).GetString(bytes);}catch(DecoderFallbackException){throw new InvalidDataException("Update metadata is not valid UTF-8.");}
        var document=JsonDocument.Parse(bytes,new(){MaxDepth=16});
        try{
            void Check(JsonElement node){
                if(node.ValueKind==JsonValueKind.Object){var names=new HashSet<string>(StringComparer.OrdinalIgnoreCase);foreach(var field in node.EnumerateObject()){Need(names.Add(field.Name),"Duplicate update field.");Check(field.Value);}}
                else if(node.ValueKind==JsonValueKind.Array)foreach(var child in node.EnumerateArray())Check(child);
            }
            Check(document.RootElement);return document;
        }catch{document.Dispose();throw;}
    }
    internal static string Text(JsonElement value,string name,int maximum)
    {string text=value.GetProperty(name).GetString()??throw new InvalidDataException("Required update text missing.");Need(text.Length<=maximum,"Update text exceeds its limit.");return text;}
    internal static string Digest(string value){Need(Regex.IsMatch(value,"^[a-f0-9]{64}$",RegexOptions.CultureInvariant),"Canonical update digest required.");return value;}
    internal static string Channel(string value){Need(value is "release" or "development","Unknown update channel.");return value;}
    internal static Version Version3(string text)
    {
        Need(Regex.IsMatch(text,@"^(0|[1-9][0-9]{0,4})\.(0|[1-9][0-9]{0,4})\.(0|[1-9][0-9]{0,4})$",RegexOptions.CultureInvariant),"Three-part update version required.");
        var version=Version.Parse(text);Need(version.Major<=255&&version.Minor<=255&&version.Build<=65535,"Update version exceeds Windows Installer limits.");return version;
    }
    internal static string Compatibility(string text){Need(Regex.IsMatch(text,"^[a-zA-Z0-9][a-zA-Z0-9._-]{0,127}$",RegexOptions.CultureInvariant),"Invalid engine compatibility identity.");return text;}
    internal static GitHubUpdateTrust ReadTrust(byte[] bytes)
    {
        using var document=Document(bytes,16384);var value=document.RootElement;int version=value.GetProperty("schemaVersion").GetInt32();
        // Schema 2 (one key) stays readable for existing installations. Schema 3
        // trusts a primary and an optional offline backup key.
        if(version==2)Fields(value,"schemaVersion","repository","keyId","signingSpkiBase64","installedChannel","profileSchema","engineCompatibility");
        else{Need(version==3,"Update configuration identity differs.");Fields(value,"schemaVersion","repository","keys","installedChannel","profileSchema","engineCompatibility");}
        Need(Text(value,"repository",80)==Repository,"Update configuration identity differs.");
        static GitHubUpdateKey Key(JsonElement entry,string role){
            string keyId=Digest(Text(entry,"keyId",64));byte[] spki=Convert.FromBase64String(Text(entry,"signingSpkiBase64",4096));
            Need(spki.Length is >=256 and <=2048&&Convert.ToHexStringLower(SHA256.HashData(spki))==keyId,"Update trust key differs.");
            // Canonical DER (as .NET exports it) and the fixed exponent make the keyId a function
            // of the modulus alone, so distinct keyIds are distinct keys. e=65537 also refuses e=1
            // (trivial forgery) and other weak exponents.
            using(var rsa=RSA.Create()){rsa.ImportSubjectPublicKeyInfo(spki,out int used);Need(used==spki.Length&&rsa.KeySize>=3072&&rsa.ExportSubjectPublicKeyInfo().AsSpan().SequenceEqual(spki)&&rsa.ExportParameters(false).Exponent.AsSpan().SequenceEqual(new byte[]{1,0,1}),"Unsupported update key.");}
            return new(keyId,spki,role);
        }
        GitHubUpdateKey[] keys;
        if(version==2)keys=[Key(value,"primary")];
        else{
            var list=value.GetProperty("keys");Need(list.ValueKind==JsonValueKind.Array&&list.GetArrayLength() is 1 or 2,"Update trust keys differ.");
            keys=list.EnumerateArray().Select(entry=>{Fields(entry,"keyId","signingSpkiBase64","role");return Key(entry,Text(entry,"role",16));}).ToArray();
            Need(keys.All(k=>k.Role is "primary" or "backup")&&keys.Count(k=>k.Role=="primary")==1&&keys.Select(k=>k.Role).Distinct().Count()==keys.Length&&keys.Select(k=>k.KeyId).Distinct().Count()==keys.Length,"Update trust keys differ.");
        }
        int schema=value.GetProperty("profileSchema").GetInt32();Need(schema is >0 and <=10000,"Invalid installed profile schema.");
        return new(keys,Channel(Text(value,"installedChannel",16)),schema,Compatibility(Text(value,"engineCompatibility",128)));
    }
    internal static SakerRelease Verify(GitHubUpdateTrust trust,byte[] bytes,string expectedChannel,string? expectedTag=null,DateTimeOffset? utcNow=null)
    {
        Channel(expectedChannel);using var envelope=Document(bytes,131072);var e=envelope.RootElement;
        Fields(e,"schemaVersion","keyId","payload","signature");string keyId=Text(e,"keyId",64);
        // Any trusted key may sign; only that key's SPKI verifies this envelope.
        var key=trust.Keys.SingleOrDefault(k=>k.KeyId==keyId)??throw new InvalidDataException("Update signature identity differs.");
        Need(e.GetProperty("schemaVersion").GetInt32()==1,"Update signature identity differs.");
        byte[] payload=Convert.FromBase64String(Text(e,"payload",100000)),signature=Convert.FromBase64String(Text(e,"signature",2048));
        Need(payload.Length is >0 and <=65536&&signature.Length is >=256 and <=1024,"Update signature size differs.");
        using(var rsa=RSA.Create()){rsa.ImportSubjectPublicKeyInfo(key.SigningSpki,out _);Need(rsa.VerifyData(payload,signature,HashAlgorithmName.SHA256,RSASignaturePadding.Pss),"Update signature verification failed.");}
        using var document=Document(payload,65536);var p=document.RootElement;
        Fields(p,"schemaVersion","product","repository","channel","tag","version","architecture","publishedUtc","expiresUtc","releaseNotes","profileSchema","engineCompatibility","msi","legacy");
        Need(p.GetProperty("schemaVersion").GetInt32()==2&&Text(p,"product",32)=="Saker"&&Text(p,"repository",80)==Repository&&Text(p,"channel",16)==expectedChannel&&Text(p,"architecture",16)=="x64","Update product, repository, channel or architecture differs.");
        // The first public build is 0.1.0 (dev-v0.1.0). The floor used to be 0.1.1
        // to keep out the old private 0.1.0 without the profile guard; that build
        // was never published or signed on GitHub, and only new builds are signed.
        var version=Version3(Text(p,"version",32));Need(version>=new Version(0,1,0),"GitHub releases require version 0.1.0 or later.");string tag=Text(p,"tag",64);
        Need(tag==(expectedChannel=="release"?"v":"dev-v")+version.ToString(3)&&(expectedTag==null||tag==expectedTag),"Signed release tag differs.");
        var published=DateTimeOffset.Parse(Text(p,"publishedUtc",40),CultureInfo.InvariantCulture,DateTimeStyles.RoundtripKind);var expires=DateTimeOffset.Parse(Text(p,"expiresUtc",40),CultureInfo.InvariantCulture,DateTimeStyles.RoundtripKind);var now=utcNow??DateTimeOffset.UtcNow;
        Need(published.Offset==TimeSpan.Zero&&expires.Offset==TimeSpan.Zero&&published<=now.AddMinutes(5)&&expires>now&&expires>published&&expires<=published.AddDays(120),"Update information expired or has invalid dates.");
        int schema=p.GetProperty("profileSchema").GetInt32();Need(schema is >0 and <=10000,"Invalid target profile schema.");
        SakerReleaseFile Artifact(JsonElement value,bool legacy){
            if(legacy)Fields(value,"path","assetName","sha256","bytes","stageManifestSha256","toolSha256");else Fields(value,"path","assetName","sha256","bytes");
            string sha=Digest(Text(value,"sha256",64)),name=Text(value,"assetName",80),path=Text(value,"path",160);long size=value.GetProperty("bytes").GetInt64();
            string fixedName=legacy?"Saker-legacy-x64.zip":"Saker-x64.msi";
            Need(name==fixedName&&path=="/api/releases/"+sha+"/"+fixedName&&size is >0 and <=1073741824,"Signed artifact mapping or size differs.");
            return new(path,sha,size,name);
        }
        var legacy=p.GetProperty("legacy");
        return new(version,Text(p,"releaseNotes",8000),published,expires,Artifact(p.GetProperty("msi"),false),Artifact(legacy,true),Digest(Text(legacy,"stageManifestSha256",64)),Digest(Text(legacy,"toolSha256",64)),bytes,expectedChannel,tag,schema,Compatibility(Text(p,"engineCompatibility",128)),key.KeyId);
    }
    internal static bool IsExplicitRevert(GitHubUpdateTrust trust,SakerRelease target,Version current,bool requested)
    {
        if(!requested){Need(target.Version>current,"Automatic and ordinary updates must be newer.");return false;}
        Need(trust.InstalledChannel=="development"&&target.Channel=="release"&&target.Version<=current,"Only an explicit Development to Release return may select an equal or older version.");return true;
    }
    internal static Uri AssetUri(string tag,string assetName)
    {
        Need(Regex.IsMatch(tag,@"^(dev-)?v[0-9]{1,3}\.[0-9]{1,3}\.[0-9]{1,5}$",RegexOptions.CultureInvariant)&&assetName is ManifestAsset or "Saker-x64.msi" or "Saker-legacy-x64.zip","Known release asset required.");
        return new("https://github.com/"+Repository+"/releases/download/"+tag+"/"+assetName);
    }
}
