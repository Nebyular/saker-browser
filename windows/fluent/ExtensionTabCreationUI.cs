using SakerBrowser.Extensions;

namespace SakerBrowser;

public sealed partial class MainWindow
{
    // Readiness is separate from mutation authority. Core owns each finite
    // deadline/cancellation and must re-enter its captured creation lease after
    // awaiting; the unchanged create path then constructs the actual tab.
    private sealed class DeferredExtensionTabCreation(WebKitHost host,ProfileStore? profile,ExtensionManager? manager,Func<bool> current,CancellationToken cancellation)
    {
        internal readonly WebKitHost Host=host;
        internal readonly ProfileStore? Profile=profile;
        internal readonly ExtensionManager? Manager=manager;
        internal readonly Func<bool> Current=current;
        internal readonly CancellationToken Cancellation=cancellation;
        internal readonly TaskCompletionSource Completion=new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal CancellationTokenRegistration Registration;
    }
    private readonly List<DeferredExtensionTabCreation> deferredExtensionTabCreations=[];
    private bool appDialogAllowsExtensionTabCreationWait;

    private void RequireExtensionTabCreationEnvironment()
    {
        RequireExtensionTabThread();
        if(closing || windowCloseRequested || host==null || restoringProfile || SessionTabBatchActive || switchingTab)
            throw new InvalidOperationException("The browser is not ready to create tabs.");
        // Exact foreground/script and owned-menu policy remains at the original
        // actual create entrypoints. Readiness must not tighten inactive ordinary
        // creation, which already permits those non-modal background operations.
        if(FileExchangeOverlayActive)throw new InvalidOperationException("A file operation is awaiting a decision.");
    }
    private bool CurrentDeferredExtensionTabCreation(DeferredExtensionTabCreation wait)
    {
        if(extensionTabServiceDisposed || closing || windowCloseRequested || !ReferenceEquals(host,wait.Host)
            || !ReferenceEquals(profile,wait.Profile) || !ReferenceEquals(extensions,wait.Manager))return false;
        try{return wait.Current();}catch{return false;}
    }

    Task IExtensionTabBrowser.WaitForTabCreationAsync(Func<bool> stillCurrent,CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(stillCurrent);cancellation.ThrowIfCancellationRequested();RequireExtensionTabCreationEnvironment();
        if(!stillCurrent())throw new OperationCanceledException("The tab creation request is no longer current.");
        if(!appDialogActive)return Task.CompletedTask;
        if(!appDialogAllowsExtensionTabCreationWait || appDialog==null)
            throw new InvalidOperationException("A protected browser dialog is awaiting a decision.");
        if(deferredExtensionTabCreations.Count>=64)throw new InvalidOperationException("Too many tab creations are waiting for the browser dialog.");
        var wait=new DeferredExtensionTabCreation(host!,profile,extensions,stillCurrent,cancellation);
        deferredExtensionTabCreations.Add(wait);
        // Cancellation can arrive from core's real deadline off the UI thread.
        // Always enqueue removal so its registration is assigned before use.
        wait.Registration=cancellation.Register(()=>{
            if(!DispatcherQueue.TryEnqueue(()=>FinishDeferredExtensionTabCreation(wait,cancelled:true)))
                wait.Completion.TrySetCanceled(cancellation);
        });
        Log.Write("Extension tab creation wait queued.");return wait.Completion.Task;
    }

    private void FinishDeferredExtensionTabCreation(DeferredExtensionTabCreation wait,bool cancelled=false,Exception? rejection=null)
    {
        if(!deferredExtensionTabCreations.Remove(wait))return;
        wait.Registration.Dispose();
        if(cancelled){Log.Write("Extension tab creation wait cancelled.");wait.Completion.TrySetCanceled(wait.Cancellation);}
        else if(rejection!=null){Log.Write("Extension tab creation wait rejected.");wait.Completion.TrySetException(rejection);}
        else{Log.Write("Extension tab creation wait resumed.");wait.Completion.TrySetResult();}
    }
    private void DrainDeferredExtensionTabCreations()
    {
        // Called only after ShowAppDialogAsync has cleared modal/airspace state.
        // Signalling FIFO readiness does not itself select, navigate or create.
        foreach(var wait in deferredExtensionTabCreations.ToArray()){
            if(wait.Cancellation.IsCancellationRequested || !CurrentDeferredExtensionTabCreation(wait)){
                FinishDeferredExtensionTabCreation(wait,cancelled:true);continue;
            }
            try{
                RequireExtensionTabCreationEnvironment();
                if(appDialogActive){
                    if(appDialogAllowsExtensionTabCreationWait && appDialog!=null)continue;
                    throw new InvalidOperationException("A protected browser dialog is awaiting a decision.");
                }
                FinishDeferredExtensionTabCreation(wait);
            }catch(Exception error){FinishDeferredExtensionTabCreation(wait,rejection:error);}
        }
    }
    private void DisposeDeferredExtensionTabCreations()
    {
        foreach(var wait in deferredExtensionTabCreations.ToArray())FinishDeferredExtensionTabCreation(wait,cancelled:true);
    }
}
