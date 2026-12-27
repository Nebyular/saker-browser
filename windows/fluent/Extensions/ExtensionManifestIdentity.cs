using System.Text.Json;

namespace SakerBrowser.Extensions;

internal static class ExtensionManifestIdentity
{
    // Firefox MV2 retains applications as a deprecated alias. The modern key
    // takes precedence as a whole; never combine identities from both objects.
    // This is the original package identity used for AMO/native-host checks,
    // distinct from the browser's random internal package directory identifier.
    internal static string Read(JsonElement manifest,int manifestVersion)
    {
        static void Unique(JsonElement value)
        {
            if(value.ValueKind!=JsonValueKind.Object)throw new InvalidDataException("Invalid browser-specific extension settings.");
            var fields=new HashSet<string>(StringComparer.Ordinal);
            foreach(var field in value.EnumerateObject())if(!fields.Add(field.Name))throw new InvalidDataException("Duplicate browser-specific extension settings.");
        }
        var modern=manifest.EnumerateObject().Count(field=>field.Name=="browser_specific_settings");
        var legacy=manifest.EnumerateObject().Count(field=>field.Name=="applications");
        if(modern>1 || legacy>1)throw new InvalidDataException("Duplicate extension identity declarations.");
        JsonElement settings;
        if(modern!=0)settings=manifest.GetProperty("browser_specific_settings");
        else if(manifestVersion==2 && legacy!=0)settings=manifest.GetProperty("applications");
        else return "";
        Unique(settings);if(!settings.TryGetProperty("gecko",out var gecko))return "";
        Unique(gecko);if(!gecko.TryGetProperty("id",out var id))return "";
        if(id.ValueKind!=JsonValueKind.String || id.GetString() is not {Length:>0 and <=256} original || ExtensionManager.HasHiddenCharacters(original))
            throw new InvalidDataException("Invalid original Firefox extension identifier.");
        return original;
    }
}
