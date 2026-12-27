using System.Runtime.InteropServices;

namespace SakerBrowser;

internal sealed partial class EngineTab
{
    // The http address whose https version is being tried instead.
    internal Uri? UpgradedFrom;
    // Set while the error bar offers to open this http address after all.
    internal string? InsecureFallback;
    // The https version was allowed to load, and the http address that came after it.
    internal bool UpgradeRunning;
    internal Uri? UpgradeRedirect;
    // The load that has not opened yet came from the browser, not from a page.
    internal bool BrowserLoad;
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
    // Plain http that HTTPS-only mode must not use without asking.
    private bool InsecureAddress(Uri? url)=>HttpsOnly && url!=null && HttpsUpgrade(url)!=null && !insecureHosts.Contains(url.IdnHost);
    private static bool IsMainFrameAction(IntPtr action)
    {
        var frame=FileWK.WKNavigationActionCopyTargetFrameInfo(action);
        try{return frame!=IntPtr.Zero && FileWK.WKFrameInfoGetIsMainFrame(frame);}finally{if(frame!=IntPtr.Zero)WK.WKRelease(frame);}
    }
    // True when the http page is not loaded: its https version opens instead, or
    // the user is asked because that version leads back to http.
    private bool UpgradeInsecureNavigation(EngineTab tab,IntPtr listener,Uri target,IntPtr action)
    {
        if(!InsecureAddress(target) || HttpsUpgrade(target) is not {} secure)return false;
        FileWK.WKFramePolicyListenerIgnore(listener);
        if(tab.UpgradeRunning && tab.Loading && tab.UpgradedFrom is {} previous && SameHost(previous,target)){
            // Either the secure site leads back to http, or the page still on
            // screen asks again. Only the first ends the https load, and then
            // ExplainFailedUpgrade asks the user.
            tab.UpgradeRedirect=target;CheckUpgradeEnded(tab,target);return true;
        }
        tab.PolicyNavigationIgnored=true;tab.Loading=false;tab.Pending=tab.Committed;ForgetUpgrade(tab);tab.Error="";
        var browser=tab.BrowserLoad;var page=SiteOf(tab.Committed);
        if(!browser && page.Length!=0 && SourceOrigin(action) is {} source && source!=page){
            // Neither the browser nor this tab's page may stand in for another
            // site, because the target could then trust the request more.
            OfferUpgrade(tab,secure,"Another website ("+source+") wants to open "+target.IdnHost+" in this tab. Choose Retry to open it over HTTPS.");
            changed(tab);return true;
        }
        // A new load must not start inside WebKit's own policy callback.
        tab.UpgradedFrom=target;var generation=tab.DocumentGeneration;
        downloadDispatcher.TryEnqueue(()=>{
            if(disposed || tab.Closed || !ReferenceEquals(tab.UpgradedFrom,target) || tab.DocumentGeneration>generation+1)return;
            if(browser){Navigate(tab,secure.AbsoluteUri);tab.UpgradedFrom=target;}
            else FollowUpgrade(tab,target,secure);
        });
        changed(tab);return true;
    }
    private static bool SameHost(Uri first,Uri second)=>first.IdnHost.Equals(second.IdnHost,StringComparison.OrdinalIgnoreCase);
    // The page itself opens the https address, so that the website still sees
    // which site the request came from. A browser load would look typed.
    private async void FollowUpgrade(EngineTab tab,Uri target,Uri secure)
    {
        try{
            var answer=await EvaluatePlainAsync(tab.Page,"location.assign("+System.Text.Json.JsonSerializer.Serialize(secure.AbsoluteUri)+");return \"1\";");
            if(answer=="1" || disposed || tab.Closed || tab.UpgradeRunning || !ReferenceEquals(tab.UpgradedFrom,target))return;
            ForgetUpgrade(tab);OfferUpgrade(tab,secure,"HTTPS-only mode is on. Choose Retry to open "+target.IdnHost+" over HTTPS.");changed(tab);
        }catch(Exception error){Log.Write("HTTPS upgrade: "+error.GetType().Name);}
    }
    private static void OfferUpgrade(EngineTab tab,Uri secure,string message){tab.FailedUrl=secure.AbsoluteUri;tab.Error=message;}
    private static void NoteUpgradeStarted(EngineTab tab,Uri target)
    {
        if(target.Scheme=="https" && tab.UpgradedFrom is {} from && SameHost(from,target))tab.UpgradeRunning=true;
    }
    private static void ForgetUpgrade(EngineTab tab)
    {
        tab.UpgradedFrom=null;tab.UpgradeRedirect=null;tab.UpgradeRunning=false;
        if(tab.InsecureFallback!=null){tab.InsecureFallback=null;tab.Error="";}
    }
    // Asks also when the engine ended the https load without reporting it.
    private void CheckUpgradeEnded(EngineTab tab,Uri target)
    {
        var navigation=tab.Navigation;var timer=downloadDispatcher.CreateTimer();timer.Interval=TimeSpan.FromSeconds(3);timer.IsRepeating=false;
        timer.Tick+=(_,_)=>{
            if(disposed || tab.Closed || tab.Navigation!=navigation || !tab.Loading || !tab.UpgradeRunning || !ReferenceEquals(tab.UpgradeRedirect,target)
                || WK.ActiveUrl(tab.Page)!=WK.CommittedUrl(tab.Page))return;
            tab.Loading=false;ShowInsecureFallback(tab,target,LeadsBackText(target));changed(tab);
        };
        timer.Start();
    }
    private static string LeadsBackText(Uri target)=>target.IdnHost+" didn't open over HTTPS and seems to send visitors back to HTTP, so Saker didn't open the insecure page.";
    private static void ShowInsecureFallback(EngineTab tab,Uri target,string message)
    {
        ForgetUpgrade(tab);tab.InsecureFallback=target.AbsoluteUri;tab.FailedUrl=target.AbsoluteUri;tab.Error=message;
    }
    // The https attempt failed: say so and offer the http page.
    private static void ExplainFailedUpgrade(EngineTab tab)
    {
        if(tab.UpgradedFrom is not {} target || !Uri.TryCreate(tab.FailedUrl,UriKind.Absolute,out var failed) || !SameHost(failed,target))return;
        if(tab.UpgradeRedirect is {} back)ShowInsecureFallback(tab,back,LeadsBackText(back));
        else ShowInsecureFallback(tab,target,"HTTPS-only mode is on and "+target.IdnHost+" didn't open over HTTPS. On the HTTP site others on the network could read or change what you see. "+tab.Error);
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
