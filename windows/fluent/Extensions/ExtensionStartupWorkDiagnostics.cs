using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace SakerBrowser.Extensions;

internal enum ExtensionStartupWorkPhase
{
    LocalGet,LocalMutation,SyncGet,SyncMutation,TabsQuery,FrameSnapshot,
    RuntimeSend,NativePost,NativeAck,Other,CreationQueueDelay,CreationQueueWork
}

// UI-thread diagnostics only: no extension identity, request or result is kept.
// This measures inclusive wall work, not exclusive CPU or provider-owned time.
// A queued ticket remembers its original window; it cannot join a later popup.
internal static class ExtensionStartupWorkDiagnostics
{
    private const int MaximumWindows=4,MaximumSamples=128,MaximumSummaryLength=2048;
    private const long MaximumSampleMilliseconds=60000;
    private static readonly long maximumSampleTicks=Stopwatch.Frequency*MaximumSampleMilliseconds/1000;
    [ThreadStatic] private static Window? current;
    [ThreadStatic] private static int windows;

    internal sealed class Window
    {
        internal readonly Counter[] Counters=new Counter[12];
        internal WeakReference<EngineTab>? Tab;
        internal bool Ended;
    }
    internal struct Counter {internal int Count;internal long Total,Maximum;internal bool Capped;}

    internal readonly struct Sample : IDisposable
    {
        private readonly Window? owner;
        private readonly ExtensionStartupWorkPhase phase;
        private readonly long started;
        internal Sample(Window owner,ExtensionStartupWorkPhase phase,long started){this.owner=owner;this.phase=phase;this.started=started;}
        internal bool Active=>owner!=null;
        internal Sample WithPhase(ExtensionStartupWorkPhase next)=>owner!=null?new(owner,next,started):default;
        public void Dispose(){if(owner!=null)Record(owner,phase,started);}
    }
    internal readonly struct Queued
    {
        internal readonly Window? Owner;
        internal readonly long Started;
        internal Queued(Window owner,long started){Owner=owner;Started=started;}
    }

    internal static Window? Begin()
    {
        try{
            if(current!=null || windows>=MaximumWindows)return null;
            var window=new Window();current=window;windows++;return window;
        }catch{return null;}
    }
    internal static void Bind(Window? window,EngineTab? tab)
    {
        try{if(window!=null && tab!=null && ReferenceEquals(current,window) && !window.Ended && window.Tab==null)window.Tab=new(tab);}catch{ }
    }
    internal static void ControlsVisible(EngineTab tab)
    {
        try{var window=current;if(window?.Tab!=null && window.Tab.TryGetTarget(out var bound) && ReferenceEquals(bound,tab))Finish(window);}catch{ }
    }
    internal static void Close(Window? window)
    {
        try{if(window!=null && ReferenceEquals(current,window))Finish(window);}catch{ }
    }

    internal static Sample Measure(ExtensionStartupWorkPhase phase)
    {
        try{
            var window=current;if(window==null || window.Ended || (uint)phase>=12)return default;
            ref var counter=ref window.Counters[(int)phase];
            if(counter.Count>=MaximumSamples){counter.Capped=true;return default;}
            return new(window,phase,Stopwatch.GetTimestamp());
        }catch{return default;}
    }
    internal static Sample CaptureRequest()
    {
        try{return current is {Ended:false} window?new(window,ExtensionStartupWorkPhase.Other,Stopwatch.GetTimestamp()):default;}catch{return default;}
    }
    internal static Sample ClassifyRequest(Sample sample,string? method)
        =>sample.Active?sample.WithPhase(RequestPhase(method)):default;
    // The method is already required by authenticated dispatch. No arguments,
    // results or identity enter the classifier or the retained sample.
    private static ExtensionStartupWorkPhase RequestPhase(string? method)
        =>method switch{
            "storage.local.get" or "storage.local.getKeys" or "storage.local.getBytesInUse"=>ExtensionStartupWorkPhase.LocalGet,
            "storage.local.set" or "storage.local.remove" or "storage.local.clear"=>ExtensionStartupWorkPhase.LocalMutation,
            "storage.sync.get" or "storage.sync.getKeys" or "storage.sync.getBytesInUse"=>ExtensionStartupWorkPhase.SyncGet,
            "storage.sync.set" or "storage.sync.remove" or "storage.sync.clear"=>ExtensionStartupWorkPhase.SyncMutation,
            "tabs.query"=>ExtensionStartupWorkPhase.TabsQuery,
            "webNavigation.getAllFrames" or "webNavigation.getFrame"=>ExtensionStartupWorkPhase.FrameSnapshot,
            "runtime.sendMessage"=>ExtensionStartupWorkPhase.RuntimeSend,
            "nativeMessaging.postMessage" or "nativeMessaging.send"=>ExtensionStartupWorkPhase.NativePost,
            "nativeMessaging.ack"=>ExtensionStartupWorkPhase.NativeAck,
            _=>ExtensionStartupWorkPhase.Other
        };
    internal static Queued CaptureQueued()
    {
        try{return current is {Ended:false} window?new(window,Stopwatch.GetTimestamp()):default;}catch{return default;}
    }
    internal static Sample BeginQueued(Queued queued)
    {
        try{
            if(queued.Owner==null || !ReferenceEquals(current,queued.Owner) || queued.Owner.Ended)return default;
            Record(queued.Owner,ExtensionStartupWorkPhase.CreationQueueDelay,queued.Started);
            return Measure(ExtensionStartupWorkPhase.CreationQueueWork);
        }catch{return default;}
    }
    private static void Record(Window window,ExtensionStartupWorkPhase phase,long started)
    {
        try{
            if(!ReferenceEquals(current,window) || window.Ended || (uint)phase>=12)return;
            ref var counter=ref window.Counters[(int)phase];
            if(counter.Count>=MaximumSamples){counter.Capped=true;return;}
            var ticks=Math.Clamp(Stopwatch.GetTimestamp()-started,0,maximumSampleTicks);
            counter.Count++;counter.Total+=ticks;counter.Maximum=Math.Max(counter.Maximum,ticks);
        }catch{ }
    }
    private static string Label(int phase)=>phase switch{
        0=>"local-get",1=>"local-mutation",2=>"sync-get",3=>"sync-mutation",4=>"tabs-query",5=>"frame-snapshot",
        6=>"runtime-send",7=>"native-post",8=>"native-ack",9=>"other",10=>"creationqueue-delay",_=>"creationqueue-work"
    };
    private static string Milliseconds(long ticks)=>(ticks*1000d/Stopwatch.Frequency).ToString("0.000",CultureInfo.InvariantCulture);
    private static void Finish(Window window)
    {
        if(!ReferenceEquals(current,window) || window.Ended)return;
        // Retire before formatting/logging, which may fail or reenter. Only
        // fixed labels and bounded numeric counters can reach this one row.
        window.Ended=true;window.Tab=null;current=null;
        try{
            var line=new StringBuilder("Extension startup work v1 ",1536);
            for(var phase=0;phase<12;phase++){
                if(phase!=0)line.Append("; ");
                var counter=window.Counters[phase];
                line.Append(Label(phase)).Append(" count=").Append(counter.Count.ToString(CultureInfo.InvariantCulture))
                    .Append(" total-ms=").Append(Milliseconds(counter.Total)).Append(" max-ms=").Append(Milliseconds(counter.Maximum))
                    .Append(" capped=").Append(counter.Capped?'1':'0');
            }
            if(line.Length<=MaximumSummaryLength)Log.Write(line.ToString());
        }catch{ }
    }
}
