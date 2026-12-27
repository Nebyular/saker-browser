using System.Security.Cryptography;
using Microsoft.UI.Dispatching;

namespace SakerBrowser.Extensions;

// Inactive host for the new native per-task resource authority. Native code
// admits a callback; URL/JSON facts alone can never create a callback or owner.
internal sealed class ExtensionFrameResourceRuntime : IDisposable
{
    private sealed class Owner(IntPtr handle,InstalledExtension package,Func<bool> current,long revision)
    {
        internal readonly IntPtr Handle=handle;
        internal readonly InstalledExtension Package=package;
        internal readonly Func<bool> CallerCurrent=current;
        internal readonly long Revision=revision;
        internal readonly TaskCompletionSource Drained=new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool Active=true,Ready,Registering=true,Released;
    }
    private sealed class Page(IntPtr handle,InstalledExtension? privateRootOwner,Func<bool> current)
    {
        internal readonly IntPtr Handle=handle;
        // Captured by the native-attested root registry, never inferred from a
        // request URL. Ordinary pages keep null and still require WAR entries.
        internal readonly InstalledExtension? PrivateRootOwner=privateRootOwner;
        internal readonly Func<bool> CallerCurrent=current;
        internal bool Active=true;
    }
    private sealed class Pending(ulong id,Page page,Owner owner,string path,string method,bool privateResource,long revision,uint diagnosticKind)
    {
        internal readonly ulong Id=id;
        internal readonly Page Page=page;
        internal readonly Owner Owner=owner;
        internal readonly string Path=path,Method=method;
        internal readonly bool PrivateResource=privateResource;
        internal readonly uint DiagnosticKind=diagnosticKind;
        internal readonly long Revision=revision;
        internal readonly CancellationTokenSource Cancellation=new(TimeSpan.FromSeconds(25));
        internal CancellationTokenRegistration Timeout;
        internal bool Active=true;
        internal int Cleaned;
    }
    private readonly ExtensionManager manager;
    private readonly ExtensionFrameResourceNative native;
    private readonly ExtensionResourceSchemeNative transport;
    private readonly DispatcherQueue dispatcher;
    private readonly ExtensionFrameResourceNative.StartTask start;
    private readonly ExtensionFrameResourceNative.StopTask stop;
    private readonly Dictionary<IntPtr,Owner> owners=[];
    private readonly Dictionary<IntPtr,Page> pages=[];
    private readonly Dictionary<ulong,Pending> pending=[];
    // Four fixed16MiB reservations cover every detached managed response until
    // its UI completion/discard. A worker keeps its slot while UI work is queued.
    private readonly SemaphoreSlim reads=new(4,4);
    private long revision;
    private bool disposed;
    // As for the public scheme: the extension that owns the file can refuse
    // it before anything is read. Set by the host.
    internal Func<ExtensionResourceAccess,CancellationToken,Task<bool>>? AccessReview;
    private readonly TaskCompletionSource drained=new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal Task Drained=>drained.Task;
    private ExtensionFrameResourceRuntime(ExtensionManager manager,ExtensionFrameResourceNative native,ExtensionResourceSchemeNative transport)
    {
        this.manager=manager;this.native=native;this.transport=transport;
        dispatcher=DispatcherQueue.GetForCurrentThread()??throw new InvalidOperationException("Private resources require the browser dispatcher.");
        start=Started;stop=Stopped;manager.Changed+=Changed;
    }
    internal static ExtensionFrameResourceRuntime? TryCreate(ExtensionManager manager,IntPtr admittedModule)
    {
        var native=ExtensionFrameResourceNative.TryCreate(admittedModule);
        var transport=ExtensionResourceSchemeNative.TryCreate(admittedModule);
        return native!=null && transport is {SupportsOrigins:true}?new(manager,native,transport):null;
    }
    private void Thread(){if(!dispatcher.HasThreadAccess)throw new InvalidOperationException("Private resource native state belongs to the browser dispatcher.");}
    private bool PackageCurrent(Owner owner)=>manager.Installed.Any(value=>ReferenceEquals(value,owner.Package) && value.Enabled && value.Unsupported.Length==0);
    private bool Current(Owner owner)=>!disposed && owner.Active && owner.Ready && owner.Revision==Volatile.Read(ref revision)
        && owners.TryGetValue(owner.Handle,out var actual) && ReferenceEquals(actual,owner) && PackageCurrent(owner) && owner.CallerCurrent();

    // Caller must await this BEFORE registering entries/creating any owner WebPage.
    // The mandatory predicate captures the actual creator lease, never page input.
    internal async Task RegisterOwnerAsync(IntPtr ownerRef,InstalledExtension package,Func<bool> callerCurrent,ulong policyRevision,CancellationToken cancellation=default)
    {
        Thread();ObjectDisposedException.ThrowIf(disposed,this);ArgumentNullException.ThrowIfNull(callerCurrent);
        if(ownerRef==IntPtr.Zero || policyRevision==0)throw new UnauthorizedAccessException("PrivateResourceRegistration:Input");
        if(owners.Count>=32)throw new UnauthorizedAccessException("PrivateResourceRegistration:OwnerQuota");
        if(owners.ContainsKey(ownerRef))throw new UnauthorizedAccessException("PrivateResourceRegistration:DuplicateOwner");
        if(!manager.Installed.Any(value=>ReferenceEquals(value,package) && value.Enabled && value.Unsupported.Length==0))throw new UnauthorizedAccessException("PrivateResourceRegistration:InputPackage");
        if(!callerCurrent())throw new UnauthorizedAccessException("PrivateResourceRegistration:InputCreator");
        native.Retain(ownerRef);var owner=new Owner(ownerRef,package,callerCurrent,Volatile.Read(ref revision));owners.Add(ownerRef,owner);
        ExtensionFrameManifestPolicy? policy=null;Exception? failure=null;byte[]? bytes=null;
        var held=false;using var timeout=CancellationTokenSource.CreateLinkedTokenSource(cancellation);timeout.CancelAfter(TimeSpan.FromSeconds(25));
        try{await reads.WaitAsync(timeout.Token).ConfigureAwait(false);held=true;bytes=await manager.ReadPrivateResourceAsync(package,"manifest.json",timeout.Token).ConfigureAwait(false);policy=ExtensionFrameManifestPolicy.Read(bytes);}
        catch(Exception error){failure=error;}
        finally{if(bytes!=null)CryptographicOperations.ZeroMemory(bytes);if(held)reads.Release();}
        var completion=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if(!dispatcher.TryEnqueue(()=>{
            owner.Registering=false;
            try{
                cancellation.ThrowIfCancellationRequested();
                if(failure!=null)throw new InvalidDataException("PrivateResourceRegistration:PolicyRead",failure);
                // Fixed guard names distinguish revocation before native policy
                // configuration from a genuine native Configure false result.
                if(disposed)throw new UnauthorizedAccessException("PrivateResourceRegistration:Disposed");
                if(!owner.Active)throw new UnauthorizedAccessException("PrivateResourceRegistration:OwnerInactive");
                if(owner.Revision!=Volatile.Read(ref revision))throw new UnauthorizedAccessException("PrivateResourceRegistration:RevisionChanged");
                if(!owners.TryGetValue(ownerRef,out var actual) || !ReferenceEquals(actual,owner))throw new UnauthorizedAccessException("PrivateResourceRegistration:OwnerBindingChanged");
                if(!PackageCurrent(owner))throw new UnauthorizedAccessException("PrivateResourceRegistration:CurrentPackage");
                if(!owner.CallerCurrent())throw new UnauthorizedAccessException("PrivateResourceRegistration:CurrentCreator");
                if(!native.Configure(ownerRef,policyRevision,policy!))throw new UnauthorizedAccessException("PrivateResourceRegistration:NativeConfigureRejected");
                owner.Ready=true;completion.SetResult();
            }catch(Exception error){Invalidate(owner);completion.SetException(error);}
            finally{ReleaseRetired(owner);}
        }))throw new InvalidOperationException("The browser dispatcher is shutting down; owner registration was not published.");
        await completion.Task.ConfigureAwait(false);
    }
    // Existing ordinary role2 moz handler must already be attached to this page.
    internal void AttachPage(IntPtr pageRef,InstalledExtension? privateRootOwner,Func<bool> pageCurrent)
    {
        Thread();ObjectDisposedException.ThrowIf(disposed,this);
        ArgumentNullException.ThrowIfNull(pageCurrent);
        if(pageRef==IntPtr.Zero || !pageCurrent())throw new ArgumentException("An actual current native page is required.");
        if(pages.ContainsKey(pageRef))return;if(pages.Count>=128)throw new InvalidOperationException("Private-resource page limit reached.");
        var page=new Page(pageRef,privateRootOwner,pageCurrent);pages.Add(pageRef,page);
        try{if(!native.Attach(pageRef,start,stop))throw new InvalidOperationException("The native private-resource client could not attach.");}
        catch{pages.Remove(pageRef);page.Active=false;throw;}
    }
    internal void DetachPage(IntPtr pageRef)
    {
        Thread();if(!pages.Remove(pageRef,out var page))return;page.Active=false;
        native.Detach(pageRef);
        foreach(var operation in pending.Values.Where(value=>ReferenceEquals(value.Page,page)).ToArray())Cancel(operation,true);
    }
    internal void InvalidateOwner(IntPtr ownerRef){Thread();if(owners.TryGetValue(ownerRef,out var owner))Invalidate(owner);}
    // Completes only after this runtime's exact owner retain and all registering
    // readers/callbacks are released. Native wire/task references keep their own
    // native lifetime; this is never a claim that IPC tombstones were recycled.
    internal Task InvalidateOwnerAsync(IntPtr ownerRef)
    {Thread();if(!owners.TryGetValue(ownerRef,out var owner))return Task.CompletedTask;Invalidate(owner);return owner.Drained.Task;}
    private void Invalidate(Owner owner)
    {
        if(owner.Active){owner.Active=false;native.Invalidate(owner.Handle);}
        foreach(var operation in pending.Values.Where(value=>ReferenceEquals(value.Owner,owner)).ToArray())Cancel(operation,true);
        ReleaseRetired(owner);
    }
    private void ReleaseRetired(Owner owner)
    {
        // Pending work holds the managed Owner. Its native ref stays retained
        // until callback cancellation and every asynchronous read have drained.
        if(owner.Active || owner.Registering || owner.Released || pending.Values.Any(value=>ReferenceEquals(value.Owner,owner)))return;
        owner.Released=true;owners.Remove(owner.Handle);native.Release(owner.Handle);owner.Drained.TrySetResult();CheckDrained();
    }
    private static string ResourcePath(string address,string ownerID)
    {
        if(address.Length>8192 || !Uri.TryCreate(address,UriKind.Absolute,out var uri) || uri.Scheme!="moz-extension" || uri.Host!=ownerID
            || uri.UserInfo.Length!=0 || !uri.IsDefaultPort)throw new UnauthorizedAccessException("The private resource target is foreign.");
        var relative=uri.GetComponents(UriComponents.Path,UriFormat.UriEscaped);
        if(relative.Contains("%2f",StringComparison.OrdinalIgnoreCase) || relative.Contains("%5c",StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("Encoded package separator refused.");
        var path=ExtensionManager.NormalizeResourcePath(Uri.UnescapeDataString(relative));
        if(path.Length==0 || path.EndsWith('/'))throw new InvalidDataException("A package file is required.");return path;
    }
    private void Started(IntPtr pageRef,IntPtr ownerRef,ulong id,IntPtr request,uint kind,IntPtr info)
    {
        // Unmanaged callbacks never propagate exceptions into WebKit.
        var privateRoot=false;
        try{
            Thread();
            privateRoot=pages.TryGetValue(pageRef,out var observedPage) && observedPage.PrivateRootOwner!=null;
            ExtensionFrameFlowDiagnostics.Mark(ExtensionFrameFlowDiagnostics.Stage.ResourceStart,ExtensionFrameFlowDiagnostics.Result.Observed,privateRoot,kind);
            if(disposed || id==0 || pending.ContainsKey(id) || kind is not (1 or 2) || pending.Count>=128
                || !pages.TryGetValue(pageRef,out var page) || !page.Active || !page.CallerCurrent() || !owners.TryGetValue(ownerRef,out var owner) || !Current(owner)
                || pending.Values.Count(value=>ReferenceEquals(value.Page,page))>=32)throw new UnauthorizedAccessException();
            var facts=native.Request(request);if(facts.Method is not ("GET" or "HEAD"))throw new UnauthorizedAccessException();
            var path=ResourcePath(facts.URL,owner.Package.Id);
            // Native kind distinguishes a pending navigation ticket (1) from a
            // committed document resource (2), not public from private access.
            // A private-root child ticket has already passed exact same-owner,
            // target/ancestor/creator lifetime checks in RegisterEntry. Preserve
            // that captured owner here and again at completion. Ordinary-page
            // entry tickets still require a declared web-accessible HTML file.
            if(page.PrivateRootOwner is {} rootOwner && !ReferenceEquals(rootOwner,owner.Package))throw new UnauthorizedAccessException();
            if(kind==1 && (Path.GetExtension(path).ToLowerInvariant() is not (".html" or ".htm")
                || page.PrivateRootOwner==null && !manager.HasWebAccessibleResourcePath(owner.Package.Id,path)))throw new UnauthorizedAccessException();
            var operation=new Pending(id,page,owner,path,facts.Method,kind==2 || page.PrivateRootOwner!=null,Volatile.Read(ref revision),kind);pending.Add(id,operation);
            ExtensionFrameFlowDiagnostics.Mark(ExtensionFrameFlowDiagnostics.Stage.ResourceAdmission,operation.PrivateResource?ExtensionFrameFlowDiagnostics.Result.PrivateRead:ExtensionFrameFlowDiagnostics.Result.PublicRead,privateRoot,kind);
            operation.Timeout=operation.Cancellation.Token.Register(()=>dispatcher.TryEnqueue(()=>Cancel(operation,true)));
            // A website opening a declared page in a frame is reviewed; an
            // extension's own pages and their resources are not.
            if(kind==1 && page.PrivateRootOwner==null && AccessReview is {} review){
                var address=ExtensionResourceSchemeRuntime.ReviewUrl(ExtensionResourceSchemeRuntime.OriginScheme+"://"+owner.Package.Id+"/",path,facts.URL);
                if(!dispatcher.TryEnqueue(()=>ReviewAndRead(operation,review,address))){Cancel(operation,true);Finish(operation,[],false);}
            }else _=ReadAsync(operation);
        }catch{ExtensionFrameFlowDiagnostics.Mark(ExtensionFrameFlowDiagnostics.Stage.ResourceAdmission,ExtensionFrameFlowDiagnostics.Result.Rejected,privateRoot,kind);try{transport.Abort(id);}catch{/* Callback boundary; native owns task retirement. */}}
    }
    private async void ReviewAndRead(Pending operation,Func<ExtensionResourceAccess,CancellationToken,Task<bool>> review,string address)
    {
        var allowed=false;
        try{
            allowed=Current(operation) && await review(new(operation.Page.Handle,operation.Owner.Package.Id,null,new(address,operation.Method,"","","0",false),"sub_frame"),operation.Cancellation.Token) && Current(operation);
        }catch(Exception error){Log.Write("Extension frame review: "+error.GetType().Name);}
        if(allowed){_=ReadAsync(operation);return;}
        ExtensionFrameFlowDiagnostics.Mark(ExtensionFrameFlowDiagnostics.Stage.ResourceAdmission,ExtensionFrameFlowDiagnostics.Result.Rejected,false,operation.DiagnosticKind);
        try{Cancel(operation,true);}finally{Finish(operation,[],false);}
    }
    private bool Current(Pending operation)=>operation.Active && !operation.Cancellation.IsCancellationRequested && operation.Revision==Volatile.Read(ref revision)
        && pending.TryGetValue(operation.Id,out var actual) && ReferenceEquals(actual,operation) && operation.Page.Active && operation.Page.CallerCurrent()
        && pages.TryGetValue(operation.Page.Handle,out var page) && ReferenceEquals(page,operation.Page) && Current(operation.Owner);
    private async Task ReadAsync(Pending operation)
    {
        byte[] body=[];string mime="text/plain";var held=false;var success=false;long reading=0;
        try{
            await reads.WaitAsync(operation.Cancellation.Token).ConfigureAwait(false);held=true;reading=System.Diagnostics.Stopwatch.GetTimestamp();
            if(operation.Revision!=Volatile.Read(ref revision))throw new OperationCanceledException();
            body=operation.PrivateResource?await manager.ReadPrivateResourceAsync(operation.Owner.Package,operation.Path,operation.Cancellation.Token).ConfigureAwait(false)
                :await manager.ReadPublicResourceAsync(operation.Owner.Package,operation.Path,operation.Cancellation.Token).ConfigureAwait(false);
            var large=operation.PrivateResource && (Path.GetExtension(operation.Path).ToLowerInvariant() is ".wasm" or ".txt");
            if(body.Length>(large?16:8)*1024*1024)throw new InvalidDataException("Private resource exceeds its read limit.");
            mime=ExtensionResourceServer.Mime(operation.Path);success=true;
        }catch(Exception error){
            // A denied, cancelled or malformed resource always fails natively.
            // A cancellation counts only after 10 s of reading: a stop or a slot wait is not the package's fault.
            if(operation.PrivateResource && error is not ArgumentException && (error is not OperationCanceledException || reading!=0 && System.Diagnostics.Stopwatch.GetElapsedTime(reading)>=TimeSpan.FromSeconds(10)))
                manager.ReportPrivateResourceFailed(operation.Owner.Package,operation.Page.Handle,error);
        }
        ExtensionFrameFlowDiagnostics.Mark(ExtensionFrameFlowDiagnostics.Stage.ResourceRead,success?ExtensionFrameFlowDiagnostics.Result.Accepted:ExtensionFrameFlowDiagnostics.Result.Rejected,operation.Page.PrivateRootOwner!=null,operation.DiagnosticKind);
        var result=body;var reservation=held;
        if(!dispatcher.TryEnqueue(()=>{
            try{
                if(success && Current(operation)){
                    // Native completion independently rechecks task authority and
                    // adds the exact frozen CSP/CORP/nosniff/no-store headers.
                    var completed=transport.Complete(operation.Id,200,mime,operation.Method=="HEAD"?[]:result,policy:null,privateResponse:true);
                    ExtensionFrameFlowDiagnostics.Mark(ExtensionFrameFlowDiagnostics.Stage.ResourceComplete,completed?ExtensionFrameFlowDiagnostics.Result.Accepted:ExtensionFrameFlowDiagnostics.Result.Rejected,operation.Page.PrivateRootOwner!=null,operation.DiagnosticKind);
                    if(!completed)transport.Abort(operation.Id);
                }else{ExtensionFrameFlowDiagnostics.Mark(ExtensionFrameFlowDiagnostics.Stage.ResourceComplete,ExtensionFrameFlowDiagnostics.Result.Stale,operation.Page.PrivateRootOwner!=null,operation.DiagnosticKind);transport.Abort(operation.Id);}
            }catch{ExtensionFrameFlowDiagnostics.Mark(ExtensionFrameFlowDiagnostics.Stage.ResourceComplete,ExtensionFrameFlowDiagnostics.Result.Fault,operation.Page.PrivateRootOwner!=null,operation.DiagnosticKind);try{transport.Abort(operation.Id);}catch{}}
            finally{Finish(operation,result,reservation);}
        })){
            // No native calls on a worker during dispatcher shutdown. Release
            // managed response/quota here; the detached native client owns stop.
            Cleanup(operation,result,reservation);
        }
    }
    private void Stopped(ulong id,uint reason,IntPtr info)
    {try{Thread();if(pending.TryGetValue(id,out var operation))Cancel(operation,false);}catch{/* Native callback boundary. */}}
    private void Cancel(Pending operation,bool abort)
    {
        if(!operation.Active)return;operation.Active=false;operation.Cancellation.Cancel();
        if(abort)try{transport.Abort(operation.Id);}catch{}
        // Keep the entry/native owner until the worker releases its slot/buffer.
    }
    private void Finish(Pending operation,byte[] body,bool held)
    {
        operation.Active=false;
        if(pending.TryGetValue(operation.Id,out var actual) && ReferenceEquals(actual,operation))pending.Remove(operation.Id);
        Cleanup(operation,body,held);ReleaseRetired(operation.Owner);
    }
    private void Cleanup(Pending operation,byte[] body,bool held)
    {
        if(Interlocked.Exchange(ref operation.Cleaned,1)!=0)return;
        CryptographicOperations.ZeroMemory(body);if(held)reads.Release();operation.Timeout.Dispose();operation.Cancellation.Dispose();
    }
    private void Changed()
    {
        // Manager events can occur within synchronous bundle IPC. Invalidate
        // managed admission immediately; native teardown runs on a later UI task.
        var eventRevision=Interlocked.Increment(ref revision);
        // Startup capability projections enqueue before the first owner exists.
        // An older queued event may retire only owners that predate that event;
        // it cannot revoke a newly registered current-revision owner. Current()
        // and admission still reject an actual later revision immediately.
        dispatcher.TryEnqueue(()=>{foreach(var owner in owners.Values.Where(value=>value.Revision<eventRevision).ToArray())Invalidate(owner);});
    }
    // Never log arbitrary Exception.Message (policy/file errors can contain
    // package paths or data). Only these authored fixed guards or the type name
    // are returned to the fixture's diagnostic boundary.
    internal static string RegistrationFailure(Exception error)=>error.Message switch {
        "PrivateResourceRegistration:Input"=>"Input",
        "PrivateResourceRegistration:OwnerQuota"=>"OwnerQuota",
        "PrivateResourceRegistration:DuplicateOwner"=>"DuplicateOwner",
        "PrivateResourceRegistration:InputPackage"=>"InputPackage",
        "PrivateResourceRegistration:InputCreator"=>"InputCreator",
        "PrivateResourceRegistration:PolicyRead"=>"PolicyRead",
        "PrivateResourceRegistration:Disposed"=>"Disposed",
        "PrivateResourceRegistration:OwnerInactive"=>"OwnerInactive",
        "PrivateResourceRegistration:RevisionChanged"=>"RevisionChanged",
        "PrivateResourceRegistration:OwnerBindingChanged"=>"OwnerBindingChanged",
        "PrivateResourceRegistration:CurrentPackage"=>"CurrentPackage",
        "PrivateResourceRegistration:CurrentCreator"=>"CurrentCreator",
        "PrivateResourceRegistration:NativeConfigureRejected"=>"NativeConfigureRejected",
        _=>error.GetType().Name
    };
    private void CheckDrained(){if(disposed && owners.Count==0 && pending.Count==0)drained.TrySetResult();}
    public void Dispose()
    {
        Thread();if(disposed)return;disposed=true;Interlocked.Increment(ref revision);manager.Changed-=Changed;
        foreach(var page in pages.Keys.ToArray())DetachPage(page);
        foreach(var owner in owners.Values.ToArray())Invalidate(owner);
        CheckDrained();
        // Keep rooted native delegates and pending Owner objects until normal UI
        // read completions drain. The caller retains this runtime through drain.
    }
}
