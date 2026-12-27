using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using SakerBrowser;

internal sealed record UpdateArtifact(string Path,string SHA256,long Bytes);
internal sealed record UpdateRelease(Version Version,UpdateArtifact MSI,UpdateArtifact Legacy,string StageSHA256,string ToolSHA256,string Channel,string Tag,int ProfileSchema,string EngineCompatibility,string KeyId);

internal static class Protocol
{
    internal const string MsiIdentity="35a5d89ebf62470973fbbda8612a3c2cdb3c4b73c8267cbdb6e91128ca14db23";
    internal const string UpgradeCode="{9C77B11C-D5A4-46B6-8ED2-DF9AD14EF189}";
    internal static void Need(bool value,string message){if(!value)throw new InvalidDataException(message);}
    internal static string Text(JsonObject value,string name)=>value[name]?.GetValue<string>()??throw new InvalidDataException("Required text missing: "+name);
    internal static long Number(JsonObject value,string name)=>value[name]?.GetValue<long>()??throw new InvalidDataException("Required integer missing: "+name);
    internal static void Keys(JsonObject value,params string[] names)=>Need(value.Count==names.Length&&names.All(value.ContainsKey),"Closed JSON fields differ");
    internal static string Digest(string value){Need(Regex.IsMatch(value,"^[a-f0-9]{64}$",RegexOptions.CultureInvariant),"Canonical SHA-256 required");return value;}
    internal static string Transaction(string value){Need(Regex.IsMatch(value,"^[a-f0-9]{32}$",RegexOptions.CultureInvariant),"Canonical transaction/profile identity required");return value;}
    internal static JsonObject Object(byte[] bytes,int maximum=4194304)
    {
        Need(bytes.Length>0&&bytes.Length<=maximum,"Bounded JSON required");
        using var parsed=System.Text.Json.JsonDocument.Parse(bytes,new(){MaxDepth=24});
        void Check(System.Text.Json.JsonElement node){
            if(node.ValueKind==System.Text.Json.JsonValueKind.Object){var seen=new HashSet<string>(StringComparer.OrdinalIgnoreCase);foreach(var property in node.EnumerateObject()){Need(seen.Add(property.Name),"Duplicate JSON field");Check(property.Value);}}
            else if(node.ValueKind==System.Text.Json.JsonValueKind.Array)foreach(var item in node.EnumerateArray())Check(item);
        }
        Check(parsed.RootElement);return JsonNode.Parse(bytes,documentOptions:new(){MaxDepth=24})!.AsObject();
    }
    internal static Version Version3(string value)
    {
        Need(Regex.IsMatch(value,"^(0|[1-9][0-9]{0,4})\\.(0|[1-9][0-9]{0,4})\\.(0|[1-9][0-9]{0,4})$",RegexOptions.CultureInvariant),"Three-part numeric version required");
        var version=Version.Parse(value);Need(version.Major<=255&&version.Minor<=255&&version.Build<=65535,"MSI-compatible version required");return version;
    }
    internal static UpdateRelease Verify(byte[] configBytes,byte[] envelopeBytes,Version current,string channel="release",string? tag=null,bool explicitReleaseReturn=false)
    {
        var trust=GitHubUpdateProtocol.ReadTrust(configBytes);
        var release=GitHubUpdateProtocol.Verify(trust,envelopeBytes,channel,tag);
        _=GitHubUpdateProtocol.IsExplicitRevert(trust,release,current,explicitReleaseReturn);
        return new(release.Version,new(release.Msi.Path,release.Msi.Sha256,release.Msi.Bytes),new(release.Legacy.Path,release.Legacy.Sha256,release.Legacy.Bytes),release.StageManifestSha256,release.ToolSha256,release.Channel,release.Tag,release.ProfileSchema,release.EngineCompatibility,release.KeyId);
    }
}