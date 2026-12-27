using System.Text;
using System.Security.Cryptography;
using SakerBrowser.Extensions;

namespace SakerBrowser;

internal sealed partial class WebKitHost
{
    private ExtensionFrameProductionOptions? privateFrameOptions;
    private ExtensionFrameProductionRegistry? privateFrameRegistry;
    private void ConfigureProductionPrivateFramePreferences(IntPtr prefs,ExtensionManager? manager,ExtensionFrameProductionOptions? requested)
    {
        // A private window has no extensions but keeps the same site isolation.
        if(PrivateWindowSettings.Active)EnableSiteIsolation(prefs);
        if(requested==null)return;requested.Validate();
        if(manager==null || extensionBridge?.NativeCreationAdmitted!=true || tabs.Count!=0)throw new NotSupportedException("Private frames require an admitted creator before pages exist.");
        // Existing native-creator admission binds the full loaded module set.
        // This additional explicit caller pin selects the separately reviewed
        // frame backend; export presence alone cannot opt a host into frames.
        using(var input=File.OpenRead(Path.Combine(nativeDirectory??throw new InvalidOperationException("Native engine path is absent."),"WebKit2.dll")))
            if(Convert.ToHexStringLower(SHA256.HashData(input))!=requested.ReviewedWebKit2SHA256)throw new UnauthorizedAccessException("The reviewed private-frame backend differs.");
        // The native owner partition gate requires actual site isolation. This
        // preference applies to ordinary pages of THIS opted-in host as well;
        // it is not a per-frame toggle or a memory/battery optimization claim.
        // Leave SharedProcess and GPU/WebGL at their original native defaults.
        EnableSiteIsolation(prefs);
        privateFrameOptions=requested;
    }
    private static void EnableSiteIsolation(IntPtr prefs)
    {
        var key=WK.WKStringCreateWithUTF8CString(Encoding.UTF8.GetBytes("SiteIsolationEnabled\0"));
        try{WK.WKPreferencesSetExperimentalFeatureForKey(prefs,true,key);}finally{WK.WKRelease(key);}
    }
    private void InitializeProductionPrivateFrames(ExtensionManager? manager)
    {
        if(privateFrameOptions==null)return;
        if(manager==null || extensionBridge==null || extensionRuntime==null || !SupportsNativeExtensionOrigins)throw new NotSupportedException("The real private-frame host prerequisites are unavailable.");
        privateRootFrameNative=ExtensionPrivateRootFrameNative.TryCreate(nativeModule);
        var native=ExtensionFrameProductionNative.TryCreate(nativeModule)??throw new NotSupportedException("The real native target-parent/owner APIs are unavailable.");
        var resources=ExtensionFrameResourceRuntime.TryCreate(manager,nativeModule)??throw new NotSupportedException("Private resource policy APIs are unavailable.");
        resources.AccessReview=extensionResourceReview;reviewedFrameResources=resources;
        ExtensionFrameRuntimeHost? runtime=null;
        try{
            runtime=extensionRuntime.CreateFrameRuntimeHost(nativeModule,requireEvents:privateFrameOptions.Events,requirePorts:privateFrameOptions.Ports)??throw new NotSupportedException("Private runtime APIs are unavailable.");
            privateFrameRegistry=new(manager,extensionBridge,native,resources,runtime,privateFrameOptions,context,package=>{
                if(!manager.Installed.Any(value=>ReferenceEquals(value,package) && value.Enabled && value.Unsupported.Length==0))throw new UnauthorizedAccessException("The package incarnation changed.");
                // Borrow the actual SAME store used by this owner's root pages,
                // retaining a new lease. Never create the fixture's separate
                // nonpersistent store or infer owner identity from a URL.
                var ownerStore=ExtensionWebsiteDataStore(package.Id);
                if(ownerStore==IntPtr.Zero || ownerStore==store)throw new UnauthorizedAccessException("A distinct actual owner store is required.");
                var held=WK.WKRetain(ownerStore);if(held!=ownerStore)throw new InvalidOperationException("Owner store could not be retained.");return held;
            },held=>WK.WKRelease(held),ProductionPrivateFramePageCurrent);
        }catch{runtime?.Dispose();resources.Dispose();throw;}
    }
    private bool ProductionPrivateFramePageCurrent(EngineTab tab)=>!disposed && !tab.Closed && !tab.RendererTerminated
        && tab.Page!=IntPtr.Zero && tabs.Any(value=>ReferenceEquals(value,tab)) && (!tab.IsExtensionHost || CurrentPrivateRootFrame(tab));
    private void AttachProductionPrivateFrames(EngineTab tab)=>privateFrameRegistry?.AttachPage(tab);
    private void ObserveProductionPrivateFrameNavigation(EngineTab tab,IntPtr action)=>privateFrameRegistry?.ObserveNavigation(tab,action);
    private bool HoldProductionPrivateFrameNavigation(EngineTab tab,IntPtr action,IntPtr listener,string address)
    {
        // Renderer recovery reuses the real page but must reinstall clients
        // before its first accepted navigation. A private root additionally
        // requires the native same-owner/store/current-creation proof. Neither
        // a URL nor attaching this client promotes a page's native role.
        if(privateFrameRegistry!=null && ProductionPrivateFramePageCurrent(tab))privateFrameRegistry.AttachPage(tab);
        return privateFrameRegistry?.TryHold(tab,action,listener,address,heldAction=>CaptureExtensionNavigationAction(tab,heldAction))==true;
    }
    private void CancelProductionPrivateFramePolicies(EngineTab tab)=>privateFrameRegistry?.CancelPage(tab);
    private void DetachProductionPrivateFrames(EngineTab tab)=>privateFrameRegistry?.DetachPage(tab);
    internal Task DrainProductionPrivateFramesAsync(){privateFrameRegistry?.Dispose();return privateFrameRegistry?.Drained??Task.CompletedTask;}
    private void AssertProductionPrivateFramesDrained()
    {
        if(privateFrameRegistry==null)return;
        // Constructor failure before pages/owners can be disposed synchronously.
        // Running owners require the awaited close hook with UI pumping.
        if(!privateFrameRegistry.HasWork)privateFrameRegistry.Dispose();
        if(!privateFrameRegistry.Drained.IsCompletedSuccessfully)throw new InvalidOperationException("Private frame resources are still draining; keep the engine loaded.");
        privateFrameRegistry=null;
    }
}
