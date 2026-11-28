using System.ComponentModel;
using System.Runtime.InteropServices;

namespace SakerBrowser.Extensions;

internal readonly record struct ExtensionIdleSnapshot(bool Locked,uint IdleMilliseconds)
{
    internal string State(int seconds)=>Locked?"locked":IdleMilliseconds>=(ulong)seconds*1000?"idle":"active";
}

// Local current-session observations only. No input hook, activity suppression,
// keyboard text, username/domain marshaling or desktop lock/unlock operation.
internal static class ExtensionIdleNative
{
    internal static bool Supported=>OperatingSystem.IsWindowsVersionAtLeast(10) && IntPtr.Size==8;
    [StructLayout(LayoutKind.Sequential)]private struct LastInput {internal uint Size,Tick;}
    // WTSINFOEX_W has an8-byte-aligned union after DWORD Level on Win64. Only
    // its numeric prefix is copied: text arrays begin after these fields.
    [StructLayout(LayoutKind.Explicit,Size=20)]private struct SessionPrefix
    {
        [FieldOffset(0)]internal uint Level;
        [FieldOffset(8)]internal uint Session;
        [FieldOffset(12)]internal int ConnectionState;
        [FieldOffset(16)]internal int Flags;
    }
    [DllImport("kernel32.dll")]private static extern uint GetCurrentProcessId();
    [DllImport("kernel32.dll",SetLastError=true)][return:MarshalAs(UnmanagedType.Bool)]private static extern bool ProcessIdToSessionId(uint process,out uint session);
    [DllImport("kernel32.dll")]private static extern ulong GetTickCount64();
    [DllImport("user32.dll",SetLastError=true)][return:MarshalAs(UnmanagedType.Bool)]private static extern bool GetLastInputInfo(ref LastInput input);
    [DllImport("wtsapi32.dll",EntryPoint="WTSQuerySessionInformationW",SetLastError=true)][return:MarshalAs(UnmanagedType.Bool)]private static extern bool QuerySession(IntPtr server,uint session,int info,out IntPtr buffer,out uint bytes);
    [DllImport("wtsapi32.dll")]private static extern void WTSFreeMemory(IntPtr buffer);

    internal static uint InputElapsed(ulong now,uint last)
    {
        var elapsed=unchecked((uint)now-last);
        // Input timestamps are32-bit and Microsoft explicitly permits injected
        // nonincremental ticks. Reject a future/ambiguous half-range instead of
        // interpreting it as weeks of idle or silently reporting active.
        if(elapsed>int.MaxValue || elapsed>now)throw new IOException("Windows last-input timing is unavailable or ambiguous.");
        return elapsed;
    }
    internal static ExtensionIdleSnapshot Read()
    {
        if(!Supported)throw new PlatformNotSupportedException("Idle observations require64-bit Windows10 or later.");
        if(!ProcessIdToSessionId(GetCurrentProcessId(),out var session))throw new Win32Exception(Marshal.GetLastWin32Error(),"Windows session identity query failed.");
        if(!QuerySession(IntPtr.Zero,session,25,out var buffer,out var bytes))throw new Win32Exception(Marshal.GetLastWin32Error(),"Windows session lock-state query failed.");
        bool locked;
        try{
            if(buffer==IntPtr.Zero || bytes<20)throw new IOException("Windows session state returned an incomplete record.");
            var prefix=Marshal.PtrToStructure<SessionPrefix>(buffer);
            if(prefix.Level!=1 || prefix.Session!=session || prefix.Flags is not (0 or 1))throw new IOException("Windows session lock state is unknown.");
            locked=prefix.Flags==0;
            if(!locked && prefix.ConnectionState!=0)throw new IOException("The Windows session is not an active, known unlocked session.");
        }finally{if(buffer!=IntPtr.Zero)WTSFreeMemory(buffer);}
        if(locked)return new(true,0);
        var input=new LastInput{Size=(uint)Marshal.SizeOf<LastInput>()};
        if(!GetLastInputInfo(ref input))throw new Win32Exception(Marshal.GetLastWin32Error(),"Windows last-input query failed.");
        return new(false,InputElapsed(GetTickCount64(),input.Tick));
    }
}

// A shared worker query coalesces timer and explicit queries while one native
// sample is in flight; the WinUI thread never waits on the WTS service.
internal sealed class ExtensionIdleSampler
{
    private readonly object gate=new();
    private Task<ExtensionIdleSnapshot>? running;
    internal Task<ExtensionIdleSnapshot> ReadAsync()
    {
        lock(gate)return running is {IsCompleted:false}?running:running=Task.Run(ExtensionIdleNative.Read);
    }
}
