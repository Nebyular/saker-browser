using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace SakerBrowser;

internal static class Log
{
    private static readonly string Folder=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"WebKitForWindows","Logs");
    internal static readonly string FilePath=Path.Combine(Folder,"fluent-"+Environment.ProcessId+".log");
    // Page addresses reach some entries, and pages can cause entries, so the
    // file holds no addresses and has a size limit.
    private const long MaximumBytes=4*1024*1024;
    private static readonly Regex Address=new(@"\b(https?|wss?|ftps?|sftp|file|blob|data|mailto|moz-extension)(:)[^\s""'<>]+",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant);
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
            Directory.CreateDirectory(Folder);RemoveOld();
            using var output=new StreamWriter(new FileStream(FilePath,FileMode.Append,FileAccess.Write,FileShare.ReadWrite),new UTF8Encoding(false));
            output.WriteLine(DateTime.UtcNow.ToString("o")+$" Dedicated diagnostic writer EcoQoS accepted={tagged} error={error}; UI/helper QoS unchanged");
            var full=false;
            void Line(string entry)
            {
                if(full)return;
                output.WriteLine(Address.Replace(entry,"$1$2[address]"));
                if(output.BaseStream.Position<=MaximumBytes)return;
                full=true;output.WriteLine("Log size limit reached.");
            }
            foreach(var entry in queue.GetConsumingEnumerable()) {
                Line(entry);
                while(queue.TryTake(out var next))Line(next);
                var lost=Interlocked.Exchange(ref dropped,0);
                if(lost!=0)Line(DateTime.UtcNow.ToString("o")+$" Diagnostic queue overflow: {lost} entries dropped");
                output.Flush();
                // Block on the queue signal until more work; no idle wake timer.
            }
        }catch { /* Diagnostics are best-effort and cannot take down browsing. */ }
    }
    // Files of other running Saker windows are open and stay. Logs from 0.1.2 and
    // earlier hold the addresses of visited pages, so none are kept.
    internal static void RemoveOld()
    {
        try{
            foreach(var file in Directory.EnumerateFiles(Folder,"fluent-*.log")){
                if(StringComparer.OrdinalIgnoreCase.Equals(file,FilePath))continue;
                try{File.Delete(file);}catch(Exception error) when(error is IOException or UnauthorizedAccessException){}
            }
        }catch(Exception error) when(error is IOException or UnauthorizedAccessException){}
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
