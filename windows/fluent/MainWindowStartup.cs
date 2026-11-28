using SakerBrowser.Extensions;

namespace SakerBrowser;

public sealed partial class MainWindow
{
    private CancellationTokenSource? startupProvenanceCancellation;
    private Task<ExtensionManager>? startupRegistryWorker;
    private Task<ExtensionManager.StartupProvenancePreparation>? startupProvenanceWorker;
    // After registry IO ends, this covers the await between profile publication
    // and extension-manager publication. Close releases these actual leases
    // before DisposeStartupProfile can release the owned profile lock.
    private ExtensionManager? pendingStartupRegistryManager;

    private void RetireUnconsumedStartupRegistryVerification()
    {
        Interlocked.Exchange(ref pendingStartupRegistryManager,null)?.RetireStartupRegistryVerification();
        extensions?.RetireStartupRegistryVerification();
    }

    private async Task<ExtensionManager> LoadStartupExtensionManagerAsync(string directory)
    {
        if(startupProvenanceCancellation!=null || startupRegistryWorker!=null || startupProvenanceWorker!=null)
            throw new InvalidOperationException("Startup registry work is already owned.");
        var cancellation=new CancellationTokenSource();startupProvenanceCancellation=cancellation;
        var token=cancellation.Token;
        var worker=Task.Run(()=>{
            using var work=StartupWorkDiagnostics.Begin(StartupWorkDiagnostics.Stage.ExtensionRegistryLoad);
            return new ExtensionManager(directory,retainStartupVerification:true,cancellation:token);
        });
        startupRegistryWorker=worker;
        var loaded=await worker;
        if(closing || windowCloseRequested || token.IsCancellationRequested){
            loaded.RetireStartupRegistryVerification();
            throw new OperationCanceledException("Startup registry ownership was retired.",token);
        }
        return loaded;
    }

    private async Task<ExtensionManager.StartupProvenancePreparation?> PrepareStartupProvenanceAsync(ExtensionManager.StartupCapabilityBatch? batch)
    {
        if(batch==null)return null;
        if(startupProvenanceWorker!=null || startupRegistryWorker is {IsCompleted:false})
            throw new InvalidOperationException("Startup provenance work is already owned.");
        var expectedProfile=profile;var expectedManager=extensions;
        var cancellation=startupProvenanceCancellation??=new CancellationTokenSource();
        var token=cancellation.Token;
        var worker=batch.PrepareProvenanceAsync(token);startupProvenanceWorker=worker;
        // Exactly one scalar dispatcher observation, not polling or an input
        // test. Pending=1 establishes this callback ran during the worker span.
        DispatcherQueue.TryEnqueue(()=>{
            if(!closing && ReferenceEquals(startupProvenanceWorker,worker))
                Log.Write("STARTUP_UI_DISPATCH phase=provenance_worker pending="+(worker.IsCompleted?0:1)+" thread="+Environment.CurrentManagedThreadId);
        });
        var prepared=await worker;
        if(closing || windowCloseRequested || token.IsCancellationRequested
            || !ReferenceEquals(profile,expectedProfile) || !ReferenceEquals(extensions,expectedManager)){
            prepared.Dispose();throw new OperationCanceledException("Startup profile ownership was retired.",token);
        }
        return prepared;
    }
    private void CancelStartupProvenancePreparation()
    {
        startupProvenanceCancellation?.Cancel();
        // Covers a published registry manager whose UI batch never began.
        RetireUnconsumedStartupRegistryVerification();
    }
    private void FinishStartupProvenancePreparation()
    {
        RetireUnconsumedStartupRegistryVerification();
        var cancellation=startupProvenanceCancellation;startupProvenanceCancellation=null;
        var registryWorker=startupRegistryWorker;
        var worker=startupProvenanceWorker;
        if((worker==null || worker.IsCompleted) && (registryWorker==null || registryWorker.IsCompleted)){
            startupRegistryWorker=null;startupProvenanceWorker=null;cancellation?.Dispose();return;
        }
        // Cleanup can run before the queued startup continuation. Cancellation
        // releases proof handles independently; dispose its source only after
        // the worker has stopped registering reads and proof ownership.
        cancellation?.Cancel();_ = FinishCancelledStartupWorkersAsync(registryWorker,worker,cancellation);
    }
    private async Task FinishCancelledStartupWorkersAsync(Task<ExtensionManager>? registryWorker,Task<ExtensionManager.StartupProvenancePreparation>? worker,CancellationTokenSource? cancellation)
    {
        try{
            if(registryWorker!=null)try{var abandoned=await registryWorker.ConfigureAwait(false);abandoned.RetireStartupRegistryVerification();}catch{/* The normal UI continuation owns the error. */}
            if(worker!=null)try{using var abandoned=await worker.ConfigureAwait(false);}catch{/* The normal UI continuation owns the error. */}
        }finally{
            cancellation?.Dispose();
            if(registryWorker!=null)_=Interlocked.CompareExchange(ref startupRegistryWorker,null,registryWorker);
            if(worker!=null)_=Interlocked.CompareExchange(ref startupProvenanceWorker,null,worker);
        }
    }
    private void DisposeStartupProfile()
    {
        var owned=profile;profile=null;if(owned==null)return;
        var worker=startupProvenanceWorker;
        if(worker is {IsCompleted:false}){_ = DisposeProfileAfterStartupWorkerAsync(owned,worker);return;}
        owned.Dispose();
    }
    private static async Task DisposeProfileAfterStartupWorkerAsync(ProfileStore owned,Task worker)
    {
        // The same profile lock stays owned while canceled verification stops.
        // No UI/native work or synchronous Task wait runs on this continuation.
        try{await worker.ConfigureAwait(false);}catch{/* Cancellation/failure still releases the profile below. */}
        try{await owned.DisposeAsync().ConfigureAwait(false);}catch{/* A closed window has no remaining profile consumer. */}
    }
}
