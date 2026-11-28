namespace SakerBrowser;

// Fixed public destinations only. The native AMO package review remains the
// authority for the identity, permissions and capabilities of today's package.
internal sealed record FirstLaunchAddon(string Id,string Name,string Description,Uri Listing,string ExtensionId);
internal sealed record SetupAddonInstallOutcome(string Status,string Message,bool RequiresRestart=false);

internal static class FirstLaunchSetupCatalog
{
    internal static IReadOnlyList<FirstLaunchAddon> PasswordManagers {get;}=Array.AsReadOnly(new[]{
        new FirstLaunchAddon("1password","1Password","Use your 1Password account and desktop app.",new("https://addons.mozilla.org/firefox/addon/1password-x-password-manager/"),"{d634138d-c276-4fc8-924b-40a0ea21d284}"),
        new FirstLaunchAddon("bitwarden","Bitwarden","An open-source password manager for your devices.",new("https://addons.mozilla.org/firefox/addon/bitwarden-password-manager/"),"{446900e4-71c2-419f-a6a7-df9c091e268b}"),
        new FirstLaunchAddon("proton-pass","Proton Pass","Passwords and email aliases with your Proton account.",new("https://addons.mozilla.org/firefox/addon/proton-pass/"),"78272b6fa58f4a1abaac99321d503a20@proton.me"),
        new FirstLaunchAddon("keeper","Keeper","Use your Keeper account for passwords and sign-ins.",new("https://addons.mozilla.org/firefox/addon/keeper-password-manager/"),"KeeperFFStoreExtension@KeeperSecurityInc")
    });
    internal static IReadOnlyList<FirstLaunchAddon> AdBlockers {get;}=Array.AsReadOnly(new[]{
        new FirstLaunchAddon("ublock-origin","uBlock Origin","Block ads, trackers and unwanted page elements.",new("https://addons.mozilla.org/firefox/addon/ublock-origin/"),"uBlock0@raymondhill.net"),
        new FirstLaunchAddon("adguard","AdGuard AdBlocker","Filter advertising and tracking with configurable lists.",new("https://addons.mozilla.org/firefox/addon/adguard-adblocker/"),"adguardadblocker@adguard.com"),
        new FirstLaunchAddon("adblock-plus","Adblock Plus","An alternative ad blocker. Acceptable Ads are enabled by default.",new("https://addons.mozilla.org/firefox/addon/adblock-plus/"),"{d10d0bf8-f5b5-c8b4-a8b2-2b9879e08c5d}")
    });
    internal static IReadOnlyList<FirstLaunchAddon> Utilities {get;}=Array.AsReadOnly(new[]{
        new FirstLaunchAddon("sponsorblock","SponsorBlock","Skip community-marked sponsor segments in YouTube videos.",new("https://addons.mozilla.org/firefox/addon/sponsorblock/"),"sponsorBlocker@ajay.app"),
        new FirstLaunchAddon("dark-reader","Dark Reader","Choose adjustable dark colors for websites.",new("https://addons.mozilla.org/firefox/addon/darkreader/"),"addon@darkreader.org"),
        new FirstLaunchAddon("clearurls","ClearURLs","Remove known tracking parameters from links.",new("https://addons.mozilla.org/firefox/addon/clearurls/"),"{74145f27-f039-47ce-a470-a662b129930a}"),
        new FirstLaunchAddon("singlefile","SingleFile","Save a web page and its resources in one HTML file.",new("https://addons.mozilla.org/firefox/addon/single-file/"),"{531906d3-e22f-4a6c-a102-8057b88a1a63}")
    });
    internal static IEnumerable<FirstLaunchAddon> All=>PasswordManagers.Concat(AdBlockers).Concat(Utilities);
    internal static FirstLaunchAddon? Find(string? id)=>All.FirstOrDefault(value=>value.Id==id);
    internal static bool IsInstalledStatus(string? status)=>status is "installed" or "already-installed" or "installed-disabled" or "installed-enabled-restart-required";
    internal static bool IsOutcome(string value)=>value is "cancelled" or "already-installed" or "installed" or "installed-disabled" or "installed-enabled-restart-required" or "unavailable" or "failed";
    internal static string OutcomeLabel(string? value)=>value switch{
        "installed"=>"Installed", "already-installed"=>"Already installed", "installed-disabled"=>"Installed, not enabled",
        "installed-enabled-restart-required"=>"Installed — restart to enable", "cancelled"=>"Review cancelled",
        "unavailable"=>"Review unavailable", "failed"=>"Couldn’t install", _=>"Not reviewed"
    };
}
