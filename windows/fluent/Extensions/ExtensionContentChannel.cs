using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace SakerBrowser.Extensions;

internal sealed partial class ExtensionHostBridge
{
    private sealed record ContentPageChannel(CreationPage Creation,NativeCreationLease Lease);
    private sealed record ContentProof(NativeCreationIdentity Identity,string Incarnation,bool IsMainFrame);
    private readonly Dictionary<IntPtr,ContentPageChannel> contentPageChannels=[];
    private SetContentClient? setContentClient;
    private ClearContentClient? clearContentClient;
    private ContentReceiveSync? contentReceivedSync;
    private PageReply? sendContentReply;
    private IntPtr authenticatedContentPage;
    private ContentProof? authenticatedContentProof;
    internal bool SupportsAuthenticatedContentPages {get;private set;}

    private void InitializeContentPageChannels(IntPtr module)
    {
        if(module==IntPtr.Zero || Marshal.SizeOf<ContentClient>()!=24
            || !NativeLibrary.TryGetExport(module,"WKPageSetContentExtensionClientV1",out var set)
            || !NativeLibrary.TryGetExport(module,"WKMessageListenerSendReply",out var reply)
            || !NativeLibrary.TryGetExport(module,"WKBundleFramePostContentExtensionSynchronousMessageV1",out _))return;
        setContentClient=Marshal.GetDelegateForFunctionPointer<SetContentClient>(set);
        clearContentClient=Marshal.GetDelegateForFunctionPointer<ClearContentClient>(set);
        sendContentReply=Marshal.GetDelegateForFunctionPointer<PageReply>(reply);
        contentReceivedSync=ReceiveContentPageSync;
        SupportsAuthenticatedContentPages=true;
    }
    private bool CanUseContentPage(IntPtr page,ContentPageChannel channel)=>!disposed
        && IsCurrentCreationLease(channel.Lease) && creationPages.TryGetValue(page,out var creation)
        && ReferenceEquals(creation,channel.Creation) && creation.Role==2 && creation.TabId>0 && creation.WindowId>0;
    private void RegisterContentPageChannel(IntPtr page,CreationPage creation)
    {
        if(!SupportsAuthenticatedContentPages || setContentClient==null)
            throw new NotSupportedException("Website extension access requires the authenticated native frame channel.");
        var lease=CaptureCreationLease()??throw new UnauthorizedAccessException("The extension creator is inactive.");
        if(creation.Role!=2 || creation.Plan==null || creation.TabId<=0 || creation.WindowId<=0
            || lease!=NativeCreationLease.From(creation.Plan) || contentPageChannels.ContainsKey(page))
            throw new UnauthorizedAccessException("The ordinary native page binding is invalid.");
        var client=new ContentClient {Version=1,DidReceiveSync=Marshal.GetFunctionPointerForDelegate(contentReceivedSync!)};
        // Register before installing the callback; only the browser-held creation
        // entry can identify this page, its tab and its configuration lease.
        contentPageChannels.Add(page,new(creation,lease));
        if(!setContentClient(page,ref client)){
            contentPageChannels.Remove(page);
            throw new UnauthorizedAccessException("The native content channel rejected its page binding.");
        }
    }
    private void RemoveContentPageChannel(IntPtr page)
    {
        if(contentPageChannels.Remove(page) && clearContentClient!=null)
            _=clearContentClient(page,IntPtr.Zero);
    }
    private static ContentProof ReadContentProof(IntPtr proof)
    {
        if(proof==IntPtr.Zero || WK.WKGetTypeID(proof)!=WK.WKStringGetTypeID()
            || WK.WKStringGetMaximumUTF8CStringSize(proof).ToUInt64()>3*65536+1)
            throw new UnauthorizedAccessException("Invalid native content proof.");
        // WK's capacity is worst-case UTF-8 expansion, not the wire length.
        // Escaped URL characters must not accidentally reduce the proof quota.
        var json=WK.BorrowedString(proof);
        if(Encoding.UTF8.GetByteCount(json)>65536)throw new UnauthorizedAccessException("Native content proof exceeds its wire quota.");
        using var parsed=JsonDocument.Parse(json,new JsonDocumentOptions {MaxDepth=8});
        var value=parsed.RootElement;
        if(value.ValueKind!=JsonValueKind.Object || value.EnumerateObject().Select(p=>p.Name).Distinct(StringComparer.Ordinal).Count()!=value.EnumerateObject().Count())
            throw new UnauthorizedAccessException("Ambiguous native content proof.");
        var actual=NativeCreationIdentity.RequiredString(value,"actualURL",8192);
        var identity=NativeCreationIdentity.Parse(value,actual,true);
        var main=value.GetProperty("isMainFrame");
        if(main.ValueKind is not (JsonValueKind.True or JsonValueKind.False))throw new UnauthorizedAccessException();
        return new(identity,NativeCreationIdentity.Decimal(value,"browserDocumentIncarnation"),main.GetBoolean());
    }
    private NativeCreationIdentity ValidateContentPageSender(JsonElement request,NativeCreationIdentity claimed)
    {
        if(authenticatedOwnedPage!=IntPtr.Zero || authenticatedContentPage==IntPtr.Zero
            || authenticatedContentProof is not {} proof
            || !contentPageChannels.TryGetValue(authenticatedContentPage,out var channel)
            || !CanUseContentPage(authenticatedContentPage,channel) || claimed!=proof.Identity
            || request.GetProperty("tabId").GetInt32()!=channel.Creation.TabId
            || request.GetProperty("windowId").GetInt32()!=channel.Creation.WindowId)
            throw new UnauthorizedAccessException("The website endpoint differs from its native sender.");
        var frame=request.GetProperty("browserFrameId").GetInt32();
        if(proof.IsMainFrame?frame!=0:frame<=0)throw new UnauthorizedAccessException("The native frame role differs.");
        // This incarnation comes exclusively from the UI process. A renderer
        // cannot replay a prior Document merely by reusing its adapter IDs.
        return proof.Identity with {BrowserDocumentIncarnation=proof.Incarnation};
    }
    private void ReceiveContentPageSync(IntPtr page,IntPtr name,IntPtr body,IntPtr proofJSON,IntPtr listener,IntPtr info)
    {
        IntPtr reply=IntPtr.Zero;var previousPage=authenticatedContentPage;var previousProof=authenticatedContentProof;
        try{
            if(authenticatedOwnedPage!=IntPtr.Zero || authenticatedContentPage!=IntPtr.Zero
                || !contentPageChannels.TryGetValue(page,out var channel) || !CanUseContentPage(page,channel))
                throw new UnauthorizedAccessException("The native content page is inactive.");
            var proof=ReadContentProof(proofJSON);
            if(proof.Identity.CreationLease!=channel.Lease)throw new UnauthorizedAccessException("The native content lease differs.");
            authenticatedContentPage=page;authenticatedContentProof=proof;
            reply=DispatchSyncMessage(name,body);
        }catch{reply=String("{\"ok\":false,\"error\":\"Website extension access denied.\"}");}
        finally{
            authenticatedContentPage=previousPage;authenticatedContentProof=previousProof;
            try{if(sendContentReply!=null && listener!=IntPtr.Zero)sendContentReply(listener,reply);}
            finally{if(reply!=IntPtr.Zero)WK.WKRelease(reply);}
        }
    }
    private void DisposeContentPageChannels()
    {
        foreach(var page in contentPageChannels.Keys.ToArray())RemoveContentPageChannel(page);
        GC.KeepAlive(contentReceivedSync);
    }
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void ContentReceiveSync(IntPtr page,IntPtr name,IntPtr body,IntPtr proof,IntPtr listener,IntPtr info);
    // Two delegates share the export: a live fixed-layout client or a null
    // pointer for teardown. No marshalled temporary client outlives this call.
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] [return:MarshalAs(UnmanagedType.I1)] private delegate bool SetContentClient(IntPtr page,ref ContentClient client);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] [return:MarshalAs(UnmanagedType.I1)] private delegate bool ClearContentClient(IntPtr page,IntPtr client);
    [StructLayout(LayoutKind.Sequential)] private struct ContentClient {internal int Version;internal IntPtr Info,DidReceiveSync;}
}
