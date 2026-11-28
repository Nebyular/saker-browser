using System.Diagnostics;
using System.Globalization;

namespace SakerBrowser;

// Fixed stage names and scalar timings only. These observations measure work;
// an end record is not an integrity/admission success receipt. No native engine
// call, profile path, package identity or provider payload belongs in this log.
internal static class StartupWorkDiagnostics
{
    internal enum Stage
    {
        ViewportStartup, ProfileInitialization, ProfileOpen, WebsiteDataPreparation,
        ExtensionRegistryLoad, WebsitePermissionsOpen, ProfilePublication,
        ReviewedBackendSelection, HostConstruction, FeatureAttachment,
        InitialTabs, NativeAdmission, NativeModuleValidation, NativeSourceValidation,
        NativeHostValidation, ExtensionCapabilities, ExtensionPackageRevalidation,
        ExtensionProvenancePreparation
    }
    // Startup-only diagnostics carry an ordinal, never package identity/data.
    // A shared liveness flag suppresses logging from captured async contexts
    // after the constructor exits. No reader/verification authority is created.
    internal enum RegistryStep { ManagerSetup, RegistryRead, RegistryPersist, RegistrySeal, PackageLease, ProvenanceLease, ManifestParse, ProvenanceVerify, ReceiptRead, ReceiptUnprotect, ReceiptMetadata, ArchiveHash, ArchiveInventory, ExtractedVerify, NamespaceCheck, InstallState }
    private sealed class RegistrySession { internal int Active=1; }
    private sealed record RegistryContext(RegistrySession Session,int Ordinal);
    private static readonly AsyncLocal<RegistryContext?> registryContext=new();
    private sealed class RegistryContextLease(RegistryContext? previous,RegistryContext current,bool ownsSession) : IDisposable
    {
        private int ended;
        public void Dispose()
        {
            if(Interlocked.Exchange(ref ended,1)!=0)return;
            if(ownsSession)Volatile.Write(ref current.Session.Active,0);
            try{registryContext.Value=previous;}catch{ /* Diagnostics cannot change startup cleanup. */ }
        }
    }
    internal static IDisposable? RegistryDiagnostics(bool enabled)
    {
        if(!enabled)return null;
        try{
            var previous=registryContext.Value;var current=new RegistryContext(new RegistrySession(),-1);
            var lease=new RegistryContextLease(previous,current,true);registryContext.Value=current;return lease;
        }catch{return null;}
    }
    internal static IDisposable? RegistryPackage(int ordinal)
    {
        try{
            var previous=registryContext.Value;if(previous==null || Volatile.Read(ref previous.Session.Active)==0 || ordinal is <0 or >63)return null;
            var current=new RegistryContext(previous.Session,ordinal);var lease=new RegistryContextLease(previous,current,false);registryContext.Value=current;return lease;
        }catch{return null;}
    }
    internal static IDisposable? MeasureRegistry(RegistryStep step,int count=0,long bytes=0)
    {
        try{
            var current=registryContext.Value;
            return current==null || Volatile.Read(ref current.Session.Active)==0 || !Enum.IsDefined(step)?null:new RegistryTiming(current,step,count,bytes);
        }catch{return null;}
    }
    private sealed class RegistryTiming : IDisposable
    {
        private readonly RegistryContext context;
        private readonly RegistryStep step;
        private readonly long started;
        private readonly int count,thread;
        private readonly long bytes;
        private int ended;
        public RegistryTiming(RegistryContext context,RegistryStep step,int count,long bytes)
        {this.context=context;this.step=step;this.count=Math.Clamp(count,0,10240);this.bytes=Math.Clamp(bytes,0,128L*1024*1024);thread=Environment.CurrentManagedThreadId;started=Stopwatch.GetTimestamp();}
        public void Dispose()
        {
            if(Interlocked.Exchange(ref ended,1)!=0)return;
            try{
                if(Volatile.Read(ref context.Session.Active)==0)return;
                var elapsed=Stopwatch.GetElapsedTime(started).TotalMilliseconds.ToString("F3",CultureInfo.InvariantCulture);
                Log.Write($"STARTUP_REGISTRY_PHASE stage={step} ordinal={context.Ordinal} elapsedMs={elapsed} count={count} bytes={bytes} beginThread={thread} endThread={Environment.CurrentManagedThreadId}");
            }catch{ /* Fixed telemetry must not replace success, failure or cancellation. */ }
        }
    }
    private static long sequence;
    internal static Scope Begin(Stage stage,int count=0)=>new(stage,count);
    internal sealed class Scope : IDisposable
    {
        private readonly Stage stage;
        private readonly int count,thread;
        private readonly long id,started;
        private int ended;
        internal Scope(Stage stage,int count)
        {
            this.stage=stage;this.count=count;thread=Environment.CurrentManagedThreadId;
            id=Interlocked.Increment(ref sequence);started=Stopwatch.GetTimestamp();
            Log.Write($"STARTUP_WORK stage={stage} phase=begin id={id} thread={thread} count={count}");
        }
        public void Dispose()
        {
            if(Interlocked.Exchange(ref ended,1)!=0)return;
            var milliseconds=Stopwatch.GetElapsedTime(started).TotalMilliseconds.ToString("F3",CultureInfo.InvariantCulture);
            Log.Write($"STARTUP_WORK stage={stage} phase=end id={id} elapsedMs={milliseconds} beginThread={thread} endThread={Environment.CurrentManagedThreadId} count={count}");
        }
    }
}
