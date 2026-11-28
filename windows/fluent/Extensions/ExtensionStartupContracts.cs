using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace SakerBrowser.Extensions;

// A coordinator-owned epoch lease, never an extension-supplied readiness flag.
// Unknown/pending/failed proofs keep the historical before-request contract.
internal sealed class ExtensionStartupContracts : IDisposable
{
    internal const string StrictEvent="onBeforeRequest",AuthEvent="onAuthRequired";
    internal sealed class Acquisition : IDisposable
    {
        private readonly object gate=new();
        private List<IDisposable>? held=[];
        internal bool IsDisposed {get{lock(gate)return held==null;}}
        internal void Hold(IDisposable resource)
        {
            lock(gate){if(held!=null){held.Add(resource);return;}}
            resource.Dispose();throw new OperationCanceledException();
        }
        public void Dispose()
        {
            List<IDisposable>? release;lock(gate){release=held;held=null;}
            if(release!=null)for(var index=release.Count-1;index>=0;index--)try{release[index].Dispose();}catch{/* Continue releasing the remaining read leases. */}
        }
    }
    private sealed class Entry(InstalledExtension owner,string epoch)
    {
        internal readonly InstalledExtension Owner=owner;
        internal readonly string Epoch=epoch;
        internal readonly CancellationTokenSource Cancellation=new();
        internal readonly Acquisition Reads=new();
        internal Func<bool>? ProofCurrent;
        internal int Diagnostics;
    }
    private readonly object gate=new();
    private readonly Dictionary<string,Entry> entries=new(StringComparer.Ordinal);
    private readonly Func<InstalledExtension,string,bool> current;
    private readonly Func<InstalledExtension,Acquisition,CancellationToken,Task<Func<bool>?>> acquire;
    private readonly Func<Action,bool> post;
    private readonly Action<InstalledExtension,string> changed;
    private readonly Action<string> log;
    private static int diagnosticCount;
    private bool disposed;
    internal ExtensionStartupContracts(Func<InstalledExtension,string,bool> current,
        Func<InstalledExtension,Acquisition,CancellationToken,Task<Func<bool>?>> acquire,
        Func<Action,bool> post,Action<InstalledExtension,string> changed,Action<string> log)
        {this.current=current;this.acquire=acquire;this.post=post;this.changed=changed;this.log=log;}
    internal static bool CatalogCandidate(InstalledExtension owner)=>
        owner.SourceId=="{d634138d-c276-4fc8-924b-40a0ea21d284}" && owner.Version=="8.12.41.1"
        || owner.SourceId=="auth-only-startup-v1@example.invalid" && owner.Version=="1.0";
    private void Diagnostic(Entry entry,int bit,string value)
    {
        lock(gate){if((entry.Diagnostics&bit)!=0)return;entry.Diagnostics|=bit;}
        try{if(Interlocked.Increment(ref diagnosticCount)<=32)post(()=>log(value));}catch{/* Fixed diagnostics cannot alter proof ownership. */}
    }
    internal string Expected(InstalledExtension owner,string epoch)
    {
        Entry? entry;lock(gate){if(disposed || !entries.TryGetValue(owner.Id,out entry) || !ReferenceEquals(entry.Owner,owner) || entry.Epoch!=epoch || entry.Reads.IsDisposed || entry.Cancellation.IsCancellationRequested || entry.ProofCurrent==null)return StrictEvent;}
        try{
            var approved=current(owner,epoch) && entry.ProofCurrent();
            lock(gate)return approved && !disposed && entries.TryGetValue(owner.Id,out var found) && ReferenceEquals(found,entry)
                && !entry.Reads.IsDisposed && !entry.Cancellation.IsCancellationRequested?AuthEvent:StrictEvent;
        }catch{return StrictEvent;}
    }
    internal void Begin(InstalledExtension owner,string epoch)
    {
        Entry entry;Entry? prior;
        lock(gate){if(disposed)return;entries.TryGetValue(owner.Id,out prior);if(prior!=null && ReferenceEquals(prior.Owner,owner) && prior.Epoch==epoch)return;entry=new(owner,epoch);entries[owner.Id]=entry;}
        if(prior!=null)Release(prior);
        if(!CatalogCandidate(owner)){Diagnostic(entry,1,"Extension startup contract v1 state=strict-default");return;}
        Diagnostic(entry,2,"Extension startup contract v1 state=pending");
        _=Task.Run(()=>Acquire(entry));
    }
    private async Task Acquire(Entry entry)
    {
        Func<bool>? proof=null;
        try{
            proof=await acquire(entry.Owner,entry.Reads,entry.Cancellation.Token).ConfigureAwait(false);
            entry.Cancellation.Token.ThrowIfCancellationRequested();
            var result=proof;
            if(post(()=>Complete(entry,result)))return;
        }catch{/* Missing/changed/unverified packages never relax the contract. */}
        entry.Reads.Dispose();
        if(!entry.Cancellation.IsCancellationRequested)post(()=>Failed(entry));
    }
    private void Complete(Entry entry,Func<bool>? proof)
    {
        bool publish;
        lock(gate)publish=!disposed && entries.TryGetValue(entry.Owner.Id,out var found) && ReferenceEquals(found,entry)
            && !entry.Cancellation.IsCancellationRequested && !entry.Reads.IsDisposed;
        try{publish=publish && proof!=null && current(entry.Owner,entry.Epoch) && proof();}catch{publish=false;}
        if(!publish){entry.Reads.Dispose();Failed(entry);return;}
        lock(gate){if(disposed || !entries.TryGetValue(entry.Owner.Id,out var found) || !ReferenceEquals(found,entry) || entry.Cancellation.IsCancellationRequested){entry.Reads.Dispose();return;}entry.ProofCurrent=proof;}
        Diagnostic(entry,4,"Extension startup contract v1 state=auth-verified");
        changed(entry.Owner,entry.Epoch);
    }
    private void Failed(Entry entry)
    {
        lock(gate){if(disposed || !entries.TryGetValue(entry.Owner.Id,out var found) || !ReferenceEquals(found,entry) || entry.Cancellation.IsCancellationRequested)return;entry.ProofCurrent=null;}
        Diagnostic(entry,8,"Extension startup contract v1 state=proof-failed");
    }
    // Safe under the manager's pre-mutation lock: no manager call, UI wait or
    // verification occurs. Cancel first, synchronously release all acquired reads.
    internal void Retire(string id,string? epoch=null,InstalledExtension? owner=null)
    {
        Entry? entry;lock(gate){if(!entries.TryGetValue(id,out entry) || epoch!=null && entry.Epoch!=epoch || owner!=null && !ReferenceEquals(entry.Owner,owner))return;entries.Remove(id);entry.ProofCurrent=null;}
        Release(entry);
    }
    private void Release(Entry entry)
    {
        try{entry.Cancellation.Cancel();}
        // Close policy before OS handle cleanup; cleanup still completes before
        // the manager pre-mutation callback returns. No task/UI wait is added.
        finally{try{changed(entry.Owner,entry.Epoch);}
        finally{entry.Reads.Dispose();Diagnostic(entry,16,"Extension startup contract v1 state=revoked");}}
    }
    internal void InvalidateAll()
    {
        string[] ids;lock(gate)ids=entries.Keys.ToArray();Exception? first=null;
        foreach(var id in ids)try{Retire(id);}catch(Exception error){first??=error;}
        if(first!=null)System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
    }
    public void Dispose(){lock(gate){if(disposed)return;disposed=true;}InvalidateAll();}
}

// Read-only user-package counterpart of ProtectedEntryFiles' relative-handle
// mechanics. It deliberately does not import that helper's Administrators ACL
// policy. Ancestors allow writes but no deletion; package directories/files do
// not allow write/delete sharing. Every opened handle joins acquisition at once.
// This retains the verified original bytes and directory names, not a namespace
// ACL: Windows permits adding new children. Inventory is rechecked at grant;
// arbitrary same-user filesystem additions after that are outside this proof.
internal sealed class ExtensionStartupPackageReads
{
    private readonly ExtensionStartupContracts.Acquisition acquisition;
    private readonly string root;
    private readonly Dictionary<string,SafeFileHandle> files=new(StringComparer.Ordinal);
    private readonly Dictionary<string,SafeFileHandle> directories=new(StringComparer.Ordinal);
    private readonly string[] inventory;
    internal int FileCount=>files.Count;
    internal int DirectoryCount=>directories.Count;
    internal ExtensionStartupPackageReads(string path,ExtensionStartupContracts.Acquisition acquisition,CancellationToken cancellation)
    {
        this.acquisition=acquisition;root=Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        ExtensionStoreService.PlainPath(root);
        var volume=Path.GetPathRoot(root)!;Need(volume.Length==3 && char.IsAsciiLetter(volume[0]) && volume[1]==':' && volume[2]=='\\');
        var parent=CreateFileW(volume,0x00120080,3,IntPtr.Zero,3,0x02200000,IntPtr.Zero);
        if(parent.IsInvalid){parent.Dispose();throw new IOException("Startup package volume unavailable.");}
        acquisition.Hold(parent);Check(parent,volume,true);
        var components=root[volume.Length..].Split('\\');var current=volume;
        for(var index=0;index<components.Length;index++){
            cancellation.ThrowIfCancellationRequested();current=Path.Combine(current,components[index]);
            parent=Open(parent,components[index],current,true,index==components.Length-1?1u:3u,cancellation);
        }
        directories.Add("",parent);var seen=new HashSet<string>(StringComparer.OrdinalIgnoreCase);var paths=new List<string>();
        void Walk(string relative,int depth){
            cancellation.ThrowIfCancellationRequested();Need(depth<=128 && directories.Count<=8192);
            var directory=relative.Length==0?root:Path.Combine(root,relative.Replace('/','\\'));
            foreach(var child in Directory.EnumerateFileSystemEntries(directory)){
                cancellation.ThrowIfCancellationRequested();var name=Path.GetFileName(child);Validate(name);Need(!name.Contains('/'));
                var member=relative.Length==0?name:relative+"/"+name;Need(seen.Add(member));paths.Add(member);Need(paths.Count<=10240);
                var isDirectory=Directory.Exists(child);var handle=Open(directories[relative],name,child,isDirectory,1,cancellation);
                if(isDirectory){directories.Add(member,handle);Walk(member,depth+1);}else{Need(files.Count<2048);files.Add(member,handle);}
            }
        }
        Walk("",0);inventory=paths.OrderBy(value=>value,StringComparer.Ordinal).ToArray();
    }
    internal bool Current=>!acquisition.IsDisposed;
    internal void RequireInventoryUnchanged(CancellationToken cancellation)
    {
        var now=new List<string>();
        foreach(var directory in directories.Keys){
            cancellation.ThrowIfCancellationRequested();
            var path=directory.Length==0?root:Path.Combine(root,directory.Replace('/','\\'));
            foreach(var child in Directory.EnumerateFileSystemEntries(path)){
                var name=Path.GetFileName(child);Validate(name);now.Add(directory.Length==0?name:directory+"/"+name);Need(now.Count<=10240);
            }
        }
        Need(now.OrderBy(value=>value,StringComparer.Ordinal).SequenceEqual(inventory,StringComparer.Ordinal));
    }
    internal void RequireFile(string member,long bytes,string digest,CancellationToken cancellation)
    {
        Need(files.TryGetValue(member,out var file) && RandomAccess.GetLength(file)==bytes);
        using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);var buffer=new byte[65536];long offset=0;int count;
        while((count=RandomAccess.Read(file!,buffer,offset))!=0){cancellation.ThrowIfCancellationRequested();hash.AppendData(buffer,0,count);offset+=count;Need(offset<=bytes);}
        cancellation.ThrowIfCancellationRequested();Need(offset==bytes && RandomAccess.GetLength(file!)==bytes && Convert.ToHexStringLower(hash.GetHashAndReset())==digest);
    }
    private SafeFileHandle Open(SafeFileHandle parent,string name,string expected,bool directory,uint share,CancellationToken cancellation)
    {
        Validate(name);Need(!name.Contains('/'));cancellation.ThrowIfCancellationRequested();
        IntPtr text=Marshal.StringToHGlobalUni(name),unicodePointer=IntPtr.Zero;var added=false;
        try{
            var unicode=new UnicodeString{Length=checked((ushort)(name.Length*2)),MaximumLength=checked((ushort)((name.Length+1)*2)),Buffer=text};
            unicodePointer=Marshal.AllocHGlobal(Marshal.SizeOf<UnicodeString>());Marshal.StructureToPtr(unicode,unicodePointer,false);
            parent.DangerousAddRef(ref added);
            var attributes=new ObjectAttributes{Length=Marshal.SizeOf<ObjectAttributes>(),RootDirectory=parent.DangerousGetHandle(),ObjectName=unicodePointer,Attributes=0x40};
            var status=NtCreateFile(out var file,0x00120081,ref attributes,out _,IntPtr.Zero,0,share,1,0x00200020u|(directory?1u:0x40u),IntPtr.Zero,0);
            if(status<0){file?.Dispose();throw new IOException("Startup package component unavailable.");}
            acquisition.Hold(file);Check(file,expected,directory);cancellation.ThrowIfCancellationRequested();return file;
        }finally{if(added)parent.DangerousRelease();if(unicodePointer!=IntPtr.Zero)Marshal.FreeHGlobal(unicodePointer);Marshal.FreeHGlobal(text);}
    }
    private static void Check(SafeFileHandle file,string expected,bool directory)
    {
        Need(GetFileInformationByHandle(file,out var info));Need((info.Attributes&0x400)==0 && ((info.Attributes&0x10)!=0)==directory && (directory || info.Links==1));
        var buffer=new char[32768];var count=GetFinalPathNameByHandleW(file,buffer,(uint)buffer.Length,0);Need(count>0 && count<buffer.Length);
        var actual=new string(buffer,0,(int)count);Need(actual.StartsWith(@"\\?\",StringComparison.Ordinal) && !actual.StartsWith(@"\\?\UNC\",StringComparison.OrdinalIgnoreCase)
            && Path.TrimEndingDirectorySeparator(actual[4..]).Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(expected)),StringComparison.OrdinalIgnoreCase));
    }
    private static void Validate(string relative)
    {
        Need(relative.Length is >0 and <=2048 && !relative.Any(c=>c<32 || "\\:*?\"<>|".Contains(c)));
        foreach(var part in relative.Split('/')){
            Need(part is not "" and not "." and not ".." && !part.EndsWith('.') && !part.EndsWith(' '));
            var stem=part.Split('.')[0];Need(!new[]{"CON","PRN","AUX","NUL"}.Contains(stem,StringComparer.OrdinalIgnoreCase)
                && !(stem.Length==4 && (stem.StartsWith("COM",StringComparison.OrdinalIgnoreCase)||stem.StartsWith("LPT",StringComparison.OrdinalIgnoreCase)) && stem[3] is >= '1' and <= '9'));
        }
    }
    private static void Need(bool value){if(!value)throw new InvalidDataException("Startup package read proof differs.");}
    [StructLayout(LayoutKind.Sequential)] private struct UnicodeString {internal ushort Length,MaximumLength;internal IntPtr Buffer;}
    [StructLayout(LayoutKind.Sequential)] private struct ObjectAttributes {internal int Length;internal IntPtr RootDirectory,ObjectName;internal uint Attributes;internal IntPtr SecurityDescriptor,SecurityQualityOfService;}
    [StructLayout(LayoutKind.Sequential)] private struct IoStatus {internal IntPtr Status,Information;}
    [StructLayout(LayoutKind.Sequential)] private struct FileInformation {internal uint Attributes;internal System.Runtime.InteropServices.ComTypes.FILETIME Creation,Access,Write;internal uint Volume,SizeHigh,SizeLow,Links,IndexHigh,IndexLow;}
    [DllImport("ntdll.dll")] private static extern int NtCreateFile(out SafeFileHandle file,uint access,ref ObjectAttributes attributes,out IoStatus status,IntPtr allocation,uint attributes2,uint share,uint disposition,uint options,IntPtr ea,uint eaLength);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)] private static extern SafeFileHandle CreateFileW(string name,uint access,uint share,IntPtr security,uint disposition,uint flags,IntPtr template);
    [DllImport("kernel32.dll",SetLastError=true)] private static extern bool GetFileInformationByHandle(SafeFileHandle file,out FileInformation information);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)] private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file,char[] buffer,uint count,uint flags);
}

internal sealed partial class ExtensionRuntimeCoordinator
{
    private readonly ExtensionStartupContracts startupContracts;
    private int startupContractReconcileQueued;
    private string ExpectedStartupEvent(InstalledExtension owner,string epoch)=>startupContracts.Expected(owner,epoch);
    private bool StartupContractCurrent(InstalledExtension owner,string epoch)=>!disposed && bridge.CreationWorkIsCurrent
        && manager.StartupBlockingRequirements.Any(value=>ReferenceEquals(value,owner))
        && manager.Installed.Any(value=>ReferenceEquals(value,owner) && value.Enabled && value.Unsupported.Length==0)
        && backgrounds.TryGetValue(owner.Id,out var background) && ReferenceEquals(background.Package,owner) && background.Epoch==epoch;
    private void StartupContractChanged(InstalledExtension owner,string epoch)
    {
        // Also runs during the manager's pre-mutation lock. No manager calls or
        // UI waits here: close using captured identity, then defer fresh lookup.
        startupProtection.BlockingListenerPublished(owner,epoch,false);
        if(disposed || Interlocked.Exchange(ref startupContractReconcileQueued,1)!=0)return;
        if(!TryQueueCreationWork(()=>{Volatile.Write(ref startupContractReconcileQueued,0);RefreshStartupContracts();PublishWebRequestInterests();},()=>Volatile.Write(ref startupContractReconcileQueued,0)))Volatile.Write(ref startupContractReconcileQueued,0);
    }
    private void RefreshStartupContracts()
    {
        foreach(var background in backgrounds.Values.ToArray())if(StartupContractCurrent(background.Package,background.Epoch))startupContracts.Begin(background.Package,background.Epoch);
    }
    private void StartupPackageMutating(InstalledExtension owner)=>startupContracts.Retire(owner.Id,owner:owner);
    private void StartupContractPermissionsChanged(InstalledExtension owner,ExtensionPermissionSet _,bool __)=>startupContracts.Retire(owner.Id,owner:owner);
    private async Task<Func<bool>?> AcquireStartupContract(InstalledExtension owner,ExtensionStartupContracts.Acquisition reads,CancellationToken cancellation)
    {
        if(!ExtensionStartupContracts.CatalogCandidate(owner))return null;
        if(owner.Id.Length!=32 || owner.Id.Any(c=>c is not (>= '0' and <= '9') and not (>= 'a' and <= 'f')))return null;
        var package=Path.Combine(manager.ProfileRoot,"packages",owner.Id);
        // Begin runs this delegate in Task.Run; directory enumeration/hash work
        // and the reused AMO verification never run on the browser dispatcher.
        if(owner.SourceId=="auth-only-startup-v1@example.invalid" && owner.Version=="1.0"){
            var tree=new ExtensionStartupPackageReads(package,reads,cancellation);
            // Exact reviewed owned-XPI ca839238… uncompressed closure, not AMO
            // or nativeMessaging authority. No identity-only local exemption.
            if(tree.FileCount!=3 || tree.DirectoryCount!=1)return null;
            tree.RequireFile("background.html",192,"7bcb7b969c428e5c73fa831257c7fe76304ca3a1c50776fb0c583a34247c7015",cancellation);
            tree.RequireFile("background.js",309,"8b46d4ffd8c1fe4be8d4c04f6f30c4563aec6cd68ed2236007d8b99d8732380f",cancellation);
            tree.RequireFile("manifest.json",565,"6debdad62411544f2e4a00487f81ed682d9525fd743696465079cf8e7f45f20c",cancellation);
            tree.RequireInventoryUnchanged(cancellation);return ()=>tree.Current;
        }
        var review=manager.CaptureNativeMessagingProvenance(owner);
        using var tracking=ExtensionPackageProvenance.TrackVerificationReads(reads.Hold);
        var verified=await manager.AcquireNativeMessagingProvenance(owner,review,cancellation).ConfigureAwait(false);reads.Hold(verified);
        if(verified.ArchiveSHA256!="6b00acff73253865303af49e99329245a940348484cbd931ea39f9fa215134f5")return null;
        // Background code for this archive is delivered only through verified
        // reads; a failed read makes the provenance check below false.
        cancellation.ThrowIfCancellationRequested();
        return ()=>!reads.IsDisposed && manager.NativeMessagingProvenanceCurrent(owner,review);
    }
}
