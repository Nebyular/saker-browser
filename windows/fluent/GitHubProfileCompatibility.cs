using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SakerBrowser;

// Private schema2 metadata, never a profile import format. A profile's original
// lineage survives clones/restores, while each stamp binds its actual native
// profile ID and receipt namespace. Historical route compatibility is not an
// instruction to open intermediate data; only the final current stamp can open.
internal sealed record GitHubProfileStamp(string InstallIdentity,string ProfileKey,string ProfileId,string LineageRootId,string LineageId,string Channel,string Version,int ProfileSchema,string EngineCompatibility,string? ReplacementId)
{
    internal const string FileName="saker-profile-compatibility.json";
    internal const string ActivityFileName="saker-update-in-progress.json";
    // Written field by field: the update helper is a native program, where JsonSerializer cannot inspect types.
    internal byte[] Bytes()
    {
        using var output=new MemoryStream();
        using(var json=new Utf8JsonWriter(output)){
            json.WriteStartObject();json.WriteNumber("schemaVersion",2);json.WriteString("installIdentity",InstallIdentity);json.WriteString("profileKey",ProfileKey);json.WriteString("profileId",ProfileId);json.WriteString("lineageRootId",LineageRootId);json.WriteString("lineageId",LineageId);json.WriteString("channel",Channel);json.WriteString("version",Version);json.WriteNumber("profileSchema",ProfileSchema);json.WriteString("engineCompatibility",EngineCompatibility);json.WriteString("replacementId",ReplacementId);json.WriteEndObject();
        }
        return output.ToArray();
    }
    internal static string ProfileIdentity(string id)
    {
        GitHubUpdateProtocol.Need(id=="default"||id.Length==32&&id.All(c=>c is >= '0' and <= '9' or >= 'a' and <= 'f'),"Invalid compatibility profile identity.");return id;
    }
    internal static string LineageFor(string installIdentity,string profileKey,string rootId)
    {
        GitHubUpdateProtocol.Digest(installIdentity);GitHubUpdateProtocol.Digest(profileKey);ProfileIdentity(rootId);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("Saker.profile-lineage.v1\0"+installIdentity+"\0"+profileKey+"\0"+rootId)));
    }
    internal static GitHubProfileStamp Current(GitHubUpdateTrust trust,string version,string installIdentity,string profileKey,string profileId,string? lineageRootId=null)
    {
        ProfileIdentity(profileId);string root=lineageRootId??profileId;
        return new(GitHubUpdateProtocol.Digest(installIdentity),GitHubUpdateProtocol.Digest(profileKey),profileId,ProfileIdentity(root),LineageFor(installIdentity,profileKey,root),trust.InstalledChannel,GitHubUpdateProtocol.Version3(version).ToString(3),trust.ProfileSchema,trust.EngineCompatibility,null);
    }
    internal static GitHubProfileStamp Read(byte[] bytes)
    {
        using var document=GitHubUpdateProtocol.Document(bytes,4096);var p=document.RootElement;
        GitHubUpdateProtocol.Fields(p,"schemaVersion","installIdentity","profileKey","profileId","lineageRootId","lineageId","channel","version","profileSchema","engineCompatibility","replacementId");GitHubUpdateProtocol.Need(p.GetProperty("schemaVersion").GetInt32()==2,"Profile compatibility marker differs.");
        string installIdentity=GitHubUpdateProtocol.Digest(GitHubUpdateProtocol.Text(p,"installIdentity",64)),profileKey=GitHubUpdateProtocol.Digest(GitHubUpdateProtocol.Text(p,"profileKey",64)),profileId=ProfileIdentity(GitHubUpdateProtocol.Text(p,"profileId",32)),rootId=ProfileIdentity(GitHubUpdateProtocol.Text(p,"lineageRootId",32)),lineageId=GitHubUpdateProtocol.Digest(GitHubUpdateProtocol.Text(p,"lineageId",64));
        GitHubUpdateProtocol.Need(lineageId==LineageFor(installIdentity,profileKey,rootId),"Profile lineage differs from its receipt namespace.");
        string channel=GitHubUpdateProtocol.Channel(GitHubUpdateProtocol.Text(p,"channel",16)),version=GitHubUpdateProtocol.Version3(GitHubUpdateProtocol.Text(p,"version",32)).ToString(3),engine=GitHubUpdateProtocol.Compatibility(GitHubUpdateProtocol.Text(p,"engineCompatibility",128));int schema=p.GetProperty("profileSchema").GetInt32();GitHubUpdateProtocol.Need(schema is >0 and <=10000,"Invalid profile compatibility schema.");
        string? id=p.GetProperty("replacementId").GetString();if(id!=null){ProfileIdentity(id);GitHubUpdateProtocol.Need(id!="default","A replacement must be a native-owned named profile.");}
        return new(installIdentity,profileKey,profileId,rootId,lineageId,channel,version,schema,engine,id);
    }
    internal void ValidateContext(string installIdentity,string profileKey,string profileId)
    {
        GitHubUpdateProtocol.Need(InstallIdentity==GitHubUpdateProtocol.Digest(installIdentity)&&ProfileKey==GitHubUpdateProtocol.Digest(profileKey)&&ProfileId==ProfileIdentity(profileId)&&LineageId==LineageFor(installIdentity,profileKey,LineageRootId),"Profile compatibility context differs from the native owner.");
    }
    internal bool Matches(GitHubUpdateTrust trust)=>ProfileSchema==trust.ProfileSchema&&EngineCompatibility==trust.EngineCompatibility;
    internal bool CanOpen(GitHubUpdateTrust trust,string installedVersion)=>Matches(trust)&&Channel==trust.InstalledChannel&&GitHubUpdateProtocol.Version3(Version)<=GitHubUpdateProtocol.Version3(installedVersion);
}

internal static class GitHubProfileRoute
{
    internal const int MaximumLinks=16;
    // The reader must validate the native owner and hold fixed derived profile
    // ancestry/metadata. Every intermediate is read as metadata only, never
    // opened by WebKit/ProfileStore. A route error always refuses the launch.
    internal static (string Id,GitHubProfileStamp Stamp) Resolve(string firstId,string installIdentity,string profileKey,GitHubUpdateTrust trust,string installedVersion,Func<string,GitHubProfileStamp> read)
    {
        string id=GitHubProfileStamp.ProfileIdentity(firstId);string? lineage=null;var seen=new HashSet<string>(StringComparer.Ordinal);
        for(int links=0;links<=MaximumLinks;links++){
            GitHubUpdateProtocol.Need(seen.Add(id),"Profile replacement cycle refused.");var stamp=read(id);stamp.ValidateContext(installIdentity,profileKey,id);lineage??=stamp.LineageId;GitHubUpdateProtocol.Need(stamp.LineageId==lineage,"Profile replacement crosses a different profile lineage.");
            if(stamp.ReplacementId==null){GitHubUpdateProtocol.Need(stamp.CanOpen(trust,installedVersion),"The final profile is incompatible with this channel, engine, format or version. The original profiles were preserved.");return(id,stamp);}
            GitHubUpdateProtocol.Need(links<MaximumLinks,"Profile replacement chain exceeds its bound.");id=GitHubProfileStamp.ProfileIdentity(stamp.ReplacementId);GitHubUpdateProtocol.Need(id!="default","A replacement must be a native-owned named profile.");
        }
        throw new InvalidDataException("Profile replacement chain exceeds its bound.");
    }
}
