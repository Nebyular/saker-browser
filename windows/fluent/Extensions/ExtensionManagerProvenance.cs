namespace SakerBrowser.Extensions;

internal sealed class ExtensionNativeProvenanceDeniedException():UnauthorizedAccessException(ExtensionPackageProvenance.DeniedDescription);

internal sealed partial class ExtensionManager
{
    // This private slot is authority. Registry DTOs, SourceId text and receipt
    // JSON never populate it without protected-receipt/archive verification.
    // Store identity also authenticates cross-extension messaging; native host
    // access still requires its separate permission and launch-time proof.
    private sealed record NativeProvenanceAuthority(InstalledExtension Owner,string Fingerprint);
    private readonly Dictionary<string,NativeProvenanceAuthority> nativeProvenance=new(StringComparer.Ordinal);
    private static bool DeclaresNativeMessaging(InstalledExtension owner)=>owner.Permissions.Contains("nativeMessaging",StringComparer.Ordinal)
        || (owner.OptionalPermissions??[]).Contains("nativeMessaging",StringComparer.Ordinal);
    private void RefreshPackageProvenance(InstalledExtension owner)
    {
        nativeProvenance.Remove(owner.Id);
        if(!File.Exists(Path.Combine(ExtensionPackageProvenance.DirectoryFor(root,owner.Id),"receipt.dpapi")))return;
        try{nativeProvenance[owner.Id]=new(owner,SealedFingerprint(owner)??throw new InvalidDataException("The sealed package identity is unavailable."));}
        catch(Exception error) when(error is not OutOfMemoryException){Log.Write("Extension package provenance unavailable; public identity and native desktop access denied.");}
    }
    private void RebindPackageProvenance(InstalledExtension previous,InstalledExtension current)
    {
        if(nativeProvenance.TryGetValue(previous.Id,out var authority) && ReferenceEquals(authority.Owner,previous)
            && previous.Id==current.Id && previous.SourceId==current.SourceId && previous.Version==current.Version)
            nativeProvenance[current.Id]=new(current,authority.Fingerprint);
        else nativeProvenance.Remove(current.Id);
    }
    internal string NativeMessagingProvenanceDescription(string id)
    {
        lock(gate){var owner=installed.SingleOrDefault(value=>value.Id==id);if(owner==null || !DeclaresNativeMessaging(owner))return "";
            if(IsTampered(id))return IntegrityFailureMessage;if(IsUnavailable(id))return UnavailableText(id);
            return nativeProvenance.TryGetValue(id,out var authority) && ReferenceEquals(authority.Owner,owner) && AuthorityVerified(authority)?ExtensionPackageProvenance.VerifiedDescription:ExtensionPackageProvenance.DeniedDescription;}
    }
    internal string ExternalMessageIdentity(InstalledExtension owner)
    {
        lock(gate){
            if(!installed.Any(value=>ReferenceEquals(value,owner) && value.Enabled && value.Unsupported.Length==0))throw new UnauthorizedAccessException("The extension package has changed.");
            // Local/unverified packages inhabit the random installed-ID
            // namespace. A manifest's claimed public ID conveys no authority.
            return owner.SourceId.Length!=0 && nativeProvenance.TryGetValue(owner.Id,out var authority) && ReferenceEquals(authority.Owner,owner) && AuthorityVerified(authority)?owner.SourceId:owner.Id;
        }
    }
    internal object CaptureNativeMessagingProvenance(InstalledExtension owner)
    {
        lock(gate){if(!installed.Any(value=>ReferenceEquals(value,owner) && value.Enabled && value.Unsupported.Length==0)
                || !nativeProvenance.TryGetValue(owner.Id,out var authority) || !ReferenceEquals(authority.Owner,owner) || !AuthorityVerified(authority))throw new ExtensionNativeProvenanceDeniedException();return authority;}
    }
    internal bool NativeMessagingProvenanceCurrent(InstalledExtension owner,object token)
    {
        lock(gate)return installed.Any(value=>ReferenceEquals(value,owner) && value.Enabled && value.Unsupported.Length==0)
            && nativeProvenance.TryGetValue(owner.Id,out var authority) && ReferenceEquals(authority,token) && ReferenceEquals(authority.Owner,owner) && AuthorityVerified(authority);
    }
    internal async Task<ExtensionPackageProvenance.Verified> AcquireNativeMessagingProvenance(InstalledExtension owner,object token,CancellationToken cancellation)
    {
        string fingerprint;
        lock(gate){if(!NativeMessagingProvenanceCurrent(owner,token))throw new ExtensionNativeProvenanceDeniedException();fingerprint=((NativeProvenanceAuthority)token).Fingerprint;}
        try{
            var proof=await Task.Run(()=>ExtensionPackageProvenance.VerifySealed(root,owner.Id,owner.SourceId,owner.Version,fingerprint,cancellation),cancellation).ConfigureAwait(false);
            if(!NativeMessagingProvenanceCurrent(owner,token)){proof.Dispose();throw new ExtensionNativeProvenanceDeniedException();}return proof;
        }catch(OperationCanceledException){throw;}
        catch(Exception error) when(error is not OutOfMemoryException){
            bool changed=false;lock(gate){if(nativeProvenance.TryGetValue(owner.Id,out var authority) && ReferenceEquals(authority,token))changed=nativeProvenance.Remove(owner.Id);}
            if(changed)RaiseChanged();throw new ExtensionNativeProvenanceDeniedException();
        }
    }
    // The access shown in the store review must be the access installed (P1).
    // Both come from the same held archive; this checks the parsed result.
    internal static bool SameReviewedAccess(InstalledExtension reviewed,InstalledExtension installed)
    {
        static bool Same(string[]? a,string[]? b)=>(a??[]).SequenceEqual(b??[],StringComparer.Ordinal);
        return reviewed.SourceId==installed.SourceId && reviewed.Version==installed.Version
            && Same(reviewed.Permissions,installed.Permissions) && Same(reviewed.HostPermissions,installed.HostPermissions)
            && Same(reviewed.OptionalPermissions,installed.OptionalPermissions) && Same(reviewed.OptionalHostPermissions,installed.OptionalHostPermissions)
            && Same(reviewed.ContentScripts.SelectMany(script=>script.Matches).ToArray(),installed.ContentScripts.SelectMany(script=>script.Matches).ToArray());
    }
    internal InstalledExtension InstallFromStore(ExtensionStorePackage downloaded)
    {
        // Consumed only after the real native review. A manually constructed
        // package/path or a copied JSON identity has no downloader CWT entry.
        var proof=ExtensionStoreService.ConsumeVerifiedDownload(downloaded);
        lock(gate)if(installed.Count>=64 || installed.Any(value=>value.SourceId==proof.SourceId))throw new InvalidOperationException("This extension is already installed or the extension limit was reached.");
        var id=Guid.NewGuid().ToString("N");var target=PackagePath(id);InstalledExtension extension;
        try{
            Directory.CreateDirectory(target);ExtractPackage(downloaded.PackagePath,target);
            extension=ReadManifest(target,id) with {Enabled=false};
            if(extension.SourceId!=proof.SourceId || extension.Version!=proof.Version)throw new InvalidDataException("The installed package differs from its reviewed store identity.");
            ExtensionPackageProvenance.Write(root,id,target,extension.SourceId,extension.Version,downloaded,proof);
            using var verified=ExtensionPackageProvenance.Verify(root,id,target,extension.SourceId,extension.Version);
            // Load the inventory while the verified files are held, so every
            // later read of this package is checked against this receipt. The
            // first parse predates the receipt; keep only a checked one.
            if(SealedFingerprint(extension)!=verified.Fingerprint)throw new InvalidDataException("The sealed package identity is unavailable.");
            extension=ReadManifest(target,id) with {Enabled=false};
            if(SealedFingerprint(extension)!=verified.Fingerprint)throw new InvalidDataException("The installed package differs from its reviewed store identity.");
            lock(gate){
                if(installed.Count>=64 || installed.Any(value=>value.SourceId==proof.SourceId))throw new InvalidOperationException("This extension was installed while its review was open.");
                RequireReceipt(id);installed.Add(extension);wantedEnabled[id]=false;toolbarPins[id]=false;installStates[id]=NewInstallState(extension.Version);
                nativeProvenance[id]=new(extension,verified.Fingerprint);
                try{Save(grows:true);}catch{installed.Remove(extension);wantedEnabled.Remove(id);toolbarPins.Remove(id);installStates.Remove(id);nativeProvenance.Remove(id);throw;}
            }
        }catch{
            lock(gate){localeCatalogs.Remove(id);localizedManifests.Remove(id);nativeProvenance.Remove(id);ForgetIntegrity(id);}
            if(Directory.Exists(target)){ExtensionStoreService.PlainPath(target);Directory.Delete(target,true);}
            try{ExtensionPackageProvenance.RemoveOwned(root,id);}catch(Exception error){Log.Write("Extension provenance rollback cleanup: "+error.GetType().Name);}throw;
        }
        RaiseChanged();return extension;
    }
}
