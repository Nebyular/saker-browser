using System.Diagnostics;

namespace SakerBrowser.Extensions;

internal sealed partial class ExtensionRuntimeCoordinator
{
    // This is an exact event-page attempt, not a package-wide sleeping flag.
    // Five seconds bounds the real delivery/cleanup window; listener Promises
    // are not an unload lock and no asynchronous cleanup completion is promised.
    private sealed class BackgroundSuspension(string id,Background background,Endpoint endpoint,NativeCreationLease creation,long now)
    {
        internal readonly string Id=id,Token=ExtensionRuntimeCoordinator.Token();
        internal readonly Background Background=background;internal readonly Endpoint Endpoint=endpoint;
        internal readonly NativeCreationLease Creation=creation;
        internal readonly long Activity=background.LastActivity,Deadline=now+5*Stopwatch.Frequency;
        internal readonly long DocumentGeneration=background.Tab?.DocumentGeneration??-1;
        internal bool Acknowledged,Terminal;
    }
    private readonly Dictionary<string,BackgroundSuspension> backgroundSuspensions=[];
    private bool HasOpenExtensionView(string id)=>uiPages.Values.Any(value=>value.Id==id)
        || ownedPopups.Values.Any(value=>value.Owner.Id==id) || ownedBrowserTabs.Values.Any(value=>value.Owner.Id==id);
    private bool SuspensionEndpointCurrent(BackgroundSuspension state)=>!disposed && bridge.IsCurrentCreationLease(state.Creation)
        && backgrounds.TryGetValue(state.Id,out var background) && ReferenceEquals(background,state.Background)
        && !background.Persistent && background.Endpoint==state.Endpoint && background.Epoch==state.Endpoint.Epoch
        && background.Tab is {Closed:false,RendererTerminated:false,Loading:false} && background.Tab.DocumentGeneration==state.DocumentGeneration && background.Ready.Task.IsCompletedSuccessfully
        && endpoints.TryGetValue(state.Endpoint.DocumentId,out var endpoint) && endpoint==state.Endpoint
        && manager.Installed.Any(value=>ReferenceEquals(value,background.Package) && value.Enabled && value.Unsupported.Length==0);
    private bool SuspensionCurrent(BackgroundSuspension state)=>!state.Terminal
        && backgroundSuspensions.TryGetValue(state.Id,out var current) && ReferenceEquals(current,state) && SuspensionEndpointCurrent(state);

    private void BeginBackgroundSuspension(string id,Background background,long now)
    {
        if(disposed || backgroundSuspensions.ContainsKey(id) || !IdleEligible(id,background) || background.Endpoint is not {} endpoint || bridge.CaptureCreationLease() is not {} creation)return;
        var state=new BackgroundSuspension(id,background,endpoint,creation,now);backgroundSuspensions.Add(id,state);
        if(!SuspensionCurrent(state)){backgroundSuspensions.Remove(id);return;}
        // Target only this authenticated background Document. The adapter sends
        // a private ACK after actual synchronous listener dispatch (not after
        // returned Promises). A missing ACK cannot keep an idle page forever.
        try{bridge.SendEvent(new {target=endpoint.Target,type="runtime.lifecycle",name="onSuspend",args=Array.Empty<object>(),suspendToken=state.Token});}
        catch{CancelBackgroundSuspension(state,notify:false);Log.Write("Extension suspension delivery unavailable.");}
    }
    private void AcknowledgeBackgroundSuspension(Endpoint sender,string token)
    {
        if(sender.Role!="background")throw new UnauthorizedAccessException("Suspension delivery requires its actual background.");
        if(!backgroundSuspensions.TryGetValue(sender.Id,out var state) || state.Token!=token)return; // late, already cancelled receipt
        if(state.Endpoint!=sender || !SuspensionCurrent(state))return;
        state.Acknowledged=true;
        // Never close a page while handling its synchronous injected-bundle ACK.
        Queue(()=>{FinishBackgroundSuspension(state,Stopwatch.GetTimestamp());Schedule();});
    }
    private void CancelBackgroundSuspension(BackgroundSuspension state,bool notify)
    {
        if(state.Terminal)return;state.Terminal=true;
        if(backgroundSuspensions.TryGetValue(state.Id,out var current) && ReferenceEquals(current,state))backgroundSuspensions.Remove(state.Id);
        if(SuspensionEndpointCurrent(state))state.Background.LastActivity=Stopwatch.GetTimestamp();
        if(!notify)return;
        // Touch can run in synchronous API IPC. Defer native event delivery and
        // repeat the exact original owner/Document/epoch check on the UI turn.
        Queue(()=>{if(SuspensionEndpointCurrent(state))bridge.SendEvent(new {target=state.Endpoint.Target,type="runtime.lifecycle",name="onSuspendCanceled",args=Array.Empty<object>()});});
    }
    private void FinishBackgroundSuspension(BackgroundSuspension state,long now)
    {
        if(!SuspensionCurrent(state)){CancelBackgroundSuspension(state,notify:false);return;}
        if(state.Background.LastActivity!=state.Activity){CancelBackgroundSuspension(state,notify:true);return;}
        if(!state.Acknowledged && now<state.Deadline)return;
        // Eligibility was checked before emitting onSuspend. Cleanup-created
        // asynchronous jobs are NOT an unload lock; explicit new incoming
        // activity calls Touch and cancels the exact attempt. A newly opened
        // owned view is separately real activity even before its first API call.
        if(HasOpenExtensionView(state.Id)){CancelBackgroundSuspension(state,notify:true);return;}
        state.Terminal=true;backgroundSuspensions.Remove(state.Id);
        var background=state.Background;
        startupSleepingBackgrounds[state.Id]=new(background.Package,background.Epoch);
        dispatcher.TryEnqueue(()=>{if(!disposed)UpdateRestartOffer();});
        backgrounds.Remove(state.Id);background.Ready.TrySetCanceled();
        foreach(var endpoint in endpoints.Values.Where(value=>value.Id==state.Id && value.Role=="background" && value.Epoch==background.Epoch).ToArray()){
            endpoints.Remove(endpoint.DocumentId);RemoveEndpoint(endpoint);
        }
        if(background.Tab!=null)host.CloseExtensionPage(background.Tab);
        Log.Write("Extension event page unloaded id="+state.Id);
    }
    private long BackgroundSuspensionDeadline()
    {
        var next=long.MaxValue;var now=Stopwatch.GetTimestamp();
        foreach(var state in backgroundSuspensions.Values){
            var due=state.Acknowledged?now:state.Deadline;
            next=Math.Min(next,due);
        }
        return next;
    }
    private void ExpireBackgroundSuspensions(long now)
    {foreach(var state in backgroundSuspensions.Values.ToArray())FinishBackgroundSuspension(state,now);}
    private void RetireBackgroundSuspension(Endpoint endpoint)
    {
        if(backgroundSuspensions.TryGetValue(endpoint.Id,out var state) && state.Endpoint==endpoint)CancelBackgroundSuspension(state,notify:false);
    }
    private void RetireStaleBackgroundSuspensions()
    {foreach(var state in backgroundSuspensions.Values.Where(value=>!SuspensionCurrent(value)).ToArray())CancelBackgroundSuspension(state,notify:false);}
}
