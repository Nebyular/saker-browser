namespace SakerBrowser;

public sealed partial class MainWindow
{
    private WindowsPowerMonitor? powerMonitor;
    private bool maintenanceQueued;
    internal long MaintenanceTickCount {get;private set;}
    internal bool MaintenanceTimerRunning=>timer.IsEnabled;

    // Native notifications can arrive in bursts inside load-state transactions.
    // Always defer one drain to the UI dispatcher; never reenter WebKit there.
    private void QueueMaintenance()
    {
        if(closing || maintenanceQueued)return;
        maintenanceQueued=true;
        if(!DispatcherQueue.TryEnqueue(()=>{maintenanceQueued=false;RunMaintenance();}))maintenanceQueued=false;
    }
    private void RunMaintenance()
    {
        if(closing || host==null)return;
        host.Poll();PollWebsiteInteractions();UpdateMaintenanceSchedule();
    }
    private void UpdateMaintenanceSchedule()
    {
        var interactionPending=activeScriptRequest!=null || dialogQueue.Count!=0 || pendingCloses.Count!=0;
        if(host==null || closing || !(host.NeedsMaintenance || interactionPending)) {
            // Zero periodic shell wakeups for a settled page. Native engine and
            // power notifications wake the dispatcher independently of this timer.
            if(timer.IsEnabled){timer.Stop();Log.Write("Shell maintenance idle: timer stopped");}
            return;
        }
        // Native notifications still update immediately. This timer only bounds
        // loading/request timeout and dialog-cancellation maintenance.
        var interval=TimeSpan.FromMilliseconds(powerMonitor is {Minimized:true} or {DisplayOff:true} ? 1000
            : powerMonitor is {OnBattery:true} or {SaverEnabled:true} ? 250 : 200);
        if(timer.Interval!=interval)timer.Interval=interval;
        if(!timer.IsEnabled)timer.Start();
    }
}
