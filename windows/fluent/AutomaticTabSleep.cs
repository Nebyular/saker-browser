using Microsoft.UI.Xaml.Controls;

namespace SakerBrowser;

internal sealed partial class EngineTab
{
    internal long LastUsedTick=Environment.TickCount64;
    // An automatic sleep never asks the user anything: a page that wants to ask stays awake.
    internal bool AutomaticSleepPending;
}

public sealed partial class MainWindow
{
    private const int BatterySaverSleepMinutes=5;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? sleepTimer;
    private bool sleepCheckRunning;

    // Minutes before an unused tab sleeps, or null for never. Battery saver shortens the wait.
    internal static int? SleepAfterMinutes(int setting,bool batterySaver)=>setting<=0?null:batterySaver?Math.Min(setting,BatterySaverSleepMinutes):setting;

    private void UpdateSleepTimer()
    {
        if(closing || interfacePreferences.SleepTabsAfterMinutes<=0){sleepTimer?.Stop();return;}
        if(sleepTimer==null){sleepTimer=DispatcherQueue.CreateTimer();sleepTimer.Interval=TimeSpan.FromSeconds(60);sleepTimer.Tick+=(_,_)=>SleepUnusedTabs();}
        sleepTimer.Start();
    }
    private async void SleepUnusedTabs()
    {
        if(closing){sleepTimer?.Stop();return;}
        if(SelectedTab is {} current)current.LastUsedTick=Environment.TickCount64;
        if(sleepCheckRunning || host is not {} owner || windowCloseRequested || discardAssessmentRunning || appDialogActive || SessionTabBatchActive || ExtensionChangesHoldTabs
            || SleepAfterMinutes(interfacePreferences.SleepTabsAfterMinutes,powerMonitor?.SaverEnabled==true) is not {} minutes)return;
        sleepCheckRunning=true;
        try{
            var cutoff=Environment.TickCount64-minutes*60000L;
            foreach(var tab in items.Keys.Where(value=>value.LastUsedTick<cutoff).OrderBy(value=>value.LastUsedTick).ToArray()){
                bool Ready()=>!closing && !windowCloseRequested && !discardAssessmentRunning && ReferenceEquals(host,owner) && !tab.Closed && !tab.IsExtensionHost
                    && SelectedTab!=tab && tab.LastUsedTick<cutoff && !tab.ResourceDiscardPending && !tab.CloseNegotiationPending && tab.Committed is not ("" or "about:blank");
                if(!Ready())continue;
                var assessment=await owner.CheckManualDiscardAsync(tab,allowFrames:true);
                if(!assessment.Allowed || !Ready())continue;
                tab.AutomaticSleepPending=true;
                if(owner.TryBeginResourceDiscard(tab,out var reason))CommitResourceDiscard(tab);
                else if(reason!="")tab.AutomaticSleepPending=false;
            }
        }catch(Exception error){Log.Write("Automatic tab sleep: "+error.GetType().Name);}
        finally{sleepCheckRunning=false;}
    }
}
