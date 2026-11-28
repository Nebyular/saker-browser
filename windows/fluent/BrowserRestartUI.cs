using System.Diagnostics;

namespace SakerBrowser;

public sealed partial class MainWindow
{
    private sealed record BrowserRestartLaunch(BrowserTaskbarRelaunch Launch);
    private BrowserRestartLaunch? pendingBrowserRestart;
    private bool browserRestartPreparing,browserRestartFlushRunning;

    private async void RestartBrowserForExtensions()
    {
        await PrepareProfileRestartAsync(null);
    }

    // The manager closes its dialog before requesting this normal restart. Do
    // not switch a live WebKitHost: website/extension stores bind at creation.
    internal async void RequestProfileSwitch(string id)
    {
        await PrepareProfileRestartAsync(id);
    }

    private async Task PrepareProfileRestartAsync(string? selectedId)
    {
        if(closing || windowCloseRequested || appDialogActive || browserRestartPreparing || profile is not {} owner)return;
        browserRestartPreparing=true;
        try{
            var catalog=await BrowserProfileCatalog.OpenAsync(owner.DirectoryPath);
            string id=selectedId??catalog.CurrentId;
            if(selectedId!=null&&id==catalog.CurrentId)return;
            var launch=await catalog.CreateRelaunchAsync(id);
            if(closing||windowCloseRequested||!ReferenceEquals(profile,owner))return;
            SaveSessionSnapshot();await owner.FlushAsync();
            if(closing || windowCloseRequested || !ReferenceEquals(profile,owner))return;
            pendingBrowserRestart=new(launch);
            StatusText.Text=selectedId==null?"Restarting after pages finish their close checks…":"Opening the selected profile after pages finish their close checks…";
            // The normal window-close path negotiates ordinary pages and owned
            // extension editors. Choosing Stay revokes this pending restart.
            RequestWindowClose();
        }catch(Exception error){if(!closing)StatusText.Text="The browser could not restart: "+error.Message;}
        finally{browserRestartPreparing=false;}
    }

    private void CancelPendingBrowserRestart(){pendingBrowserRestart=null;pendingSakerUpdateRequest=null;}

    private async void FinishWindowClose()
    {
        if(closing || !windowCloseRequested || browserRestartFlushRunning)return;
        browserRestartFlushRunning=true;
        try{await PrepareAutomaticSakerCloseAsync();await WaitForStartupWorkerBeforeCloseAsync();}
        finally{browserRestartFlushRunning=false;}
        if(closing || !windowCloseRequested)return;
        if((pendingBrowserRestart!=null || pendingSakerUpdateRequest!=null) && profile is {} owner){
            browserRestartFlushRunning=true;
            try{
                // Close callbacks can finish writes after the initial snapshot.
                // A failed flush keeps the window open instead of relaunching a
                // profile whose most recent state was not confirmed on disk.
                await owner.FlushAsync();
                if(closing || !windowCloseRequested || !ReferenceEquals(profile,owner))return;
            }catch(Exception error){
                CancelPendingBrowserRestart();windowCloseRequested=false;
                StatusText.Text="Restart paused because saving failed. Keep the browser open and retry: "+error.Message;
                return;
            }finally{browserRestartFlushRunning=false;}
        }
        if(host is {} resourceOwner){
            browserRestartFlushRunning=true;
            try{
                // Keep UI dispatch alive while native read
                // cancellation/completions release their custom owner refs.
                await DrainWindowResourcesForCloseAsync();
                if(closing || !windowCloseRequested || !ReferenceEquals(host,resourceOwner))return;
            }catch(Exception error){
                CancelPendingBrowserRestart();windowCloseRequested=false;
                StatusText.Text="Browser resource cleanup failed; keep the browser open: "+error.GetType().Name;return;
            }finally{browserRestartFlushRunning=false;}
        }
        permitWindowClose=true;ClosePreparedWindow();
    }

    private async Task WaitForStartupWorkerBeforeCloseAsync()
    {
        CancelStartupProvenancePreparation();
        var registryWorker=startupRegistryWorker;
        if(registryWorker!=null)try{await registryWorker;}catch{/* The initial local profile stays owned until this registry worker stops. */}
        var worker=startupProvenanceWorker;
        if(worker!=null)try{await worker;}catch{/* Its normal startup continuation owns cancellation/failure; the worker has stopped. */}
        // DisposeStartupProfile can now release the actual profile lease before
        // CompletePendingBrowserRestart, rather than merely setting profile=null.
    }

    private async Task DrainWindowResourcesForCloseAsync()
    {
        await WaitForStartupWorkerBeforeCloseAsync();
        if(host is {} owner)await owner.DrainProductionPrivateFramesAsync();
    }

    private void ClosePreparedWindow()
    {
        // Regression teardown writes its report after Cleanup but before closing
        // the XAML window. It must meet the same awaited-drain permit, and a
        // failed partial Cleanup must never destroy its still-owned engine.
        if(!permitWindowClose || (closing && (host!=null || profile!=null)))
            throw new InvalidOperationException("Window cleanup has not completed safely.");
        Close();
    }

    private void CompletePendingBrowserRestart()
    {
        var launch=pendingBrowserRestart;pendingBrowserRestart=null;
        if(launch==null || !closing || profile!=null || host!=null)return;
        try{
            // Called only after native disposal and the profile's ownership
            // handle are released. Inherit the exact runtime/admission env;
            // relaunch arguments do not replay URLs or diagnostic workloads.
            var start=new ProcessStartInfo(launch.Launch.Executable){UseShellExecute=false,WorkingDirectory=AppContext.BaseDirectory};
            foreach(string argument in launch.Launch.Arguments)start.ArgumentList.Add(argument);
            Process.Start(start)?.Dispose();
        }catch(Exception error){Log.Write("Browser restart launch failed: "+error.GetType().Name+" "+error.Message);}
    }
}
