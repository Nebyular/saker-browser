using SakerBrowser.Extensions;
using Microsoft.UI.Xaml;

namespace SakerBrowser;

public sealed partial class MainWindow
{
    private sealed class SetupAddonInstallIntent(FirstLaunchAddon addon,Uri listing,ProfileStore profile,ExtensionManager manager)
    {
        internal FirstLaunchAddon Addon {get;}=addon;
        internal Uri Listing {get;}=listing;
        internal ProfileStore Profile {get;}=profile;
        internal ExtensionManager Manager {get;}=manager;
    }
    private SetupAddonInstallIntent? setupAddonInstallIntent;
    private bool SetupRestartRequired {get;set;}

    private void MenuFirstLaunchSetup(object sender,RoutedEventArgs args)=>MenuAction(ShowFirstLaunchSetup);
    private void MenuProfiles(object sender,RoutedEventArgs args)=>MenuAction(ShowProfileManager);
    private Task RunSetupImportAsync()=>ShowBrowserImportAsync();
    private void FinishSetupRestart()=>RestartBrowserForExtensions();

    private async Task<SetupAddonInstallOutcome> ReviewSetupAddonAsync(FirstLaunchAddon addon)
    {
        if(closing || windowCloseRequested || profile is not {} owner || extensions is not {} manager || appDialogActive || !FirstLaunchSetupBusy
            || setupAddonInstallIntent!=null || !ReferenceEquals(FirstLaunchSetupCatalog.Find(addon.Id),addon) || !ExtensionStoreService.TryGetListing(addon.Listing.AbsoluteUri,out var listing))
            return new("unavailable","The store page couldn't be loaded. Try again, or continue setup.");
        if(manager.Installed.FirstOrDefault(entry=>entry.SourceId==addon.ExtensionId) is {} existing)
            return !manager.FromVerifiedStore(existing.Id)?new("unavailable",UnverifiedCopyMessage):new(existing.Enabled?"already-installed":"installed-disabled",existing.Enabled?"Already installed in this profile.":"Already installed, but turned off. You can turn it on in Extensions.");

        // Selection's explicit Review action has dismissed setup. The native
        // downloader can review this fixed catalog listing directly; a slow,
        // redirected or failed AMO website must not block its independent API.
        // Original package hash/GUID/permissions and explicit Add remain required.
        var intent=new SetupAddonInstallIntent(addon,listing,owner,manager);
        setupAddonInstallIntent=intent;
        try{
            var result=await ShowExtensionStoreInstallAsync(null,null,deferRestart:true,expectedSourceId:addon.ExtensionId,setupAddon:addon);
            if(result.RequiresRestart)SetupRestartRequired=true;
            return result;
        }finally{if(ReferenceEquals(setupAddonInstallIntent,intent))setupAddonInstallIntent=null;}
    }

    private bool SetupAddonReviewCurrent(FirstLaunchAddon addon,Uri listing,ProfileStore owner,ExtensionManager manager)
        =>FirstLaunchSetupBusy && setupAddonInstallIntent is {} intent && ReferenceEquals(intent.Addon,addon)
            && ReferenceEquals(intent.Profile,owner) && ReferenceEquals(intent.Manager,manager) && intent.Listing==listing;
    private void CancelSetupAddonInstall()
    {
        if(setupAddonInstallIntent!=null){extensionStoreCancellation?.Cancel();setupAddonInstallIntent=null;}
    }
}
