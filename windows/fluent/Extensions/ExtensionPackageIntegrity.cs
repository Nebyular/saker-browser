using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SakerBrowser.Extensions;

// Digests for one installed package incarnation (its random internal ID), loaded
// once per session from the DPAPI receipt chain. Inventory is null when the chain
// itself could not be used (moved profile, missing provenance): that package is
// read like an unsealed local package and has no native/public identity, which is
// the same outcome today's startup Verify failure produces.
internal sealed class ExtensionPackageIntegrity(string id,ExtensionPackageProvenance.TrustedInventory? inventory)
{
    internal string Id {get;}=id;
    internal ExtensionPackageProvenance.TrustedInventory? Inventory {get;}=inventory;
    private int tampered;
    // Sticky for the session. Reads that still match keep succeeding; only the
    // manager's authority checks and runtime state change (see MarkTampered).
    internal bool Tampered=>Volatile.Read(ref tampered)!=0;
    internal bool TrySetTampered()=>Interlocked.Exchange(ref tampered,1)==0;
}

internal sealed partial class ExtensionManager
{
    internal const string IntegrityFailureReason="package integrity: files changed; remove, then install again from Firefox Add-ons";
    internal const string IntegrityFailureMessage="This extension's files changed. To use it again, remove it, then install it again from Firefox Add-ons.";
    internal const string UnavailableReason="package files could not be read; restart Saker, or remove this extension and install it again";
    internal const string UnavailableMessage="This extension's files could not be read. Restart Saker. If this continues, remove the extension and install it again.";
    internal const string LimitReason="extensions exceed the size limit; turn one off, then restart Saker";
    internal const string LimitMessage="The extensions that are on exceed the 10 MiB limit together, so this one is not running. Turn off an extension, then restart Saker.";
    internal const string ReceiptReason="install record missing or damaged; restart Saker, or remove this extension and install it again";
    internal const string ReceiptMessage="This extension's install record is missing or damaged, so its files cannot be checked and it is not running. Restart Saker. If this continues, remove the extension, then install it again from Firefox Add-ons.";
    // Damaged lifecycle metadata in the registry (P2): not the files, and a restart does not help (OF6).
    internal const string InstallStateReason="saved extension settings damaged; remove this extension and install it again";
    internal const string InstallStateMessage="This extension's saved settings are damaged, so it is not running. Remove the extension, then install it again.";
    private sealed class InstallStateException(string message):Exception(message);
    // A digest failure is an InvalidDataException (existing package-read
    // failure handling applies); MarkTampered has already recorded it.
    private static InvalidDataException IntegrityFailure()=>new(IntegrityFailureMessage);
    private readonly object integrityGate=new();
    private readonly Dictionary<string,ExtensionPackageIntegrity> integrity=new(StringComparer.Ordinal);
    // Raised at most once per package incarnation, possibly on a worker thread
    // and possibly while the manager gate is held. Handlers may only queue work
    // (the coordinator queues ApplyIntegrityFailure on its UI dispatcher).
    internal event Action<string>? PackageIntegrityFailed;

    // Package file access for one root. Verified mode serves only inventory
    // members and returns exactly the buffer that hashed correctly, so callers
    // never parse or deliver bytes other than the checked ones. Disk mode keeps
    // the existing SafeFile behaviour for packages with no usable receipt
    // (review temp directories, local installs; sealed in Phase C).
    private sealed class PackageFiles(ExtensionManager owner,string root,ExtensionPackageIntegrity? integrity)
    {
        internal string Root {get;}=root;
        internal ExtensionPackageIntegrity? Integrity {get;}=integrity;
        private ExtensionPackageProvenance.TrustedInventory? Inventory=>Integrity?.Inventory;
        internal bool Verified=>Inventory!=null;

        private ExtensionPackageProvenance.TrustedMember Member(string relative,long maximum)
        {
            if(!Inventory!.Members.TryGetValue(relative,out var member) || member.Bytes>maximum)
                throw new InvalidDataException("Missing or oversized package resource: "+relative);
            return member;
        }
        // A listed member that is missing, linked or resized on disk is a
        // changed package, not an ordinary missing resource.
        private string DiskPath(string relative,long maximum)
        {
            try{return SafeFile(Root,relative,maximum);}
            catch(InvalidDataException missing){
                // File.Exists is also false when access is denied. Ask for the
                // reason: anything but a missing file stays an access error.
                try{_=File.GetAttributes(Path.Combine(Root,relative));return SafeFile(Root,relative,maximum);}
                catch(Exception error) when(!Verified && error is not UnauthorizedAccessException){throw missing;}
                catch(Exception error) when(error is FileNotFoundException or DirectoryNotFoundException){
                    // .NET and NTFS disagree on the case of some letters: if the
                    // listed name is still there, only the asked name is missing.
                    var listed=Inventory!.Members[relative].Path;
                    if(listed!=relative)
                        try{_=File.GetAttributes(Path.Combine(Root,listed));throw missing;}
                        catch(Exception gone) when(gone is FileNotFoundException or DirectoryNotFoundException){}
                    owner.MarkTampered(Integrity!);throw IntegrityFailure();
                }
                catch(InvalidDataException){owner.MarkTampered(Integrity!);throw IntegrityFailure();}
            }
        }
        // Existence/size check that replaces bare SafeFile probes.
        internal string Require(string relative,long maximum=MaximumFileBytes)
        {
            relative=Relative(relative);
            if(Verified)_=Member(relative,maximum);
            return DiskPath(relative,maximum);
        }
        internal byte[] Read(string relative,long maximum=MaximumFileBytes)
        {
            relative=Relative(relative);
            var member=Verified?Member(relative,maximum):null;
            var path=DiskPath(relative,maximum);
            using var input=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
            var expected=member?.Bytes??input.Length;
            if(expected>maximum)throw new InvalidDataException("Missing or oversized package resource: "+relative);
            var buffer=new byte[checked((int)expected)];var used=0;int read;
            while(used<buffer.Length && (read=input.Read(buffer,used,buffer.Length-used))!=0)used+=read;
            var grew=input.ReadByte()!=-1;
            return Accept(relative,member,buffer,used,grew);
        }
        internal async Task<byte[]> ReadAsync(string relative,long maximum,CancellationToken cancellation)
        {
            relative=Relative(relative);
            var member=Verified?Member(relative,maximum):null;
            var path=DiskPath(relative,maximum);
            await using var input=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read,64*1024,FileOptions.Asynchronous|FileOptions.SequentialScan);
            var expected=member?.Bytes??input.Length;
            if(expected>maximum)throw new InvalidDataException("Missing or oversized package resource: "+relative);
            var buffer=new byte[checked((int)expected)];var used=0;int read;
            while(used<buffer.Length && (read=await input.ReadAsync(buffer.AsMemory(used),cancellation).ConfigureAwait(false))!=0)used+=read;
            var probe=new byte[1];var grew=await input.ReadAsync(probe,cancellation).ConfigureAwait(false)!=0;
            cancellation.ThrowIfCancellationRequested();
            return Accept(relative,member,buffer,used,grew);
        }
        internal string ReadText(string relative,long maximum=MaximumFileBytes)=>Text(Read(relative,maximum));
        // Same decoding as File.ReadAllText (BOM detection, UTF-8 default).
        internal static string Text(byte[] bytes)
        {
            using var reader=new StreamReader(new MemoryStream(bytes,false),Encoding.UTF8,true);return reader.ReadToEnd();
        }
        internal bool DirectoryExists(string relative)
        {
            if(!Verified)return Directory.Exists(Path.Combine(Root,relative));
            var prefix=relative.TrimEnd('/')+"/";
            return Inventory!.Members.Keys.Any(path=>path.StartsWith(prefix,StringComparison.OrdinalIgnoreCase));
        }
        // Verified mode lists only directories that contain inventory members.
        internal string[] ChildDirectories(string relative)
        {
            var prefix=relative.TrimEnd('/')+"/";
            return Inventory!.Members.Keys.Where(path=>path.StartsWith(prefix,StringComparison.OrdinalIgnoreCase))
                .Select(path=>path[prefix.Length..]).Where(rest=>rest.Contains('/')).Select(rest=>rest[..rest.IndexOf('/')])
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        }
        private static string Relative(string relative)
        {
            relative=NormalizeResourcePath(relative);if(relative.Length==0)throw new InvalidDataException("A package file is required.");return relative;
        }
        private byte[] Accept(string relative,ExtensionPackageProvenance.TrustedMember? member,byte[] buffer,int used,bool grew)
        {
            if(member==null){
                if(used!=buffer.Length || grew)throw new InvalidDataException("Package resource changed while reading.");
                return buffer;
            }
            if(used!=member.Bytes || grew || Convert.ToHexStringLower(SHA256.HashData(buffer.AsSpan(0,used)))!=member.SHA256){
                owner.MarkTampered(Integrity!);
                throw IntegrityFailure();
            }
            return buffer;
        }
    }

    // Verified locale catalogs: locale names come from the sealed inventory, so
    // a directory planted after install is never listed or read.
    private sealed class LocaleFiles(PackageFiles files) : ExtensionLocaleCatalog.IFiles
    {
        public bool LocalesExist()=>files.DirectoryExists("_locales");
        public string[] LocaleNames()=>files.ChildDirectories("_locales");
        public byte[] ReadMessages(string locale,int maximum)=>files.Read("_locales/"+locale+"/messages.json",maximum);
    }

    private PackageFiles Files(string directory,string id)
    {
        if(IsId(id) && Path.GetFullPath(directory).Equals(Path.GetFullPath(PackagePath(id)),StringComparison.OrdinalIgnoreCase))
            return new(this,directory,CheckedIntegrity(id));
        return new(this,directory,null);
    }
    // A package installed from Firefox Add-ons must have a usable receipt. One
    // loaded from a file or folder has none and stays unsealed.
    private readonly HashSet<string> receiptRequired=new(StringComparer.Ordinal);
    private void RequireReceipt(string id){lock(integrityGate)receiptRequired.Add(id);}
    private bool RequiresReceipt(string id){lock(integrityGate)return receiptRequired.Contains(id);}
    private ExtensionPackageIntegrity? CheckedIntegrity(string id)
    {
        var value=Integrity(id);if(value?.Inventory==null && RequiresReceipt(id))throw new InvalidDataException(ReceiptMessage);return value;
    }
    private PackageFiles Files(InstalledExtension owner)=>Files(PackagePath(owner.Id),owner.Id);

    private ExtensionPackageIntegrity? Integrity(string id)
    {
        lock(integrityGate)if(integrity.TryGetValue(id,out var cached))return cached;
        // No receipt: a review/install directory before provenance is written,
        // or an unsealed local package. Not cached, so a later receipt is seen.
        if(!ExtensionPackageProvenance.HasReceipt(root,id))return null;
        ExtensionPackageIntegrity built;
        try{built=new(id,ExtensionPackageProvenance.LoadTrustedInventory(root,id));}
        catch(Exception error) when(error is InvalidDataException or UnauthorizedAccessException or CryptographicException or VaultDataException or JsonException or FileNotFoundException or DirectoryNotFoundException){
            // Same outcome as today's failed startup Verify: no native/public
            // identity. Transient IO errors are not cached and fail the read.
            Log.Write("Extension package receipt unavailable; package reads are unverified and native desktop access is denied.");
            built=new(id,null);
        }
        lock(integrityGate){if(integrity.TryGetValue(id,out var raced))return raced;integrity[id]=built;}
        return built;
    }
    // Receipt fingerprint when this parsed package is the sealed release and no
    // read has failed. Member bytes are checked when read, not here.
    private string? SealedFingerprint(InstalledExtension owner)
        =>!IsUnavailable(owner.Id) && Integrity(owner.Id) is {Tampered:false,Inventory:{} inventory} && inventory.SourceId==owner.SourceId && inventory.Release==owner.Version?inventory.Fingerprint:null;
    // Authority holds only while this session's reads of the package are checked
    // against the very receipt that granted it. Never touches the disk.
    private bool AuthorityVerified(NativeProvenanceAuthority authority)
        {lock(integrityGate)return !unavailablePackages.ContainsKey(authority.Owner.Id) && integrity.TryGetValue(authority.Owner.Id,out var value) && !value.Tampered && value.Inventory?.Fingerprint==authority.Fingerprint;}
    // A package first used without a receipt stays unsealed for the session, so
    // a receipt that appears later cannot vouch for code that already ran.
    private void PinIntegrity(string id){lock(integrityGate)integrity.TryAdd(id,new(id,null));}
    // One package that cannot be loaded must not take the others down. It is
    // non-runnable for the session but keeps its saved identity, intent and
    // permissions. It never holds navigation, also when it is a blocker.
    private readonly Dictionary<string,string> unavailablePackages=new(StringComparer.Ordinal); // Reason.
    private bool IsUnavailable(string id){lock(integrityGate)return unavailablePackages.ContainsKey(id);}
    private bool IsLeftOut(string id){lock(integrityGate)return unavailablePackages.GetValueOrDefault(id)==LimitReason;}
    // Marked, possibly not yet retired by the queued step.
    internal bool IsOutOfService(string id)=>IsTampered(id) || IsUnavailable(id);
    internal string OutOfServiceNotice
    {
        get{
            int count;bool blocker;
            lock(gate){
                var stopped=installed.Where(value=>wantedEnabled.GetValueOrDefault(value.Id) && value.Unsupported.Any(reason=>reason is IntegrityFailureReason or UnavailableReason or LimitReason or ReceiptReason or InstallStateReason)).ToArray();
                count=stopped.Length;blocker=stopped.Any(value=>IsBlockerOutOfService(value.Id));
            }
            return count==0?"":(count==1?"1 extension is not running"+(blocker?" and does not protect pages":""):count+" extensions are not running"+(blocker?". Pages are not fully protected":""))+". Open Extensions for details.";
        }
    }
    private string UnavailableText(string id){lock(integrityGate)return unavailablePackages.GetValueOrDefault(id) switch{LimitReason=>LimitMessage,ReceiptReason=>ReceiptMessage,InstallStateReason=>InstallStateMessage,_=>UnavailableMessage};}
    // For the blocker notice and the size only: a package that cannot be read
    // has no known optional declarations, so its saved grant still counts.
    // Grants nothing.
    private bool HoldPermission(InstalledExtension owner,string permission)
        =>HasPermission(owner,permission) || IsUnavailable(owner.Id) && optionalGrants.TryGetValue(owner.Id,out var saved) && saved.Permissions.Contains(permission,StringComparer.Ordinal);
    private static bool PackageFailure(Exception error)=>error is not (OperationCanceledException or OutOfMemoryException);
    // Antivirus, backup and indexing hold files briefly. The caller bounds the
    // total wait, which can be on the UI thread.
    private static bool SharingViolation(IOException error)=>(error.HResult&0xFFFF) is 32 or 33;
    private static T RetryShared<T>(Func<T> read,int retries)
    {
        while(true)try{return read();}catch(IOException error) when(retries>0 && SharingViolation(error)){retries--;Thread.Sleep(50);}
    }
    // The background page reads these files after the first tab exists. Found
    // changed or unreadable here, its package is out of service before that.
    // Files that a background page loads itself are checked when it loads them.
    private void RequireBackground(InstalledExtension package)
    {
        if(package.Background is not {} background)return;
        var files=Files(package);string[] names=background.Page is {} page?[page]:background.Scripts;
        foreach(var name in names.Distinct(StringComparer.OrdinalIgnoreCase))_=RetryShared(()=>files.Read(name),4);
    }
    // A private file that an admitted page of this package did not get: missing
    // (InvalidDataException) or unreadable. The second argument is the native page.
    // Raised on a worker thread. Handlers may only queue work.
    internal event Action<InstalledExtension,IntPtr,Exception>? PrivateResourceFailed;
    internal void ReportPrivateResourceFailed(InstalledExtension owner,IntPtr page,Exception error)=>PrivateResourceFailed?.Invoke(owner,page,error);
    internal void MarkUnreadable(InstalledExtension owner,Exception error)
        {lock(gate)if(installed.Any(value=>ReferenceEquals(value,owner)))MarkUnavailable(owner.Id,error);}
    private InstalledExtension Unavailable(InstalledExtension known,Exception error)
    {
        string reason;
        lock(integrityGate){
            reason=error is InstallStateException?InstallStateReason:error is InvalidDataException && receiptRequired.Contains(known.Id) && integrity.GetValueOrDefault(known.Id)?.Inventory==null?ReceiptReason:UnavailableReason;
            unavailablePackages.TryAdd(known.Id,reason);
        }
        Log.Write("Extension package unavailable type="+error.GetType().Name+" reason="+(reason==ReceiptReason?"receipt":reason==InstallStateReason?"settings":"files"));
        // Registry text is unchecked. Keep only what identifies the package and
        // a blocker; the next good manifest read rebuilds the rest.
        var package=known with {Name=known.Name??"Unavailable extension",Version=known.Version??"0",SourceId=known.SourceId??"",
            Permissions=(known.Permissions??[]).Where(value=>value!=null).ToArray(),HostPermissions=known.HostPermissions?.Where(value=>value!=null).ToArray(),
            ContentScripts=[],Action=null,Options=null,Enabled=false,Unsupported=[IsTampered(known.Id)?IntegrityFailureReason:reason]};
        lock(gate){
            nativeProvenance.Remove(known.Id);
            // Management listings of other extensions still need metadata.
            localizedManifests.TryAdd(known.Id,JsonSerializer.SerializeToElement(new {manifest_version=2,name=package.Name,version=package.Version}));
        }
        return package;
    }
    // Caller holds the manager gate.
    // A running package whose script cannot be read (locked or missing file)
    // becomes non-runnable for the session through the same queued step as a
    // changed one. Its other parts must not keep running without that script.
    private void MarkUnavailable(string id,Exception error,string reason=UnavailableReason)
    {
        lock(integrityGate)if(!unavailablePackages.TryAdd(id,reason))return;
        Log.Write("Extension package unavailable ordinal="+installed.FindIndex(entry=>entry.Id==id)+" type="+error.GetType().Name+" reason="+(reason==LimitReason?"limit":"files"));
        try{PackageIntegrityFailed?.Invoke(id);}catch(Exception failure){Log.Write("Extension package integrity notification: "+failure.GetType().Name);}
    }
    private InstalledExtension Retired(InstalledExtension value)
    {
        string? reason;lock(integrityGate)unavailablePackages.TryGetValue(value.Id,out reason);
        if(IsTampered(value.Id))reason=IntegrityFailureReason;reason??=UnavailableReason;
        return value.Unsupported.Contains(reason,StringComparer.Ordinal)?value:value with {Enabled=false,Unsupported=[..value.Unsupported,reason]};
    }
    private bool IsTampered(string id){lock(integrityGate)return integrity.TryGetValue(id,out var value) && value.Tampered;}
    private void ForgetIntegrity(string id){lock(integrityGate){integrity.Remove(id);receiptRequired.Remove(id);}}

    // Fail closed (D108). Immediate, on any thread: authority checks deny native
    // messaging and public identity. Queued UI step (ApplyIntegrityFailure):
    // the package becomes non-runnable through the shared
    // Enabled && Unsupported.Length==0 authority test, and Changed drops its
    // scripts, rules and background. The user's enable intent is unchanged.
    private void MarkTampered(ExtensionPackageIntegrity value)
    {
        if(!value.TrySetTampered())return;
        int ordinal;lock(gate)ordinal=installed.FindIndex(entry=>entry.Id==value.Id);
        Log.Write("Extension package integrity failed ordinal="+ordinal);
        try{PackageIntegrityFailed?.Invoke(value.Id);}catch(Exception error){Log.Write("Extension package integrity notification: "+error.GetType().Name);}
    }
    // Byte check for readers that keep their own open/decode path (CSS).
    // Unlisted members are unavailable, not tampered.
    private void RequireVerifiedBytes(string id,string relative,ReadOnlySpan<byte> bytes)
    {
        var value=CheckedIntegrity(id);if(value?.Inventory==null)return;
        if(!value.Inventory.Members.TryGetValue(relative,out var member))throw new InvalidDataException("Missing package resource: "+relative);
        if(bytes.Length!=member.Bytes || Convert.ToHexStringLower(SHA256.HashData(bytes))!=member.SHA256){
            MarkTampered(value);throw IntegrityFailure();
        }
    }
    // Runs on the coordinator's UI dispatcher. During the startup registry or
    // capability batch the package identity must not change under the batch's
    // reference checks; publication re-parses every manifest and ReadManifest
    // adds the integrity reason then.
    internal void ApplyIntegrityFailure(string id)
    {
        var changed=false;
        lock(gate){
            if(startupCapabilityBatch!=null || startupRegistryVerification!=null || !IsTampered(id) && !IsUnavailable(id))return;
            var index=installed.FindIndex(entry=>entry.Id==id);if(index<0)return;
            var old=installed[index];var retired=Retired(old);if(ReferenceEquals(old,retired))return;
            // Nothing is written to the package here, so a failure to end its
            // contracts must not keep it running. Their file reads are closed
            // even when ending them throws.
            try{PackageMutating?.Invoke(old);}catch(Exception error) when(PackageFailure(error)){Log.Write("Extension package retirement contract: "+error.GetType().Name);}
            installed[index]=retired;
            nativeProvenance.Remove(id);RemoveContentScriptExtension(id);RevokeActiveTab(id);changed=true;
        }
        if(changed)RaiseChanged();
    }
    internal string PackageFailureDescription(InstalledExtension entry)
        =>entry.Unsupported.Contains(IntegrityFailureReason,StringComparer.Ordinal)?IntegrityFailureMessage
            :entry.Unsupported.Contains(ReceiptReason,StringComparer.Ordinal)?ReceiptMessage
            :entry.Unsupported.Contains(LimitReason,StringComparer.Ordinal)?LimitMessage
            :entry.Unsupported.Contains(InstallStateReason,StringComparer.Ordinal)?InstallStateMessage
            :entry.Unsupported.Contains(UnavailableReason,StringComparer.Ordinal)?UnavailableMessage:"";
    // The switch shows saved intent, not runnable state, so a package that
    // cannot run can always be turned off.
    internal (bool On,bool CanChange) EnableSwitch(InstalledExtension entry)
        {lock(gate){var wanted=wantedEnabled.GetValueOrDefault(entry.Id);return (wanted,wanted || entry.Unsupported.Length==0);}}
}
