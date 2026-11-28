using System.Text.Json;
using System.Runtime.InteropServices;
using SakerBrowser.Extensions;

namespace SakerBrowser;

internal sealed partial class WebKitHost
{
    private ExtensionNetworkBrokerNative? extensionNetworkBroker;
    private readonly Microsoft.UI.Dispatching.DispatcherQueue networkBrokerDispatcher=Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread()??throw new InvalidOperationException("The network broker requires the browser UI dispatcher.");
    private bool extensionNetworkInterests;
    private readonly Dictionary<(IntPtr Page,string Frame),int> networkFrames=[];
    private readonly Dictionary<IntPtr,int> networkFrameCounters=[];
    private void NetworkBrokerEvent(IntPtr page,JsonElement value,byte[] bytes)
    {
        // Native references are already copied. Leave the C API callback before
        // waking background JavaScript or applying any continuation decision.
        networkBrokerDispatcher.TryEnqueue(()=>{
            if(disposed || extensionRuntime==null)return;
            var tab=tabs.SingleOrDefault(tab=>tab.Page==page && !tab.IsExtensionHost && !tab.Closed && !tab.RendererTerminated);
            if(tab==null)return;
            if(value.TryGetProperty("eventName",out var name) && name.GetString()=="client.retired"){
                extensionRuntime.NetworkBrokerRetired(tab);
                AttachNetworkBroker(tab);return;
            }
            extensionRuntime.NetworkBrokerNotification(tab,value,bytes);
        });
    }
    internal int NetworkFrameId(EngineTab tab,string frame,bool main)
    {
        if(frame.Length==0 || frame=="0")return main?0:-1;
        var key=(tab.Page,frame);
        // UI frame IDs, rather than renderer scheduling hints, identify the
        // actual main frame even when the parent's earlier request was cached.
        var mainFrame=NetworkFrameNative.WKPageGetMainFrame(tab.Page);
        if(main || mainFrame!=IntPtr.Zero && NativeNetworkFrameIdentity(mainFrame).ToString(System.Globalization.CultureInfo.InvariantCulture)==frame){networkFrames[key]=0;return 0;}
        if(networkFrames.TryGetValue(key,out var known)){
            if(known>0)return known;
            // A prior renderer's main-frame cache entry cannot turn a genuine
            // current child into frame0 after process replacement/ID reuse.
            networkFrames.Remove(key);
        }
        var next=checked(networkFrameCounters.GetValueOrDefault(tab.Page)+1);networkFrameCounters[tab.Page]=next;networkFrames.Add(key,next);return next;
    }
    // An initial main response precedes any committed HTTP Document. Prove
    // the actual UI-owned provisional navigation instead of trusting the
    // renderer's resource-type hint or treating its destination as committed.
    private int initialMainProofRejections;
    internal bool IsInitialMainResource(EngineTab tab,string nativeFrameId,Uri actualRequestUrl)
    {
        if(disposed||tab.Closed||tab.RendererTerminated||tab.IsExtensionHost||tab.Page==IntPtr.Zero)return false;
        var frame=NetworkFrameNative.WKPageGetMainFrame(tab.Page);
        if(frame==IntPtr.Zero||NativeNetworkFrameIdentity(frame).ToString(System.Globalization.CultureInfo.InvariantCulture)!=nativeFrameId){
            // A cross-site process swap retains the old committed main frame
            // until commit. Only the native UI's current provisional owner can
            // attest the replacement identity and its exact current URL.
            if(IsCurrentProvisionalMainResource(tab,nativeFrameId,actualRequestUrl))return true;
            if(++initialMainProofRejections<=8)Log.Write("Extension pending main request rejected: native UI frame identity differs.");return false;
        }
        var provisional=NavigationUrl(NavigationWK.WKFrameCopyProvisionalURL(frame));
        var matches=Uri.TryCreate(provisional,UriKind.Absolute,out var pendingUrl) && pendingUrl.Scheme is "http" or "https" && pendingUrl.UserInfo.Length==0
            && Uri.Compare(pendingUrl,actualRequestUrl,UriComponents.HttpRequestUrl,UriFormat.UriEscaped,StringComparison.Ordinal)==0;
        // Same-process redirects also reach this hook before WebKit publishes
        // the new provisional URL. Only an authenticated native network proof
        // for this exact active main navigation can supply that pending hop.
        if(!matches && HasCurrentMainRedirectProof(tab,nativeFrameId,actualRequestUrl))return true;
        if(!matches&&++initialMainProofRejections<=8)Log.Write("Extension pending main request rejected: provisional destination differs; available="+(provisional.Length!=0));
        return matches;
    }
    private bool HasCurrentMainRedirectProof(EngineTab tab,string nativeFrameId,Uri actualRequestUrl)
    {
        if(disposed || tab.Closed || tab.RendererTerminated || tab.IsExtensionHost || tab.Page==IntPtr.Zero || nativeModule==IntPtr.Zero
            || actualRequestUrl.Scheme is not ("http" or "https") || actualRequestUrl.UserInfo.Length!=0
            || !ulong.TryParse(nativeFrameId,System.Globalization.NumberStyles.None,System.Globalization.CultureInfo.InvariantCulture,out var identifier) || identifier==0
            || identifier.ToString(System.Globalization.CultureInfo.InvariantCulture)!=nativeFrameId)return false;
        IntPtr url=IntPtr.Zero;
        try{
            if(!NativeLibrary.TryGetExport(nativeModule,"WKPageHasCurrentMainRedirectProofV1",out var address))return false;
            var query=Marshal.GetDelegateForFunctionPointer<NetworkFrameNative.ProvisionalMainFramePredicate>(address);
            url=WK.WKURLCreateWithUTF8CString(System.Text.Encoding.UTF8.GetBytes(actualRequestUrl.AbsoluteUri+'\0'));
            return url!=IntPtr.Zero && query(tab.Page,identifier,url)==1;
        }catch{return false;}
        finally{if(url!=IntPtr.Zero)WK.WKRelease(url);}
    }
    internal bool IsCurrentProvisionalMainResource(EngineTab tab,string nativeFrameId,Uri actualRequestUrl)
    {
        if(disposed || tab.Closed || tab.RendererTerminated || tab.IsExtensionHost || tab.Page==IntPtr.Zero || nativeModule==IntPtr.Zero
            || actualRequestUrl.Scheme is not ("http" or "https") || actualRequestUrl.UserInfo.Length!=0
            || !ulong.TryParse(nativeFrameId,System.Globalization.NumberStyles.None,System.Globalization.CultureInfo.InvariantCulture,out var identifier) || identifier==0
            || identifier.ToString(System.Globalization.CultureInfo.InvariantCulture)!=nativeFrameId)return false;
        IntPtr url=IntPtr.Zero;
        try{
            // Optional only for old reviewed engines: absence retains the
            // existing denial. No renderer hint or display-URL fallback grants
            // an initial request. The admitted UI-process API returns C++ bool.
            if(!NativeLibrary.TryGetExport(nativeModule,"WKPageIsCurrentProvisionalMainFrameV1",out var address))return false;
            var predicate=Marshal.GetDelegateForFunctionPointer<NetworkFrameNative.ProvisionalMainFramePredicate>(address);
            url=WK.WKURLCreateWithUTF8CString(System.Text.Encoding.UTF8.GetBytes(actualRequestUrl.AbsoluteUri+'\0'));
            return url!=IntPtr.Zero && predicate(tab.Page,identifier,url)==1;
        }catch{return false;}
        finally{if(url!=IntPtr.Zero)WK.WKRelease(url);}
    }
    internal bool QueueProvisionalMainRequestCompletion(EngineTab tab,IntPtr expectedPage,string nativeFrameId,Uri actualRequestUrl,object reply)
    {
        if(!networkBrokerDispatcher.HasThreadAccess || disposed || tab.Closed || tab.RendererTerminated || tab.IsExtensionHost
            || tab.Page==IntPtr.Zero || tab.Page!=expectedPage || nativeModule==IntPtr.Zero
            || actualRequestUrl.Scheme is not ("http" or "https") || actualRequestUrl.UserInfo.Length!=0
            || !ulong.TryParse(nativeFrameId,System.Globalization.NumberStyles.None,System.Globalization.CultureInfo.InvariantCulture,out var identifier) || identifier==0
            || identifier.ToString(System.Globalization.CultureInfo.InvariantCulture)!=nativeFrameId)return false;
        IntPtr url=IntPtr.Zero,body=IntPtr.Zero;
        try{
            if(!NativeLibrary.TryGetExport(nativeModule,"WKPagePostCurrentProvisionalMainRequestCompletionV1",out var address))return false;
            var json=JsonSerializer.Serialize(reply);
            if(System.Text.Encoding.UTF8.GetByteCount(json)>2*1024*1024)return false;
            var sender=Marshal.GetDelegateForFunctionPointer<NetworkFrameNative.ProvisionalMainRequestSender>(address);
            url=WK.WKURLCreateWithUTF8CString(System.Text.Encoding.UTF8.GetBytes(actualRequestUrl.AbsoluteUri+'\0'));
            body=WK.WKStringCreateWithUTF8CString(System.Text.Encoding.UTF8.GetBytes(json+'\0'));
            // The native sender reattests current ownership and URL at send
            // time. Failure never falls back to the old committed renderer.
            // True is only successful IPC queueing, not task completion.
            return url!=IntPtr.Zero && body!=IntPtr.Zero && sender(expectedPage,identifier,url,body)==1;
        }catch{return false;}
        finally{if(body!=IntPtr.Zero)WK.WKRelease(body);if(url!=IntPtr.Zero)WK.WKRelease(url);}
    }
    internal bool QueueAuthenticatedSubframeRequestCompletion(EngineTab tab,IntPtr expectedPage,string token,object reply)
    {
        if(!networkBrokerDispatcher.HasThreadAccess || disposed || tab.Closed || tab.RendererTerminated || tab.IsExtensionHost
            || tab.Page==IntPtr.Zero || tab.Page!=expectedPage || nativeModule==IntPtr.Zero
            || !ulong.TryParse(token,System.Globalization.NumberStyles.None,System.Globalization.CultureInfo.InvariantCulture,out var identifier)
            || identifier==0 || identifier.ToString(System.Globalization.CultureInfo.InvariantCulture)!=token)return false;
        IntPtr body=IntPtr.Zero;
        try{
            if(!NativeLibrary.TryGetExport(nativeModule,"WKPagePostAuthenticatedSubframeRequestCompletionV1",out var address))return false;
            var json=JsonSerializer.Serialize(reply);
            if(System.Text.Encoding.UTF8.GetByteCount(json)>2*1024*1024)return false;
            var sender=Marshal.GetDelegateForFunctionPointer<NetworkFrameNative.AuthenticatedSubframeRequestSender>(address);
            body=WK.WKStringCreateWithUTF8CString(System.Text.Encoding.UTF8.GetBytes(json+'\0'));
            // The token names a native receive-channel/owner record, never a
            // renderer PID. False has no generic-main or broadcast fallback.
            return body!=IntPtr.Zero && sender(expectedPage,identifier,body)==1;
        }catch{return false;}
        finally{if(body!=IntPtr.Zero)WK.WKRelease(body);}
    }
    internal JsonElement NetworkBrokerCommand(IntPtr page,object value,byte[]? bytes=null)
        =>extensionNetworkBroker?.Send(page,value,bytes)??throw new NotSupportedException("The native UI network broker is unavailable.");
    // Only an actual current-page failure consumes this observer-only native
    // snapshot. Values are fixed enum labels, never producer text or IDs.
    private string ConsumeMainRedirectDiagnostic(EngineTab tab,IntPtr page)
    {
        if(!networkBrokerDispatcher.HasThreadAccess || disposed || tab.Closed || tab.IsExtensionHost || tab.Page!=page || page==IntPtr.Zero)return "unavailable";
        try{
            var value=NetworkBrokerCommand(page,new{method="diagnostic.mainRedirectLast"});
            if(!value.TryGetProperty("available",out var available) || available.ValueKind!=JsonValueKind.True)return "unavailable";
            static string? Reason(JsonElement value,string key){
                if(!value.TryGetProperty(key,out var field) || !field.TryGetInt32(out var reason))return null;
                return reason switch{
                    0=>"none",1=>"page-unavailable",2=>"page-closed",3=>"client-unavailable",4=>"session-mismatch",
                    5=>"main-frame-unavailable",6=>"frame-owner-mismatch",7=>"process-unavailable",8=>"connection-unavailable",
                    9=>"native-navigation-unavailable",10=>"native-navigation-changed",11=>"pending-navigation-changed",
                    12=>"frame-not-provisional",13=>"native-root-mismatch",14=>"no-current-provisional",15=>"provisional-failed",
                    16=>"typed-identity-mismatch",17=>"invalid-network-event",18=>"invalid-url",19=>"source-response-mismatch",
                    20=>"sequence-invalid",21=>"binding-mismatch",22=>"chain-rejected",23=>"capacity-exceeded",24=>"epoch-exhausted",
                    25=>"owner-changed",26=>"missing-stamp",27=>"publication-rejected",_=>null};
            }
            var continuation=Reason(value,"continuation");var bootstrap=Reason(value,"bootstrap");var proof=Reason(value,"proof");var publication=Reason(value,"publication");
            return continuation==null || bootstrap==null || proof==null || publication==null?"invalid-snapshot":
                "continuation="+continuation+" bootstrap="+bootstrap+" proof="+proof+" publication="+publication;
        }catch{return "unavailable";}
    }
    // All requested clients applied by this publication must accept every
    // current ordinary page. A fixed rejection log alone is not success.
    internal bool SetNetworkBrokerInterests(bool enabled)
    {
        if(extensionNetworkBroker==null)return !enabled;extensionNetworkInterests=enabled;
        var accepted=true;
        foreach(var tab in tabs.Where(tab=>!tab.IsExtensionHost && !tab.Closed && !tab.RendererTerminated && tab.Page!=IntPtr.Zero).ToArray()){
            if(enabled){if(!extensionNetworkBroker.Attach(tab.Page)){accepted=false;Log.Write("Native UI network page registration was rejected");}}
            else extensionNetworkBroker.Detach(tab.Page);
            if(enabled && extensionHTTPAuthenticationInterests){if(extensionHTTPAuthentication?.Attach(tab.Page)!=true)accepted=false;}
            else extensionHTTPAuthentication?.Detach(tab.Page);
        }
        return accepted;
    }
    private void AttachNetworkBroker(EngineTab tab){
        if(!tab.IsExtensionHost && !tab.Closed && !tab.RendererTerminated && extensionNetworkInterests && tab.Page!=IntPtr.Zero){
            extensionNetworkBroker?.Attach(tab.Page);
            // A NetworkProcess retirement invalidates its UI auth registration.
            extensionHTTPAuthentication?.Detach(tab.Page);if(extensionHTTPAuthenticationInterests)extensionHTTPAuthentication?.Attach(tab.Page);
        }
    }
    private void DetachNetworkBroker(EngineTab tab)
    {
        extensionHTTPAuthentication?.Detach(tab.Page);
        extensionNetworkBroker?.Detach(tab.Page);networkFrameCounters.Remove(tab.Page);
        foreach(var key in networkFrames.Keys.Where(key=>key.Page==tab.Page).ToArray())networkFrames.Remove(key);
    }
    private static class NetworkFrameNative
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]internal delegate byte ProvisionalMainFramePredicate(IntPtr page,ulong nativeFrameId,IntPtr requestUrl);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]internal delegate byte ProvisionalMainRequestSender(IntPtr page,ulong nativeFrameId,IntPtr requestUrl,IntPtr reply);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]internal delegate byte AuthenticatedSubframeRequestSender(IntPtr page,ulong token,IntPtr reply);
        [DllImport("WebKit2.dll",CallingConvention=CallingConvention.Cdecl)]internal static extern IntPtr WKPageGetMainFrame(IntPtr page);
        [DllImport("WebKit2.dll",CallingConvention=CallingConvention.Cdecl)]internal static extern IntPtr WKFrameCreateFrameHandle(IntPtr frame);
        [DllImport("WebKit2.dll",CallingConvention=CallingConvention.Cdecl)]internal static extern ulong WKFrameHandleGetFrameID(IntPtr handle);
    }
    // The pinned C API exposes identity through an owned frame handle. There
    // is no WKFrameGetFrameID export; keep the actual lifetime/ABI explicit.
    private static ulong NativeNetworkFrameIdentity(IntPtr frame)
    {
        var handle=NetworkFrameNative.WKFrameCreateFrameHandle(frame);
        try{return handle==IntPtr.Zero?0:NetworkFrameNative.WKFrameHandleGetFrameID(handle);}finally{if(handle!=IntPtr.Zero)WK.WKRelease(handle);}
    }
}
