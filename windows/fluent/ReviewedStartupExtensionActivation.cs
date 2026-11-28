using SakerBrowser.Extensions;

namespace SakerBrowser;

public sealed partial class MainWindow
{
    private const string ReviewedStartupActivationArgument="--enable-reviewed-extension";

    // Only an explicitly reviewed copied build may pass developerOptIn:true.
    // CLI text selects one CURRENT installed package; it never creates package,
    // creator, provenance, capability or native-Document authority.
    private async Task<bool> ActivateReviewedExtensionAtStartupAsync(bool developerOptIn)
    {
        bool Reject(string code){
            Log.Write("Reviewed startup extension activation: "+code);
            if(!closing)StatusText.Text="The requested extension was not started. Review this build and the installed package before retrying.";
            return false;
        }
        var requests=Environment.GetCommandLineArgs().Where(value=>value.StartsWith(ReviewedStartupActivationArgument,StringComparison.Ordinal)).ToArray();
        if(requests.Length==0)return true;
        if(!developerOptIn)return Reject("copied-build-opt-in-required");
        var prefix=ReviewedStartupActivationArgument+"=";
        if(requests.Length!=1 || !requests[0].StartsWith(prefix,StringComparison.Ordinal))return Reject("invalid-or-duplicate-request");
        var id=requests[0][prefix.Length..];
        if(id.Length!=32 || id.Any(value=>value is not (>= '0' and <= '9') and not (>= 'a' and <= 'f')))return Reject("invalid-internal-id");
        if(!DispatcherQueue.HasThreadAccess || closing || windowCloseRequested || host is not {} actualHost || profile is not {} actualProfile || extensions is not {} manager)
            return Reject("current-host-profile-required");
        if(!actualHost.SupportsNativeExtensionCreation || actualHost.ExtensionCreationState!=NativeCreationState.Ready || BrowserTabs.TabItems.Count!=0)
            return Reject("native-creator-before-initial-tabs-required");
        var selected=manager.Installed.SingleOrDefault(value=>value.Id==id);
        if(selected==null || selected.Enabled || selected.Unsupported.Length!=0)return Reject("current-disabled-supported-package-required");
        bool Current()=>!closing && !windowCloseRequested && ReferenceEquals(host,actualHost) && ReferenceEquals(profile,actualProfile) && ReferenceEquals(extensions,manager)
            && actualHost.SupportsNativeExtensionCreation && actualHost.ExtensionCreationState==NativeCreationState.Ready && BrowserTabs.TabItems.Count==0
            && manager.Installed.Any(value=>ReferenceEquals(value,selected) && !value.Enabled && value.Unsupported.Length==0);
        try{
            var extensionRoot=Path.Combine(actualProfile.DirectoryPath,"Extensions");
            var package=Path.Combine(extensionRoot,"packages",selected.Id);
            using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(60));
            // Full existing original-archive/metadata/DPAPI/extracted-file proof,
            // not a description string or cached hash. Its deny-write/delete
            // leases remain held through the final UI check and SetEnabled.
            // Worker code makes no native-engine/host/Document calls.
            using var verified=await Task.Run(()=>ExtensionPackageProvenance.Verify(extensionRoot,selected.Id,package,selected.SourceId,selected.Version,cancellation:deadline.Token));
            if(!Current())return Reject("package-or-host-retired-during-verification");
            manager.SetEnabled(selected.Id,true);
            // SetEnabled intentionally replaces the record and uses the normal
            // creator/startup barrier. Saved intent is not background readiness.
            if(closing || windowCloseRequested || !ReferenceEquals(host,actualHost) || !ReferenceEquals(profile,actualProfile) || !ReferenceEquals(extensions,manager))
                return Reject("enable-intent-saved-host-retired");
            var enabled=manager.Installed.SingleOrDefault(value=>value.Id==id);
            if(enabled==null || !enabled.Enabled || enabled.Unsupported.Length!=0 || enabled.SourceId!=selected.SourceId || enabled.Version!=selected.Version)
                return Reject("enable-state-not-confirmed");
            if(actualHost.ExtensionCreationState!=NativeCreationState.Ready)return Reject("enable-intent-saved-restart-required");
            Log.Write("Reviewed startup extension activation: enable-intent-saved-runtime-starting");
            return true;
        }catch(OperationCanceledException){return Reject("original-provenance-verification-deadline");}
        catch(Exception error){Log.Write("Reviewed startup extension activation failure type="+error.GetType().Name);return Reject("original-provenance-or-enable-check-failed");}
    }
}
