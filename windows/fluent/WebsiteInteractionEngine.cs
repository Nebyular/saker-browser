using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace SakerBrowser;

internal enum ScriptDialogKind { Alert, Confirm, Prompt, BeforeUnload }

// One owned listener, completed exactly once on its originating UI thread. Text
// and origin are managed copies, so no callback-borrowed pointer crosses awaits.
internal sealed class ScriptDialogRequest
{
    internal const int InputLimit=32768;
    private IntPtr listener;
    private readonly int threadId=Environment.CurrentManagedThreadId;
    private readonly Action<ScriptDialogRequest,bool> completed;
    internal long Id {get;}
    internal ScriptDialogKind Kind {get;}
    internal EngineTab Tab {get;}
    internal long DocumentGeneration {get;}
    internal string Origin {get;}
    internal string Message {get;}
    internal string DefaultText {get;}
    internal bool IsCloseNegotiation {get;}
    internal long CloseAttempt {get;}
    internal bool IsCompleted=>listener==IntPtr.Zero;
    internal ScriptDialogRequest(long id,ScriptDialogKind kind,EngineTab tab,IntPtr ownedListener,string origin,string message,string defaultText,bool isCloseNegotiation,long closeAttempt,Action<ScriptDialogRequest,bool> completed)
    {Id=id;Kind=kind;Tab=tab;DocumentGeneration=tab.DocumentGeneration;listener=ownedListener;Origin=origin;Message=message;DefaultText=defaultText;IsCloseNegotiation=isCloseNegotiation;CloseAttempt=closeAttempt;this.completed=completed;}
    internal void Complete(bool accepted,string? text=null)
    {
        if(Environment.CurrentManagedThreadId!=threadId)throw new InvalidOperationException("Complete script dialogs on their owning UI thread");
        var owned=Interlocked.Exchange(ref listener,IntPtr.Zero);if(owned==IntPtr.Zero)return;
        try { CompleteNative(Kind,owned,accepted,text); }
        finally {try {WK.WKRelease(owned);}finally {completed(this,accepted);}}
    }
    internal static void CompleteNative(ScriptDialogKind kind,IntPtr listener,bool accepted,string? text=null)
    {
        switch(kind) {
            case ScriptDialogKind.Alert: WK.WKPageRunJavaScriptAlertResultListenerCall(listener);break;
            case ScriptDialogKind.Confirm: WK.WKPageRunJavaScriptConfirmResultListenerCall(listener,accepted);break;
            case ScriptDialogKind.BeforeUnload: WK.WKPageRunBeforeUnloadConfirmPanelResultListenerCall(listener,accepted);break;
            case ScriptDialogKind.Prompt:
                var result=accepted ? WK.WKStringCreateWithUTF8CString(Encoding.UTF8.GetBytes((text??"")+"\0")) : IntPtr.Zero;
                try {WK.WKPageRunJavaScriptPromptResultListenerCall(listener,result);}finally {if(result!=IntPtr.Zero)WK.WKRelease(result);}
                break;
        }
    }
}

internal sealed partial class EngineTab
{
    internal long DocumentGeneration;
    internal bool RendererTerminated;
    internal uint RendererTerminationReason;
    internal bool CloseNegotiationPending;
    // Messages since the user last opened a page here, and the choice to stop them.
    internal int DialogCount;
    internal bool DialogsBlocked;
    internal long CloseAttempt;
    internal WK.ProcessTerminated? Terminated;
    internal WK.PageSignal? EngineCloseSignal;
    internal WK.CreatePage? CreatePageCallback;
    internal WK.ScriptDialog? AlertCallback,ConfirmCallback;
    internal WK.ScriptPrompt? PromptCallback;
    internal WK.BeforeUnload? BeforeUnloadCallback;
}

internal sealed partial class WebKitHost
{
    internal Action<ScriptDialogRequest>? DialogRequested;
    internal Action<EngineTab>? CloseRequested;
    internal Action<EngineTab>? CloseCancelled;
    internal Func<EngineTab,IntPtr,IntPtr,IntPtr,EngineTab?>? CreatePageRequested;
    private readonly HashSet<ScriptDialogRequest> dialogRequests=[];
    private long nextDialogId;

    private void AttachWebsiteClients(EngineTab tab,IntPtr[] pointers)
    {
        tab.EngineCloseSignal=(p,i)=>Safe(tab,()=>{
            if(p!=tab.Page)return;
            tab.CloseNegotiationPending=false;
            CancelTabRequests(tab,"Engine accepted close");
            // Final destruction belongs to the UI coordinator. Do not destroy
            // native views while WebKit is still invoking its close callback.
            var dispatcher=Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
            if(dispatcher!=null)dispatcher.TryEnqueue(()=>{if(!disposed && !tab.Closed){if(tab.IsExtensionHost)tab.ExtensionSurfaceClose?.Invoke();else CloseRequested?.Invoke(tab);}});
        });
        tab.CreatePageCallback=(p,config,action,features,i)=>{
            try {
                if(disposed || tab.Closed || tab.IsExtensionHost || tab.RendererTerminated || p!=tab.Page || action==IntPtr.Zero || !WK.WKNavigationActionHasUnconsumedUserGesture(action)) {
                    Log.Write("Related view denied: absent live user gesture tab="+tab.Id);return IntPtr.Zero;
                }
                var child=CreatePageRequested?.Invoke(tab,config,action,features);
                if(child==null)return IntPtr.Zero;
                RequireLiveTab(child);if(child==tab)throw new InvalidOperationException("Related creation must return a distinct page");
                ExtensionNavigationTargetCreated(tab,child,action);
                // The pinned C adapter adopts the callback return. A view owns
                // its borrowed page; transfer one additional reference here.
                return WK.WKRetain(child.Page);
            } catch(Exception error){Log.Write("Create related view: "+error);return IntPtr.Zero;}
        };
        tab.AlertCallback=(p,message,frame,origin,listener,i)=>ReceiveDialog(tab,p,ScriptDialogKind.Alert,message,IntPtr.Zero,frame,origin,listener);
        tab.ConfirmCallback=(p,message,frame,origin,listener,i)=>ReceiveDialog(tab,p,ScriptDialogKind.Confirm,message,IntPtr.Zero,frame,origin,listener);
        tab.PromptCallback=(p,message,text,frame,origin,listener,i)=>ReceiveDialog(tab,p,ScriptDialogKind.Prompt,message,text,frame,origin,listener);
        tab.BeforeUnloadCallback=(p,message,frame,listener,i)=>ReceiveDialog(tab,p,ScriptDialogKind.BeforeUnload,message,IntPtr.Zero,frame,IntPtr.Zero,listener);
        pointers[2]=Marshal.GetFunctionPointerForDelegate(tab.EngineCloseSignal);
        pointers[57]=Marshal.GetFunctionPointerForDelegate(tab.CreatePageCallback);
        pointers[58]=Marshal.GetFunctionPointerForDelegate(tab.AlertCallback);
        pointers[59]=Marshal.GetFunctionPointerForDelegate(tab.ConfirmCallback);
        pointers[60]=Marshal.GetFunctionPointerForDelegate(tab.PromptCallback);
        pointers[62]=Marshal.GetFunctionPointerForDelegate(tab.BeforeUnloadCallback);
    }

    private void ReceiveDialog(EngineTab tab,IntPtr page,ScriptDialogKind kind,IntPtr message,IntPtr defaultText,IntPtr frame,IntPtr origin,IntPtr listener)
    {
        if(listener==IntPtr.Zero)return;
        IntPtr owned=IntPtr.Zero;ScriptDialogRequest? request=null;
        try {
            owned=WK.WKRetain(listener);
            // OF12: the refused document of an unretired page (OF3) shows no dialog;
            // its unload prompt is answered Leave, so that the tab can still close.
            if(!disposed && !tab.Closed && Unretired(tab) && tab.Committed==""){ScriptDialogRequest.CompleteNative(kind,owned,kind==ScriptDialogKind.BeforeUnload);return;}
            if(disposed || tab.Closed || tab.IsExtensionHost && (tab.ExtensionPurpose is not (Extensions.ExtensionPagePurpose.BrowserPopup or Extensions.ExtensionPagePurpose.BrowserTab) || tab.ExtensionSurfaceDialog==null) || tab.RendererTerminated || page!=tab.Page) {
                ScriptDialogRequest.CompleteNative(kind,owned,false);return;
            }
            // A page that is being closed, or that the user silenced, shows nothing more.
            if(kind!=ScriptDialogKind.BeforeUnload && (tab.DialogsBlocked || tab.CloseNegotiationPending)){ScriptDialogRequest.CompleteNative(kind,owned,false);return;}
            if(kind!=ScriptDialogKind.BeforeUnload)tab.DialogCount++;
            var isClose=kind==ScriptDialogKind.BeforeUnload && tab.CloseNegotiationPending;
            request=new ScriptDialogRequest(++nextDialogId,kind,tab,owned,CopyDialogOrigin(frame,origin),CopyDialogText(message,"This message is too long to show."),CopyDialogText(defaultText,""),isClose,tab.CloseAttempt,(done,accepted)=>{
                dialogRequests.Remove(done);
                if(done.IsCloseNegotiation && !accepted && done.Tab.CloseNegotiationPending && done.CloseAttempt==done.Tab.CloseAttempt && !done.Tab.Closed && !disposed) {
                    done.Tab.CloseNegotiationPending=false;
                    if(done.Tab.IsExtensionHost)done.Tab.ExtensionSurfaceCloseCancelled?.Invoke();else CloseCancelled?.Invoke(done.Tab);
                }
                else if(done.Kind==ScriptDialogKind.BeforeUnload && !done.IsCloseNegotiation && !accepted && !done.Tab.Closed && !done.Tab.RendererTerminated && !disposed && done.DocumentGeneration==done.Tab.DocumentGeneration) {
                    // Stay can abort before provisional navigation begins, so no
                    // start/fail/finish callback is guaranteed to settle chrome.
                    // Do not let an older invalidated request reset a newer load.
                    var current=done.Tab;current.Loading=false;current.Pending=current.Committed;
                    current.Navigation=IntPtr.Zero;current.Stopped=false;current.Error="";current.FailedUrl="";
                    if(!current.Editing)current.Draft=current.Committed=="about:blank" ? "" : current.Committed;
                    AttachDOMFullscreen(current);Log.Write("Navigation Stay restored committed state tab="+current.Id);changed(current);
                }
            });
            owned=IntPtr.Zero;dialogRequests.Add(request);
            Log.Write("Script dialog requested id="+request.Id+" kind="+kind+" tab="+tab.Id);
            if(DialogRequested==null || isClose && tab.AutomaticSleepPending)request.Complete(false);else DialogRequested(request);
        } catch(Exception error) {
            Log.Write("Script dialog callback: "+error);
            try {if(request!=null)request.Complete(false);else if(owned!=IntPtr.Zero)ScriptDialogRequest.CompleteNative(kind,owned,false);}catch(Exception cleanup){Log.Write("Script dialog fallback: "+cleanup);}
        } finally {if(owned!=IntPtr.Zero)WK.WKRelease(owned);}
    }

    // Strings of many megabytes are not copied: showing them would stop the browser.
    private static string CopyDialogText(IntPtr value,string tooLong)
    {
        if(value==IntPtr.Zero)return "";
        if(WK.WKStringGetMaximumUTF8CStringSize(value).ToUInt64()>1<<20)return tooLong;
        var text=WK.BorrowedString(value);return text.Length>ScriptDialogRequest.InputLimit?text[..ScriptDialogRequest.InputLimit]:text;
    }
    private static string CopyDialogOrigin(IntPtr frame,IntPtr origin)
    {
        if(origin!=IntPtr.Zero)return WK.TakeString(WK.WKSecurityOriginCopyToString(origin));
        if(frame==IntPtr.Zero)return "Unknown origin";
        var info=WK.WKFrameCreateFrameInfo(frame);
        if(info==IntPtr.Zero)return "Unknown origin";
        try {
            var frameOrigin=WK.WKFrameInfoCopySecurityOrigin(info);
            if(frameOrigin==IntPtr.Zero)return "Unknown origin";
            try {return WK.TakeString(WK.WKSecurityOriginCopyToString(frameOrigin));}finally{WK.WKRelease(frameOrigin);}
        } finally {WK.WKRelease(info);}
    }

    internal EngineTab CreateRelatedTab(IntPtr configuration)
    {
        if(configuration==IntPtr.Zero)throw new ArgumentException("Engine supplied configuration is required",nameof(configuration));
        // Configuration is borrowed for the synchronous create callback. Do not
        // overwrite its related-page/opener/data-store settings or start a load.
        return CreateTabCore(configuration,select:false);
    }
    internal bool TryClose(EngineTab tab)
    {
        RequireLiveTab(tab);
        // Settle old navigation dialogs before associating any new beforeunload
        // request with this close attempt. A declined ordinary navigation dialog
        // must never cancel a subsequent window/tab close coordinator.
        CancelTabRequests(tab,"Tab close requested");tab.CloseAttempt++;tab.CloseNegotiationPending=true;
        try {
            var immediate=tab.RendererTerminated || WK.WKPageTryClose(tab.Page);
            if(immediate)tab.CloseNegotiationPending=false;
            return immediate;
        } catch {tab.CloseNegotiationPending=false;throw;}
    }
    internal void Terminate(EngineTab tab)
    {
        RequireLiveTab(tab);WK.WKPageTerminate(tab.Page);
    }
    private void RendererEnded(EngineTab tab,IntPtr page,uint reason)
    {
        if(page!=tab.Page)return;
        CancelStartupNavigation(tab,"The webpage process ended before extension protection became ready.");
        RetireDOMFullscreen(tab);
        tab.DocumentGeneration++;tab.RendererTerminated=true;tab.RendererTerminationReason=reason;
        tab.Loading=false;tab.Stopped=false;tab.Navigation=IntPtr.Zero;
        tab.FindRevision++;tab.FindDocumentRevision++;tab.FindMatchCount=null;tab.FindResult="unavailable";tab.ActiveFind=tab.QueuedFind=null;
        CancelTabRequests(tab,"Web content process ended");extensionRuntime?.WebNavigationPageChanged(tab);
        DetachProductionPrivateFrames(tab);
        var detail=reason switch {0=>"memory limit",1=>"CPU limit",2=>"requested by client",3=>"crash",_=>"unknown reason "+reason};
        tab.FailedUrl=tab.Committed!="" ? tab.Committed : tab.Pending;
        tab.Error="The webpage process ended ("+detail+"). Reload to recover.";
        Log.Write("Renderer terminated tab="+tab.Id+" reason="+reason);changed(tab);
    }
    private void CancelTabRequests(EngineTab tab,string reason)
    {
        CancelBrowserInputPickerRequests(tab);
        CancelProductionPrivateFramePolicies(tab);
        extensionRuntime?.RevokeActiveTab(tab);
        extensionRuntime?.CancelInjections(tab,reason);
        CancelFileRequests(tab);
        CancelDownloadPermission(tab);
        CancelAuthenticationRequests(tab);
        CancelWebsitePermissionRequests(tab);
        CancelBrowserPrintRequests(tab);
        CancelCredentialRequests(tab);
        CancelFormValueRequests(tab);
        // Settle tasks before releasing listeners: completion can synchronously
        // unblock page script. A late reply must not beat explicit cancellation.
        foreach(var pair in evaluations.Where(value=>ReferenceEquals(value.Value.Host,this) && value.Value.Tab==tab).ToArray())
            if(evaluations.TryRemove(pair.Key,out var pending))pending.Completion.TrySetCanceled();
        foreach(var request in dialogRequests.Where(value=>value.Tab==tab).ToArray()) {
            try {request.Complete(false);}catch(Exception error){Log.Write("Cancel script dialog: "+error);}
        }
        try{tab.ExtensionSurfaceRequestsCancelled?.Invoke();}catch(Exception error){Log.Write("Extension dialog presentation cancellation failed: "+error.GetType().Name);}
    }
    private void BeginDocumentChange(EngineTab tab,string reason)
    {
        // Do this before sending navigation IPC. Waiting for didStartProvisional
        // can deadlock when the old document is blocked on one of our listeners.
        RetireDOMFullscreen(tab);ClosePictureInPicture(tab);tab.DocumentGeneration++;CancelTabRequests(tab,reason);
    }

    private sealed record ScriptEvaluation(WebKitHost Host,EngineTab Tab,long Generation,TaskCompletionSource<string> Completion,long StartedAt);
    private static readonly ConcurrentDictionary<long,ScriptEvaluation> evaluations=new();
    private static readonly WK.JavaScriptEvaluated evaluated=JavaScriptCompleted;
    private static long nextEvaluationId;

    // Internal fixture bridge through the actual page process, without supplying
    // a user gesture. The older EvaluateJavaScriptInMainFrame forces activation
    // at this pin and must not be used to assert real popup/beforeunload behavior.
    internal Task<string> EvaluateJavaScriptAsync(EngineTab tab,string script)
    {
        RequireLiveTab(tab);ArgumentNullException.ThrowIfNull(script);
        if(tab.RendererTerminated)throw new InvalidOperationException("Recover the renderer before evaluating JavaScript");
        var completion=new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var id=Interlocked.Increment(ref nextEvaluationId);
        evaluations[id]=new ScriptEvaluation(this,tab,tab.DocumentGeneration,completion,Stopwatch.GetTimestamp());
        ActivityChanged?.Invoke();
        var body="return String(await (0,eval)("+System.Text.Json.JsonSerializer.Serialize(script)+"));";
        var text=WK.WKStringCreateWithUTF8CString(Encoding.UTF8.GetBytes(body+"\0"));
        var arguments=IntPtr.Zero;
        try {
            if(text==IntPtr.Zero)throw new InvalidOperationException("Could not create script string");
            // Required even with zero arguments: the pinned C adapter maps null
            // to std::nullopt, while ScriptController::callInWorld asserts and
            // dereferences the arguments map for RunAsAsyncFunction::Yes.
            arguments=WK.WKDictionaryCreate(IntPtr.Zero,IntPtr.Zero,UIntPtr.Zero);
            if(arguments==IntPtr.Zero)throw new InvalidOperationException("Could not create script argument dictionary");
            WK.WKPageCallAsyncJavaScriptWithoutUserGesture(tab.Page,text,arguments,IntPtr.Zero,new IntPtr(id),evaluated);
        } catch(Exception error){evaluations.TryRemove(id,out _);completion.TrySetException(error);}
        finally {if(arguments!=IntPtr.Zero)WK.WKRelease(arguments);if(text!=IntPtr.Zero)WK.WKRelease(text);}
        return completion.Task;
    }
    private static void JavaScriptCompleted(IntPtr value,IntPtr error,IntPtr context)
    {
        if(!evaluations.TryRemove(context.ToInt64(),out var request))return;
        try {
            if(request.Host.disposed || request.Tab.Closed || request.Tab.RendererTerminated || request.Generation!=request.Tab.DocumentGeneration)throw new OperationCanceledException("Script document is no longer current");
            if(error!=IntPtr.Zero)throw new InvalidOperationException(WK.TakeString(WK.WKErrorCopyLocalizedDescription(error)));
            // JavaScriptEvaluationResult::toAPI returns the concrete API value at
            // this pin. Our wrapper always returns text: validate before reading
            // its borrowed WKStringRef; never cast it to SerializedScriptValue.
            if(value==IntPtr.Zero || WK.WKGetTypeID(value)!=WK.WKStringGetTypeID())throw new InvalidOperationException("Script did not return a text result (execution failed or its document ended)");
            request.Completion.TrySetResult(WK.BorrowedString(value));
        } catch(Exception exception){request.Completion.TrySetException(exception);}
        finally {if(!request.Host.disposed)request.Host.ActivityChanged?.Invoke();}
    }
    private void ExpireEvaluations()
    {
        foreach(var pair in evaluations.Where(value=>ReferenceEquals(value.Value.Host,this)).ToArray())
            if(Stopwatch.GetElapsedTime(pair.Value.StartedAt)>TimeSpan.FromSeconds(10) && evaluations.TryRemove(pair.Key,out var request))request.Completion.TrySetException(new TimeoutException("Native JavaScript evaluation did not complete within ten seconds"));
    }
}
