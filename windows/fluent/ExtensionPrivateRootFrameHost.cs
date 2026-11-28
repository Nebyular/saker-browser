using SakerBrowser.Extensions;

namespace SakerBrowser;

internal sealed partial class WebKitHost
{
    private ExtensionPrivateRootFrameNative? privateRootFrameNative;
    private bool TryCurrentPrivateRootFrame(EngineTab tab,out InstalledExtension owner,out NativeCreationLease lease,out IntPtr ownerStore,bool diagnose=false)
    {
        owner=null!;lease=null!;ownerStore=IntPtr.Zero;
        if(disposed || privateRootFrameNative==null || !tab.IsExtensionHost || tab.Closed || tab.RendererTerminated || tab.Page==IntPtr.Zero
            || !tabs.Any(value=>ReferenceEquals(value,tab)) || tab.ExtensionSurfaceRetired || tab.ExtensionSurfaceRetirementPending
            || tab.PrivateViewOwner is not {} package || tab.PrivateViewLease is not {} creation
            || tab.PrivateViewRole is not ("background" or "popup" or "options") || tab.ExtensionOwnerId!=package.Id
            || tab.PrivateViewStore==IntPtr.Zero || tab.PrivateViewStore==store || extensionBridge?.IsCurrentCreationLease(creation)!=true
            || !extensionWebsiteDataStores.TryGetValue(package.Id,out var expected) || expected!=tab.PrivateViewStore){
            if(diagnose)ExtensionFrameFlowDiagnostics.Mark(ExtensionFrameFlowDiagnostics.Stage.RootCurrent,ExtensionFrameFlowDiagnostics.Result.Rejected,true);return false;
        }
        if(diagnose)ExtensionFrameFlowDiagnostics.Mark(ExtensionFrameFlowDiagnostics.Stage.RootCurrent,ExtensionFrameFlowDiagnostics.Result.Accepted,true);
        if(extensionBridge.CanAnchorPrivateView(tab.Page,package,creation)!=true){
            if(diagnose)ExtensionFrameFlowDiagnostics.Mark(ExtensionFrameFlowDiagnostics.Stage.RootAnchor,ExtensionFrameFlowDiagnostics.Result.Rejected,true);return false;
        }
        if(diagnose)ExtensionFrameFlowDiagnostics.Mark(ExtensionFrameFlowDiagnostics.Stage.RootAnchor,ExtensionFrameFlowDiagnostics.Result.Accepted,true);
        if(!privateRootFrameNative.IsCurrent(tab.Page,package,creation,expected)){
            if(diagnose)ExtensionFrameFlowDiagnostics.Mark(ExtensionFrameFlowDiagnostics.Stage.RootNative,ExtensionFrameFlowDiagnostics.Result.Rejected,true);return false;
        }
        if(diagnose)ExtensionFrameFlowDiagnostics.Mark(ExtensionFrameFlowDiagnostics.Stage.RootNative,ExtensionFrameFlowDiagnostics.Result.Accepted,true);
        owner=package;lease=creation;ownerStore=expected;return true;
    }
    private bool CurrentPrivateRootFrame(EngineTab tab)=>TryCurrentPrivateRootFrame(tab,out _,out _,out _);
    private bool HandlePrivateRootNestedNavigation(EngineTab tab,IntPtr action,IntPtr listener,string address)
    {
        // Observe only actual navigation calls. Hot lifetime/current predicates
        // retain their original behavior and cannot exhaust the fixed budget.
        if(!TryCurrentPrivateRootFrame(tab,out var owner,out var lease,out var ownerStore,diagnose:true))return false;
        // about:blank/srcdoc are local inherited DOM documents, not extension
        // entry grants. The native current target-parent chain decides; a URL,
        // no-src attribute or a caller's claimed main-frame bit cannot do so.
        if(privateRootFrameNative!.AllowsInheritedAction(tab.Page,action,owner,lease,ownerStore)){
            ExtensionFrameFlowDiagnostics.Mark(ExtensionFrameFlowDiagnostics.Stage.InheritedAction,ExtensionFrameFlowDiagnostics.Result.Inherited,true);
            FileWK.WKFramePolicyListenerUse(listener);return true;
        }
        ExtensionFrameFlowDiagnostics.Mark(ExtensionFrameFlowDiagnostics.Stage.InheritedAction,ExtensionFrameFlowDiagnostics.Result.NotInherited,true);
        var held=HoldProductionPrivateFrameNavigation(tab,action,listener,address);
        ExtensionFrameFlowDiagnostics.Mark(ExtensionFrameFlowDiagnostics.Stage.Hold,held?ExtensionFrameFlowDiagnostics.Result.Held:ExtensionFrameFlowDiagnostics.Result.Declined,true);
        return held;
    }
    private bool IsPrivateRootInheritedResponse(EngineTab tab,IntPtr response)=>TryCurrentPrivateRootFrame(tab,out var owner,out var lease,out var ownerStore)
        && privateRootFrameNative!.AllowsInheritedResponse(tab.Page,response,owner,lease,ownerStore);
}
