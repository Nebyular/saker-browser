using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace SakerBrowser.Extensions;

internal sealed partial class ExtensionHostBridge
{
    private sealed record OwnedPageChannel(string Id,string Role,string Prefix,string Epoch,NativeCreationLease Lease);
    private readonly Dictionary<IntPtr,OwnedPageChannel> ownedPageChannels=[];
    private readonly Dictionary<string,IntPtr> ownedDocumentPages=new(StringComparer.Ordinal);
    private readonly Dictionary<IntPtr,uint> verifiedOwnedProcesses=[];
    private IntPtr authenticatedOwnedPage,ownedNotificationPage;
    private SetPageBundleClient? setPageBundleClient;
    private PageReply? sendPageReply;
    private PageProcessIdentifier? pageProcessIdentifier;
    private PageReceive? ownedReceived;
    private PageReceiveSync? ownedReceivedSync;
    internal Func<IntPtr,string,bool>? OwnedPageIsolation;
    internal Func<JsonElement,IReadOnlyList<IntPtr>>? EventPages;
    internal bool SupportsAuthenticatedOwnedPages {get;private set;}

    private void InitializeOwnedPageChannels(IntPtr module)
    {
        if(module==IntPtr.Zero || Marshal.SizeOf<PageBundleClient>()!=48
            || !NativeLibrary.TryGetExport(module,"WKPageSetPageInjectedBundleClient",out var set)
            || !NativeLibrary.TryGetExport(module,"WKMessageListenerSendReply",out var reply)
            || !NativeLibrary.TryGetExport(module,"WKPageGetProcessIdentifier",out var process)
            || !NativeLibrary.TryGetExport(module,"WKBundlePagePostExtensionSynchronousMessageV2",out _))return;
        setPageBundleClient=Marshal.GetDelegateForFunctionPointer<SetPageBundleClient>(set);
        sendPageReply=Marshal.GetDelegateForFunctionPointer<PageReply>(reply);
        pageProcessIdentifier=Marshal.GetDelegateForFunctionPointer<PageProcessIdentifier>(process);
        ownedReceived=ReceiveOwnedPage;ownedReceivedSync=ReceiveOwnedPageSync;
        SupportsAuthenticatedOwnedPages=true;
    }
    internal uint PageProcessId(IntPtr page)=>page==IntPtr.Zero || pageProcessIdentifier==null?0:pageProcessIdentifier(page);
    private bool CanUseOwnedPage(IntPtr page,OwnedPageChannel channel)
    {
        if(disposed || !IsCurrentCreationLease(channel.Lease) || OwnedPageIsolation?.Invoke(page,channel.Id)!=true)return false;
        // This getter reads existing UIProcess state; it sends no IPC and runs
        // no page JavaScript, including during a page-channel sync callback.
        var process=PageProcessId(page);if(process==0)return false;
        if(!verifiedOwnedProcesses.TryGetValue(page,out var old) || old!=process){verifiedOwnedProcesses[page]=process;Log.Write("Authenticated extension page process page="+page+" pid="+process+" owner="+channel.Id);}
        return true;
    }
    private void RegisterOwnedPageChannel(IntPtr page,string id,string role,string prefix,string epoch)
    {
        if(!SupportsAuthenticatedOwnedPages || setPageBundleClient==null)throw new NotSupportedException("Authenticated extension pages require the V2 native channel.");
        var lease=CaptureCreationLease()??throw new UnauthorizedAccessException("The extension creator is inactive.");
        if(ownedPageChannels.ContainsKey(page))throw new InvalidOperationException("The extension page is already registered.");
        ownedPageChannels.Add(page,new(id,role,prefix,epoch,lease));
        var client=new PageBundleClient {Version=2,DidReceive=Marshal.GetFunctionPointerForDelegate(ownedReceived!),DidReceiveFromMain=Marshal.GetFunctionPointerForDelegate(ownedReceivedSync!)};
        setPageBundleClient(page,ref client);
    }
    private void RemoveOwnedPageChannel(IntPtr page)
    {
        mainViewDocuments.Remove(page);
        if(ownedPageChannels.Remove(page) && setPageBundleClient!=null){var empty=new PageBundleClient {Version=2};setPageBundleClient(page,ref empty);}
        verifiedOwnedProcesses.Remove(page);
        foreach(var key in ownedDocumentPages.Where(pair=>pair.Value==page).Select(pair=>pair.Key).ToArray())ownedDocumentPages.Remove(key);
    }
    private void ValidateOwnedPageSender(JsonElement request,string role)
    {
        if(role=="content"){
            if(authenticatedOwnedPage!=IntPtr.Zero || authenticatedContentPage==IntPtr.Zero || authenticatedContentProof==null)throw new UnauthorizedAccessException("A verified native content frame is required.");
            return;
        }
        if(authenticatedContentPage!=IntPtr.Zero || authenticatedOwnedPage==IntPtr.Zero || !ownedPageChannels.TryGetValue(authenticatedOwnedPage,out var channel)
            || !CanUseOwnedPage(authenticatedOwnedPage,channel) || request.GetProperty("id").GetString()!=channel.Id
            || role!=channel.Role || request.GetProperty("epoch").GetString()!=channel.Epoch
            || request.GetProperty("url").GetString() is not {} url || !url.StartsWith(channel.Prefix,StringComparison.Ordinal))
            throw new UnauthorizedAccessException("The native owned-page sender differs from the extension endpoint.");
        var document=request.GetProperty("documentId").GetString();
        if(document is not {Length:>0 and <=128})throw new UnauthorizedAccessException("Invalid owned document identity.");
        if(ownedDocumentPages.TryGetValue(document,out var previous) && previous!=authenticatedOwnedPage)throw new UnauthorizedAccessException("The document belongs to another native page.");
        if(!ownedDocumentPages.ContainsKey(document) && (ownedDocumentPages.Count>=4096 || ownedDocumentPages.Values.Count(page=>page==authenticatedOwnedPage)>=128))throw new InvalidOperationException("Too many owned extension documents.");
        ownedDocumentPages[document]=authenticatedOwnedPage;
    }
    private void ReceiveOwnedPageSync(IntPtr page,IntPtr name,IntPtr body,bool fromMainProcess,IntPtr listener,IntPtr info)
    {
        IntPtr reply=IntPtr.Zero;var previous=authenticatedOwnedPage;
        try{
            if(!fromMainProcess || !ownedPageChannels.TryGetValue(page,out var channel) || !CanUseOwnedPage(page,channel))throw new UnauthorizedAccessException("The native extension process is not the page owner.");
            authenticatedOwnedPage=page;reply=DispatchSyncMessage(name,body);
        }catch{reply=String("{\"ok\":false,\"error\":\"Extension page access denied.\"}");}
        finally{
            authenticatedOwnedPage=previous;
            try{if(sendPageReply!=null && listener!=IntPtr.Zero)sendPageReply(listener,reply);}finally{if(reply!=IntPtr.Zero)WK.WKRelease(reply);}
        }
    }
    private void ReceiveOwnedPage(IntPtr page,IntPtr name,IntPtr body,IntPtr info)
    {
        try{
            if(!ownedPageChannels.TryGetValue(page,out var channel) || !CanUseOwnedPage(page,channel))return;
            var message=WK.BorrowedString(name);if(message is not ("FluentExtensions.PageGone" or "FluentExtensions.StartupClient"))return;
            using var parsed=JsonDocument.Parse(ReadBody(body));var data=parsed.RootElement.Clone();
            var document=data.TryGetProperty("documentId",out var field)?field.GetString():null;
            if(document==null || !ownedDocumentPages.TryGetValue(document,out var owner) || owner!=page)return;
            dispatcher.TryEnqueue(()=>{
                if(disposed || !ownedPageChannels.TryGetValue(page,out var live) || !ReferenceEquals(live,channel))return;
                if(message=="FluentExtensions.StartupClient" && !CanUseOwnedPage(page,live))return;
                var previous=ownedNotificationPage;ownedNotificationPage=page;
                try{Notification?.Invoke(message,data);}finally{ownedNotificationPage=previous;}
            });
        }catch{/* A native document/page teardown is authoritative even if its optional notification is unreadable. */}
    }
    internal bool IsOwnedEndpointNotification(string document)=>ownedNotificationPage!=IntPtr.Zero && ownedDocumentPages.TryGetValue(document,out var page) && page==ownedNotificationPage;
    internal void ForgetEndpointDocument(string document)
    {
        contentDocuments.Remove(document);
        if(ownedDocumentPages.Remove(document,out var page) && mainViewDocuments.TryGetValue(page,out var root) && root.DocumentId==document)mainViewDocuments.Remove(page);
    }
    internal IntPtr OwnedEndpointPage(string document)=>ownedDocumentPages.TryGetValue(document,out var page) && ownedPageChannels.TryGetValue(page,out var channel) && CanUseOwnedPage(page,channel)?page:IntPtr.Zero;
    private void SendTargetedEvent(JsonElement envelope)
    {
        if(!dispatcher.HasThreadAccess)throw new InvalidOperationException("Extension event delivery requires the UI dispatcher.");
        if(!envelope.TryGetProperty("target",out var target) || !target.TryGetProperty("id",out var owner) || owner.GetString() is not {} id)return;
        var document=target.TryGetProperty("documentId",out var exact)?exact.GetString():null;
        var pages=EventPages?.Invoke(envelope)??[];
        var json=envelope.GetRawText();if(Encoding.UTF8.GetByteCount(json)>2*1024*1024)throw new InvalidDataException("Extension event exceeds wire quota.");
        var name=String("FluentExtensions.Event");var data=String(json);
        try{
            foreach(var page in pages.Distinct()){
                if(page==IntPtr.Zero)continue;
                if(ownedPageChannels.TryGetValue(page,out var channel)?channel.Id!=id || !CanUseOwnedPage(page,channel):!ContentTargetCurrent(page,id,document))continue;
                Native.WKPagePostMessageToInjectedBundle(page,name,data);
            }
        }finally{WK.WKRelease(name);WK.WKRelease(data);}
    }
    private void DisposeOwnedPageChannels()
    {
        foreach(var page in ownedPageChannels.Keys.ToArray())RemoveOwnedPageChannel(page);
        GC.KeepAlive(ownedReceived);GC.KeepAlive(ownedReceivedSync);
    }
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void PageReceive(IntPtr page,IntPtr name,IntPtr body,IntPtr info);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void PageReceiveSync(IntPtr page,IntPtr name,IntPtr body,[MarshalAs(UnmanagedType.I1)]bool fromMainProcess,IntPtr listener,IntPtr info);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void SetPageBundleClient(IntPtr page,ref PageBundleClient client);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void PageReply(IntPtr listener,IntPtr data);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate uint PageProcessIdentifier(IntPtr page);
    [StructLayout(LayoutKind.Sequential)] private struct PageBundleClient {internal int Version;internal IntPtr Info,DidReceive,DidReceiveSync,DidReceiveWithListener,DidReceiveFromMain;}
}
