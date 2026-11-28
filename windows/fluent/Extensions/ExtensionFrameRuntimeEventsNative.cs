using System.Runtime.InteropServices;

namespace SakerBrowser.Extensions;

// Optional E1 only. The admitted module remains owned by WebKitHost until both
// the E and C hosts have drained. There is deliberately no Port export binding.
internal interface IExtensionFrameRuntimeEventsNative
{
    bool Configure(IntPtr owner,ulong revision);
    bool Attach(IntPtr page,ulong attachment,ExtensionFrameRuntimeEventsNative.Operation operation);
    bool Detach(IntPtr page);
    bool Complete(IntPtr document,ulong operation,bool accepted,string? error);
    // False means rejected before send, with no result callback. True means a
    // real native wire slot exists; even a failed send completes through kind100.
    bool Deliver(IntPtr document,ulong delivery,string messageJSON,string senderJSON);
}
internal sealed class ExtensionFrameRuntimeEventsNative : IExtensionFrameRuntimeEventsNative
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate void Operation(IntPtr document,ulong operation,uint kind,IntPtr json,IntPtr info);
    [StructLayout(LayoutKind.Sequential)] private struct Client {internal uint Version;internal IntPtr Info,Operation;}
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] [return:MarshalAs(UnmanagedType.I1)] private delegate bool ConfigurePolicy(IntPtr owner,ulong revision,uint capabilities);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] [return:MarshalAs(UnmanagedType.I1)] private delegate bool SetClient(IntPtr page,IntPtr client);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] [return:MarshalAs(UnmanagedType.I1)] private delegate bool CompleteOperation(IntPtr document,ulong operation,[MarshalAs(UnmanagedType.I1)] bool accepted,IntPtr json,[MarshalAs(UnmanagedType.I1)] bool undefined,IntPtr error);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] [return:MarshalAs(UnmanagedType.I1)] private delegate bool DeliverMessage(IntPtr document,ulong delivery,IntPtr json,IntPtr sender);
    internal static readonly string[] Exports=["WKExtensionFrameOwnerSetRuntimeEventsPolicyV1","WKPageSetExtensionFrameRuntimeEventsClientV1","WKExtensionFrameDocumentCompleteEventOperationV1","WKExtensionFrameDocumentDeliverMessageV1"];
    private readonly ConfigurePolicy configure;private readonly SetClient client;private readonly CompleteOperation complete;private readonly DeliverMessage deliver;
    private ExtensionFrameRuntimeEventsNative(IntPtr module)
    {
        if(IntPtr.Size!=8 || Marshal.SizeOf<Client>()!=24 || Marshal.OffsetOf<Client>(nameof(Client.Info)).ToInt32()!=8 || Marshal.OffsetOf<Client>(nameof(Client.Operation)).ToInt32()!=16)throw new PlatformNotSupportedException("Private message event ABI differs.");
        T Get<T>(string name)where T:Delegate=>Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(module,name));
        configure=Get<ConfigurePolicy>(Exports[0]);client=Get<SetClient>(Exports[1]);complete=Get<CompleteOperation>(Exports[2]);deliver=Get<DeliverMessage>(Exports[3]);
    }
    internal static ExtensionFrameRuntimeEventsNative? TryCreate(IntPtr module)=>module!=IntPtr.Zero && Exports.All(name=>NativeLibrary.TryGetExport(module,name,out _))?new(module):null;
    public bool Configure(IntPtr owner,ulong revision)=>owner!=IntPtr.Zero && revision!=0 && configure(owner,revision,1);
    public bool Attach(IntPtr page,ulong attachment,Operation operation)
    {
        if(attachment==0 || attachment>long.MaxValue)return false;
        var value=new Client{Version=1,Info=(IntPtr)(long)attachment,Operation=Marshal.GetFunctionPointerForDelegate(operation)};var memory=Marshal.AllocHGlobal(24);
        try{Marshal.StructureToPtr(value,memory,false);return client(page,memory);}finally{Marshal.FreeHGlobal(memory);}
    }
    public bool Detach(IntPtr page)=>client(page,IntPtr.Zero);
    public bool Complete(IntPtr document,ulong operation,bool accepted,string? error)
    {
        var text=error==null?IntPtr.Zero:ExtensionHostBridge.String(error);
        try{return complete(document,operation,accepted,IntPtr.Zero,true,text);}finally{if(text!=IntPtr.Zero)WK.WKRelease(text);}
    }
    public bool Deliver(IntPtr document,ulong delivery,string messageJSON,string senderJSON)
    {
        IntPtr message=IntPtr.Zero,sender=IntPtr.Zero;
        try{message=ExtensionHostBridge.String(messageJSON);sender=ExtensionHostBridge.String(senderJSON);return deliver(document,delivery,message,sender);}
        finally{if(sender!=IntPtr.Zero)WK.WKRelease(sender);if(message!=IntPtr.Zero)WK.WKRelease(message);}
    }
}
