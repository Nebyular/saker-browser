namespace SakerBrowser.Extensions;

internal sealed partial class ExtensionRuntimeCoordinator
{
    private Func<Uri,bool,CancellationToken,Task>? CreateBackgroundConnectPolicy(BackgroundFetch fetch,long revision)
    {
        if(!host.SupportsOriginalExtensionPolicy)return null;
        return async(destination,redirected,cancellation)=>{
            var policy=await host.ReadOriginalExtensionPolicyAsync(fetch.Package,cancellation).ConfigureAwait(false);
            cancellation.ThrowIfCancellationRequested();
            // A manifest read or DNR header callback can outlive the initial
            // probe. Obtain a new genuine native Document acknowledgement
            // after that wait, including on the final pre-send invocation.
            await AuthorizeFetchHop(fetch,destination,revision,cancellation).ConfigureAwait(false);
            var allowed=await WebRequestUI(()=>{
                if(!FetchCurrent(fetch,revision) || !manager.HasHostPermission(fetch.Package.Id,destination.AbsoluteUri))return false;
                // Role1 ActualUrl is the authenticated native Document URL;
                // EffectiveUrl belongs to content/inherited identities only.
                // The fresh probe proves the Document; FetchCurrent rechecks
                // the cached endpoint/package/creator incarnation around CSP.
                return host.OriginalExtensionConnectAllowed(policy.ContentSecurityPolicy,fetch.Sender.NativeCreation!.ActualUrl,destination,redirected)
                    && FetchCurrent(fetch,revision) && manager.HasHostPermission(fetch.Package.Id,destination.AbsoluteUri);
            }).ConfigureAwait(false);
            cancellation.ThrowIfCancellationRequested();
            if(!allowed || revision!=Volatile.Read(ref fetchRevision))throw new UnauthorizedAccessException("The current extension's original connect policy denies this destination.");
        };
    }
    private bool DeclarativeHeadersPublished(Endpoint sender)
        =>host.SupportsExtensionDeclarativeHeaders && sender.NativeCreation?.Role==1 && bridge.IsCurrentNativeIdentity(sender.NativeCreation)
            && endpoints.TryGetValue(sender.DocumentId,out var actual) && actual==sender && DnrOwnerCurrent(EnabledExtension(sender.Id));
}
