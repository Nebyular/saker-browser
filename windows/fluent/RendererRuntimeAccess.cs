using System.Security.AccessControl;
using System.Text.Json;

namespace SakerBrowser;

// This is an installation payload policy, never a profile or website grant.
// The receipt selecting it must first be read through the protected legacy ACL.
internal static class RendererRuntimeAccess
{
    internal const string Policy="fixed-sid-runtime-rx-v1";
    internal const string Field="RendererRuntimeAccessPolicy";
    internal const string Sid="S-1-15-2-799986940-1173925359-3690663651-2958497881-2402205560-4247120935-1940991645";
    private static readonly HashSet<string> reserved=new(["CON","PRN","AUX","NUL","COM1","COM2","COM3","COM4","COM5","COM6","COM7","COM8","COM9","LPT1","LPT2","LPT3","LPT4","LPT5","LPT6","LPT7","LPT8","LPT9"],StringComparer.OrdinalIgnoreCase);
    internal static bool IsReservedComponent(string component)=>reserved.Contains(component.Split('.')[0]);
    internal static bool ReadPolicy(JsonElement receipt)
    {
        Need(receipt.ValueKind==JsonValueKind.Object,"Protected receipt object required.");
        var fields=receipt.EnumerateObject().Where(value=>value.Name.Equals(Field,StringComparison.OrdinalIgnoreCase)).ToArray();
        if(fields.Length==0)return false;
        Need(fields.Length==1 && fields[0].Name==Field && fields[0].Value.ValueKind==JsonValueKind.String
            && fields[0].Value.GetString()==Policy,"Unknown or ambiguous renderer runtime access policy.");
        return true;
    }
    internal static bool IsRuntimePath(string relative,bool directory)
    {
        // Callers also enforce held, canonical, non-reparse paths. Refuse
        // aliases here so this finite scope cannot expand through another caller.
        if(relative.Length is <1 or >2048 || relative.Any(c=>c<32 || "\\:*?\"<>|".Contains(c))
            || relative.Split('/').Any(part=>part is "" or "." or ".." || part.EndsWith('.') || part.EndsWith(' ') || IsReservedComponent(part)))return false;
        return directory && relative.Equals("engine",StringComparison.OrdinalIgnoreCase)
            || relative.StartsWith("engine/",StringComparison.OrdinalIgnoreCase)
            || !directory && relative.Equals("FluentExtensionAdapter.dll",StringComparison.OrdinalIgnoreCase);
    }
    internal static void ValidateDescriptor(RawSecurityDescriptor descriptor,string relative,bool directory,bool runtimePolicy)
    {
        var renderer=runtimePolicy && IsRuntimePath(relative,directory);
        Need(descriptor.Owner?.Value=="S-1-5-32-544" && (descriptor.ControlFlags&ControlFlags.DiscretionaryAclProtected)!=0
            && descriptor.DiscretionaryAcl?.Count==(renderer?4:3),"Protected Administrators-owned descriptor required.");
        var expected=new Dictionary<string,int>{{"S-1-5-18",0x1f01ff},{"S-1-5-32-544",0x1f01ff},{"S-1-5-32-545",0x1200a9}};
        if(renderer)expected.Add(Sid,0x1200a9);
        foreach(GenericAce ace in descriptor.DiscretionaryAcl!){
            Need(ace is CommonAce,"Protected allow descriptor required.");var allow=(CommonAce)ace;
            Need(allow.AceType==AceType.AccessAllowed && !allow.IsCallback && allow.OpaqueLength==0 && allow.AceFlags==AceFlags.None
                && expected.Remove(allow.SecurityIdentifier.Value,out var mask) && mask==allow.AccessMask,"Unexpected protected access rights.");
        }
        Need(expected.Count==0,"Protected descriptor is incomplete.");
    }
    private static void Need(bool condition,string message){if(!condition)throw new InvalidDataException(message);}
}
