using System.Runtime.InteropServices;
using System.Text.Json;

namespace SakerBrowser;

internal sealed record ResourceDiscardAssessment(bool Allowed,string Reason);

internal sealed partial class EngineTab
{
    internal bool ResourceDiscardPending,ResourceMediaKnown;
    internal uint ResourceMediaState;
    internal long ResourceAssessmentGeneration=-1;
    internal readonly HashSet<int> ResourceRelatedTabs=[];
    internal WK.PageSignal? ResourceAudioChanged;
}

internal sealed partial class WebKitHost
{
    private void AttachResourceActivity(EngineTab tab,IntPtr[] uiPointers) {
        // Exact V7 UI slot50 is(page,clientInfo), not a bool payload. Re-read
        // native state only for a notification or explicit resource command.
        tab.ResourceAudioChanged=(page,info)=>Safe(tab,()=> {
            if(page!=tab.Page || disposed)return;
            tab.ResourceMediaState=ResourceWK.WKPageGetMediaState(page);tab.ResourceMediaKnown=true;changed(tab);
        });
        uiPointers[50]=Marshal.GetFunctionPointerForDelegate(tab.ResourceAudioChanged);
    }
    internal void RegisterResourceRelationship(EngineTab opener,EngineTab child) {
        RequireLiveTab(opener);RequireLiveTab(child);
        opener.ResourceRelatedTabs.Add(child.Id);child.ResourceRelatedTabs.Add(opener.Id);
    }
    private string ResourceBlockReason(EngineTab tab,bool recycle=false) {
        if(tab.IsExtensionHost)return "Owned extension pages cannot be discarded or captured as ordinary tabs.";
        if(HasPictureInPicture(tab))return "This tab has a picture-in-picture window open. Close that window first.";
        if(IsExtensionResourceUrl(tab.Committed) || IsExtensionResourceUrl(tab.Pending))return "Packaged extension resources cannot be discarded or captured as ordinary tabs.";
        if(disposed || tab.Closed || tab.Page==IntPtr.Zero)return "This tab has no loaded page to unload.";
        // Recreation loads the address of a waiting or failed tab again.
        if(tab.Loading && !(recycle && IsWaitingForExtensionProtection(tab)))return "Keep this tab active while its page is loading.";
        if(tab.Error!="" && !recycle || tab.RendererTerminated)return "This page didn't load. Reload it or close it first.";
        if(tab.CloseNegotiationPending || tab.ResourceDiscardPending)return "Saker is already closing or unloading this tab.";
        if(tab.ActiveFind!=null)return "Wait for the current Find request to finish.";
        if(fileRequests.Any(value=>value.Tab==tab && !value.IsCompleted))return "A file selection is pending.";
        if(authenticationRequests.Any(value=>value.Tab==tab && !value.IsCompleted))return "This page is waiting for you to sign in.";
        if(dialogRequests.Any(value=>value.Tab==tab && !value.IsCompleted))return "A website dialog is pending.";
        // A refused document (OF3) has no user state, and the discard stops what
        // it runs: its own operations, injections and media do not block Apply
        // changes (OF15). Blocks from other tabs and from the user still apply.
        var refused=recycle && Unretired(tab) && tab.Committed=="";
        if(!refused && evaluations.Any(pair=>ReferenceEquals(pair.Value.Host,this) && pair.Value.Tab==tab))return "This page is still busy.";
        if(!refused && extensionRuntime?.HasInjection(tab)==true)return "An extension script is still running in this page.";
        if(tabs.Any(value=>!value.Closed && tab.ResourceRelatedTabs.Contains(value.Id)))return "This tab is working with another open window or tab, so both have to stay loaded.";
        if(refused)return "";
        try {
            tab.ResourceMediaState=ResourceWK.WKPageGetMediaState(tab.Page);tab.ResourceMediaKnown=true;
            if(tab.ResourceMediaState!=0)return "This tab is playing media, or is using a camera or microphone, which may be muted.";
        }catch {tab.ResourceMediaKnown=false;return "Saker can't tell whether this tab is playing media, so it stays loaded.";}
        return "";
    }
    internal async Task<ResourceDiscardAssessment> CheckManualDiscardAsync(EngineTab tab,bool allowFrames=false) {
        RequireLiveTab(tab);tab.ResourceAssessmentGeneration=-1;
        var reason=ResourceBlockReason(tab);if(reason!="")return new(false,reason);
        var generation=tab.DocumentGeneration;
        try {
            // Explicit user command only: no periodic JavaScript polling and no
            // forced user gesture. DOM observation is a conservative hint, not
            // proof that arbitrary page background tasks cannot exist.
            var result=await EvaluatePlainAsync(tab.Page,"return JSON.stringify((()=>{const inputs=Array.from(document.querySelectorAll('input,textarea,select'));return {dirty:inputs.some(e=>e.tagName==='SELECT'?Array.from(e.options).some(o=>o.selected!==o.defaultSelected):e.type==='checkbox'||e.type==='radio'?e.checked!==e.defaultChecked:e.type==='file'?false:e.value!==e.defaultValue),files:inputs.some(e=>e.type==='file'&&e.files&&e.files.length>0),editable:!!document.querySelector('[contenteditable]:not([contenteditable=\"false\"])'),frames:!!document.querySelector('iframe,frame'),media:Array.from(document.querySelectorAll('audio,video')).some(e=>!e.paused&&!e.ended),opener:window.opener!==null};})())");
            if(disposed || tab.Closed || generation!=tab.DocumentGeneration)return new(false,"The page changed while its activity was checked.");
            if(result==null)return new(false,"Saker can't tell what this page is doing, so it stays loaded.");
            using var state=JsonDocument.Parse(result);
            foreach(var key in new[]{"dirty","files","editable","frames","media","opener"}) {
                if(!state.RootElement.TryGetProperty(key,out var value) || value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))return new(false,"Saker can't tell what this page is doing, so it stays loaded.");
                // Automatic sleep, like other browsers, does not wait for embedded frames.
                if(value.GetBoolean() && !(allowFrames && key=="frames"))return new(false,key switch {
                    "dirty"=>"You've changed a form on this page. Save or reset it first.",
                    "files"=>"You've chosen files on this page, or it may be uploading, so it stays loaded.",
                    "editable"=>"This page has text you can edit, and Saker can't tell whether it's saved.",
                    "frames"=>"This page contains other pages, and Saker can't tell what they're doing.",
                    "media"=>"This page is playing audio or video.",
                    _=>"Another page opened this one and may still be using it, so it stays loaded."});
            }
            reason=ResourceBlockReason(tab);if(reason!="")return new(false,reason);
            tab.ResourceAssessmentGeneration=generation;return new(true,"Manual discard can proceed after native close negotiation.");
        }catch {return new(false,"Saker can't tell what this page is doing, so it stays loaded.");}
    }
    internal bool TryBeginResourceDiscard(EngineTab tab,out string reason) {
        RequireLiveTab(tab);reason=ResourceBlockReason(tab);
        if(reason=="" && tab.ResourceAssessmentGeneration!=tab.DocumentGeneration)reason="Check the current page's activity before discarding it.";
        if(reason!="")return false;
        tab.ResourceDiscardPending=true;
        try {return TryClose(tab);}catch{tab.ResourceDiscardPending=false;throw;}
    }
    // Applying extension changes is the user's explicit choice, so the manual
    // activity assessment is not required; native beforeunload still decides.
    internal string ExtensionRecycleBlockReason(EngineTab tab)=>ResourceBlockReason(tab,recycle:true);
    internal bool TryBeginExtensionRecycle(EngineTab tab,out string reason) {
        RequireLiveTab(tab);reason=ResourceBlockReason(tab,recycle:true);
        if(reason!="")return false;
        tab.ResourceDiscardPending=true;
        try {return TryClose(tab);}catch{tab.ResourceDiscardPending=false;throw;}
    }
    internal ClosedTabSnapshot CaptureAndDiscard(EngineTab tab) {
        RequireLiveTab(tab);
        if(!tab.ResourceDiscardPending || tab.CloseNegotiationPending)throw new InvalidOperationException("Native close has not approved this discard");
        var snapshot=CaptureClosedTab(tab);
        try {tab.ResourceDiscardPending=false;CloseTab(tab);return snapshot;}
        catch {snapshot.Dispose();throw;}
    }
}
