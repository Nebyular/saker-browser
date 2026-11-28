using System.Runtime.InteropServices;

namespace SakerBrowser;

internal sealed partial class EngineTab
{
    internal WK.NavigationChanged? ExtensionDomLoaded;
    internal string ExtensionNavigationTransition="";
    internal long ExtensionNavigationActionGeneration=-1;
}

internal sealed partial class WebKitHost
{
    private SourceFrameInfo? extensionSourceFrameInfo;
    private bool extensionSourceFrameChecked;
    internal bool SupportsWebNavigationTargets
    {
        get{
            if(!extensionSourceFrameChecked){extensionSourceFrameChecked=true;if(nativeModule!=IntPtr.Zero && NativeLibrary.TryGetExport(nativeModule,"WKNavigationActionCopyExtensionSourceFrameInfoV1",out var getter))extensionSourceFrameInfo=Marshal.GetDelegateForFunctionPointer<SourceFrameInfo>(getter);}
            return extensionSourceFrameInfo!=null;
        }
    }
    // Called once after ordinary shell navigation delegates are rooted, before
    // FileExchange copies the callback array into its larger client version.
    // A page the engine could not retire has no document for extensions: its
    // refused commit (OF3) and the loads after it are not reported (OF7).
    private void AttachExtensionWebNavigation(EngineTab tab,IntPtr[] callbacks)
    {
        if(tab.IsExtensionHost)return;
        var started=tab.Started!;var committed=tab.CommittedCallback!;var finished=tab.Finished!;var failed=tab.Failed!;var same=tab.SameDocument!;
        tab.Started=(page,navigation,data,info)=>{
            TraceExtensionNavigation(tab,page,navigation,"start");
            started(page,navigation,data,info);Safe(tab,()=>{
                if(page!=tab.Page || Stale(tab,navigation) || tab.Stopped)return;
                extensionRuntime?.ActionNavigating(tab.ExtensionTabId);
                if(tab.ExtensionNavigationActionGeneration<tab.DocumentGeneration-1)tab.ExtensionNavigationTransition="";
                extensionRuntime?.WebNavigationEvent(tab,"onBeforeNavigate",WK.ActiveUrl(page));
            });
        };
        tab.CommittedCallback=(page,navigation,data,info)=>{
            TraceExtensionNavigation(tab,page,navigation,"commit");
            committed(page,navigation,data,info);Safe(tab,()=>{if(page==tab.Page && !Stale(tab,navigation) && !tab.Stopped && !Unretired(tab))extensionRuntime?.WebNavigationEvent(tab,"onCommitted",WK.CommittedUrl(page),tab.ExtensionNavigationTransition);});
        };
        tab.Finished=(page,navigation,data,info)=>{
            TraceExtensionNavigation(tab,page,navigation,"finish");
            finished(page,navigation,data,info);Safe(tab,()=>{if(page==tab.Page && !Stale(tab,navigation) && !tab.RendererTerminated && !tab.Stopped && !Unretired(tab))extensionRuntime?.WebNavigationEvent(tab,"onCompleted",WK.CommittedUrl(page));});
        };
        tab.Failed=(page,navigation,error,data,info)=>{
            failed(page,navigation,error,data,info);Safe(tab,()=>{if(page==tab.Page && !Stale(tab,navigation) && tab.Error.Length!=0 && !tab.Stopped && !tab.RendererTerminated)extensionRuntime?.WebNavigationEvent(tab,"onErrorOccurred",tab.FailedUrl,error:tab.Error);});
        };
        tab.SameDocument=(page,navigation,kind,data,info)=>{
            TraceExtensionNavigation(tab,page,navigation,"same-document");
            same(page,navigation,kind,data,info);Safe(tab,()=>{if(page==tab.Page && !tab.RendererTerminated && !Unretired(tab))extensionRuntime?.WebNavigationEvent(tab,kind==0?"onReferenceFragmentUpdated":"onHistoryStateUpdated",WK.CommittedUrl(page));});
        };
        tab.ExtensionDomLoaded=(page,navigation,data,info)=>Safe(tab,()=>{
            TraceExtensionNavigation(tab,page,navigation,"dom");
            if(page==tab.Page && !Stale(tab,navigation) && !tab.RendererTerminated && !tab.Stopped && !Unretired(tab))extensionRuntime?.WebNavigationEvent(tab,"onDOMContentLoaded",WK.CommittedUrl(page));
        });
        callbacks[3]=Marshal.GetFunctionPointerForDelegate(tab.Started);callbacks[5]=Marshal.GetFunctionPointerForDelegate(tab.Failed);
        callbacks[6]=Marshal.GetFunctionPointerForDelegate(tab.CommittedCallback);callbacks[7]=Marshal.GetFunctionPointerForDelegate(tab.Finished);callbacks[8]=callbacks[5];
        callbacks[10]=Marshal.GetFunctionPointerForDelegate(tab.ExtensionDomLoaded);callbacks[11]=Marshal.GetFunctionPointerForDelegate(tab.SameDocument);
    }
    // These are independent native UIProcess snapshots, taken only inside real
    // callbacks. Do not promote requested/provisional URLs to committed events:
    // the UIProcess may intentionally refuse an unassociated renderer URL.
    private static void TraceExtensionNavigation(EngineTab tab,IntPtr page,IntPtr navigation,string stage)
    {
        Safe(tab,()=>{
            if(page!=tab.Page)return;
            var frame=NavigationWK.WKPageGetMainFrame(page);
            var frameUrl=frame==IntPtr.Zero?"":NavigationUrl(NavigationWK.WKFrameCopyURL(frame));
            var provisional=frame==IntPtr.Zero?"":NavigationUrl(NavigationWK.WKFrameCopyProvisionalURL(frame));
            Log.Write($"Native navigation {stage} tab={tab.Id} navigation={navigation.ToInt64():X} expected={tab.Navigation.ToInt64():X} generation={tab.DocumentGeneration} stopped={tab.Stopped} stale={Stale(tab,navigation)} committed={SafeUrl(WK.CommittedUrl(page))} active={SafeUrl(WK.ActiveUrl(page))} frame={SafeUrl(frameUrl)} provisional={SafeUrl(provisional)}");
        });
    }
    private static string NavigationUrl(IntPtr url)
    {
        try{return url==IntPtr.Zero?"":WK.TakeString(WK.WKURLCopyString(url));}finally{if(url!=IntPtr.Zero)WK.WKRelease(url);}
    }
    private void CaptureExtensionNavigationAction(EngineTab tab,IntPtr action)
    {
        if(tab.IsExtensionHost || action==IntPtr.Zero)return;
        var target=NavigationWK.WKNavigationActionCopyTargetFrameInfo(action);
        try{
            if(target==IntPtr.Zero || !NavigationWK.WKFrameInfoGetIsMainFrame(target))return;
            tab.ExtensionNavigationTransition=NavigationWK.WKNavigationActionGetNavigationType(action) switch{0=>"link",1 or 4=>"form_submit",3=>"reload",_=>""};
            tab.ExtensionNavigationActionGeneration=tab.DocumentGeneration;
        }finally{if(target!=IntPtr.Zero)WK.WKRelease(target);}
    }
    private void ExtensionNavigationTargetCreated(EngineTab source,EngineTab target,IntPtr action)
    {
        if(source.IsExtensionHost || target.IsExtensionHost || extensionRuntime==null || action==IntPtr.Zero)return;
        if(!SupportsWebNavigationTargets)return;
        var sourceInfo=extensionSourceFrameInfo!(action);IntPtr handle=IntPtr.Zero,sourceRequest=IntPtr.Zero,targetRequest=IntPtr.Zero;
        try{
            if(sourceInfo==IntPtr.Zero || NavigationWK.WKFrameInfoGetPage(sourceInfo)!=source.Page)return;
            var main=NavigationWK.WKFrameInfoGetIsMainFrame(sourceInfo);handle=NavigationWK.WKFrameInfoCreateFrameHandleRef(sourceInfo);if(handle==IntPtr.Zero)return;
            var frame=NavigationWK.WKFrameHandleGetFrameID(handle).ToString(System.Globalization.CultureInfo.InvariantCulture);
            sourceRequest=NavigationWK.WKFrameInfoCopyExtensionResourceRequestV1(sourceInfo);targetRequest=NavigationWK.WKNavigationActionCopyRequest(action);
            extensionRuntime.WebNavigationCreatedTarget(source,target,NetworkFrameId(source,frame,main),NavigationRequestUrl(sourceRequest),NavigationRequestUrl(targetRequest));
        }catch(Exception error){Log.Write("Extension created-target snapshot: "+error.GetType().Name);}
        finally{if(handle!=IntPtr.Zero)WK.WKRelease(handle);if(sourceRequest!=IntPtr.Zero)WK.WKRelease(sourceRequest);if(targetRequest!=IntPtr.Zero)WK.WKRelease(targetRequest);if(sourceInfo!=IntPtr.Zero)WK.WKRelease(sourceInfo);}
    }
    private static string NavigationRequestUrl(IntPtr request)
    {
        if(request==IntPtr.Zero)return "";var url=NavigationWK.WKURLRequestCopyURL(request);
        try{return url==IntPtr.Zero?"":WK.TakeString(WK.WKURLCopyString(url));}finally{if(url!=IntPtr.Zero)WK.WKRelease(url);}
    }
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr SourceFrameInfo(IntPtr action);
    private static class NavigationWK
    {
        [DllImport("WebKit2.dll",CallingConvention=CallingConvention.Cdecl)] internal static extern IntPtr WKPageGetMainFrame(IntPtr page);
        [DllImport("WebKit2.dll",CallingConvention=CallingConvention.Cdecl)] internal static extern IntPtr WKFrameCopyURL(IntPtr frame);
        [DllImport("WebKit2.dll",CallingConvention=CallingConvention.Cdecl)] internal static extern IntPtr WKFrameCopyProvisionalURL(IntPtr frame);
        [DllImport("WebKit2.dll",CallingConvention=CallingConvention.Cdecl)] internal static extern uint WKNavigationActionGetNavigationType(IntPtr action);
        [DllImport("WebKit2.dll",CallingConvention=CallingConvention.Cdecl)] internal static extern IntPtr WKNavigationActionCopyTargetFrameInfo(IntPtr action);
        [DllImport("WebKit2.dll",CallingConvention=CallingConvention.Cdecl)] internal static extern IntPtr WKNavigationActionCopyRequest(IntPtr action);
        [DllImport("WebKit2.dll",CallingConvention=CallingConvention.Cdecl)] [return:MarshalAs(UnmanagedType.I1)] internal static extern bool WKFrameInfoGetIsMainFrame(IntPtr info);
        [DllImport("WebKit2.dll",CallingConvention=CallingConvention.Cdecl)] internal static extern IntPtr WKFrameInfoGetPage(IntPtr info);
        [DllImport("WebKit2.dll",CallingConvention=CallingConvention.Cdecl)] internal static extern IntPtr WKFrameInfoCreateFrameHandleRef(IntPtr info);
        [DllImport("WebKit2.dll",CallingConvention=CallingConvention.Cdecl)] internal static extern ulong WKFrameHandleGetFrameID(IntPtr handle);
        [DllImport("WebKit2.dll",CallingConvention=CallingConvention.Cdecl)] internal static extern IntPtr WKFrameInfoCopyExtensionResourceRequestV1(IntPtr info);
        [DllImport("WebKit2.dll",CallingConvention=CallingConvention.Cdecl)] internal static extern IntPtr WKURLRequestCopyURL(IntPtr request);
    }
}
