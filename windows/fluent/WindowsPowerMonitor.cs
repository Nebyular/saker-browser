using System.Runtime.InteropServices;

namespace SakerBrowser;

// Window-owned notifications, not a power-plan override. Windows retains
// scheduling/QoS control of the UI and shared WebKit helper processes.
internal sealed class WindowsPowerMonitor : IDisposable
{
    private static readonly Guid AcSource=new("5D3E9A59-E9D5-4B00-A6BD-FF34FF516548");
    private static readonly Guid SaverStatus=new("E00958C0-C213-4ACE-AC77-FECCED2EEEA5");
    private static readonly Guid EnergySaverStatus=new("550E8400-E29B-41D4-A716-446655440000");
    private static readonly Guid SessionDisplay=new("2B84C20E-AD23-4DDF-93DB-05FFBD7EFCA5");
    private readonly IntPtr window;
    private readonly NativeWindow.SubclassProc callback;
    private readonly List<IntPtr> registrations=[];
    private readonly Action changed;
    private bool disposed,attached;
    private bool? energySaver;
    internal bool OnBattery {get;private set;}
    internal bool SaverEnabled {get;private set;}
    internal bool DisplayOff {get;private set;}
    internal bool Minimized {get;private set;}
    internal int RegistrationCount=>registrations.Count;
    internal WindowsPowerMonitor(IntPtr window,Action changed)
    {
        this.window=window;this.changed=changed;callback=WindowMessage;
        attached=NativeWindow.SetWindowSubclass(window,callback,new UIntPtr(0x504F5752),IntPtr.Zero);
        if(!attached)Log.Write("Power notifications unavailable: subclass error="+Marshal.GetLastWin32Error());
        ReadSystemState();Minimized=IsIconic(window);
        if(attached)foreach(var setting in new[]{AcSource,SaverStatus,EnergySaverStatus,SessionDisplay}) {
            var value=setting;var registration=RegisterPowerSettingNotification(window,ref value,0);
            if(registration!=IntPtr.Zero)registrations.Add(registration);
            else Log.Write("Power notification registration unavailable error="+Marshal.GetLastWin32Error());
        }
        LogState();
    }
    private void ReadSystemState()
    {
        if(GetSystemPowerStatus(out var state)){OnBattery=state.AcLineStatus==0;SaverEnabled=energySaver ?? state.SystemStatusFlag==1;}
        else Log.Write("Power state unavailable error="+Marshal.GetLastWin32Error());
    }
    private IntPtr WindowMessage(IntPtr hwnd,uint message,IntPtr wParam,IntPtr lParam,UIntPtr id,IntPtr data)
    {
        try {
            if(!disposed && (message==5 || message==0x218)) {
                var previous=(OnBattery,SaverEnabled,DisplayOff,Minimized);
                if(message==5)Minimized=IsIconic(window);
                else if(wParam.ToInt64()==0x8013 && lParam!=IntPtr.Zero) {
                    // POWERBROADCAST_SETTING has GUID + DWORD length + bytes.
                    // Read the transient DWORD only for the registered settings.
                    var setting=Marshal.PtrToStructure<Guid>(lParam);
                    if(Marshal.ReadInt32(lParam,16)==4) {
                        var value=Marshal.ReadInt32(lParam,20);
                        if(setting==AcSource)OnBattery=value==1;
                        else if(setting==SaverStatus)SaverEnabled=energySaver ?? value==1;
                        // Windows 11 24H2+ uses Energy Saver instead of the
                        // legacy battery-saver notification (SDK 26100).
                        else if(setting==EnergySaverStatus && value is >=0 and <=2){energySaver=value!=0;SaverEnabled=energySaver.Value;}
                        else if(setting==SessionDisplay)DisplayOff=value==0;
                    }
                } else ReadSystemState();
                if(previous!=(OnBattery,SaverEnabled,DisplayOff,Minimized)){LogState();changed();}
            }
        }catch(Exception error){Log.Write("Power notification: "+error.Message);}
        return NativeWindow.DefSubclassProc(hwnd,message,wParam,lParam);
    }
    private void LogState()=>Log.Write($"Windows power battery={OnBattery} saver={SaverEnabled} displayOff={DisplayOff} minimized={Minimized} registrations={RegistrationCount}; UI/helper QoS=system-managed");
    public void Dispose()
    {
        if(disposed)return;disposed=true;
        foreach(var registration in registrations)if(!UnregisterPowerSettingNotification(registration))Log.Write("Power notification cleanup error="+Marshal.GetLastWin32Error());
        registrations.Clear();
        if(attached){NativeWindow.RemoveWindowSubclass(window,callback,new UIntPtr(0x504F5752));attached=false;}
        Log.Write("Windows power notifications detached");
    }
    [StructLayout(LayoutKind.Sequential)] private struct SystemPowerStatus
    {internal byte AcLineStatus,BatteryFlag,BatteryLifePercent,SystemStatusFlag;internal uint BatteryLifeTime,BatteryFullLifeTime;}
    [DllImport("kernel32.dll",SetLastError=true)] private static extern bool GetSystemPowerStatus(out SystemPowerStatus status);
    [DllImport("user32.dll",SetLastError=true)] private static extern IntPtr RegisterPowerSettingNotification(IntPtr recipient,ref Guid setting,uint flags);
    [DllImport("user32.dll",SetLastError=true)] private static extern bool UnregisterPowerSettingNotification(IntPtr handle);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr window);
}
