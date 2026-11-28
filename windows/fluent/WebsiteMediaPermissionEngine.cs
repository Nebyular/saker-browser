using Microsoft.UI.Dispatching;

namespace SakerBrowser;

internal sealed class WebsiteMediaPermissionRequest
{
    private readonly WebsiteMediaPermissionNative native;
    private readonly WebsiteMediaPermissionNative.Choices choices;
    private readonly Func<bool> ownerCurrent;
    private readonly Action<WebsiteMediaPermissionRequest> completed;
    private readonly int thread=Environment.CurrentManagedThreadId;
    private readonly long deadline=System.Diagnostics.Stopwatch.GetTimestamp()+45*System.Diagnostics.Stopwatch.Frequency;
    private IntPtr listener,page,frame;
    private DispatcherQueueTimer? timeout;
    private Windows.Foundation.TypedEventHandler<DispatcherQueueTimer,object>? expired;
    internal EngineTab Tab {get;}
    internal long Generation {get;}
    internal string Origin {get;}
    internal WebsiteMediaKind Kinds=>choices.Kinds;
    internal bool IsCompleted=>listener==IntPtr.Zero;
    internal Action? CancelPrompt;
    internal WebsiteMediaPermissionRequest(EngineTab tab,IntPtr page,IntPtr frame,IntPtr request,string origin,WebsiteMediaPermissionNative native,WebsiteMediaPermissionNative.Choices choices,Func<bool> current,Action<WebsiteMediaPermissionRequest> completed)
    {
        Tab=tab;Generation=tab.DocumentGeneration;Origin=origin;this.native=native;this.choices=choices;ownerCurrent=current;this.completed=completed;
        try{this.page=native.Retain(page);this.frame=native.Retain(frame);listener=native.Retain(request);}
        catch{native.Release(listener);native.Release(this.frame);native.Release(this.page);choices.Dispose();throw;}
    }
    private void Thread(){if(thread!=Environment.CurrentManagedThreadId)throw new InvalidOperationException("Media permission belongs to the browser UI thread.");}
    private bool CurrentRequest(IntPtr request)=>System.Diagnostics.Stopwatch.GetTimestamp()<deadline && ownerCurrent() && !Tab.Closed && !Tab.RendererTerminated && !Tab.CloseNegotiationPending
        && Tab.Page==page && Tab.DocumentGeneration==Generation && WebsitePermissionStore.OriginFromUrl(Tab.Committed)==Origin && native.Current(page,frame,request,Kinds);
    internal bool Current {get{Thread();return listener!=IntPtr.Zero && CurrentRequest(listener);}}
    internal void StartTimeout(DispatcherQueue dispatcher)
    {
        Thread();if(IsCompleted)return;timeout=dispatcher.CreateTimer();timeout.IsRepeating=false;timeout.Interval=TimeSpan.FromSeconds(45);
        expired=(_,_)=>Complete(false);timeout.Tick+=expired;timeout.Start();
    }
    internal void Complete(bool allowed)
    {
        Thread();var owned=Interlocked.Exchange(ref listener,IntPtr.Zero);if(owned==IntPtr.Zero)return;
        var decisionSent=false;var granted=false;
        try{
            // The native current-request getter joins the original pending
            // request to the actual current Document, not a URL-only snapshot.
            // Native Allow must revalidate its device-catalog generation too.
            granted=allowed && CurrentRequest(owned);decisionSent=true;
            if(granted)native.AllowRequest(owned,choices);else native.DenyRequest(owned);
        }catch{if(!decisionSent)native.DenyRequest(owned);granted=false;}
        finally{
            var timer=timeout;var handler=expired;timeout=null;expired=null;
            if(timer!=null)try{timer.Stop();if(handler!=null)timer.Tick-=handler;}catch(Exception error){Log.Write("Website media timeout retirement: "+error.GetType().Name);}
            native.Release(owned);native.Release(Interlocked.Exchange(ref frame,IntPtr.Zero));native.Release(Interlocked.Exchange(ref page,IntPtr.Zero));choices.Dispose();completed(this);
            if(!granted)try{CancelPrompt?.Invoke();}catch(Exception error){Log.Write("Website media prompt cancellation: "+error.GetType().Name);}
        }
    }
}

internal sealed partial class WebKitHost
{
    private WebsiteMediaPermissionNative? websiteMediaNative;
    private readonly HashSet<WebsiteMediaPermissionRequest> websiteMediaRequests=[];
    internal Action<WebsiteMediaPermissionRequest>? WebsiteMediaPermissionRequested;
    private void ReceiveWebsiteMediaPermission(EngineTab tab,IntPtr page,IntPtr frame,IntPtr documentOrigin,IntPtr topOrigin,IntPtr listener)
    {
        if(listener==IntPtr.Zero)return;
        WebsiteMediaPermissionRequest? pending=null;WebsiteMediaPermissionNative.Choices? choices=null;
        try{
            if(page==IntPtr.Zero || frame==IntPtr.Zero || documentOrigin==IntPtr.Zero || topOrigin==IntPtr.Zero){WebsitePermissionNative.WKUserMediaPermissionRequestDeny(listener,5);return;}
            var origin=WebsitePermissionStore.NormalizeOrigin(WK.TakeString(WK.WKSecurityOriginCopyToString(documentOrigin)));
            var top=WebsitePermissionStore.NormalizeOrigin(WK.TakeString(WK.WKSecurityOriginCopyToString(topOrigin)));
            bool OwnerCurrent()=>!disposed && tabs.Any(value=>ReferenceEquals(value,tab)) && !tab.IsExtensionHost && !tab.Closed && !tab.RendererTerminated
                && !tab.Loading && !tab.CloseNegotiationPending && tab.Page==page && Selected==tab && frame==PageToolsNative.WKPageGetMainFrame(page)
                && origin!=null && origin==top && WebsitePermissionStore.IsSecureOrigin(origin) && WebsitePermissionStore.OriginFromUrl(tab.Committed)==origin;
            websiteMediaNative??=WebsiteMediaPermissionNative.TryCreate(nativeModule);var native=websiteMediaNative;
            if(native==null || !OwnerCurrent() || websiteDispatcher==null || websitePermissions?.Available!=true || WebsiteMediaPermissionRequested==null || websiteMediaRequests.Count+websitePermissionRequests.Count>=16){WebsitePermissionNative.WKUserMediaPermissionRequestDeny(listener,1);return;}
            var kinds=native.Kinds(listener,out var display);
            if(display || kinds==WebsiteMediaKind.None || !native.Current(page,frame,listener,kinds)){WebsitePermissionNative.WKUserMediaPermissionRequestDeny(listener,1);return;}
            choices=native.Select(listener,kinds);
            pending=new(tab,page,frame,listener,origin!,native,choices,OwnerCurrent,value=>websiteMediaRequests.Remove(value));choices=null;websiteMediaRequests.Add(pending);
            if(tab.WebsitePromptCount++>=3 || !pending.Current){pending.Complete(false);return;}
            pending.StartTimeout(websiteDispatcher);WebsiteMediaPermissionRequested(pending);
        }catch(Exception error){Log.Write("Website media permission callback: "+error.GetType().Name);if(pending!=null)pending.Complete(false);else WebsitePermissionNative.WKUserMediaPermissionRequestDeny(listener,5);}
        finally{choices?.Dispose();}
    }
    private void CancelWebsiteMediaPermissions(EngineTab tab)
    {foreach(var request in websiteMediaRequests.Where(value=>ReferenceEquals(value.Tab,tab)).ToArray())request.Complete(false);}
    private void DisposeWebsiteMediaPermissions()
    {foreach(var request in websiteMediaRequests.ToArray())request.Complete(false);websiteMediaNative=null;}
}
