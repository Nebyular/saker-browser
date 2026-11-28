using System.Runtime.CompilerServices;
using System.Security.Cryptography;

namespace SakerBrowser.Extensions;

// A package incarnation is the key. A URL/id or a policy string supplied by a
// renderer cannot populate this cache. Ephemerons avoid retaining old packages.
internal sealed class ExtensionOriginalPolicyStore(ExtensionManager manager) : IDisposable
{
    // This existing private-byte policy is an additional restriction, never
    // a substitute for a stricter original package CSP.
    internal const string LocalResourceRestriction="default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; font-src 'self'; media-src 'self'; connect-src 'self'; frame-src 'self'; object-src 'none'; base-uri 'none'; form-action 'none'; frame-ancestors 'self'";
    private const string LocalWasmResourceRestriction="default-src 'self'; script-src 'self' 'wasm-unsafe-eval'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; font-src 'self'; media-src 'self'; connect-src 'self'; frame-src 'self'; object-src 'none'; base-uri 'none'; form-action 'none'; frame-ancestors 'self'";
    private sealed record Entry(Task<ExtensionFrameManifestPolicy> Read);
    private readonly ConditionalWeakTable<InstalledExtension,Entry> cache=new();
    private readonly object gate=new();
    private readonly CancellationTokenSource lifetime=new();
    private bool disposed;
    private static bool HasMandatoryAllUrls(InstalledExtension package)
        =>package.Permissions.Concat(package.HostPermissions??[]).Contains("<all_urls>",StringComparer.Ordinal);
    private static string PrivateRestrictionFor(ExtensionFrameManifestPolicy original)
    {
        // WebCore currently derives global WASM state from the last enforced
        // policy denying JS eval. Keep that final restriction aligned with the
        // validated original's explicit single-policy permission. A comma may
        // hide another policy or belong to a value; retain the old denial then.
        if(original.ContentSecurityPolicy.Contains(','))return LocalResourceRestriction;
        foreach(var part in original.ContentSecurityPolicy.Split(';')){
            var fields=part.Split(' ',StringSplitOptions.RemoveEmptyEntries);
            if(fields.Length>0 && fields[0]=="script-src")
                return fields.Skip(1).Contains("'wasm-unsafe-eval'",StringComparer.Ordinal)?LocalWasmResourceRestriction:LocalResourceRestriction;
        }
        return LocalResourceRestriction;
    }
    internal async Task<ExtensionFrameManifestPolicy> ReadAsync(InstalledExtension package,CancellationToken cancellation)
    {
        // Native root WebSockets still lack a narrow-host grant hook. Keep this
        // network-facing admission independent of a previously cached local read.
        if(!HasMandatoryAllUrls(package))throw new NotSupportedException("Original root policy currently requires a mandatory all-URLs host grant.");
        return await ReadManifestPolicyAsync(package,cancellation).ConfigureAwait(false);
    }
    internal async Task<ExtensionFrameManifestPolicy> ReadPrivateResourcePolicyAsync(InstalledExtension package,CancellationToken cancellation)
    {
        var original=await ReadManifestPolicyAsync(package,cancellation).ConfigureAwait(false);
        if(HasMandatoryAllUrls(package))return original;
        // Package bytes do not require website access. Preserve the original
        // policy verbatim, then intersect the prior private-resource restriction
        // as a second enforced CSP. This also confines native socket/subresource
        // channels while their general narrow-host native hooks remain absent.
        var policy=original.ContentSecurityPolicy+", "+PrivateRestrictionFor(original);
        // Native completion accepts one ASCII policy-list header of at most8192
        // bytes. The original was already validated ASCII; never truncate it.
        if(policy.Length>8192)throw new NotSupportedException("The restricted private-resource policy exceeds its native limit.");
        return new(policy);
    }
    private async Task<ExtensionFrameManifestPolicy> ReadManifestPolicyAsync(InstalledExtension package,CancellationToken cancellation)
    {
        Entry entry;
        lock(gate){
            ObjectDisposedException.ThrowIf(disposed,this);
            entry=cache.GetValue(package,key=>new(Task.Run(()=>ReadOwnedAsync(key,lifetime.Token))));
        }
        try{return await entry.Read.WaitAsync(cancellation).ConfigureAwait(false);}
        catch{
            // A caller cancellation does not cancel another page's shared read.
            // Retry an actual failed read; never replace a newer cache entry.
            if(entry.Read.IsFaulted || entry.Read.IsCanceled)lock(gate){if(cache.TryGetValue(package,out var current) && ReferenceEquals(current,entry))cache.Remove(package);}
            throw;
        }
    }
    private async Task<ExtensionFrameManifestPolicy> ReadOwnedAsync(InstalledExtension package,CancellationToken cancellation)
    {
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(25));byte[]? manifest=null;
        try{
            manifest=await manager.ReadPrivateResourceAsync(package,"manifest.json",timeout.Token).ConfigureAwait(false);
            timeout.Token.ThrowIfCancellationRequested();
            // Initial admitted scope is the same validated MV2 policy as B.
            // Unsupported versions/directives fail rather than get a new CSP.
            return ExtensionFrameManifestPolicy.Read(manifest);
        }finally{if(manifest!=null)CryptographicOperations.ZeroMemory(manifest);}
    }
    public void Dispose()
    {
        lock(gate){if(disposed)return;disposed=true;cache.Clear();}
        lifetime.Cancel();lifetime.Dispose();
    }
}
