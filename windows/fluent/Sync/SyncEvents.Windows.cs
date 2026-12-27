using System.Net.NetworkInformation;
using Microsoft.Windows.System.Power;

namespace SakerBrowser;

// Says when the network came back or the PC woke, for SyncLive.Reconnect. A change of network comes as several events: they count once.
internal sealed class SyncConnectionEvents : IDisposable
{
    private readonly Timer settled;

    internal SyncConnectionEvents(Action reconnect)
    {
        // An exception that leaves a timer's callback ends Saker.
        settled=new(_=>{try{if(NetworkInterface.GetIsNetworkAvailable())reconnect();}catch(Exception error){SyncLog.Write("Reconnecting: "+error.GetType().Name);}});
        NetworkChange.NetworkAddressChanged+=NetworkChanged;PowerManager.SystemSuspendStatusChanged+=PowerChanged;
    }
    private void Soon(){try{settled.Change(500,Timeout.Infinite);}catch(ObjectDisposedException){}}
    private void NetworkChanged(object? sender,EventArgs e)=>Soon();
    private void PowerChanged(object? sender,object e)
    {
        if(PowerManager.SystemSuspendStatus is SystemSuspendStatus.AutoResume or SystemSuspendStatus.ManualResume)Soon();
    }
    public void Dispose()
    {
        NetworkChange.NetworkAddressChanged-=NetworkChanged;PowerManager.SystemSuspendStatusChanged-=PowerChanged;settled.Dispose();
    }
}
