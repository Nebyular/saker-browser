using SakerBrowser.Extensions;
using Microsoft.UI.Xaml;

namespace SakerBrowser;

internal static class PasswordManagerPolicy
{
    // Preserve decoding of legacy encrypted data for profile compatibility,
    // while retiring every browser-owned password/card entry and fill route.
    internal static bool UsesExternalManagers=>true;
}

public sealed partial class MainWindow
{
    private sealed record PasswordManagerInstallIntent(string Provider,Uri Listing,ProfileStore Profile,ExtensionManager Manager,EngineTab Tab);
    private PasswordManagerInstallIntent? passwordManagerInstallIntent;
    private void MenuPasswordManager(object sender,RoutedEventArgs args)=>MenuAction(ShowPasswordManagerChooser);
    private void BeginPasswordManagerInstall(string providerId,Uri listing)
    {
        if(closing||profile is not {} owner||extensions is not {} manager||!ExtensionStoreService.TryGetListing(listing.AbsoluteUri,out var verified))return;
        AddTab(verified.AbsoluteUri);
        if(SelectedTab is {} tab)passwordManagerInstallIntent=new(providerId,verified,owner,manager,tab);
        TryOpenPasswordManagerInstall();
    }
    private void OpenPasswordManagerStore(Uri store)
    {
        if(closing)return;passwordManagerInstallIntent=null;AddTab(store.AbsoluteUri);
    }
    private void TryOpenPasswordManagerInstall()
    {
        if(passwordManagerInstallIntent is not {} intent)return;
        if(closing||!ReferenceEquals(profile,intent.Profile)||!ReferenceEquals(extensions,intent.Manager)||intent.Tab.Closed){passwordManagerInstallIntent=null;return;}
        if(!ReferenceEquals(SelectedTab,intent.Tab)||intent.Tab.IsExtensionHost||intent.Tab.RendererTerminated||intent.Tab.Error!="")return;
        if(!ExtensionStoreService.TryGetListing(intent.Tab.Committed,out var current)||current.AbsoluteUri!=intent.Listing.AbsoluteUri)return;
        if(appDialogActive||activeScriptRequest!=null||menuIsOpen||FileExchangeOverlayActive||extensionStoreBusy)return;
        passwordManagerInstallIntent=null;
        // Invoke only the existing owner/source-bound permission review after
        // actual AMO commit and chooser dismissal. Selection is not consent to
        // an extension's requested permissions and never bypasses inspection.
        DispatcherQueue.TryEnqueue(()=>{
            if(!closing&&ReferenceEquals(profile,intent.Profile)&&ReferenceEquals(extensions,intent.Manager)&&ReferenceEquals(SelectedTab,intent.Tab))ShowExtensionStoreInstall(intent.Tab,null);
        });
    }
}
