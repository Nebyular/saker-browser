using System.Security.Cryptography;
using System.Net;
using System.Text;
using Microsoft.UI.Dispatching;

namespace SakerBrowser.Extensions;

// Browser UI-thread task ownership with bounded asynchronous owned-file reads.
// A public scheme URL never creates a native extension API/document principal.
internal sealed class ExtensionResourceSchemeRuntime : IDisposable
{
    internal const string Scheme="fluent-extension-resource";
    internal const string OriginScheme="moz-extension";
    private const string PublicPolicy="default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; font-src 'self'; media-src 'self'; connect-src 'none'; object-src 'none'; base-uri 'none'; form-action 'none'; frame-ancestors http: https: fluent-extension-resource: moz-extension:";
    private const string PrivatePolicy=ExtensionOriginalPolicyStore.LocalResourceRestriction;
    private sealed class Page(IntPtr page,InstalledExtension? owner,string? privatePrefix,string? privateOrigin)
    {
        internal readonly IntPtr NativePage=page;
        internal readonly InstalledExtension? Owner=owner;
        internal readonly string? PrivatePrefix=privatePrefix,PrivateOrigin=privateOrigin;
        internal bool Attached=true;
    }
    private sealed class Pending(ulong taskId,Page page,ExtensionResourceRequestFacts facts,long revision)
    {
        internal readonly ulong TaskId=taskId;
        internal readonly Page Page=page;
        internal readonly ExtensionResourceRequestFacts Facts=facts;
        internal readonly long Revision=revision;
        internal readonly CancellationTokenSource Cancellation=new(TimeSpan.FromSeconds(25));
        // Metadata only, serialized on the existing browser dispatcher.
        internal bool WasmObserved,WasmManaged,WasmRejected,WasmTerminal;
        internal WasmObservationRole WasmRole;
        internal int WasmRows;
    }
    private readonly ExtensionManager manager;
    // Shared browser-owned cache; this transport borrows it. The host disposes
    // it after transports, never per response or through guest data.
    private readonly ExtensionOriginalPolicyStore? originalPolicies;
    private readonly ExtensionResourceSchemeNative native;
    private readonly DispatcherQueue dispatcher;
    private readonly ExtensionResourceSchemeNative.StartTask start;
    private readonly ExtensionResourceSchemeNative.StopTask stop;
    private readonly Dictionary<IntPtr,Page> pages=[];
    private readonly Dictionary<ulong,Pending> pending=[];
    private readonly SemaphoreSlim readSlots=new(4,4);
    private readonly string runToken=Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24));
    private long revision;
    private int privateRequesterDenialReports;

    private enum WasmObservationRole { Private,Background }
    private enum WasmObservationEvent { Requested,ManagedReady,NativeQueued,NativeRejected,Aborted,BudgetExhausted }
    private const int WasmObservationRequests=8,WasmObservationRowsPerRequest=4;
    // This budget is transport-lifetime state. Package calls, revisions and
    // page replacement never reset it or create additional serving authority.
    private int wasmRequested,wasmManaged,wasmQueued,wasmRejected,wasmAborted;
    private bool wasmBudgetReported;
    private bool disposed;
    internal bool SupportsOrigins=>native.SupportsOrigins;
    internal string PrivateOriginUrl(string id)
    {
        Thread();ObjectDisposedException.ThrowIf(disposed,this);
        if(!SupportsOrigins)throw new NotSupportedException("The native extension-origin transport is unavailable.");
        if(id.Length!=32 || id.Any(character=>character is not (>= '0' and <= '9') and not (>= 'a' and <= 'f'))
            || !manager.Installed.Any(value=>value.Id==id && value.Enabled && value.Unsupported.Length==0))throw new UnauthorizedAccessException("The native extension origin owner is not enabled.");
        return OriginScheme+"://"+id+"/";
    }
    // Runs on the browser dispatcher after native origin/manifest admission,
    // before any package bytes are read. Only the resource's own extension may
    // guard it; a public URL never acquires private extension-page authority.
    internal Func<ExtensionResourceAccess,CancellationToken,Task<bool>>? AccessReview;
    private ExtensionResourceSchemeRuntime(ExtensionManager manager,ExtensionResourceSchemeNative native,ExtensionOriginalPolicyStore? originalPolicies=null)
    {
        this.manager=manager;this.native=native;this.originalPolicies=originalPolicies;dispatcher=DispatcherQueue.GetForCurrentThread()??throw new InvalidOperationException("Create extension resource transport on the browser dispatcher.");
        start=Started;stop=Stopped;manager.Changed+=Changed;
    }
    internal static ExtensionResourceSchemeRuntime? TryCreate(ExtensionManager manager,IntPtr loadedWebKit,ExtensionOriginalPolicyStore? originalPolicies=null)
        =>ExtensionResourceSchemeNative.TryCreate(loadedWebKit) is {} api?new(manager,api,originalPolicies):null;
    private void Thread(){if(!dispatcher.HasThreadAccess)throw new InvalidOperationException("Extension resource pages belong to the browser dispatcher.");}
    internal void AttachPage(IntPtr page,string? ownerId=null,string? privatePrefix=null)
    {
        Thread();ObjectDisposedException.ThrowIf(disposed,this);if(page==IntPtr.Zero)throw new ArgumentException("A native page is required.");
        InstalledExtension? package=null;string? privateOrigin=null;
        if(ownerId!=null || privatePrefix!=null){
            if(ownerId==null || privatePrefix==null || !Uri.TryCreate(privatePrefix,UriKind.Absolute,out var prefix) || prefix.UserInfo.Length!=0 || !privatePrefix.EndsWith('/'))throw new ArgumentException("An exact owned extension resource prefix is required.");
            if(SupportsOrigins?privatePrefix!=PrivateOriginUrl(ownerId):prefix.Scheme!="http" || prefix.Host!="127.0.0.1")throw new ArgumentException("The owned resource prefix does not match the actual transport.");
            package=manager.Installed.SingleOrDefault(value=>value.Id==ownerId && value.Enabled && value.Unsupported.Length==0)??throw new UnauthorizedAccessException("The owned resource page package changed.");
            privateOrigin=prefix.GetLeftPart(UriPartial.Authority);
        }
        if(pages.TryGetValue(page,out var existing)){
            if(!ReferenceEquals(existing.Owner,package) || existing.PrivatePrefix!=privatePrefix)throw new InvalidOperationException("The resource page binding cannot change ownership.");
            return;
        }
        var owner=new Page(page,package,privatePrefix,privateOrigin);pages.Add(page,owner);
        try{if(!native.Attach(page,start,stop,SupportsOrigins?ownerId:null))throw new InvalidOperationException("The engine could not attach the extension resource handler.");}
        catch{pages.Remove(page);owner.Attached=false;throw;}
    }
    internal void DetachPage(IntPtr page)
    {
        Thread();if(!pages.Remove(page,out var owner))return;owner.Attached=false;
        foreach(var request in pending.Values.Where(value=>ReferenceEquals(value.Page,owner)).ToArray())Retire(request,false);
        native.Detach(page);
    }
    internal string ResourceUrl(string id,string path)
    {
        Thread();ObjectDisposedException.ThrowIf(disposed,this);
        if(path.Length>8192 || path.Any(char.IsControl))throw new InvalidDataException("Invalid public extension resource URL.");
        if(!manager.Installed.Any(value=>value.Id==id && value.Enabled && value.Unsupported.Length==0))throw new UnauthorizedAccessException("The resource owner is not enabled.");
        var suffixAt=path.IndexOfAny(['?','#']);var suffix=suffixAt<0?"":path[suffixAt..];
        var resource=ExtensionManager.NormalizeResourcePath(suffixAt<0?path:path[..suffixAt]);
        var prefix=SupportsOrigins?PrivateOriginUrl(id):Scheme+"://"+id+"/"+runToken+"/";
        return prefix+string.Join('/',resource.Split('/').Select(Uri.EscapeDataString))+suffix;
    }
    internal bool IsResourceUrlForOwner(string id,string url)
    {
        Thread();return !disposed && ResourceTarget(url,out var actual,out var path) && actual==id && manager.HasWebAccessibleResourcePath(id,path);
    }
    internal bool IsDeclaredResourcePath(string id,string path)
    {
        Thread();if(disposed || path.Length>8192 || path.Any(char.IsControl))return false;
        var suffixAt=path.IndexOfAny(['?','#']);
        try{return manager.HasWebAccessibleResourcePath(id,ExtensionManager.NormalizeResourcePath(suffixAt<0?path:path[..suffixAt]));}
        catch(InvalidDataException){return false;}
    }
    private bool ResourceTarget(string address,out string id,out string path)
    {
        id=path="";
        if(address.Length>8192 || !Uri.TryCreate(address,UriKind.Absolute,out var url) || url.Scheme!=(SupportsOrigins?OriginScheme:Scheme) || url.UserInfo.Length!=0 || !url.IsDefaultPort || url.Host.Length!=32 || !url.Host.All(Uri.IsHexDigit))return false;
        var relative=url.GetComponents(UriComponents.Path,UriFormat.UriEscaped);
        if(!SupportsOrigins){var slash=relative.IndexOf('/');if(slash<0 || !relative[..slash].Equals(runToken,StringComparison.Ordinal))return false;relative=relative[(slash+1)..];}
        // Decode each segment once; encoded separators/dot segments cannot
        // create an alternate package path after URI or filesystem normalization.
        if(relative.Contains("%2f",StringComparison.OrdinalIgnoreCase) || relative.Contains("%5c",StringComparison.OrdinalIgnoreCase))return false;
        try{path=ExtensionManager.NormalizeResourcePath(Uri.UnescapeDataString(relative));}catch(InvalidDataException){return false;}
        if(path.Length==0 || path.EndsWith('/'))return false;
        id=url.Host.ToLowerInvariant();return true;
    }
    private bool Current(Pending request)=>!disposed && request.Revision==Volatile.Read(ref revision) && !request.Cancellation.IsCancellationRequested
        && request.Page.Attached && pages.TryGetValue(request.Page.NativePage,out var page) && ReferenceEquals(page,request.Page)
        && pending.TryGetValue(request.TaskId,out var actual) && ReferenceEquals(actual,request);
    private void ObserveWasmRequest(Pending operation)
    {
        try{
            // Classification is a source-derived diagnostic hint, never a
            // principal, role grant, successful admission or serving decision.
            if(!dispatcher.HasThreadAccess || !SupportsOrigins || operation.Page.Owner is not {} package
                || operation.Facts.Method!="GET" || !ResourceTarget(operation.Facts.Url,out var id,out var path)
                || id!=package.Id || ExtensionResourceServer.Mime(path)!="application/wasm")return;
            var role=WasmObservationRole.Private;
            if(package.Background is {} background
                && ResourceTarget(operation.Facts.RequestingDocumentUrl,out var documentOwner,out var documentPath)
                && documentOwner==id && documentPath==(background.Page??"__fluent_background__.html"))role=WasmObservationRole.Background;
            if(wasmRequested>=WasmObservationRequests){
                if(!wasmBudgetReported){wasmBudgetReported=true;WriteWasmObservation(WasmObservationEvent.BudgetExhausted,role,0,-1);}
                return;
            }
            operation.WasmObserved=true;operation.WasmRole=role;operation.WasmRows=1;wasmRequested++;
            WriteWasmObservation(WasmObservationEvent.Requested,role,0,-1);
        }catch{/* Metadata allocation, classification and I/O never change resource handling. */}
    }
    private void ObserveWasm(Pending operation,WasmObservationEvent code,uint status=0,int length=-1)
    {
        try{
            // Every caller is already on this dispatcher. Keep the guard here
            // so metadata cannot race or become a cross-thread ownership path.
            if(!dispatcher.HasThreadAccess || !operation.WasmObserved || operation.WasmTerminal
                || operation.WasmRows>=WasmObservationRowsPerRequest)return;
            switch(code){
                case WasmObservationEvent.ManagedReady:
                    if(operation.WasmManaged)return;operation.WasmManaged=true;wasmManaged++;break;
                case WasmObservationEvent.NativeQueued:
                    operation.WasmTerminal=true;wasmQueued++;break;
                case WasmObservationEvent.NativeRejected:
                    if(operation.WasmRejected)return;operation.WasmRejected=true;wasmRejected++;break;
                case WasmObservationEvent.Aborted:
                    operation.WasmTerminal=true;wasmAborted++;break;
                default:return;
            }
            operation.WasmRows++;WriteWasmObservation(code,operation.WasmRole,status,length);
        }catch{/* Observations must not unwind a resource callback or alter its exception path. */}
    }
    private void WriteWasmObservation(WasmObservationEvent code,WasmObservationRole role,uint status,int length)
    {
        static string N(int value)=>value.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var eventName=code switch{
            WasmObservationEvent.Requested=>"requested",WasmObservationEvent.ManagedReady=>"managed-ready",
            WasmObservationEvent.NativeQueued=>"native-queued",WasmObservationEvent.NativeRejected=>"native-rejected",
            WasmObservationEvent.Aborted=>"aborted",_=>"budget-exhausted"};
        var roleName=role==WasmObservationRole.Background?"background":"private";
        var statusClass=status==0?"none":(status/100) switch{2=>"2xx",4=>"4xx",5=>"5xx",_=>"other"};
        var byteClass=length<0?"unavailable":length==0?"empty":length<=1024*1024?"up-to-1m"
            :length<=8*1024*1024?"1m-to-8m":length<=16*1024*1024?"8m-to-16m":"over-limit";
        // Only literals, bounded counters and numeric classes reach this sink.
        // No URI, path, owner, task, header, body, MIME or error value is logged.
        Log.Write("Extension private wasm v1 event="+eventName+" role="+roleName+" class=wasm status="+statusClass
            +" bytes="+byteClass+" requested="+N(wasmRequested)+" managed="+N(wasmManaged)
            +" queued="+N(wasmQueued)+" rejected="+N(wasmRejected)+" aborted="+N(wasmAborted));
    }
    private bool Admit(Pending request,out InstalledExtension? owner,out string path,out bool privateResource)
    {
        owner=null;path="";privateResource=false;
        if(!ResourceTarget(request.Facts.Url,out var id,out path))return false;
        owner=manager.Installed.SingleOrDefault(value=>value.Id==id && value.Enabled && value.Unsupported.Length==0);if(owner==null)return false;
        if(request.Page.Owner is {} pageOwner){
            if(SupportsOrigins){
                // Only an actual excluded native page registered to this owner
                // enters this branch. URL text in an ordinary WAR page cannot.
                if(!ReferenceEquals(pageOwner,owner) || request.Page.PrivatePrefix!=OriginScheme+"://"+id+"/" || request.Facts.Method=="OPTIONS")return false;
                var initial=(request.Facts.RequestingOrigin is "" or "null") && request.Facts.IsMainFrame && (request.Facts.RequestingDocumentUrl is "" or "about:blank");
                // A child frame's first packaged HTML load can still snapshot
                // its initial empty/about:blank Document. Its inherited, nonopaque
                // native origin must already be this exact excluded-page owner.
                // This admits bytes only; APIs still require the committed
                // canonical package Document's independent native identity.
                var inheritedChild=!request.Facts.IsMainFrame && (request.Facts.RequestingDocumentUrl is "" or "about:blank");
                var ownDocument=request.Facts.RequestingOrigin==request.Page.PrivateOrigin
                    && (request.Facts.RequestingDocumentUrl.StartsWith(request.Page.PrivatePrefix,StringComparison.Ordinal) || inheritedChild);
                if(!initial && !ownDocument){
                    if(Interlocked.Increment(ref privateRequesterDenialReports)<=8){
                        static string SchemeOf(string value)=>Uri.TryCreate(value,UriKind.Absolute,out var uri)?uri.Scheme:"opaque";
                        Log.Write("Extension private resource requester denied owner="+id+" path="+path[..Math.Min(path.Length,256)]+" main="+request.Facts.IsMainFrame
                            +" originScheme="+SchemeOf(request.Facts.RequestingOrigin)+" documentScheme="+SchemeOf(request.Facts.RequestingDocumentUrl));
                    }
                    return false;
                }
                privateResource=true;return true;
            }
            // An owned page's loopback transport is not an ordinary website or
            // an authenticated foreign extension resource principal. Its own
            // declared assets use the actual native frame prefix/origin proof.
            if(!ReferenceEquals(pageOwner,owner))return false;
            if(request.Page.PrivatePrefix!=null && request.Facts.RequestingDocumentUrl.StartsWith(request.Page.PrivatePrefix,StringComparison.Ordinal)
                && request.Facts.RequestingOrigin==request.Page.PrivateOrigin)return manager.HasWebAccessibleResourcePath(id,path);
        }
        if(!Uri.TryCreate(request.Facts.RequestingOrigin,UriKind.Absolute,out var origin))return false;
        if(origin.Scheme is "http" or "https")return manager.CanReadWebAccessibleResource(id,path,request.Facts.RequestingOrigin);
        // A nested public document needs both native origin ownership and the
        // native frame URL's current run token. Origin text alone has no token.
        return origin.Scheme==(SupportsOrigins?OriginScheme:Scheme) && origin.Host.Equals(id,StringComparison.OrdinalIgnoreCase)
            && ResourceTarget(request.Facts.RequestingDocumentUrl,out var requestingId,out _) && requestingId==id
            && (!SupportsOrigins || ResourceTarget(request.Facts.RequestingDocumentUrl,out _,out var requestingPath) && manager.HasWebAccessibleResourcePath(id,requestingPath))
            && manager.HasWebAccessibleResourcePath(id,path);
    }
    private void Started(IntPtr page,ulong taskId,IntPtr request,IntPtr frame,IntPtr origin,IntPtr info)
    {
        try{
            Thread();if(disposed || taskId==0 || !pages.TryGetValue(page,out var owner) || !owner.Attached || pending.Count>=128 || pending.Values.Count(value=>ReferenceEquals(value.Page,owner))>=32){native.Abort(taskId);return;}
            var facts=native.Facts(request,frame,origin,SupportsOrigins?owner.Owner?.Id:null);if(facts.Method is not ("GET" or "HEAD" or "OPTIONS")){native.Abort(taskId);return;}
            var operation=new Pending(taskId,owner,facts,Volatile.Read(ref revision));
            if(!pending.TryAdd(taskId,operation)){operation.Cancellation.Dispose();native.Abort(taskId);return;}
            ObserveWasmRequest(operation);
            dispatcher.TryEnqueue(()=>ReviewAndServe(operation));
        }catch{try{if(pending.TryGetValue(taskId,out var failed))Retire(failed,false);native.Abort(taskId);}catch{/* A native callback must never unwind into WebKit. */}}
    }
    // The guard must see the file that will be read, not another spelling of
    // its address (a doubled slash or needless escapes). The query stays: an
    // extension can keep a secret there.
    internal static string ReviewUrl(string prefix,string path,string address)
        =>prefix+string.Join('/',path.Split('/').Select(Uri.EscapeDataString))+(Uri.TryCreate(address,UriKind.Absolute,out var url)?url.Query:"");
    private async void ReviewAndServe(Pending operation)
    {
        try{
            if(!Current(operation) || !Admit(operation,out var owner,out var path,out var privateResource)){Retire(operation,true);return;}
            if(!privateResource && AccessReview!=null && !await AccessReview(new(operation.Page.NativePage,owner!.Id,operation.Page.Owner?.Id,operation.Facts with {Url=ReviewUrl(SupportsOrigins?OriginScheme+"://"+owner.Id+"/":Scheme+"://"+owner.Id+"/"+runToken+"/",path,operation.Facts.Url)}),operation.Cancellation.Token)){
                Retire(operation,true);return;
            }
            if(!Current(operation)){Retire(operation,true);return;}
            _=Task.Run(()=>ServeAsync(operation));
        }catch{Retire(operation,true);}
    }
    private async Task ServeAsync(Pending operation)
    {
        byte[] body=[];uint status=403;string mime="text/plain";InstalledExtension? owner=null;string path="";string? originalPolicy=null;var entered=false;var privateRead=false;long reading=0;
        try{
            await readSlots.WaitAsync(operation.Cancellation.Token).ConfigureAwait(false);entered=true;reading=System.Diagnostics.Stopwatch.GetTimestamp();
            if(operation.Revision!=Volatile.Read(ref revision) || !Admit(operation,out owner,out path,out var privateResource))throw new UnauthorizedAccessException();
            privateRead=privateResource;
            if(operation.Facts.Method=="OPTIONS")status=204;
            else{
                if(privateResource && path=="__fluent_background__.html" && owner!.Background is {Page:null} background){
                    var scripts=string.Concat(background.Scripts.Select(script=>"<script src=\""+WebUtility.HtmlEncode(string.Join('/',script.Split('/').Select(Uri.EscapeDataString)))+"\"></script>"));
                    body=Encoding.UTF8.GetBytes("<!doctype html><meta charset=utf-8><title>Extension background</title>"+scripts);
                }else body=privateResource?await manager.ReadPrivateResourceAsync(owner!,path,operation.Cancellation.Token).ConfigureAwait(false):await manager.ReadPublicResourceAsync(owner!,path,operation.Cancellation.Token).ConfigureAwait(false);
                mime=ExtensionResourceServer.Mime(path);status=200;
                if(privateResource && originalPolicies!=null){
                    // Read only from the exact admitted package incarnation.
                    // A failed opted-in read rejects this response; it must not
                    // silently substitute a policy or discard the original package CSP.
                    originalPolicy=(await originalPolicies.ReadPrivateResourcePolicyAsync(owner!,operation.Cancellation.Token).ConfigureAwait(false)).ContentSecurityPolicy;
                    operation.Cancellation.Token.ThrowIfCancellationRequested();
                }
            }
        }catch(OperationCanceledException error){status=499;if(reading!=0 && System.Diagnostics.Stopwatch.GetElapsedTime(reading)>=TimeSpan.FromSeconds(10))Failed(error);}
        catch(InvalidDataException error){status=404;Failed(error);}
        catch(Exception error) when(error is IOException or UnauthorizedAccessException or ArgumentException){status=403;Failed(error);}
        catch(Exception error){status=500;Failed(error);}
        finally{if(entered)readSlots.Release();operation.Cancellation.Dispose();}
        void Failed(Exception error){if(privateRead && error is not ArgumentException)manager.ReportPrivateResourceFailed(owner!,operation.Page.NativePage,error);}
        if(status is not (200 or 204)){CryptographicOperations.ZeroMemory(body);body=[];mime="text/plain";originalPolicy=null;}
        // The callback facts and file bytes are detached; completion touches no
        // borrowed native reference and is always returned to the UI thread.
        dispatcher.TryEnqueue(()=>Finish(operation,owner,path,status,mime,body,originalPolicy));
    }
    private void Finish(Pending operation,InstalledExtension? owner,string path,uint status,string mime,byte[] body,string? originalPolicy)
    {
        Thread();
        if(!Current(operation)){Retire(operation,true);return;}
        var privateResource=false;
        if(status is 200 or 204){
            if(owner==null || !manager.Installed.Any(value=>ReferenceEquals(value,owner) && value.Enabled && value.Unsupported.Length==0)
                || !Admit(operation,out var current,out var currentPath,out privateResource) || !ReferenceEquals(current,owner) || currentPath!=path
                || status==200 && privateResource && originalPolicies!=null && originalPolicy==null){status=403;CryptographicOperations.ZeroMemory(body);body=[];mime="text/plain";privateResource=false;}
        }
        pending.Remove(operation.TaskId);
        var policy=privateResource?status==200 && originalPolicies!=null?originalPolicy!:PrivatePolicy:PublicPolicy;
        ObserveWasm(operation,WasmObservationEvent.ManagedReady,status,body.Length);
        try{
            if(!native.Complete(operation.TaskId,status,mime,body,policy,privateResource)){
                ObserveWasm(operation,WasmObservationEvent.NativeRejected,status,body.Length);
                ObserveWasm(operation,WasmObservationEvent.Aborted,status,body.Length);
                native.Abort(operation.TaskId);
            }else{
                // True means accepted for native queuing, not fetch/compile
                // completion or acknowledgement from the requesting script.
                ObserveWasm(operation,WasmObservationEvent.NativeQueued,status,body.Length);
            }
        }catch{
            ObserveWasm(operation,WasmObservationEvent.Aborted,status,body.Length);
            native.Abort(operation.TaskId);
        }
    }
    private void Stopped(ulong taskId,uint reason,IntPtr info)
    {try{Thread();if(pending.TryGetValue(taskId,out var operation))Retire(operation,false);}catch{/* Native stop callback owns no borrowed pointers. */}}
    private void Retire(Pending operation,bool abort)
    {
        if(!pending.Remove(operation.TaskId))return;
        // Local terminal retirement/abort path, not native acknowledgement.
        ObserveWasm(operation,WasmObservationEvent.Aborted);
        try{operation.Cancellation.Cancel();}catch(ObjectDisposedException){/* Worker has already finished I/O and disposed its deadline. */}
        if(abort)native.Abort(operation.TaskId);
    }
    private void Changed()
    {
        Interlocked.Increment(ref revision);
        dispatcher.TryEnqueue(()=>{foreach(var request in pending.Values.ToArray())Retire(request,true);});
    }
    public void Dispose()
    {
        Thread();if(disposed)return;disposed=true;Interlocked.Increment(ref revision);manager.Changed-=Changed;
        foreach(var page in pages.Keys.ToArray())DetachPage(page);
    }
}

internal sealed record ExtensionResourceAccess(IntPtr Page,string OwnerId,string? PageOwnerId,ExtensionResourceRequestFacts Facts,string Type="other");
