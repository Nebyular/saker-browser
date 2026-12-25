using System.Runtime.InteropServices;

namespace SakerBrowser;

internal sealed partial class EngineTab
{
    // The http address whose https version is being tried instead.
    internal Uri? UpgradedFrom;
    // Set while the error bar offers to open this http address after all.
    internal string? InsecureFallback;
}

// HTTPS-only mode, Global Privacy Control and autoplay, decided for each page load.
internal sealed partial class WebKitHost
{
    internal bool HttpsOnly {get;set;}
    internal bool GlobalPrivacyControl {get;set;}=true;
    internal bool AutoplaySound {get;set;}
    // Hosts the user chose to open over http, until Saker quits.
    private readonly HashSet<string> insecureHosts=new(StringComparer.OrdinalIgnoreCase);

    internal static Uri? HttpsUpgrade(Uri url)
    {
        if(url.Scheme!="http" || url.IdnHost.Length==0 || url.IsLoopback || url.IdnHost.EndsWith(".localhost",StringComparison.OrdinalIgnoreCase)
            || url.IdnHost.EndsWith(".local",StringComparison.OrdinalIgnoreCase))return null;
        return new UriBuilder(url){Scheme="https",Port=url.IsDefaultPort?-1:url.Port}.Uri;
    }
    private static bool IsMainFrameAction(IntPtr action)
    {
        var frame=FileWK.WKNavigationActionCopyTargetFrameInfo(action);
        try{return frame!=IntPtr.Zero && FileWK.WKFrameInfoGetIsMainFrame(frame);}finally{if(frame!=IntPtr.Zero)WK.WKRelease(frame);}
    }
    // True when the http page is not loaded: its https version opens instead, or
    // the user is asked because that version leads back to http.
    private bool UpgradeInsecureNavigation(EngineTab tab,IntPtr listener,Uri target)
    {
        if(!HttpsOnly || HttpsUpgrade(target) is not {} secure || insecureHosts.Contains(target.IdnHost))return false;
        FileWK.WKFramePolicyListenerIgnore(listener);
        tab.PolicyNavigationIgnored=true;tab.Loading=false;tab.Pending=tab.Committed;
        if(tab.UpgradedFrom is {} previous && previous.IdnHost.Equals(target.IdnHost,StringComparison.OrdinalIgnoreCase))
            ShowInsecureFallback(tab,target,target.IdnHost+" sends secure visitors back to HTTP, so Saker didn't open the insecure page.");
        else{
            // A new load must not start inside WebKit's own policy callback.
            tab.UpgradedFrom=target;tab.Error="";var generation=tab.DocumentGeneration;
            downloadDispatcher.TryEnqueue(()=>{
                if(disposed || tab.Closed || !ReferenceEquals(tab.UpgradedFrom,target) || tab.DocumentGeneration>generation+1)return;
                Navigate(tab,secure.AbsoluteUri);tab.UpgradedFrom=target;
            });
        }
        changed(tab);return true;
    }
    private static void ShowInsecureFallback(EngineTab tab,Uri target,string message)
    {
        tab.UpgradedFrom=null;tab.InsecureFallback=target.AbsoluteUri;tab.FailedUrl=target.AbsoluteUri;tab.Error=message;
    }
    // The https attempt failed: say so and offer the http page.
    private static void ExplainFailedUpgrade(EngineTab tab)
    {
        if(tab.UpgradedFrom is {} target && Uri.TryCreate(tab.FailedUrl,UriKind.Absolute,out var failed) && failed.IdnHost.Equals(target.IdnHost,StringComparison.OrdinalIgnoreCase))
            ShowInsecureFallback(tab,target,"HTTPS-only mode is on and "+target.IdnHost+" didn't open over HTTPS. On the HTTP site others on the network could read or change what you see. "+tab.Error);
    }
    internal void OpenInsecureFallback(EngineTab tab)
    {
        if(tab.InsecureFallback is not {} address || !Uri.TryCreate(address,UriKind.Absolute,out var url))return;
        insecureHosts.Add(url.IdnHost);Navigate(tab,address);
    }
    // WebKit prepares a page's own request before the policy decision below, so
    // the tab's defaults carry the signal too.
    private void SetDefaultPagePolicies(IntPtr configuration)
    {
        var policies=CreatePagePolicies();
        try{WKPageConfigurationSetDefaultWebsitePolicies(configuration,policies);}
        finally{WK.WKRelease(policies);}
    }
    private void UsePolicy(IntPtr action,IntPtr listener)
    {
        if(!IsMainFrameAction(action)){FileWK.WKFramePolicyListenerUse(listener);return;}
        var policies=CreatePagePolicies();
        try{WKFramePolicyListenerUseWithPolicies(listener,policies);}
        finally{WK.WKRelease(policies);}
    }
    private const uint AutoplayAllowed=1,AutoplayWithoutSound=2;
    private IntPtr CreatePagePolicies()
    {
        var policies=WKWebsitePoliciesCreate();
        WKWebsitePoliciesSetGlobalPrivacyControlEnabled(policies,GlobalPrivacyControl);
        WKWebsitePoliciesSetAutoplayPolicy(policies,AutoplaySound?AutoplayAllowed:AutoplayWithoutSound);
        return policies;
    }
    [DllImport("WebKit2.dll",CallingConvention=CallingConvention.Cdecl)] private static extern void WKWebsitePoliciesSetAutoplayPolicy(IntPtr policies,uint policy);
    [DllImport("WebKit2.dll",CallingConvention=CallingConvention.Cdecl)] private static extern IntPtr WKWebsitePoliciesCreate();
    [DllImport("WebKit2.dll",CallingConvention=CallingConvention.Cdecl)] private static extern void WKPageConfigurationSetDefaultWebsitePolicies(IntPtr configuration,IntPtr policies);
    [DllImport("WebKit2.dll",CallingConvention=CallingConvention.Cdecl)] private static extern void WKWebsitePoliciesSetGlobalPrivacyControlEnabled(IntPtr policies,[MarshalAs(UnmanagedType.I1)] bool enabled);
    [DllImport("WebKit2.dll",CallingConvention=CallingConvention.Cdecl)] private static extern void WKFramePolicyListenerUseWithPolicies(IntPtr listener,IntPtr policies);
}
