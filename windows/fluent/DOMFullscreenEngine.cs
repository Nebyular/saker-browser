using Microsoft.UI.Dispatching;

namespace SakerBrowser;

internal enum DOMFullscreenPhase:uint {PrepareEnter=1,BeganEnter=2,PrepareExit=3,BeganExit=4,Reset=5}

// Registration identity, document epoch, session and transition are independent.
// Retiring an epoch cancels queued work before native clear can call back inline.
internal sealed class DOMFullscreenBinding(EngineTab tab,IntPtr page,long generation)
{
    internal readonly EngineTab Tab=tab;
    internal readonly IntPtr Page=page;
    internal readonly long Generation=generation;
    internal bool Active=true;
    internal ulong LastToken;
    internal DOMFullscreenSession? Session;
    internal DOMFullscreenRequest? Pending;
    internal DOMFullscreenNative.Notify Notify=null!;

    internal DOMFullscreenRequest? Accept(ulong session,ulong transition,DOMFullscreenPhase phase)
    {
        if(!Active || session==0 || transition==0 || transition<=LastToken || phase is <DOMFullscreenPhase.PrepareEnter or >DOMFullscreenPhase.BeganExit)return null;
        if(phase==DOMFullscreenPhase.PrepareEnter){
            if(Session is {Ended:false,Cancelled:false})return null;
            Session=new(this,session);
        }else if(Session is not {} current || current.Id!=session || current.Ended)return null;
        var owner=Session!;
        if(phase==DOMFullscreenPhase.BeganEnter && owner.Phase!=DOMFullscreenPhase.PrepareEnter
            || phase==DOMFullscreenPhase.PrepareExit && owner.Phase is not (DOMFullscreenPhase.PrepareEnter or DOMFullscreenPhase.BeganEnter)
            || phase==DOMFullscreenPhase.BeganExit && owner.Phase!=DOMFullscreenPhase.PrepareExit)return null;
        // Native may preempt enter with exit. Its old token is already retired;
        // the queued managed callback must not present a superseded transition.
        if(Pending is {} previous)previous.Superseded=true;
        LastToken=transition;owner.Phase=phase;owner.LastTransition=transition;
        return Pending=new(owner,transition,phase);
    }
    internal DOMFullscreenSession? Cancel(ulong session=0)
    {
        if(Session is not {} owner || session!=0 && owner.Id!=session)return null;
        owner.Cancelled=true;return owner;
    }
}
internal sealed class DOMFullscreenSession(DOMFullscreenBinding binding,ulong id)
{
    internal readonly DOMFullscreenBinding Binding=binding;
    internal readonly ulong Id=id;
    internal EngineTab Tab=>Binding.Tab;
    internal long Generation=>Binding.Generation;
    internal bool Cancelled,Ended;
    internal ulong LastTransition;
    internal DOMFullscreenPhase Phase;
    // A rejected current phase can precede UI application (for example a
    // phase-2 visibility failure after phase 1 presented). Retire that older
    // snapshot, but never a snapshot advanced past the rejected token.
    internal bool OwnsRollback(ulong presentedTransition,ulong rejectedTransition)=>rejectedTransition==0
        || LastTransition==rejectedTransition && presentedTransition<=rejectedTransition;
}
internal sealed class DOMFullscreenRequest(DOMFullscreenSession session,ulong transition,DOMFullscreenPhase phase)
{
    internal readonly DOMFullscreenSession Session=session;
    internal readonly ulong Transition=transition;
    internal readonly DOMFullscreenPhase Phase=phase;
    internal bool Superseded,Completed;
    internal bool IsEnter=>Phase is DOMFullscreenPhase.PrepareEnter or DOMFullscreenPhase.BeganEnter;
}
internal sealed partial class EngineTab
{
    internal DOMFullscreenBinding? DOMFullscreen;
    // The site that opened this tab. An empty document in it belongs to that site.
    internal string OpenerSite="";
}

internal sealed partial class WebKitHost
{
    private DOMFullscreenNative? domFullscreenNative;
    private bool domFullscreenProbed,domFullscreenPreferencesEnabled,domFullscreenDisposed;
    private int domFullscreenDiagnosticCount;
    // Fixed lifecycle labels and scalar ordinals only; never page pointers,
    // native tokens, origins or document contents. Logging cannot alter control flow.
    private void TraceDOMFullscreen(string stage,EngineTab? tab=null,bool? result=null,bool? before=null,bool? after=null,uint phase=0)
    {
        try{
            if(domFullscreenDiagnosticCount++>=256)return;
            static string Flag(bool? value)=>value.HasValue?(value.Value?"1":"0"):"unknown";
            Log.Write($"DOM fullscreen diagnostic v1 stage={stage} tab={tab?.Id??0} generation={tab?.DocumentGeneration??0} result={Flag(result)} before={Flag(before)} after={Flag(after)} phase={phase}");
        }catch{}
    }
    internal Func<DOMFullscreenRequest,bool>? DOMFullscreenTransition;
    // transition=0 is whole-session teardown. A rejected acknowledgment uses
    // its precise token, so late work cannot undo a newer presentation owner.
    internal Action<DOMFullscreenSession,ulong>? DOMFullscreenReset;

    private void AttachDOMFullscreen(EngineTab tab)
    {
        if(disposed || domFullscreenDisposed || tab.Closed || tab.IsExtensionHost || !tab.IsMainBrowserSurface || tab.RendererTerminated || tab.Page==IntPtr.Zero || tab.DOMFullscreen!=null)return;
        TraceDOMFullscreen("attach-begin",tab);
        if(!domFullscreenProbed){domFullscreenProbed=true;domFullscreenNative=DOMFullscreenNative.TryCreate(nativeModule);TraceDOMFullscreen("native-probe",tab,domFullscreenNative!=null);}
        if(domFullscreenNative==null)return; // Keep the port's disabled preference.
        var dispatcher=DispatcherQueue.GetForCurrentThread()??throw new InvalidOperationException("Website fullscreen requires the browser UI thread.");
        var binding=new DOMFullscreenBinding(tab,tab.Page,tab.DocumentGeneration);
        binding.Notify=(page,session,transition,rawPhase,_)=>{
            try{
                if(page!=binding.Page)return;
                TraceDOMFullscreen("notification",tab,phase:rawPhase);
                var phase=(DOMFullscreenPhase)rawPhase;
                if(phase==DOMFullscreenPhase.Reset){
                    if(transition!=0)return;
                    // This mutation deliberately precedes the dispatcher hop.
                    // In particular clear calls Reset while the delegate is rooted.
                    if(binding.Cancel(session) is {} cancelled)
                        dispatcher.TryEnqueue(()=>DOMFullscreenReset?.Invoke(cancelled,0));
                    return;
                }
                if(binding.Accept(session,transition,phase) is not {} request){
                    if(transition!=0 && phase is >=DOMFullscreenPhase.PrepareEnter and <=DOMFullscreenPhase.BeganExit)
                        domFullscreenNative.Complete(page,transition,false);
                    return;
                }
                if(!dispatcher.TryEnqueue(()=>ProcessDOMFullscreen(request)))CompleteDOMFullscreen(request,false);
            }catch(Exception error){Log.Write("Website fullscreen callback failed: "+error.GetType().Name);}
        };
        tab.DOMFullscreen=binding;
        bool attached=domFullscreenNative.Attach(binding.Page,binding.Notify);
        TraceDOMFullscreen("client-attach",tab,attached);
        if(!attached){binding.Active=false;tab.DOMFullscreen=null;return;}
        // Never advertise fullscreen on an older native runtime or before an
        // ordinary page's production client has actually been registered.
        if(!domFullscreenPreferencesEnabled){
            var before=domFullscreenNative.ReadEnabledForDiagnostic(preferences);
            domFullscreenNative.Enable(preferences,true);domFullscreenPreferencesEnabled=true;
            TraceDOMFullscreen("preference-enable",tab,true,before,domFullscreenNative.ReadEnabledForDiagnostic(preferences));
        }else TraceDOMFullscreen("preference-already-enabled",tab,true,after:domFullscreenNative.ReadEnabledForDiagnostic(preferences));
    }
    private bool CurrentDOMFullscreen(DOMFullscreenSession session)
    {
        var binding=session.Binding;var tab=binding.Tab;
        return !disposed && !domFullscreenDisposed && binding.Active && !tab.Closed && !tab.RendererTerminated
            && !tab.IsExtensionHost && tab.IsMainBrowserSurface && tab.Page==binding.Page && tab.DocumentGeneration==binding.Generation
            && ReferenceEquals(tab.DOMFullscreen,binding) && ReferenceEquals(binding.Session,session) && !session.Ended;
    }
    private bool CanEnterDOMFullscreen(DOMFullscreenSession session)=>CurrentDOMFullscreen(session) && !session.Cancelled
        && Selected==session.Tab && session.Tab.Error=="" && boundsVisible
        && !nativeContentSuppressed && !nativeContentInputSuppressed && session.Tab.NativeViewWindow!=IntPtr.Zero
        && NativeWindow.IsWindowVisible(session.Tab.NativeViewWindow);

    private void ProcessDOMFullscreen(DOMFullscreenRequest request)
    {
        if(request.Completed)return;
        var session=request.Session;var binding=session.Binding;
        bool current=CurrentDOMFullscreen(session) && !request.Superseded && ReferenceEquals(binding.Pending,request);
        bool succeeded=false;
        try{
            // Cleanup phases are allowed for a canceled session. They must not
            // leave WebCore waiting merely because a tab/navigation is retiring.
            if(current && (!request.IsEnter || CanEnterDOMFullscreen(session)))succeeded=DOMFullscreenTransition?.Invoke(request)==true;
            else DOMFullscreenReset?.Invoke(session,request.Transition);
        }catch(Exception error){Log.Write("Website fullscreen presentation failed: "+error.GetType().Name);}
        CompleteDOMFullscreen(request,succeeded);
    }
    private void CompleteDOMFullscreen(DOMFullscreenRequest request,bool succeeded)
    {
        if(request.Completed)return;request.Completed=true;
        var session=request.Session;var binding=session.Binding;
        succeeded &= !request.Superseded && CurrentDOMFullscreen(session) && (!request.IsEnter || CanEnterDOMFullscreen(session));
        bool accepted=false;
        // After retirement the page can already be freed, so only its live owner may be told.
        try{accepted=binding.Active && !binding.Tab.Closed && binding.Tab.Page==binding.Page && domFullscreenNative?.Complete(binding.Page,request.Transition,succeeded)==true;}
        catch(Exception error){Log.Write("Website fullscreen completion failed: "+error.GetType().Name);}
        finally{
            if(ReferenceEquals(binding.Pending,request))binding.Pending=null;
            if(!succeeded || !accepted){session.Cancelled=true;DOMFullscreenReset?.Invoke(session,request.Transition);}
            if(request.Phase==DOMFullscreenPhase.BeganExit || !accepted && !binding.Active)session.Ended=true;
        }
    }
    internal DOMFullscreenSession? DOMFullscreenOwner=>tabs.Select(tab=>tab.DOMFullscreen?.Session).FirstOrDefault(session=>session is {Ended:false,Cancelled:false});
    internal bool HasDOMFullscreen=>DOMFullscreenOwner!=null;
    internal bool RequestExitDOMFullscreen(DOMFullscreenSession? expected=null)
    {
        var session=DOMFullscreenOwner;
        if(session==null || expected!=null && !ReferenceEquals(expected,session))return false;
        var tab=session.Tab;
        // Cancel immediately, including an enter already posted to the UI.
        session.Cancelled=true;DOMFullscreenReset?.Invoke(session,0);
        domFullscreenNative?.RequestExit(tab.Page);return true;
    }
    private void RetireDOMFullscreen(EngineTab tab)
    {
        if(tab.DOMFullscreen is not {} binding)return;
        TraceDOMFullscreen("retire-begin",tab);
        // No old document request may be reclassified under the next epoch.
        // Keep the delegate rooted on tab until native confirms retirement.
        binding.Active=false;var session=binding.Cancel();
        if(session!=null){DOMFullscreenReset?.Invoke(session,0);domFullscreenNative?.RequestExit(binding.Page);}
        bool detached=domFullscreenNative?.Detach(binding.Page)==true;
        TraceDOMFullscreen("client-detach",tab,detached);
        if(!detached)
            throw new InvalidOperationException("Website fullscreen callbacks could not be retired.");
        GC.KeepAlive(binding.Notify);tab.DOMFullscreen=null;
        if(session!=null)session.Ended=true;
        // FullScreenEnabled is an embedder capability, not a registration epoch.
        // Generated DOM prototypes omit fullscreen APIs when it is false; the
        // later preference setter does not reinstall them for that document.
        // Keep it true after the first admitted ordinary client until disposal.
        // Native clear above still retires callbacks/tokens immediately, and a
        // request without its current client remains rejected by the native port.
        TraceDOMFullscreen("retire-capability-retained",tab,true,after:domFullscreenNative?.ReadEnabledForDiagnostic(preferences));
    }
    private void ExitDOMFullscreenForSelection(EngineTab next)
    {
        if(Selected is {} previous && previous!=next)RetireDOMFullscreen(previous);
        AttachDOMFullscreen(next);
    }
    private void DisposeDOMFullscreen()
    {
        if(domFullscreenDisposed)return;domFullscreenDisposed=true;
        if(domFullscreenPreferencesEnabled){
            var before=domFullscreenNative?.ReadEnabledForDiagnostic(preferences);
            domFullscreenNative?.Enable(preferences,false);domFullscreenPreferencesEnabled=false;
            TraceDOMFullscreen("preference-dispose",before:before,after:domFullscreenNative?.ReadEnabledForDiagnostic(preferences));
        }
        foreach(var tab in tabs.ToArray())RetireDOMFullscreen(tab);
        DOMFullscreenTransition=null;DOMFullscreenReset=null;
    }
    internal void DisposeDOMFullscreenForWindow()=>DisposeDOMFullscreen();
}
