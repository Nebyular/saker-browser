using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using SakerBrowser.Extensions;
using Microsoft.UI.Dispatching;
using Windows.ApplicationModel.DataTransfer;

namespace SakerBrowser;

internal sealed partial class EngineTab
{
    internal bool AudioMuted;
    internal PageToolsNative.ProposedMenu? BuildContextMenu;
    internal PageToolsNative.MenuChosen? ContextMenuChosen;
    internal PageToolsNative.MenuDismissed? ContextMenuDismissed;
    internal readonly Dictionary<uint,PageContextAction> ContextActions=[];
    internal long ContextDocumentGeneration;
    internal long ContextMenuSequence;
    internal string? ContextMenuToken;
    internal bool ContextMenuSelected;
    internal int InspectorShowGeneration;
    internal IntPtr InspectorFrontendWindow,InspectorFrontendView;
    internal bool InspectorFrontendSubclassed;
}
internal sealed record PageContextAction(string Url,bool Background,bool Copy,ExtensionMenuSelection? Extension=null);

internal static class PageClipboard
{
    // keep: the text stays available after Saker closes. Text from a private
    // window never does, and it stays out of Windows' clipboard history and sync.
    internal static void SetText(string text,bool keep=false)
    {
        var data=new DataPackage();data.SetText(text);
        if(PrivateWindowSettings.Active){
            if(!Clipboard.SetContentWithOptions(data,new ClipboardContentOptions{IsAllowedInHistory=false,IsRoamable=false}))Log.Write("Private copy was not accepted.");
            return;
        }
        Clipboard.SetContent(data);if(keep)Clipboard.Flush();
    }
}

internal sealed partial class WebKitHost
{
    // The shell must queue creation on its dispatcher, rather than create a view
    // reentrantly while the native popup's command handler is unwinding.
    internal Action<EngineTab,string,bool>? OpenContextUrlRequested;
    private static readonly ConcurrentDictionary<long,SourceRequest> sourceRequests=new();
    private static readonly PageToolsNative.SourceReturned sourceReturned=PageSourceReturned;
    private static long nextSourceRequest;
    // Windows reconstructs a selected item from its command tag without its
    // WK userData. Never recycle a tag, even across tabs/host instances: a late
    // command must not bind to a later menu's action.
    private static long nextContextTag=10999;
    private DispatcherQueue? pageToolsDispatcher;
    private uint pageToolsThreadId;
    internal long ExtensionContextMenuSequence {get;private set;}

    internal void AttachPageTools(EngineTab tab)
    {
        if(Marshal.SizeOf<PageToolsNative.ContextMenuClient>()!=48)throw new PlatformNotSupportedException("Pinned context-menu V2 requires the validated x64 layout");
        pageToolsDispatcher??=DispatcherQueue.GetForCurrentThread()??throw new InvalidOperationException("Page tools require the browser UI dispatcher.");
        var thread=PageToolsNative.GetCurrentThreadId();if(pageToolsThreadId!=0 && pageToolsThreadId!=thread)throw new InvalidOperationException("Page tools belong to one UI thread.");pageToolsThreadId=thread;
        PageToolsNative.WKPreferencesSetDeveloperExtrasEnabled(preferences,true);
        tab.BuildContextMenu=(IntPtr page,IntPtr proposed,out IntPtr replacement,IntPtr hitTest,IntPtr userData,IntPtr clientInfo)=>BuildPageContextMenu(tab,proposed,out replacement,hitTest,userData);
        tab.ContextMenuChosen=(_,item,_)=>Safe(tab,()=>{
            var tag=PageToolsNative.WKContextMenuItemGetTag(item);
            if(disposed || tab.Closed || tab.ContextMenuSequence!=ExtensionContextMenuSequence || tab.DocumentGeneration!=tab.ContextDocumentGeneration || !tab.ContextActions.TryGetValue(tag,out var action))return;
            if(action.Extension is {} selection){
                if(tab.ContextMenuSelected)return;
                // Dismissal can run while a queued click is waiting for an idle
                // event page. Latch selection on this native callback stack.
                tab.ContextMenuSelected=true;
                if(!InvokeExtensionContextMenu(tab,selection with {Modifiers=ContextMenuModifiers()}))CancelExtensionContextMenu(tab,selection.Context.Token);
                return;
            }
            if(action.Copy){PageClipboard.SetText(action.Url);Log.Write("Context address copied for tab="+tab.Id);}
            else if(CanOpenContextUrl(tab,action.Url))OpenContextUrlRequested?.Invoke(tab,action.Url,action.Background);
        });
        tab.ContextMenuDismissed=(_,_)=>Safe(tab,()=>DeferContextMenuCancellation(tab));
        var client=new PageToolsNative.ContextMenuClient {Version=2,Callbacks=[IntPtr.Zero,Marshal.GetFunctionPointerForDelegate(tab.ContextMenuChosen),Marshal.GetFunctionPointerForDelegate(tab.ContextMenuDismissed),Marshal.GetFunctionPointerForDelegate(tab.BuildContextMenu)]};
        PageToolsNative.WKPageSetPageContextMenuClient(tab.Page,ref client);
    }
    private void BuildPageContextMenu(EngineTab tab,IntPtr proposed,out IntPtr replacement,IntPtr hitTest,IntPtr userData)
    {
        replacement=IntPtr.Zero;
        var owned=new List<IntPtr>();
        try {
            // Even an owned/empty/failed builder retires work from the prior
            // popup. Do this before any early return or cached registry read.
            ExtensionContextMenuSequence=checked(ExtensionContextMenuSequence+1);
            tab.ContextMenuSequence=ExtensionContextMenuSequence;tab.ContextMenuToken=null;tab.ContextMenuSelected=false;
            tab.ContextActions.Clear();tab.ContextDocumentGeneration=tab.DocumentGeneration;
            if(disposed || tab.Closed){replacement=WK.WKRetain(proposed);return;}
            if(tab.IsExtensionHost){replacement=PageToolsNative.WKArrayCreate([],UIntPtr.Zero);return;}
            var items=new List<IntPtr>();
            var count=proposed==IntPtr.Zero ? 0 : Math.Min(512,(int)PageToolsNative.WKArrayGetSize(proposed).ToUInt64());
            for(var index=0;index<count;index++){var item=PageToolsNative.WKArrayGetItemAtIndex(proposed,(UIntPtr)index);if(item!=IntPtr.Zero && !ClaimsBrowserTag(item))items.Add(item);}
            void Add(string title,string url,bool background,bool copy){
                var text=WK.WKStringCreateWithUTF8CString(Encoding.UTF8.GetBytes(title+"\0"));
                try {var tag=AllocateContextTag();var item=PageToolsNative.WKContextMenuItemCreateAsAction(tag,text,true);if(item==IntPtr.Zero)throw new InvalidOperationException("Native context action unavailable.");owned.Add(item);items.Add(item);tab.ContextActions[tag]=new(url,background,copy);}
                finally {WK.WKRelease(text);}
            }
            var link=TakeContextUrl(PageToolsNative.WKHitTestResultCopyAbsoluteLinkURL(hitTest));
            var image=TakeContextUrl(PageToolsNative.WKHitTestResultCopyAbsoluteImageURL(hitTest));
            if(link!="" || image!=""){
                // SeparatorItem is a borrowed singleton at this pin, unlike
                // CreateAsAction. The array retains it; never release it here.
                var separator=PageToolsNative.WKContextMenuItemSeparatorItem();items.Add(separator);
            }
            if(link!=""){
                if(CanOpenContextUrl(tab,link)){Add("Open link in new tab",link,false,false);Add("Open link in background tab",link,true,false);}
                Add("Copy link address",link,false,true);
            }
            if(image!=""){
                if(CanOpenContextUrl(tab,image)){Add("Open image in new tab",image,false,false);Add("Open image in background tab",image,true,false);}
                Add("Copy image address",image,false,true);
            }
            // A malformed/missing extension snapshot must not remove editing,
            // Inspector or the existing native/link/image actions.
            var extensionItems=new List<IntPtr>();var extensionTags=new List<uint>();
            try {
                var context=ReadExtensionMenuContext(tab,userData,hitTest);
                if(context!=null){
                    tab.ContextMenuToken=context.Token;
                    foreach(var group in ExtensionMenuViews(tab,context)){
                        IntPtr Render(ExtensionMenuNode node){
                            if(node.Item.Type=="separator")return PageToolsNative.WKContextMenuItemSeparatorItem();
                            if(node.IsSubmenu)return Submenu(node.DisplayTitle,node.Item.Enabled,node.Children.Select(Render).ToArray());
                            var tag=AllocateContextTag();var text=WK.WKStringCreateWithUTF8CString(Encoding.UTF8.GetBytes(node.DisplayTitle+"\0"));
                            try {
                                // The pinned Windows C API has one checkable
                                // visual. Radio exclusivity belongs to the
                                // registry; both render their actual state.
                                var item=node.Item.Type is "checkbox" or "radio"?PageToolsNative.WKContextMenuItemCreateAsCheckableAction(tag,text,node.Item.Enabled,node.Item.Checked):PageToolsNative.WKContextMenuItemCreateAsAction(tag,text,node.Item.Enabled);
                                if(item==IntPtr.Zero)throw new InvalidOperationException("Native extension action unavailable.");owned.Add(item);
                                var selection=new ExtensionMenuSelection(context,group.Owner,node.Item,group.RegistryRevision,tab.ContextMenuSequence,tab.Page,tab.DocumentGeneration,Array.AsReadOnly(Array.Empty<string>()));
                                tab.ContextActions[tag]=new("",false,false,selection);extensionTags.Add(tag);return item;
                            }finally{WK.WKRelease(text);}
                        }
                        IntPtr Submenu(string title,bool enabled,IntPtr[] children){
                            var text=WK.WKStringCreateWithUTF8CString(Encoding.UTF8.GetBytes(title+"\0"));var array=IntPtr.Zero;
                            try {array=PageToolsNative.WKArrayCreate(children,(UIntPtr)children.Length);if(array==IntPtr.Zero)throw new InvalidOperationException("Native extension submenu array unavailable.");var item=PageToolsNative.WKContextMenuItemCreateAsSubmenu(text,enabled,array);if(item==IntPtr.Zero)throw new InvalidOperationException("Native extension submenu unavailable.");owned.Add(item);return item;}
                            finally{if(array!=IntPtr.Zero)WK.WKRelease(array);WK.WKRelease(text);}
                        }
                        var roots=group.Items.Select(Render).ToArray();
                        // Always under the extension's name, so that no item passes for Saker's own.
                        var owner=DisplayText.Clean(group.Owner.Name,64);
                        if(roots.Length!=0)extensionItems.Add(Submenu(owner.Length!=0?owner:"Extension",true,roots));
                    }
                }
                if(extensionItems.Count!=0){if(items.Count!=0)items.Add(PageToolsNative.WKContextMenuItemSeparatorItem());items.AddRange(extensionItems);}
            }catch(Exception error){foreach(var tag in extensionTags)tab.ContextActions.Remove(tag);Log.Write("Extension menu snapshot/render refused: "+error.GetType().Name);}
            // WKArrayCreate retains every item. Transfer the owned array to the
            // native adapter, which adoptRefs it after this synchronous callback.
            // Proposed items stay borrowed; release only newly created items.
            replacement=PageToolsNative.WKArrayCreate(items.ToArray(),(UIntPtr)items.Count);
            Log.Write("Native context menu tab="+tab.Id+" proposed="+count+" appended="+tab.ContextActions.Count);
        }catch(Exception error){tab.ContextActions.Clear();Log.Write("Context menu customization failed: "+error.Message);if(replacement==IntPtr.Zero && proposed!=IntPtr.Zero)replacement=WK.WKRetain(proposed);}
        finally {foreach(var item in owned)WK.WKRelease(item);}
    }
    private static uint AllocateContextTag()
    {var tag=Interlocked.Increment(ref nextContextTag);if(tag>int.MaxValue || tag<11000)throw new InvalidOperationException("Application context-menu tags are exhausted.");return (uint)tag;}
    private static IReadOnlyList<string> ContextMenuModifiers()
    {var values=new List<string>(3);if((NativeWindow.GetKeyState(0x10)&0x8000)!=0)values.Add("Shift");if((NativeWindow.GetKeyState(0x12)&0x8000)!=0)values.Add("Alt");if((NativeWindow.GetKeyState(0x11)&0x8000)!=0)values.Add("Ctrl");return values.AsReadOnly();}
    private static ExtensionMenuContext? ReadExtensionMenuContext(EngineTab tab,IntPtr data,IntPtr hitTest)
    {
        if(data==IntPtr.Zero)return null;
        if(WK.WKGetTypeID(data)!=PageToolsNative.WKDictionaryGetTypeID() || PageToolsNative.WKDictionaryGetSize(data).ToUInt64()!=2)throw new InvalidDataException("Invalid typed native menu dictionary.");
        IntPtr Value(string name){var key=WK.WKStringCreateWithUTF8CString(Encoding.UTF8.GetBytes(name+"\0"));try{return PageToolsNative.WKDictionaryGetItemForKey(data,key);}finally{WK.WKRelease(key);}}
        var text=Value("fluentContextMenuV1");var frame=Value("frame");
        if(text==IntPtr.Zero || WK.WKGetTypeID(text)!=WK.WKStringGetTypeID() || frame==IntPtr.Zero || WK.WKGetTypeID(frame)!=PageToolsNative.WKFrameGetTypeID() || PageToolsNative.WKFrameGetPage(frame)!=tab.Page)throw new InvalidDataException("Native menu frame does not belong to its page.");
        // MaximumUTF8CStringSize is a worst-case UTF-16 expansion. Bound the
        // temporary allocation, then enforce the actual 64KiB UTF-8 payload.
        var capacity=WK.WKStringGetMaximumUTF8CStringSize(text).ToUInt64();if(capacity is <1 or >196609)throw new InvalidDataException("Oversized native menu string.");
        var bytes=new byte[(int)capacity];var written=WK.WKStringGetUTF8CString(text,bytes,(UIntPtr)capacity).ToUInt64();if(written is <1 or >65537 || written>capacity)throw new InvalidDataException("Oversized native menu payload.");
        using var parsed=JsonDocument.Parse(new UTF8Encoding(false,true).GetString(bytes,0,(int)written-1));var context=ExtensionMenuContext.Parse(parsed.RootElement);
        if(context.TabId!=tab.ExtensionTabId)throw new InvalidDataException("Native menu tab identity differs.");
        var handle=PageToolsNative.WKFrameCreateFrameHandle(frame);if(handle==IntPtr.Zero)throw new InvalidDataException("Native menu frame handle unavailable.");
        try {Log.Write("Native extension menu frame="+PageToolsNative.WKFrameHandleGetFrameID(handle)+" tab="+tab.Id+" browserFrame="+context.BrowserFrameId);}
        finally {WK.WKRelease(handle);}
        // The frame is callback-borrowed. This pin's full 64-bit native ID
        // includes the process component. Keep it native-only for this join's
        // log, never a JS Number, persistent/browser frame ID or authority.
        return context with {Editable=hitTest!=IntPtr.Zero && PageToolsNative.WKHitTestResultIsContentEditable(hitTest)};
    }
    private async void DeferContextMenuCancellation(EngineTab tab)
    {
        var sequence=tab.ContextMenuSequence;var token=tab.ContextMenuToken;
        if(token==null || tab.ContextMenuSelected)return;
        try {
            await WaitForExtensionContextMenuClosureAsync(tab);
            if(!disposed && !tab.Closed && sequence==ExtensionContextMenuSequence && sequence==tab.ContextMenuSequence && token==tab.ContextMenuToken && !tab.ContextMenuSelected){tab.ContextMenuToken=null;CancelExtensionContextMenu(tab,token);}
        }catch(Exception error){if(!disposed)Log.Write("Context menu dismissal not confirmed: "+error.GetType().Name);}
        // V2 can omit/ambiguously time dismissal. A new menu, navigation,
        // configuration retirement or the native 60-second expiry is final.
    }
    internal Task WaitForExtensionContextMenuClosureAsync(EngineTab tab)
    {
        var dispatcher=pageToolsDispatcher;
        if(dispatcher==null || !dispatcher.HasThreadAccess || PageToolsNative.GetCurrentThreadId()!=pageToolsThreadId)return Task.FromException(new InvalidOperationException("Context-menu closure requires its UI thread."));
        var completion=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);var sequence=tab.ContextMenuSequence;var page=tab.Page;var generation=tab.DocumentGeneration;var started=Stopwatch.GetTimestamp();DispatcherQueueTimer? timer=null;
        void Finish(Exception? error){if(timer!=null){timer.Stop();timer.Tick-=Tick;timer=null;}if(error==null)completion.TrySetResult(true);else completion.TrySetException(error);}
        void Check(){
            if(completion.Task.IsCompleted)return;
            if(disposed || tab.Closed || tab.Page!=page || page==IntPtr.Zero || tab.DocumentGeneration!=generation || sequence!=ExtensionContextMenuSequence || sequence!=tab.ContextMenuSequence){Finish(new OperationCanceledException("The native menu owner was retired."));return;}
            try {
                var info=new PageToolsNative.GuiThreadInfo {Size=(uint)Marshal.SizeOf<PageToolsNative.GuiThreadInfo>()};
                if(!PageToolsNative.GetGUIThreadInfo(pageToolsThreadId,ref info)){Finish(new InvalidOperationException("The UI thread's native menu state could not be read."));return;}
                if((info.Flags&PageToolsNative.MenuModeFlags)==0){Finish(null);return;}
                if(Stopwatch.GetElapsedTime(started)>=TimeSpan.FromSeconds(2)){Finish(new TimeoutException("The native menu is still active."));return;}
                if(timer==null){timer=dispatcher.CreateTimer();timer.Interval=TimeSpan.FromMilliseconds(16);timer.IsRepeating=true;timer.Tick+=Tick;timer.Start();}
            }catch(Exception error){Finish(error);}
        }
        void Tick(DispatcherQueueTimer sender,object args)=>Check();
        // Always cross a dispatcher boundary, including the already-closed
        // case. Never wake a background while TrackPopupMenuEx is unwinding.
        if(!dispatcher.TryEnqueue(Check))Finish(new InvalidOperationException("The browser UI dispatcher is shutting down."));
        return completion.Task;
    }
    private static string TakeContextUrl(IntPtr url)
    {if(url==IntPtr.Zero)return "";try{return WK.TakeString(WK.WKURLCopyString(url));}finally{WK.WKRelease(url);}}
    // Links to files on this PC only from a file that the user opened.
    internal static bool CanOpenContextUrl(EngineTab tab,string value)=>Uri.TryCreate(value,UriKind.Absolute,out var uri) && uri.UserInfo==""
        && (uri.Scheme is "http" or "https" || uri.Scheme=="file" && Uri.TryCreate(tab.Committed,UriKind.Absolute,out var page) && page.Scheme=="file");
    // The web process proposes items too. One with a tag of Saker's own range
    // could stand for an action that the user never chose.
    [DllImport("WebKit2.dll",CallingConvention=CallingConvention.Cdecl)] private static extern IntPtr WKContextMenuCopySubmenuItems(IntPtr item);
    private static bool ClaimsBrowserTag(IntPtr item,int depth=0)
    {
        if(depth>8 || PageToolsNative.WKContextMenuItemGetTag(item)>=10000)return true;
        var children=WKContextMenuCopySubmenuItems(item);if(children==IntPtr.Zero)return false;
        try{
            var count=PageToolsNative.WKArrayGetSize(children).ToUInt64();if(count>512)return true;
            for(var index=0;index<(int)count;index++)if(ClaimsBrowserTag(PageToolsNative.WKArrayGetItemAtIndex(children,(UIntPtr)index),depth+1))return true;
            return false;
        }finally{WK.WKRelease(children);}
    }

    internal void DetachPageTools(EngineTab tab)
    {
        if(tab.Page==IntPtr.Zero)return;
        tab.InspectorShowGeneration++;ReleaseInspectorFrontend(tab);
        var empty=new PageToolsNative.ContextMenuClient {Version=2,Callbacks=new IntPtr[4]};
        PageToolsNative.WKPageSetPageContextMenuClient(tab.Page,ref empty);
        tab.ContextActions.Clear();
        foreach(var request in sourceRequests.Values.Where(value=>value.Host==this && value.Tab==tab))request.Completion.TrySetCanceled();
        var inspector=PageToolsNative.WKPageGetInspector(tab.Page);
        if(inspector!=IntPtr.Zero)PageToolsNative.WKInspectorClose(inspector);
        // Delegates remain rooted by the tab through native teardown. Do not
        // null them while an already-entered native callback can still unwind.
    }
    internal bool ToggleMute(EngineTab tab){SetAudioMuted(tab,!tab.AudioMuted);return tab.AudioMuted;}
    internal void SetAudioMuted(EngineTab tab,bool muted)
    {
        if(disposed || tab.Closed || tab.Page==IntPtr.Zero)return;
        PageToolsNative.WKPageSetMuted(tab.Page,muted ? 1u : 0u);tab.AudioMuted=muted;changed(tab);
    }
    internal bool IsAudioPlaying(EngineTab tab)=>!disposed && !tab.Closed && tab.Page!=IntPtr.Zero && PageToolsNative.WKPageIsPlayingAudio(tab.Page);
    internal void ShowInspector(EngineTab tab)
    {
        if(disposed || tab.Closed || tab.Page==IntPtr.Zero)return;
        var inspector=PageToolsNative.WKPageGetInspector(tab.Page);if(inspector==IntPtr.Zero)throw new NotSupportedException("The engine did not provide an inspector");
        var before=InspectorWindowCandidates().ToHashSet();
        PageToolsNative.WKInspectorShow(inspector);Log.Write("Inspector show requested tab="+tab.Id);
        ReconcileInspectorFrontend(tab,inspector,before,++tab.InspectorShowGeneration);
    }
    internal void CloseInspector(EngineTab tab)
    {
        if(disposed || tab.Closed || tab.Page==IntPtr.Zero)return;
        tab.InspectorShowGeneration++;ReleaseInspectorFrontend(tab);
        var inspector=PageToolsNative.WKPageGetInspector(tab.Page);if(inspector!=IntPtr.Zero)PageToolsNative.WKInspectorClose(inspector);
        // Closing a docked frontend must leave the selected page using its full
        // known host viewport, rather than a stale half-height child rectangle.
        WK.MoveWindow(WK.WKViewGetWindow(tab.View),0,0,width,height,true);changed(tab);
    }
    internal bool IsInspectorVisible(EngineTab tab)
    {if(disposed || tab.Closed || tab.Page==IntPtr.Zero)return false;var inspector=PageToolsNative.WKPageGetInspector(tab.Page);return inspector!=IntPtr.Zero && PageToolsNative.WKInspectorIsVisible(inspector);}
    internal Task<string> GetPageSourceAsync(EngineTab tab)
    {
        ObjectDisposedException.ThrowIf(disposed,this);
        if(tab.Closed || tab.Page==IntPtr.Zero)throw new InvalidOperationException("The tab is closed");
        var frame=PageToolsNative.WKPageGetMainFrame(tab.Page);
        if(frame==IntPtr.Zero)throw new InvalidOperationException("No main frame is available yet");
        var id=Interlocked.Increment(ref nextSourceRequest);
        var request=new SourceRequest(this,tab,tab.DocumentGeneration,WK.WKRetain(tab.Page));sourceRequests[id]=request;
        try {PageToolsNative.WKPageGetSourceForFrame(tab.Page,frame,new IntPtr(id),sourceReturned);}
        catch(Exception error){if(sourceRequests.TryRemove(id,out _)){WK.WKRelease(request.Page);request.Completion.TrySetException(error);}}
        // WaitAsync times out the caller, but native state remains rooted until
        // its eventual callback; no freed/reused GCHandle crosses the C boundary.
        return request.Completion.Task.WaitAsync(TimeSpan.FromSeconds(15));
    }
    private static void PageSourceReturned(IntPtr source,IntPtr error,IntPtr context)
    {
        if(!sourceRequests.TryRemove(context.ToInt64(),out var request))return;
        try {
            if(request.Host.disposed || request.Tab.Closed || request.Generation!=request.Tab.DocumentGeneration){request.Completion.TrySetCanceled();return;}
            if(error!=IntPtr.Zero){request.Completion.TrySetException(new IOException(WK.TakeString(WK.WKErrorCopyLocalizedDescription(error))));return;}
            // WKString is callback-borrowed, not an owned Copy result.
            request.Completion.TrySetResult(WK.BorrowedString(source));
        }catch(Exception failure){request.Completion.TrySetException(failure);}
        finally {WK.WKRelease(request.Page);}
    }
    private sealed class SourceRequest(WebKitHost host,EngineTab tab,long generation,IntPtr page)
    {
        internal WebKitHost Host {get;}=host;internal EngineTab Tab {get;}=tab;
        internal long Generation {get;}=generation;internal IntPtr Page {get;}=page;
        internal TaskCompletionSource<string> Completion {get;}=new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
