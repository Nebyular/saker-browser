using System.Text.Json;

namespace SakerBrowser.Extensions;

internal sealed partial class ExtensionManager
{
    // ReadManifest/InspectPackage must call this even while the capability is
    // unavailable: valid unsupported subsets stay disabled; invalid rules fail
    // validation. Merely recognizing a manifest key never enables its owner.
    private static IReadOnlyList<DnrStaticRuleset> ReadDeclarativeHeaderManifest(PackageFiles files,JsonElement manifest)
    {
        if(!manifest.TryGetProperty("declarative_net_request",out var declaration))return Array.Empty<DnrStaticRuleset>();
        // Bounded read; sealed packages also verify the rule file's digest.
        return DnrRuleParser.Static(declaration,relative=>files.Read(NormalizeResourcePath(relative),DnrRuleParser.MaximumJsonBytes));
    }
    internal IReadOnlyList<DnrStaticRuleset> ReadDeclarativeHeaderManifest(InstalledExtension owner)
    {
        lock(gate){
            if(!installed.Any(current=>ReferenceEquals(current,owner) && current.Enabled && current.Unsupported.Length==0))throw new UnauthorizedAccessException("The declarative package is not current.");
            return ReadDeclarativeHeaderManifest(Files(owner),localizedManifests[owner.Id]);
        }
    }
}
