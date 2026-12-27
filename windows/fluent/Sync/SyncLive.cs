namespace SakerBrowser;

// Decides when to sync (spec section 8): soon after a change here, at once when the server reports one, every five minutes without a
// connection to it. Its methods can be called from any thread; Changed is raised on a pool thread.
internal sealed class SyncLive : IDisposable
{
    internal static readonly TimeSpan Quiet=TimeSpan.FromSeconds(1),Longest=TimeSpan.FromSeconds(5),TabsWait=TimeSpan.FromSeconds(3),TabsEvery=TimeSpan.FromSeconds(10),
        Poll=TimeSpan.FromMinutes(5),FirstRetry=TimeSpan.FromSeconds(5),MaxReconnect=TimeSpan.FromMinutes(1);
    private readonly SyncSession session;private readonly Lock gate=new();private readonly SemaphoreSlim wake=new(0,1);
    private CancellationTokenSource? running;private CancellationTokenSource? stream;private Task worker=Task.CompletedTask,listener=Task.CompletedTask;
    // Milliseconds of Environment.TickCount64; long.MaxValue for never.
    private long changeFirst=long.MaxValue,changeDue=long.MaxValue,tabsDue=long.MaxValue,tabsSent=long.MinValue/2,nowDue=long.MaxValue,retryDue=long.MaxValue,pollDue=long.MaxValue;
    // The server asked not to be asked again before this. Only the user may be faster.
    private long notBefore=long.MinValue;
    // Listening again waits for a sync that works, or for Reconnect.
    private bool blocked;
    private bool connected;private int failures;private TaskCompletionSource? idle;

    internal SyncLive(SyncSession session)=>this.session=session;

    // Something in Settings › Sync, the list of other devices' tabs, or an add-on offer may have changed.
    internal event Action? Changed;
    internal bool Syncing {get;private set;}
    // Whether the server says at once when something changes. Otherwise it is asked every five minutes.
    internal bool Connected {get{lock(gate)return connected;}}
    // Why the last sync failed, or null. A SyncLateRemoval waits for Answer.
    internal Exception? Problem {get;private set;}

    private static long Now=>Environment.TickCount64;

    // Starts syncing a linked profile, or starts again after signing in.
    internal void Start()
    {
        lock(gate){
            if(running!=null)return;
            running=new();var token=running.Token;Problem=null;failures=0;notBefore=long.MinValue;blocked=false;nowDue=Now;pollDue=Now+(long)Poll.TotalMilliseconds;
            worker=Task.Run(()=>Work(token));listener=Task.Run(()=>Listen(token));
        }
    }

    internal async Task Stop()
    {
        Task a,b;
        lock(gate){if(running==null)return;running.Cancel();running=null;a=worker;b=listener;changeFirst=changeDue=tabsDue=nowDue=retryDue=pollDue=long.MaxValue;}
        await Task.WhenAll(a,b).ConfigureAwait(false);
    }
    public void Dispose()=>_=Stop();

    private void Signal(){if(wake.CurrentCount==0)try{wake.Release();}catch(SemaphoreFullException){}}

    // The user changed something that syncs: sent after a second without another change, and at most five seconds after the first.
    internal void LocalChanged()
    {
        lock(gate){
            if(running==null)return;
            changeFirst=Math.Min(changeFirst,Now);changeDue=Math.Min(Now+(long)Quiet.TotalMilliseconds,changeFirst+(long)Longest.TotalMilliseconds);
        }
        Signal();
    }

    // This device's open tabs changed: sent after three seconds, at most every ten.
    internal void TabsChanged()
    {
        lock(gate){
            if(running==null||tabsDue!=long.MaxValue)return;
            tabsDue=Math.Max(Now+(long)TabsWait.TotalMilliseconds,tabsSent+(long)TabsEvery.TotalMilliseconds);
        }
        Signal();
    }

    internal void SyncNow(){lock(gate){if(running==null)return;nowDue=Now;notBefore=long.MinValue;}Signal();}

    // The network came back, or the computer woke: a connection from before may be dead without saying so.
    internal void Reconnect()
    {
        // What waits for the cancellation goes on elsewhere, never on this thread and under the lock.
        lock(gate){if(running==null)return;_=stream?.CancelAsync();nowDue=Now;}
        Signal();
    }

    // Completes when nothing is waiting to be sent, or the attempt failed. For tests and for closing the app.
    internal Task WhenIdle()
    {
        lock(gate){
            if(running==null||!Syncing&&Math.Min(changeDue,Math.Min(tabsDue,nowDue))==long.MaxValue)return Task.CompletedTask;
            return (idle??=new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
        }
    }

    private async Task Work(CancellationToken cancellation)
    {
        try{
            while(true){
                long due;lock(gate){due=Math.Min(Math.Min(changeDue,tabsDue),Math.Min(nowDue,Math.Min(retryDue,connected?long.MaxValue:pollDue)));if(due!=long.MaxValue)due=Math.Max(due,notBefore);}
                long wait=due==long.MaxValue?Timeout.Infinite:Math.Clamp(due-Now,0,int.MaxValue);
                if(wait!=0){await wake.WaitAsync((int)wait,cancellation).ConfigureAwait(false);if(Now<due)continue;}
                cancellation.ThrowIfCancellationRequested();
                bool tabs;
                lock(gate){
                    // Open tabs go along once it is their time; the first sync of a run sends them too.
                    tabs=tabsDue<=Now||tabsSent<0;if(tabs){tabsDue=long.MaxValue;tabsSent=Now;}
                    changeFirst=changeDue=nowDue=retryDue=long.MaxValue;pollDue=Now+(long)Poll.TotalMilliseconds;Syncing=true;
                }
                Changed?.Invoke();
                Exception? problem=null;
                try{await session.Sync(tabs,cancellation).ConfigureAwait(false);}
                catch(OperationCanceledException) when(cancellation.IsCancellationRequested){throw;}
                catch(Exception error){problem=error;}
                lock(gate){
                    Syncing=false;Problem=problem;
                    if(problem==null){failures=0;if(blocked)_=stream?.CancelAsync();}
                    else if(Retries(problem)){
                        // Longer each time, up to five minutes, or as long as the server asks for.
                        var delay=TimeSpan.FromSeconds(Math.Min(Poll.TotalSeconds,FirstRetry.TotalSeconds*Math.Pow(2,Math.Min(failures++,10))));
                        if(problem is SyncException{RetryAfter:{} asked}){notBefore=Now+(long)asked.TotalMilliseconds;if(asked>delay)delay=asked;}
                        retryDue=Now+(long)delay.TotalMilliseconds;if(tabs)tabsDue=retryDue;
                    // Another certificate, or a way round what was in between, may come by itself. The rest needs the user.
                    }else if(problem is SyncLateRemoval or SyncException{Error:SyncError.SignedOut or SyncError.NotSignedIn or SyncError.SpaceGone})pollDue=long.MaxValue;
                    if(Math.Min(changeDue,Math.Min(tabsDue,nowDue))==long.MaxValue||problem!=null){idle?.TrySetResult();idle=null;}
                }
                if(problem!=null)SyncLog.Write(problem is SyncException known?known.LogText:problem.GetType().Name);
                Changed?.Invoke();
            }
        }catch(OperationCanceledException){}
        finally{lock(gate){Syncing=false;idle?.TrySetResult();idle=null;}}
    }

    // Whether trying again soon can help. Otherwise something has to change first.
    private static bool Retries(Exception problem)=>problem is not SyncLateRemoval&&!(problem is SyncException{Error:SyncError.SignedOut or SyncError.NotSignedIn or SyncError.SpaceGone
        or SyncError.CertificateChanged or SyncError.UntrustedCertificate or SyncError.WrongAddress or SyncError.BundleRollback});

    private async Task Listen(CancellationToken cancellation)
    {
        var delay=Quiet;
        while(!cancellation.IsCancellationRequested){
            using var current=CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            lock(gate)stream=current;
            try{
                long started=Now;TimeSpan? asked=null;bool wait=false;
                try{
                    await session.Listen(()=>{lock(gate){connected=true;nowDue=Now;}Signal();},()=>{lock(gate)nowDue=Now;Signal();},current.Token).ConfigureAwait(false);
                }catch(OperationCanceledException){}
                catch(Exception error){
                    asked=(error as SyncException)?.RetryAfter;wait=!Retries(error);
                    if(error is not SyncException)SyncLog.Write("Listening for changes: "+error.GetType().Name);
                }
                bool again=current.IsCancellationRequested,was;
                // What stops it stops the sync too, which reports it.
                lock(gate){was=connected;connected=false;if(wait&&!again){blocked=true;nowDue=Now;}}
                if(was)Changed?.Invoke();
                // The network came back: at once. A connection that lasted starts from the shortest wait again.
                if(again||Now-started>10_000)delay=Quiet;
                if(again)continue;
                if(wait){
                    Signal();
                    try{await Task.Delay(Timeout.Infinite,current.Token).ConfigureAwait(false);}catch(OperationCanceledException){}
                }
                var pause=asked>delay?asked.Value:delay;delay=delay*2<MaxReconnect?delay*2:MaxReconnect;
                // Also after a sync that worked: one that works while listening doesn't must not make both go round without a pause.
                try{await Task.Delay(pause,wait?cancellation:current.Token).ConfigureAwait(false);}catch(OperationCanceledException){delay=Quiet;}
            }finally{lock(gate){blocked=false;if(ReferenceEquals(stream,current))stream=null;}}
        }
    }
}
