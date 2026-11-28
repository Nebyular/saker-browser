using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using SakerBrowser.Extensions;
using Microsoft.UI.Dispatching;

namespace SakerBrowser;

internal sealed record ExtensionPopupLayout(double CssWidth,double CssHeight,string Background,bool Ready,bool HasControls,long DocumentGeneration);

internal sealed partial class EngineTab
{
    // Browser-owned presentation observer; it is not an extension API endpoint.
    internal Action? ExtensionPopupLayoutChanged;
}

internal sealed partial class WebKitHost
{
    private enum PopupLayoutDiagnostic { None,Dispatch,DispatchFailed,CallbackNull,CallbackError,CallbackWrongType,ParsedReady,ParsedNotReady,StaleGeneration,ParseFailed }
    private enum PopupDomPresence { Unavailable,Absent,Present }
    // Read only our boolean from the existing bounded result. Missing/unknown
    // values are unavailable; no document text or control data is inspected.
    private static PopupDomPresence ReadPopupDomPresence(JsonElement value)
        =>value.ValueKind==JsonValueKind.Object && value.TryGetProperty("hasControls",out var controls)
            ?controls.ValueKind switch{JsonValueKind.True=>PopupDomPresence.Present,JsonValueKind.False=>PopupDomPresence.Absent,_=>PopupDomPresence.Unavailable}
            :PopupDomPresence.Unavailable;
    private enum PopupStructureMarker { Unavailable,Neither,LockArt,TinySpinner,Both }
    private sealed record PopupStructureScope(InstalledExtension Owner,NativeCreationLease Creation);
    private PopupStructureScope? CapturePopupStructureScope(EngineTab tab)
    {
        if(!tab.IsExtensionHost || tab.ExtensionPurpose!=ExtensionPagePurpose.ActionPopup || tab.ExtensionOwnerId is not {} id || extensionBridge is not {} bridge)return null;
        try{
            var owner=bridge.CapturePrivateViewOwner(id);var creation=bridge.CaptureCreationLease();
            return owner.SourceId=="{d634138d-c276-4fc8-924b-40a0ea21d284}" && owner.Version=="8.12.41.1" && creation!=null && bridge.CanAnchorPrivateView(tab.Page,owner,creation)?new(owner,creation):null;
        }catch{return null;}
    }
    private static PopupDomPresence ReadPopupRawControls(JsonElement value)
        =>value.ValueKind==JsonValueKind.Object && value.TryGetProperty("rawControls",out var controls)
            ?controls.ValueKind switch{JsonValueKind.True=>PopupDomPresence.Present,JsonValueKind.False=>PopupDomPresence.Absent,_=>PopupDomPresence.Unavailable}
            :PopupDomPresence.Unavailable;
    private static PopupStructureMarker ReadPopupStructureMarker(JsonElement value)
        =>value.ValueKind==JsonValueKind.Object && value.TryGetProperty("presentationMarker",out var marker) && marker.ValueKind==JsonValueKind.Number && marker.TryGetInt32(out var mask)
            ?mask switch{0=>PopupStructureMarker.Neither,1=>PopupStructureMarker.LockArt,2=>PopupStructureMarker.TinySpinner,3=>PopupStructureMarker.Both,_=>PopupStructureMarker.Unavailable}
            :PopupStructureMarker.Unavailable;
    private sealed record PopupLayoutRequest(PopupLayoutObservation Observation,long Generation);
    private static readonly ConcurrentDictionary<long,PopupLayoutRequest> popupLayoutRequests=new();
    private static readonly WK.JavaScriptEvaluated popupLayoutReturned=PopupLayoutReturned;
    private static long nextPopupLayoutRequest;

    internal IDisposable ObserveExtensionPopupLayout(EngineTab tab,Action<ExtensionPopupLayout> changed)
    {
        RequireLiveTab(tab);ArgumentNullException.ThrowIfNull(changed);
        if(!tab.IsExtensionHost || tab.ExtensionPurpose!=ExtensionPagePurpose.ActionPopup || string.IsNullOrEmpty(tab.ExtensionResourcePrefix))
            throw new InvalidOperationException("Popup layout requires a browser-owned extension action page.");
        var dispatcher=DispatcherQueue.GetForCurrentThread()??throw new InvalidOperationException("Popup layout belongs to the browser dispatcher.");
        return new PopupLayoutObservation(this,tab,changed,dispatcher);
    }

    internal IDisposable RefreshFirstExtensionPopupPresentation(EngineTab tab)
    {
        RequireLiveTab(tab);
        if(!tab.IsExtensionHost || tab.ExtensionPurpose!=ExtensionPagePurpose.ActionPopup || string.IsNullOrEmpty(tab.ExtensionResourcePrefix))
            throw new InvalidOperationException("Popup presentation requires an owned action page.");
        var dispatcher=DispatcherQueue.GetForCurrentThread()??throw new InvalidOperationException("Popup presentation belongs to the browser dispatcher.");
        var page=tab.Page;var prefix=tab.ExtensionResourcePrefix;var generation=tab.DocumentGeneration;
        TabPresentationTarget? Capture(EngineTab current)=>!disposed && ReferenceEquals(current,tab) && !tab.Closed && !tab.RendererTerminated
            && tab.IsExtensionHost && tab.ExtensionPurpose==ExtensionPagePurpose.ActionPopup && tab.ExtensionResourcePrefix==prefix && tab.Page==page && tab.DocumentGeneration==generation
            && tab.View!=IntPtr.Zero && tab.NativeViewWindow!=IntPtr.Zero && NativeWindow.IsWindowVisible(tab.NativeViewWindow)
                ?new(tab,page,tab.NativeViewWindow,generation):null;
        // Layout can finish while the popup owner is hidden. Showing the HWND
        // does not necessarily commit WebKit's existing backing store. Reuse
        // the bounded native coordination used for stale tab presentation;
        // callback success itself is not a claim about observed pixels.
        var refresh=new TabPresentationScheduler(action=>dispatcher.TryEnqueue(()=>action()),Capture,
            (target,token)=>WK.WKPageForceRepaint(target.Page,new IntPtr(token),TabPresentationScheduler.NativeCompletion),
            target=>{if(!NativeWindow.RedrawWindow(target.Window,IntPtr.Zero,IntPtr.Zero,0x1|0x4|0x80|0x100))throw new InvalidOperationException("Native popup redraw was refused.");},
            message=>Log.Write("Extension popup "+message));
        refresh.Observe(tab);return refresh;
    }

    private sealed class PopupLayoutObservation : IDisposable
    {
        private readonly WebKitHost host;
        private readonly EngineTab tab;
        private readonly IntPtr page;
        private readonly string prefix,stopEvent="__fluent_popup_layout_stop_"+Guid.NewGuid().ToString("N");
        private readonly Action<ExtensionPopupLayout> changed;
        private readonly DispatcherQueue dispatcher;
        private readonly Action? previous;
        private readonly Action pageChanged;
        private bool ended;
        private long pending,generation=-1;
        private long missedPageChangeGeneration=-1,queuedPageChangeRetry;
        private string prior="";
        private long diagnosticGeneration=-1;
        private int diagnosticRemaining;
        private long popupDomGeneration=-1;
        private int popupDomSeen;
        private PopupStructureScope? structureScope;
        private long structureGeneration=-1;
        private int structureSeen,structureRemaining;

        internal PopupLayoutObservation(WebKitHost host,EngineTab tab,Action<ExtensionPopupLayout> changed,DispatcherQueue dispatcher)
        {
            this.host=host;this.tab=tab;this.changed=changed;this.dispatcher=dispatcher;page=tab.Page;prefix=tab.ExtensionResourcePrefix!;
            previous=tab.ExtensionPopupLayoutChanged;
            pageChanged=()=>{previous?.Invoke();PageChanged();};tab.ExtensionPopupLayoutChanged=pageChanged;
            Arm();
        }
        private bool Current=>!ended && !host.disposed && !tab.Closed && !tab.RendererTerminated && tab.Page==page && page!=IntPtr.Zero
            && tab.IsExtensionHost && tab.ExtensionPurpose==ExtensionPagePurpose.ActionPopup && tab.ExtensionResourcePrefix==prefix;

        private void Diagnostic(PopupLayoutDiagnostic code)
        {
            if(ended || host.disposed || code==PopupLayoutDiagnostic.None)return;
            // All calls run on this observer's existing dispatcher. The small
            // per-document budget adds no pending authority or polling, and
            // only compile-time labels reach the log: never result contents,
            // error strings, identities, geometry or document-derived text.
            if(diagnosticGeneration!=tab.DocumentGeneration){diagnosticGeneration=tab.DocumentGeneration;diagnosticRemaining=16;}
            if(diagnosticRemaining<=0)return;diagnosticRemaining--;
            Log.Write(code switch{
                PopupLayoutDiagnostic.Dispatch=>"Popup layout dispatch",
                PopupLayoutDiagnostic.DispatchFailed=>"Popup layout dispatch-failed",
                PopupLayoutDiagnostic.CallbackNull=>"Popup layout callback-null",
                PopupLayoutDiagnostic.CallbackError=>"Popup layout callback-error",
                PopupLayoutDiagnostic.CallbackWrongType=>"Popup layout callback-wrong-type",
                PopupLayoutDiagnostic.ParsedReady=>"Popup layout parsed-ready",
                PopupLayoutDiagnostic.ParsedNotReady=>"Popup layout parsed-not-ready",
                PopupLayoutDiagnostic.StaleGeneration=>"Popup layout stale-generation",
                _=>"Popup layout parse-failed"});
        }

        private void PopupDomDiagnostic(PopupDomPresence code)
        {
            // This is DOM presence with nonzero boxes/style, not a pixel or
            // provider-state claim. Reuse admitted layout callbacks only and
            // emit each of the three fixed labels at most once per generation.
            if(!Current || generation!=tab.DocumentGeneration)return;
            if(popupDomGeneration!=generation){popupDomGeneration=generation;popupDomSeen=0;}
            var bit=code switch{PopupDomPresence.Present=>1,PopupDomPresence.Absent=>2,_=>4};
            if((popupDomSeen&bit)!=0)return;popupDomSeen|=bit;
            Log.Write(code switch{
                PopupDomPresence.Present=>"Extension popup dom v1 controls=present",
                PopupDomPresence.Absent=>"Extension popup dom v1 controls=absent",
                _=>"Extension popup dom v1 controls=unavailable"});
        }

        private void PopupStructureDiagnostic(PopupDomPresence raw,PopupStructureMarker marker,string url)
        {
            if(!Current || generation!=tab.DocumentGeneration || structureScope is not {} scope)return;
            var entry=prefix+"popup/index.html";
            if(url!=entry && !url.StartsWith(entry+"?",StringComparison.Ordinal) && !url.StartsWith(entry+"#",StringComparison.Ordinal))return;
            var current=host.CapturePopupStructureScope(tab);
            if(current==null || !ReferenceEquals(current.Owner,scope.Owner) || current.Creation!=scope.Creation)return;
            if(structureGeneration!=generation){structureGeneration=generation;structureSeen=0;structureRemaining=6;}
            var bit=1<<((int)raw*5+(int)marker);
            if(structureRemaining<=0 || (structureSeen&bit)!=0)return;structureSeen|=bit;structureRemaining--;
            // Fixed DOM structure observations, not provider state or pixel proof.
            // Original class meanings are pinned for this version only; no values,
            // text, account/config flags or provider functions are inspected.
            var rawLabel=raw switch{PopupDomPresence.Present=>"present",PopupDomPresence.Absent=>"absent",_=>"unavailable"};
            var markerLabel=marker switch{PopupStructureMarker.LockArt=>"lock-art",PopupStructureMarker.TinySpinner=>"tiny-spinner",PopupStructureMarker.Both=>"both",PopupStructureMarker.Neither=>"neither",_=>"unavailable"};
            Log.Write("Extension popup structure v1 raw-controls="+rawLabel+" marker="+markerLabel);
        }

        private void PageChanged()
        {
            if(!Current){Dispose();return;}
            if(generation!=tab.DocumentGeneration){
                if(pending!=0)popupLayoutRequests.TryRemove(pending,out _);
                pending=0;prior="";generation=tab.DocumentGeneration;
                missedPageChangeGeneration=-1;queuedPageChangeRetry=0;
            }
            // Loading/about:blank waits for the next real native page event,
            // rather than spinning immediate script evaluations or polling.
            // Keep its witness if the older read is still returning not-ready.
            if(pending!=0){missedPageChangeGeneration=generation;return;}
            Arm();
        }
        private void Arm()
        {
            if(!Current || pending!=0)return;
            missedPageChangeGeneration=-1;queuedPageChangeRetry=0;
            generation=tab.DocumentGeneration;
            var id=Interlocked.Increment(ref nextPopupLayoutRequest);if(id<=0)throw new InvalidOperationException("Popup layout request IDs exhausted.");
            structureScope=host.CapturePopupStructureScope(tab);
            pending=id;popupLayoutRequests[id]=new(this,generation);
            var source=PopupLayoutScript.Replace("__PREFIX__",JsonSerializer.Serialize(prefix),StringComparison.Ordinal)
                .Replace("__STOP__",JsonSerializer.Serialize(stopEvent),StringComparison.Ordinal)
                .Replace("__PRIOR__",JsonSerializer.Serialize(prior),StringComparison.Ordinal)
                .Replace("__STRUCTURE__",structureScope!=null?"true":"false",StringComparison.Ordinal);
            try{Diagnostic(PopupLayoutDiagnostic.Dispatch);Dispatch(source,new IntPtr(id));}
            catch{popupLayoutRequests.TryRemove(id,out _);pending=0;Diagnostic(PopupLayoutDiagnostic.DispatchFailed);}
        }
        private void QueueMissedPageChange(long id,long capturedGeneration)
        {
            if(pending!=0 || missedPageChangeGeneration!=capturedGeneration)return;
            missedPageChangeGeneration=-1;queuedPageChangeRetry=id;
            // A newer native event can start its own read before this runs.
            // Arm/generation changes/disposal invalidate this exact retry.
            if(!dispatcher.TryEnqueue(()=>{
                if(queuedPageChangeRetry!=id)return;
                queuedPageChangeRetry=0;
                if(Current && generation==capturedGeneration && tab.DocumentGeneration==capturedGeneration)Arm();
            }))queuedPageChangeRetry=0;
        }
        private void Dispatch(string source,IntPtr token)
        {
            var text=WK.WKStringCreateWithUTF8CString(Encoding.UTF8.GetBytes(source+"\0"));var arguments=IntPtr.Zero;
            try{
                if(text==IntPtr.Zero)throw new InvalidOperationException("Popup layout script allocation failed.");
                // The pinned API requires a real empty dictionary, not null.
                arguments=WK.WKDictionaryCreate(IntPtr.Zero,IntPtr.Zero,UIntPtr.Zero);
                if(arguments==IntPtr.Zero)throw new InvalidOperationException("Popup layout arguments allocation failed.");
                WK.WKPageCallAsyncJavaScriptWithoutUserGesture(page,text,arguments,IntPtr.Zero,token,popupLayoutReturned);
            }finally{if(arguments!=IntPtr.Zero)WK.WKRelease(arguments);if(text!=IntPtr.Zero)WK.WKRelease(text);}
        }
        internal void Complete(long id,long capturedGeneration,string? json,PopupLayoutDiagnostic callback)
        {
            if(pending!=id){if(capturedGeneration!=tab.DocumentGeneration)Diagnostic(PopupLayoutDiagnostic.StaleGeneration);return;}pending=0;
            if(!Current){Dispose();return;}
            if(capturedGeneration!=tab.DocumentGeneration){Diagnostic(PopupLayoutDiagnostic.StaleGeneration);PageChanged();return;}
            Diagnostic(callback);
            if(json==null){QueueMissedPageChange(id,capturedGeneration);return;}
            try{
                using var document=JsonDocument.Parse(json,new(){MaxDepth=4});var value=document.RootElement;
                if(value.GetProperty("stopped").GetBoolean()){Diagnostic(PopupLayoutDiagnostic.ParsedNotReady);QueueMissedPageChange(id,capturedGeneration);return;}
                var ready=value.GetProperty("ready").GetBoolean();
                if(!ready){Diagnostic(PopupLayoutDiagnostic.ParsedNotReady);QueueMissedPageChange(id,capturedGeneration);return;}
                var url=value.GetProperty("url").GetString()??"";if(!url.StartsWith(prefix,StringComparison.Ordinal)){Diagnostic(PopupLayoutDiagnostic.ParsedNotReady);QueueMissedPageChange(id,capturedGeneration);return;}
                var width=value.GetProperty("width").GetDouble();var height=value.GetProperty("height").GetDouble();
                var background=value.GetProperty("background").GetString()??"";
                if(!double.IsFinite(width) || !double.IsFinite(height) || width<=0 || height<=0 || width>32768 || height>32768 || background.Length>128){Diagnostic(PopupLayoutDiagnostic.ParseFailed);return;}
                prior=value.GetProperty("signature").GetString()??"";
                Diagnostic(PopupLayoutDiagnostic.ParsedReady);
                var controls=ReadPopupDomPresence(value);
                PopupDomDiagnostic(controls);
                PopupStructureDiagnostic(ReadPopupRawControls(value),ReadPopupStructureMarker(value),url);
                if(controls==PopupDomPresence.Present)ExtensionStartupWorkDiagnostics.ControlsVisible(tab);
                changed(new(width,height,background,true,controls==PopupDomPresence.Present,capturedGeneration));
                // One outstanding Promise waits on DOM/layout/font events. Its
                // callback is outside native IPC and never uses an idle timer.
                if(Current)dispatcher.TryEnqueue(Arm);
            }catch{Diagnostic(PopupLayoutDiagnostic.ParseFailed);}
        }
        internal void QueueCompletion(long id,long capturedGeneration,string? json,PopupLayoutDiagnostic callback)
        {dispatcher.TryEnqueue(()=>Complete(id,capturedGeneration,json,callback));}
        public void Dispose()
        {
            if(ended)return;
            var canStop=Current;ended=true;missedPageChangeGeneration=-1;queuedPageChangeRetry=0;
            if(ReferenceEquals(tab.ExtensionPopupLayoutChanged,pageChanged))tab.ExtensionPopupLayoutChanged=previous;
            if(pending!=0){popupLayoutRequests.TryRemove(pending,out _);pending=0;}
            // Resolves the outstanding Promise and disconnects its observers.
            // A destroyed/navigated Document already owns their destruction.
            if(canStop){try{Dispatch("window.dispatchEvent(new Event("+JsonSerializer.Serialize(stopEvent)+")); return '';",IntPtr.Zero);}catch{}}
        }
    }

    private static void PopupLayoutReturned(IntPtr value,IntPtr error,IntPtr context)
    {
        var id=context.ToInt64();if(id==0 || !popupLayoutRequests.TryRemove(id,out var request))return;
        string? json=null;
        var callback=error!=IntPtr.Zero?PopupLayoutDiagnostic.CallbackError:value==IntPtr.Zero?PopupLayoutDiagnostic.CallbackNull:PopupLayoutDiagnostic.None;
        try{
            if(error==IntPtr.Zero && value!=IntPtr.Zero){
                if(WK.WKGetTypeID(value)==WK.WKStringGetTypeID()){var copy=WK.BorrowedString(value);if(copy.Length<=4096)json=copy;else callback=PopupLayoutDiagnostic.ParseFailed;}
                else callback=PopupLayoutDiagnostic.CallbackWrongType;
            }
        }catch{callback=PopupLayoutDiagnostic.ParseFailed; /* Never cross the native callback with a managed exception. */}
        var copied=json;
        request.Observation.QueueCompletion(id,request.Generation,copied,callback);
    }

    // Read generic DOM geometry in the already authenticated owned page. In
    // particular, scrollWidth of the root is at least the current viewport and
    // cannot reveal an extension's explicitly narrower CSS width. Actual border
    // boxes preserve package padding/borders; no vendor styles are rewritten.
    // An automatic html box can still span the seeded viewport while a flex
    // body shrink-wraps its content. That viewport width is not an intrinsic
    // minimum (and otherwise leaves a blank strip beside right-aligned bodies).
    private const string PopupLayoutScript="""
        const prefix=__PREFIX__, stopEvent=__STOP__, prior=__PRIOR__, structureProbe=__STRUCTURE__;
        if (!location.href.startsWith(prefix)) return JSON.stringify({stopped:false,ready:false});
        let stopped=false,stopWait=null,abortResolve=null,domReady=null,fontDeadline=null;
        const aborted=new Promise(resolve=>{abortResolve=resolve;});
        const stop=()=>{stopped=true;abortResolve();stopWait?.();};
        window.addEventListener(stopEvent,stop,{once:true});
        try {
        if (document.readyState === 'loading') await Promise.race([new Promise(resolve=>{domReady=resolve;document.addEventListener('DOMContentLoaded',domReady,{once:true});}),aborted]);
        if(stopped)return JSON.stringify({stopped:true,ready:false});
        if (prior==='' && document.fonts && document.fonts.status !== 'loaded') await Promise.race([document.fonts.ready,new Promise(resolve=>{fontDeadline=setTimeout(resolve,350);}),aborted]);
        if(stopped)return JSON.stringify({stopped:true,ready:false});
        const measure=()=>{
            const root=document.documentElement, body=document.body;
            if (!root || !body) return {stopped:false,ready:false};
            const br=body.getBoundingClientRect(), cs=getComputedStyle(body), rs=getComputedStyle(root);
            const px=v=>Number.parseFloat(v)||0;
            const rootX=px(rs.paddingLeft)+px(rs.paddingRight)+px(rs.borderLeftWidth)+px(rs.borderRightWidth);
            const rootY=px(rs.paddingTop)+px(rs.paddingBottom)+px(rs.borderTopWidth)+px(rs.borderBottomWidth);
            const width=Math.ceil(rootX+px(cs.marginLeft)+px(cs.marginRight)+Math.max(br.width,body.scrollWidth+px(cs.borderLeftWidth)+px(cs.borderRightWidth)));
            const height=Math.ceil(rootY+px(cs.marginTop)+px(cs.marginBottom)+Math.max(br.height,body.scrollHeight+px(cs.borderTopWidth)+px(cs.borderBottomWidth)));
            const transparent=v=>v==='transparent'||v==='rgba(0, 0, 0, 0)';
            const background=transparent(rs.backgroundColor)?(transparent(cs.backgroundColor)?'rgb(255, 255, 255)':cs.backgroundColor):rs.backgroundColor;
            const ready=width>0&&height>0;
            // Generic page DOM only: never values, text, IDs, labels or host UI.
            // Omit the boolean if inspection fails rather than invent absence.
            // Only the reviewed source/version's admitted action entry probes
            // public presentation classes. Existence is not visibility or state.
            const structureEntry=structureProbe&&location.href.slice(prefix.length).split(/[?#]/,1)[0]==='popup/index.html';
            let hasControls,rawControls,presentationMarker;
            if(structureEntry){try{presentationMarker=(document.querySelector('.Yr')?1:0)|(document.querySelector('.Dx')?2:0);}catch{}}
            try {
                hasControls=false;
                // Opacity belongs to the ancestor chain. A laid-out control in
                // a transparent startup body is not a controls-ready painting
                // milestone. Cache only this measurement's scalar CSS results;
                // bound work and report unavailable if the tree exceeds it.
                const opacityCache=new Map();let opacityBudget=512,uncertain=false;
                const throughOpacity=control=>{
                    let ancestor=control,depth=0;
                    while(ancestor&&depth++<64){
                        let opacity=opacityCache.get(ancestor);
                        if(opacity===undefined){
                            if(opacityBudget--<=0)return undefined;
                            opacity=Number(getComputedStyle(ancestor).opacity);
                            if(!Number.isFinite(opacity))return undefined;
                            opacityCache.set(ancestor,opacity);
                        }
                        if(opacity<=0)return false;
                        ancestor=ancestor.parentElement;
                    }
                    return ancestor?undefined:true;
                };
                const controls=document.querySelectorAll('input,button,select,textarea,[role="button"]');
                if(structureEntry)rawControls=controls.length>0;
                for(let index=0;index<controls.length&&index<256;index++){
                    const control=controls[index],box=control.getBoundingClientRect();
                    if(!(box.width>0&&box.height>0))continue;
                    const style=getComputedStyle(control);
                    if(style.display==='none'||style.visibility==='hidden'||style.visibility==='collapse')continue;
                    const visible=throughOpacity(control);
                    if(visible===true){hasControls=true;break;}
                    if(visible===undefined)uncertain=true;
                }
                if(hasControls===false&&(controls.length>256||uncertain))hasControls=undefined;
            }catch{hasControls=undefined;}
            // Presence joins the existing event-driven signature so a same-size
            // loader-to-form transition can return through this observer. No
            // new entry point/timer/poll is added; unchanged booleans stay quiet.
            const signature=[width,height,background,hasControls===undefined?'unavailable':hasControls];
            if(structureEntry)signature.push(rawControls===undefined?'unavailable':rawControls,presentationMarker===undefined?'unavailable':presentationMarker);
            return {stopped:false,ready,url:location.href,width,height,background,hasControls,rawControls,presentationMarker,signature:signature.join('|')};
        };
        const first=measure();
        if (!first.ready || first.signature !== prior) return JSON.stringify(first);
        return await new Promise(resolve=>{
            let ended=false,resize=null,mutation=null,checkTimer=null;
            const finish=value=>{
                if(ended)return;ended=true;
                if(checkTimer!==null){clearTimeout(checkTimer);checkTimer=null;}
                resize?.disconnect();mutation?.disconnect();
                stopWait=null;window.removeEventListener('resize',scheduleCheck);
                document.removeEventListener('load',scheduleCheck,true);document.fonts?.removeEventListener('loadingdone',scheduleCheck);
                resolve(JSON.stringify(value));
            };
            const check=()=>{
                checkTimer=null;if(ended||stopped)return;
                const next=measure();if(next.ready && next.signature!==prior)finish(next);
            };
            // Initial sizing above remains immediate, including while hidden.
            // Later signals share one one-shot check; rAF alone can stall a
            // hidden popup, and a repeating timer would add idle work.
            const scheduleCheck=()=>{if(!ended&&!stopped&&checkTimer===null)checkTimer=setTimeout(check,16);};
            stopWait=()=>finish({stopped:true,ready:false});
            if(typeof ResizeObserver==='function'){resize=new ResizeObserver(scheduleCheck);resize.observe(document.documentElement);resize.observe(document.body);}
            mutation=new MutationObserver(scheduleCheck);mutation.observe(document.documentElement,{subtree:true,childList:true,characterData:true,attributes:true,attributeFilter:['class','style','hidden','open']});
            window.addEventListener('resize',scheduleCheck);
            document.addEventListener('load',scheduleCheck,true);document.fonts?.addEventListener('loadingdone',scheduleCheck);
            // Catch changes between first measurement and observer attachment,
            // without repeating the full DOM scan in this same script turn.
            scheduleCheck();
        });
        } finally {
            window.removeEventListener(stopEvent,stop);
            if(domReady)document.removeEventListener('DOMContentLoaded',domReady);
            if(fontDeadline!==null)clearTimeout(fontDeadline);
        }
        """;
}
