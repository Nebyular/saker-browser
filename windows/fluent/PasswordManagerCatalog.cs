namespace SakerBrowser;

// Fixed public destinations, not a fetched catalog or proof of vendor support.
// The existing AMO review independently verifies each actual package identity.
internal sealed record PasswordManagerProvider(string Id,string Name,Uri Listing,string Description);

internal static class PasswordManagerCatalog
{
    internal static IReadOnlyList<PasswordManagerProvider> Providers {get;}=Array.AsReadOnly(new[]{
        new PasswordManagerProvider("1password","1Password",new("https://addons.mozilla.org/firefox/addon/1password-x-password-manager/"),"Use your 1Password account."),
        new PasswordManagerProvider("bitwarden","Bitwarden",new("https://addons.mozilla.org/firefox/addon/bitwarden-password-manager/"),"Use your Bitwarden account."),
        new PasswordManagerProvider("proton-pass","Proton Pass",new("https://addons.mozilla.org/firefox/addon/proton-pass/"),"Use your Proton Pass account."),
        new PasswordManagerProvider("keeper","Keeper",new("https://addons.mozilla.org/firefox/addon/keeper-password-manager/"),"Use your Keeper account.")
    });
    internal static Uri Store {get;}=new("https://addons.mozilla.org/en-US/firefox/tag/password%20manager/");
    internal static Uri OnePasswordGuide {get;}=new("https://support.1password.com/additional-browsers/");
    internal static PasswordManagerProvider? Find(string? id)=>Providers.FirstOrDefault(provider=>provider.Id==id);
}
