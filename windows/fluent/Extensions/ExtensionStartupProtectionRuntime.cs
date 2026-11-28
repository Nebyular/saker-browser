namespace SakerBrowser.Extensions;

// Host readiness only: parser completion plus a real current blocking listener
// published to the native request bridge. A listener's returned Promise still
// owns the extension's filter readiness; this class never invents that signal.
internal sealed class ExtensionStartupProtection : IDisposable
{
    private sealed class Owner(InstalledExtension package)
    {
        internal readonly InstalledExtension Package=package;
        internal string Epoch="";
        internal bool ParserReady,ListenerPublished;
        internal bool Ready=>Epoch.Length!=0 && ParserReady && ListenerPublished;
    }
    private readonly object gate=new();
    private readonly Dictionary<string,Owner> owners=new(StringComparer.Ordinal);
    private readonly Action changed;
    private TaskCompletionSource signal=NewSignal();
    private bool disposed;
    private long revision;
    internal ExtensionStartupProtection(Action changed)=>this.changed=changed;
    private static TaskCompletionSource NewSignal()=>new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal bool IsPending {get{lock(gate)return !disposed && owners.Values.Any(value=>!value.Ready);}}
    internal bool IsPendingFor(InstalledExtension package){lock(gate)return !disposed && owners.TryGetValue(package.Id,out var owner) && ReferenceEquals(owner.Package,package) && !owner.Ready;}
    internal bool IsWaitingFor(InstalledExtension package){lock(gate)return !disposed && owners.TryGetValue(package.Id,out var owner) && ReferenceEquals(owner.Package,package) && owner.Epoch.Length!=0 && !owner.Ready;}
    internal int PendingOwners {get{lock(gate)return owners.Values.Count(value=>!value.Ready);}}
    internal long Revision {get{lock(gate)return revision;}}

    // Caller supplies currently enabled, granted webRequestBlocking background
    // packages. Exact registry object identity prevents an updated/reinstalled
    // package from inheriting the previous document's readiness.
    internal void Reconcile(IEnumerable<InstalledExtension> required)
    {
        var next=required.ToDictionary(value=>value.Id,StringComparer.Ordinal);bool mutated=false;
        lock(gate){
            ObjectDisposedException.ThrowIf(disposed,this);
            foreach(var id in owners.Keys.Where(id=>!next.ContainsKey(id)).ToArray()){owners.Remove(id);mutated=true;}
            foreach(var pair in next)if(!owners.TryGetValue(pair.Key,out var old)||!ReferenceEquals(old.Package,pair.Value)){owners[pair.Key]=new(pair.Value);mutated=true;}
            if(mutated)SignalLocked();
        }
        if(mutated)changed();
    }
    internal bool BeginBackground(InstalledExtension package,string epoch)
    {
        if(string.IsNullOrEmpty(epoch))throw new ArgumentException("A native background epoch is required.",nameof(epoch));
        return Update(package,null,owner=>{if(owner.Epoch==epoch)return false;owner.Epoch=epoch;owner.ParserReady=false;owner.ListenerPublished=false;return true;});
    }
    internal bool ParserReady(InstalledExtension package,string epoch)=>Update(package,epoch,owner=>{if(owner.ParserReady)return false;owner.ParserReady=true;return true;});
    // Positive readiness requires the explicit expected startup event (default
    // before-request), plus accepted native publication for every current
    // supported blocking phase of the exact realm. A first listener alone never
    // proves completeness. Removal/contract invalidation closes immediately;
    // parser, package identity and epoch gates remain independent.
    internal bool BlockingListenerPublished(InstalledExtension package,string epoch,bool present)=>Update(package,epoch,owner=>{if(owner.ListenerPublished==present)return false;owner.ListenerPublished=present;return true;});
    internal bool RetireBackground(InstalledExtension package,string epoch)=>Update(package,epoch,owner=>{if(owner.Epoch.Length==0)return false;owner.Epoch="";owner.ParserReady=false;owner.ListenerPublished=false;return true;});
    private bool Update(InstalledExtension package,string? epoch,Func<Owner,bool> update)
    {
        bool mutated;
        lock(gate){
            if(disposed||!owners.TryGetValue(package.Id,out var owner)||!ReferenceEquals(owner.Package,package)||epoch!=null&&owner.Epoch!=epoch)return false;
            mutated=update(owner);if(mutated)SignalLocked();
        }
        if(mutated)changed();return mutated;
    }
    private void SignalLocked(){revision++;var previous=signal;signal=NewSignal();previous.TrySetResult();}
    internal async Task WaitUntilReadyAsync(CancellationToken cancellation)
    {
        while(true){
            cancellation.ThrowIfCancellationRequested();
            Task wait;
            lock(gate){ObjectDisposedException.ThrowIf(disposed,this);if(owners.Values.All(value=>value.Ready))return;wait=signal.Task;}
            await wait.WaitAsync(cancellation).ConfigureAwait(false);
        }
    }
    public void Dispose(){lock(gate){if(disposed)return;disposed=true;owners.Clear();signal.TrySetResult();}}
}
