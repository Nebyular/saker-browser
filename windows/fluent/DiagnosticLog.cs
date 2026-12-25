using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;

namespace SakerBrowser;

internal static class Log
{
    private static readonly string Folder=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"WebKitForWindows","Logs");
    internal static readonly string FilePath=Path.Combine(Folder,"fluent-"+Environment.ProcessId+".log");
    private static readonly BlockingCollection<string> queue=new(2048);
    private static readonly Thread writer;
    private static long dropped;
    private static volatile bool stopping;
    internal static bool WriterEcoQoSEnabled {get;private set;}
    static Log()
    {
        // Dedicated OS thread: EcoQoS must never leak onto the XAML/native UI
        // thread or an unrelated .NET thread-pool continuation.
        writer=new Thread(WriteLoop){IsBackground=true,Name="Browser diagnostic writer"};writer.Start();
    }
    internal static void Write(string text)
    {
        // A private window leaves no trace of the addresses it opened.
        if(stopping || PrivateWindowSettings.Active)return;
        // Diagnostics must not block page input or grow without bound.
        var entry=DateTime.UtcNow.ToString("o")+" "+(text.Length>16384 ? text[..16384]+" [truncated]" : text);
        try {if(!queue.TryAdd(entry))Interlocked.Increment(ref dropped);}catch(InvalidOperationException) { }
    }
    private static void WriteLoop()
    {
        try {
            var state=new ThreadPowerState {Version=1,ControlMask=1,StateMask=1};
            var tagged=SetThreadInformation(GetCurrentThread(),3,ref state,12);
            var error=tagged ? 0 : Marshal.GetLastWin32Error();
            // GetThreadInformation does not document querying PowerThrottling;
            // report the documented setter result, not an unsupported readback.
            WriterEcoQoSEnabled=tagged;
            if(PrivateWindowSettings.Active)return;
            Directory.CreateDirectory(Folder);
            using var output=new StreamWriter(new FileStream(FilePath,FileMode.Append,FileAccess.Write,FileShare.ReadWrite),new UTF8Encoding(false));
            output.WriteLine(DateTime.UtcNow.ToString("o")+$" Dedicated diagnostic writer EcoQoS accepted={tagged} error={error}; UI/helper QoS unchanged");
            foreach(var entry in queue.GetConsumingEnumerable()) {
                output.WriteLine(entry);
                while(queue.TryTake(out var next))output.WriteLine(next);
                var lost=Interlocked.Exchange(ref dropped,0);
                if(lost!=0)output.WriteLine(DateTime.UtcNow.ToString("o")+$" Diagnostic queue overflow: {lost} entries dropped");
                output.Flush();
                // Block on the queue signal until more work; no idle wake timer.
            }
        }catch { /* Diagnostics are best-effort and cannot take down browsing. */ }
    }
    internal static void Shutdown()
    {
        if(stopping)return;stopping=true;queue.CompleteAdding();
        // Called after native teardown. Bound shutdown if the disk stalls.
        if(Thread.CurrentThread!=writer)writer.Join(TimeSpan.FromSeconds(2));
    }
    [StructLayout(LayoutKind.Sequential)] private struct ThreadPowerState {internal uint Version,ControlMask,StateMask;}
    [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentThread();
    [DllImport("kernel32.dll",SetLastError=true)] private static extern bool SetThreadInformation(IntPtr thread,int infoClass,ref ThreadPowerState info,uint size);
}
