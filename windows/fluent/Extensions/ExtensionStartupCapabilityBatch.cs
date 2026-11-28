namespace SakerBrowser.Extensions;

internal sealed partial class ExtensionManager
{
    private StartupCapabilityBatch? startupCapabilityBatch;

    private StartupRegistryVerification? startupRegistryVerification;

    // Only the opt-in initial registry worker mints this transaction. Sealed
    // packages retain their provenance handles; their member bytes are checked
    // by every read instead of a whole-tree lease (D108 Phase B). Packages with
    // no usable inventory keep the tree lease. Ownership transfers once; no
    // thread-affine lock is retained.
    internal sealed class StartupRegistryVerification : IDisposable
    {
        private readonly ExtensionManager owner;
        private readonly object ownership=new();
        private readonly CancellationToken cancellation;
        private CancellationTokenRegistration cancellationRegistration;
        private readonly InstalledExtension[] packages;
        private readonly ExtensionPackageProvenance.TrustedInventory?[] inventories;
        private readonly string?[] fingerprints;
        private readonly bool[] receipts,enabled,unavailable;
        private readonly ExtensionStartupContracts.Acquisition?[] acquisitions;
        private readonly ExtensionStartupPackageReads?[] packageReads,provenanceReads;
        private readonly ExtensionLocaleCatalog?[] catalogs;
        private readonly System.Text.Json.JsonElement[] manifests;
        private readonly string[][] permissions,hosts,optionalPermissions,optionalHosts;
        private long generation;
        private bool sealedInputs;
        // 0 owns resources, 1 transferred to preparation, 2 retired.
        private int state;
        internal StartupRegistryVerification(ExtensionManager owner,int count,CancellationToken cancellation)
        {
            if(count is <0 or >64)throw new InvalidDataException("Invalid startup package count.");
            this.owner=owner;this.cancellation=cancellation;
            packages=new InstalledExtension[count];inventories=new ExtensionPackageProvenance.TrustedInventory?[count];fingerprints=new string?[count];
            receipts=new bool[count];enabled=new bool[count];unavailable=new bool[count];
            acquisitions=new ExtensionStartupContracts.Acquisition?[count];
            packageReads=new ExtensionStartupPackageReads?[count];provenanceReads=new ExtensionStartupPackageReads?[count];
            catalogs=new ExtensionLocaleCatalog?[count];manifests=new System.Text.Json.JsonElement[count];
            permissions=new string[count][];hosts=new string[count][];optionalPermissions=new string[count][];optionalHosts=new string[count][];
            cancellationRegistration=cancellation.Register(DisposeReads);
        }
        internal void AcquireBeforeParse(int index,string id,string path)
        {
            cancellation.ThrowIfCancellationRequested();
            var acquisition=new ExtensionStartupContracts.Acquisition();
            lock(ownership){
                if(state!=0 || sealedInputs || index<0 || index>=packages.Length || acquisitions[index]!=null){acquisition.Dispose();throw new InvalidOperationException("The initial startup acquisition was retired.");}
                acquisitions[index]=acquisition;
            }
            var directory=ExtensionPackageProvenance.DirectoryFor(owner.root,id);
            receipts[index]=File.Exists(Path.Combine(directory,"receipt.dpapi"));
            if(receipts[index]){
                // Hold the receipt, inventory and archive before they are read.
                using(StartupWorkDiagnostics.MeasureRegistry(StartupWorkDiagnostics.RegistryStep.ProvenanceLease))
                    provenanceReads[index]=new ExtensionStartupPackageReads(directory,acquisition,cancellation);
                inventories[index]=owner.CheckedIntegrity(id)?.Inventory;
                cancellation.ThrowIfCancellationRequested();
            }
            else _=owner.CheckedIntegrity(id);
            if(inventories[index]!=null)return;
            using(StartupWorkDiagnostics.MeasureRegistry(StartupWorkDiagnostics.RegistryStep.PackageLease))
                packageReads[index]=new ExtensionStartupPackageReads(path,acquisition,cancellation);
        }
        internal void VerifyParsed(int index,InstalledExtension package)
        {
            cancellation.ThrowIfCancellationRequested();
            var acquisition=acquisitions[index]??throw new InvalidOperationException("A complete startup package lease is required.");
            if(acquisition.IsDisposed || !Protected(index))throw new OperationCanceledException("The initial package lease was retired.");
            catalogs[index]=owner.localeCatalogs[package.Id];manifests[index]=owner.localizedManifests[package.Id];Record(index,package);
            owner.nativeProvenance.Remove(package.Id);
            if(receipts[index]){
                fingerprints[index]=owner.SealedFingerprint(package);
                if(fingerprints[index] is {} fingerprint)owner.nativeProvenance[package.Id]=new(package,fingerprint);
                else Log.Write("Extension package provenance unavailable; public identity and native desktop access denied.");
            }
            using(StartupWorkDiagnostics.MeasureRegistry(StartupWorkDiagnostics.RegistryStep.NamespaceCheck))
                RequireInventory(index,cancellation);
        }
        private void Record(int index,InstalledExtension package)
        {
            packages[index]=package;
            permissions[index]=package.Permissions.ToArray();hosts[index]=(package.HostPermissions??[]).ToArray();
            optionalPermissions[index]=(package.OptionalPermissions??[]).ToArray();optionalHosts[index]=(package.OptionalHostPermissions??[]).ToArray();
        }
        // The package failed to load and is already non-runnable: release its
        // handles and keep only its identity. It can never gain authority here.
        internal void MarkUnavailable(int index,InstalledExtension package)
        {
            acquisitions[index]?.Dispose();
            inventories[index]=null;fingerprints[index]=null;packageReads[index]=null;provenanceReads[index]=null;
            unavailable[index]=true;receipts[index]=true;Record(index,package);
        }
        internal void Seal()
        {
            cancellation.ThrowIfCancellationRequested();
            lock(ownership){
                if(state!=0 || sealedInputs || owner.installed.Count!=packages.Length
                    || owner.installed.Where((value,index)=>!ReferenceEquals(value,packages[index])).Any())
                    throw new InvalidOperationException("The initial startup package incarnation changed.");
                generation=owner.styleReadGeneration;
                for(var index=0;index<packages.Length;index++)enabled[index]=owner.wantedEnabled.GetValueOrDefault(packages[index].Id);
                sealedInputs=true;
            }
        }
        internal void RequireCurrent(ExtensionManager expected,InstalledExtension[] expectedPackages,long expectedGeneration,bool[] expectedEnabled)
        {
            lock(ownership){
                if(state!=0 || !sealedInputs || !ReferenceEquals(owner,expected) || generation!=expectedGeneration
                    || expectedPackages.Length!=packages.Length || expectedEnabled.Length!=enabled.Length
                    || expectedPackages.Where((value,index)=>!ReferenceEquals(value,packages[index]) || expectedEnabled[index]!=enabled[index]).Any())
                    throw new InvalidOperationException("The retained startup registry transaction changed.");
            }
            for(var index=0;index<packages.Length;index++)RequireBeforeParse(expected,index,packages[index]);
        }
        internal void RequireBeforeParse(ExtensionManager expected,int index,InstalledExtension previous)
        {
            if(!ReferenceEquals(owner,expected) || index<0 || index>=packages.Length || !ReferenceEquals(packages[index],previous)
                || !unavailable[index] && (acquisitions[index]?.IsDisposed!=false || !ReferenceEquals(owner.localeCatalogs.GetValueOrDefault(previous.Id),catalogs[index])
                || !owner.localizedManifests.TryGetValue(previous.Id,out var manifest) || !manifest.Equals(manifests[index])))
                throw new InvalidOperationException("The retained startup package parse changed.");
            RequirePermissions(index,previous);
        }
        internal void RequirePermissions(int index,InstalledExtension current)
        {
            var previous=packages[index];
            if(current.Id!=previous.Id || current.SourceId!=previous.SourceId || current.Version!=previous.Version
                || !current.Permissions.SequenceEqual(permissions[index],StringComparer.Ordinal)
                || !(current.HostPermissions??[]).SequenceEqual(hosts[index],StringComparer.Ordinal)
                || !(current.OptionalPermissions??[]).SequenceEqual(optionalPermissions[index],StringComparer.Ordinal)
                || !(current.OptionalHostPermissions??[]).SequenceEqual(optionalHosts[index],StringComparer.Ordinal))
                throw new InvalidOperationException("The retained startup permission declarations changed.");
        }
        // A sealed package is protected by its inventory and held provenance;
        // any other package needs its tree lease.
        private bool Protected(int index)=>inventories[index]!=null?provenanceReads[index]!=null:packageReads[index]!=null;
        internal void RequireInventory(int index,CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if(unavailable[index])return;
            if(acquisitions[index]?.IsDisposed!=false || !Protected(index))throw new OperationCanceledException("The startup package read lease was retired.");
            packageReads[index]?.RequireInventoryUnchanged(token);provenanceReads[index]?.RequireInventoryUnchanged(token);
            if(!receipts[index] && File.Exists(Path.Combine(ExtensionPackageProvenance.DirectoryFor(owner.root,packages[index].Id),"receipt.dpapi")))
                throw new InvalidOperationException("A startup provenance receipt appeared after initial verification.");
        }
        internal StartupProvenancePreparation Prepare(StartupCapabilityBatch batch,CancellationToken token)
        {
            for(var index=0;index<packages.Length;index++)
                try{RequireInventory(index,token);}
                catch(InvalidDataException error){
                    // A held package or provenance tree that changed since the
                    // load (R2) puts only that package out of service: it gets
                    // no authority and is published retired.
                    MarkUnavailable(index,packages[index]);
                    lock(owner.integrityGate)owner.unavailablePackages.TryAdd(packages[index].Id,UnavailableReason);
                    Log.Write("Extension package unavailable ordinal="+index+" type="+error.GetType().Name+" reason=files");
                }
            token.ThrowIfCancellationRequested();
            // Never wait for a cancellation callback while holding ownership.
            cancellationRegistration.Dispose();
            lock(ownership){if(state!=0 || !sealedInputs)throw new OperationCanceledException("The startup registry transaction was retired.");state=1;}
            try{return new(owner,batch,packages,fingerprints,receipts,acquisitions,provenanceReads,token,this);}
            catch{foreach(var acquisition in acquisitions)acquisition?.Dispose();throw;}
        }
        private void DisposeReads()
        {
            ExtensionStartupContracts.Acquisition?[] release;
            lock(ownership){if(state!=0)return;state=2;release=acquisitions.ToArray();}
            foreach(var acquisition in release)acquisition?.Dispose();
        }
        public void Dispose(){cancellationRegistration.Dispose();DisposeReads();}
    }
    internal void RetireStartupRegistryVerification()=>Interlocked.Exchange(ref startupRegistryVerification,null)?.Dispose();


    // Only the unpublished startup manager may collect provider capabilities.
    // Fresh provenance reads may run before host construction on a worker.
    // Complete keeps capability-dependent parsing and publication on the UI;
    // an incomplete scope only aborts. Runtime reconfiguration is unchanged.
    internal StartupCapabilityBatch BeginStartupCapabilityBatch()
    {
        lock(gate){
            if(startupCapabilityBatch!=null || runtimeCapabilities.Count!=0 || styleReadGeneration!=0)
                throw new InvalidOperationException("Capability batching requires an unconfigured startup manager.");
            var retained=Interlocked.Exchange(ref startupRegistryVerification,null);
            try{return startupCapabilityBatch=new(this,retained);}
            catch{retained?.Dispose();throw;}
        }
    }
    private bool DeferStartupCapabilities(string[] capabilities)
    {
        lock(gate){
            if(startupCapabilityBatch is not {} batch)return false;
            batch.Record(capabilities);return true;
        }
    }
    internal sealed class StartupProvenancePreparation : IDisposable
    {
        private readonly ExtensionManager manager;
        private readonly StartupCapabilityBatch batch;
        private readonly InstalledExtension[] packages;
        private readonly string?[] fingerprints;
        private readonly ExtensionStartupContracts.Acquisition?[] acquisitions;
        private readonly ExtensionStartupPackageReads?[] provenanceReads;
        private readonly bool[] receipts;
        private readonly StartupRegistryVerification? registryVerification;
        private CancellationTokenRegistration cancellationRegistration;
        private int disposed;
        internal StartupProvenancePreparation(ExtensionManager manager,StartupCapabilityBatch batch,InstalledExtension[] packages,
            string?[] fingerprints,bool[] receipts,ExtensionStartupContracts.Acquisition?[] acquisitions,
            ExtensionStartupPackageReads?[] provenanceReads,CancellationToken cancellation,StartupRegistryVerification? registryVerification=null)
        {
            this.registryVerification=registryVerification;
            this.manager=manager;this.batch=batch;this.packages=packages;this.fingerprints=fingerprints;this.receipts=receipts;
            this.acquisitions=acquisitions;this.provenanceReads=provenanceReads;
            // A closed window can cancel after worker completion but before its
            // queued UI continuation. The task result still owns and releases
            // all verification handles in that case; no dispatcher is needed.
            cancellationRegistration=cancellation.Register(DisposeProofs);
        }
        private void DisposeProofs()
        {
            if(Interlocked.Exchange(ref disposed,1)!=0)return;
            foreach(var acquisition in acquisitions)acquisition?.Dispose();
        }
        internal void RequireBatch(StartupCapabilityBatch expected)
        {if(!ReferenceEquals(batch,expected) || Volatile.Read(ref disposed)!=0)throw new InvalidOperationException("The prepared startup batch changed.");}
        internal void RequireOwner(ExtensionManager expected)
        {
            if(!ReferenceEquals(manager,expected) || !batch.OwnsPreparation(this) || Volatile.Read(ref disposed)!=0)
                throw new InvalidOperationException("The startup provenance preparation was retired.");
        }
        internal void RequireBeforeParse(ExtensionManager expected,int index,InstalledExtension previous)
        {RequireOwner(expected);batch.RequirePublication();registryVerification?.RequireBeforeParse(expected,index,previous);}
        internal void BindCurrent(ExtensionManager expected,int index,InstalledExtension previous,InstalledExtension current)
        {
            RequireOwner(expected);batch.RequirePublication();
            if(index<0 || index>=packages.Length || !ReferenceEquals(packages[index],previous)
                || index>=manager.installed.Count || !ReferenceEquals(manager.installed[index],current)
                || current.Id!=previous.Id || current.SourceId!=previous.SourceId || current.Version!=previous.Version)
                throw new InvalidOperationException("The prepared startup package identity changed.");
            registryVerification?.RequirePermissions(index,current);
            registryVerification?.RequireInventory(index,CancellationToken.None);
            manager.nativeProvenance.Remove(current.Id);
            if(fingerprints[index] is {} fingerprint){
                // Parsing above returned digest-checked bytes. Recheck the held
                // provenance closure and the sealed identity of this exact parse
                // before it can become private identity/native authority.
                if(acquisitions[index]?.IsDisposed!=false || provenanceReads[index]==null)
                    throw new InvalidOperationException("The startup package read lease was retired.");
                provenanceReads[index]!.RequireInventoryUnchanged(CancellationToken.None);
                if(manager.SealedFingerprint(current)==fingerprint)manager.nativeProvenance[current.Id]=new(current,fingerprint);
            }else if(!receipts[index] && File.Exists(Path.Combine(ExtensionPackageProvenance.DirectoryFor(manager.root,current.Id),"receipt.dpapi")))
                throw new InvalidOperationException("A startup provenance receipt appeared after preparation.");
        }
        public void Dispose(){cancellationRegistration.Dispose();DisposeProofs();}
    }
    internal sealed class StartupCapabilityBatch : IDisposable
    {
        private readonly ExtensionManager owner;
        private readonly int thread=Environment.CurrentManagedThreadId;
        private readonly long generation;
        private readonly InstalledExtension[] packages;
        private readonly bool[] enabled;
        private string[]? pending;
        private int updates;
        private bool ended,preparationStarted;
        private StartupProvenancePreparation? preparation;
        private StartupProvenancePreparation? mintedPreparation;
        private StartupRegistryVerification? registryVerification;
        internal StartupCapabilityBatch(ExtensionManager owner,StartupRegistryVerification? registryVerification)
        {
            this.registryVerification=registryVerification;this.owner=owner;generation=owner.styleReadGeneration;packages=owner.installed.ToArray();
            enabled=packages.Select(package=>owner.wantedEnabled.GetValueOrDefault(package.Id)).ToArray();
            Log.Write("STARTUP_CAPABILITIES phase=begin thread="+thread+" packages="+packages.Length);
        }
        private void RequireThread()
        {
            if(Environment.CurrentManagedThreadId!=thread)
                throw new InvalidOperationException("Startup capability publication belongs to its original UI continuation.");
        }
        private void RequireCurrent()
        {
            RequireThread();
            if(ended || !ReferenceEquals(owner.startupCapabilityBatch,this)
                || owner.styleReadGeneration!=generation || owner.installed.Count!=packages.Length
                || owner.installed.Where((package,index)=>!ReferenceEquals(package,packages[index])
                    || owner.wantedEnabled.GetValueOrDefault(package.Id)!=enabled[index]).Any())
                throw new InvalidOperationException("The startup capability batch or package incarnation was retired.");
        }
        internal Task<StartupProvenancePreparation> PrepareProvenanceAsync(CancellationToken cancellation)
        {
            StartupRegistryVerification? retained;
            lock(owner.gate){
                RequireCurrent();if(preparationStarted)throw new InvalidOperationException("Startup provenance preparation already started.");
                registryVerification?.RequireCurrent(owner,packages,generation,enabled);
                preparationStarted=true;retained=Interlocked.Exchange(ref registryVerification,null);
            }
            if(retained!=null){
                try{
                    // Always enter this worker, even when already canceled, so
                    // ownership captured before scheduling cannot be abandoned.
                    return Task.Run(()=>{
                        using(retained){
                            using var work=StartupWorkDiagnostics.Begin(StartupWorkDiagnostics.Stage.ExtensionProvenancePreparation,packages.Length);
                            var result=retained.Prepare(this,cancellation);
                            if(cancellation.IsCancellationRequested){result.Dispose();cancellation.ThrowIfCancellationRequested();}
                            if(Interlocked.CompareExchange(ref mintedPreparation,result,null)!=null){result.Dispose();throw new InvalidOperationException("Startup provenance was already minted.");}
                            return result;
                        }
                    });
                }catch{retained.Dispose();throw;}
            }
            // Immutable package records and the internally synchronized integrity
            // map only. No live manager collection, parser cache or callback is
            // touched by this worker.
            var inputs=packages;var root=owner.root;
            return Task.Run(()=>{
                using var work=StartupWorkDiagnostics.Begin(StartupWorkDiagnostics.Stage.ExtensionProvenancePreparation,inputs.Length);
                var fingerprints=new string?[inputs.Length];var receipts=new bool[inputs.Length];
                var acquisitions=new ExtensionStartupContracts.Acquisition?[inputs.Length];
                var provenanceReads=new ExtensionStartupPackageReads?[inputs.Length];
                using var cancelReads=cancellation.Register(()=>{foreach(var acquisition in acquisitions)acquisition?.Dispose();});
                try{
                    for(var index=0;index<inputs.Length;index++){
                        cancellation.ThrowIfCancellationRequested();var input=inputs[index];
                        receipts[index]=File.Exists(Path.Combine(ExtensionPackageProvenance.DirectoryFor(root,input.Id),"receipt.dpapi"));
                        if(!receipts[index])continue;
                        try{
                            var acquisition=new ExtensionStartupContracts.Acquisition();acquisitions[index]=acquisition;
                            provenanceReads[index]=new ExtensionStartupPackageReads(ExtensionPackageProvenance.DirectoryFor(root,input.Id),acquisition,cancellation);
                            fingerprints[index]=owner.SealedFingerprint(input)??throw new InvalidDataException("The sealed package identity is unavailable.");
                            provenanceReads[index]!.RequireInventoryUnchanged(cancellation);
                        }
                        catch(OperationCanceledException){throw;}
                        catch(Exception error) when(error is not OutOfMemoryException){
                            acquisitions[index]?.Dispose();fingerprints[index]=null;provenanceReads[index]=null;
                            cancellation.ThrowIfCancellationRequested();Log.Write("Extension package provenance unavailable; public identity and native desktop access denied.");
                        }
                    }
                    cancellation.ThrowIfCancellationRequested();
                    var result=new StartupProvenancePreparation(owner,this,packages,fingerprints,receipts,acquisitions,provenanceReads,cancellation);
                    if(cancellation.IsCancellationRequested){result.Dispose();cancellation.ThrowIfCancellationRequested();}
                    // This exact worker result, rather than a caller-constructed
                    // object or replay from another batch, may bind authority.
                    if(Interlocked.CompareExchange(ref mintedPreparation,result,null)!=null){result.Dispose();throw new InvalidOperationException("Startup provenance was already minted.");}
                    return result;
                }catch{foreach(var acquisition in acquisitions)acquisition?.Dispose();throw;}
            },cancellation);
        }
        internal bool OwnsPreparation(StartupProvenancePreparation candidate)=>ReferenceEquals(Volatile.Read(ref mintedPreparation),candidate);
        internal void RequirePublication()
        {
            RequireThread();
            if(!ended || owner.startupCapabilityBatch!=null || owner.styleReadGeneration!=unchecked(generation+1))
                throw new InvalidOperationException("The startup provenance publication generation changed.");
        }
        internal void Record(string[] capabilities)
        {
            // The owner gate is held; retain a copy, not a provider's mutable
            // array. No manifest, enable state or native plan is published here.
            RequireCurrent();pending=capabilities.ToArray();updates++;
        }
        internal void Complete(StartupProvenancePreparation prepared)
        {
            string[] capabilities;
            lock(owner.gate){
                RequireCurrent();
                if(!preparationStarted || preparation!=null)throw new InvalidOperationException("Startup provenance preparation cannot be consumed.");
                prepared.RequireOwner(owner);prepared.RequireBatch(this);preparation=prepared;
                capabilities=pending??throw new InvalidOperationException("Startup capability providers have not attached.");
                pending=null;ended=true;owner.startupCapabilityBatch=null;
            }
            // Never invoke Changed/native configuration callbacks under the
            // outer manager gate. Final manifest parsing and capability/native
            // publication stay on this thread; the fresh worker proof remains
            // held and its exact package/provenance closure is rechecked here.
            owner.SetRuntimeCapabilitiesCore(capabilities,prepared);
            Log.Write("STARTUP_CAPABILITIES phase=complete thread="+thread+" providers="+updates+" packages="+packages.Length);
        }
        public void Dispose()
        {
            RequireThread();
            lock(owner.gate){
                if(ended)return;
                if(!ReferenceEquals(owner.startupCapabilityBatch,this))
                    throw new InvalidOperationException("The startup capability batch is no longer current.");
                ended=true;pending=null;owner.startupCapabilityBatch=null;
            }
            Interlocked.Exchange(ref registryVerification,null)?.Dispose();
            Log.Write("STARTUP_CAPABILITIES phase=abort thread="+thread+" providers="+updates);
        }
    }
}
