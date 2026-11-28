using System.Runtime.InteropServices;

namespace SakerBrowser.Extensions;

internal interface IExtensionFramePortsNative
{
    bool Configure(IntPtr owner,ulong revision);
    string BorrowedJSON(IntPtr json);
    // false=out0/no callback. true has an actual101, semantic120 or actual121
    // release, including the framework-default reply after send failure.
    bool Open(IntPtr document,string name,string senderJSON,out ulong port);
    bool Deliver(IntPtr document,ulong port,ulong sequence,uint kind,string? messageJSON,string? error);
}
internal sealed class ExtensionFramePortsNative : IExtensionFramePortsNative
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] [return:MarshalAs(UnmanagedType.I1)] private delegate bool Policy(IntPtr owner,ulong revision,uint capabilities);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] [return:MarshalAs(UnmanagedType.I1)] private delegate bool OpenPort(IntPtr document,IntPtr name,IntPtr sender,out ulong port);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] [return:MarshalAs(UnmanagedType.I1)] private delegate bool DeliverPort(IntPtr document,ulong port,ulong sequence,uint kind,IntPtr json,IntPtr error);
    internal static readonly string[] Exports=["WKExtensionFrameDocumentOpenPortV1","WKExtensionFrameDocumentDeliverPortEventV1"];
    private readonly Policy policy;private readonly OpenPort open;private readonly DeliverPort deliver;
    private ExtensionFramePortsNative(IntPtr module)
    {
        if(IntPtr.Size!=8)throw new PlatformNotSupportedException("Private Port ABI requires64-bit pointers.");
        T Get<T>(string key)where T:Delegate=>Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(module,key));
        policy=Get<Policy>("WKExtensionFrameOwnerSetRuntimeEventsPolicyV1");open=Get<OpenPort>(Exports[0]);deliver=Get<DeliverPort>(Exports[1]);
    }
    internal static ExtensionFramePortsNative? TryCreate(IntPtr module)=>module!=IntPtr.Zero && Exports.All(key=>NativeLibrary.TryGetExport(module,key,out _)) && NativeLibrary.TryGetExport(module,"WKExtensionFrameOwnerSetRuntimeEventsPolicyV1",out _)?new(module):null;
    public bool Configure(IntPtr owner,ulong revision)=>owner!=IntPtr.Zero && revision!=0 && policy(owner,revision,3);
    public string BorrowedJSON(IntPtr value)
    {
        const int maximum=68*1024;if(value==IntPtr.Zero)throw new InvalidDataException("Missing Port event JSON.");
        var capacity=WK.WKStringGetMaximumUTF8CStringSize(value).ToUInt64();if(capacity<1 || capacity>maximum*3UL+1)throw new InvalidDataException("Port event exceeds its envelope bound.");
        var bytes=new byte[(int)capacity];
        try{var count=WK.WKStringGetUTF8CString(value,bytes,(UIntPtr)capacity).ToUInt64();if(count<1 || count>capacity || count-1>maximum || bytes[(int)count-1]!=0)throw new InvalidDataException("Invalid Port event text.");return new System.Text.UTF8Encoding(false,true).GetString(bytes,0,(int)count-1);}
        finally{System.Security.Cryptography.CryptographicOperations.ZeroMemory(bytes);}
    }
    public bool Open(IntPtr document,string name,string senderJSON,out ulong port)
    {
        IntPtr text=IntPtr.Zero,sender=IntPtr.Zero;port=0;
        try{text=ExtensionHostBridge.String(name);sender=ExtensionHostBridge.String(senderJSON);return open(document,text,sender,out port);}
        finally{if(sender!=IntPtr.Zero)WK.WKRelease(sender);if(text!=IntPtr.Zero)WK.WKRelease(text);}
    }
    public bool Deliver(IntPtr document,ulong port,ulong sequence,uint kind,string? messageJSON,string? error)
    {
        // Connected/Confirmed allocation belongs to native Open. The managed
        // transport only dispatches Message2 or Disconnected3 to an existing Port.
        if(kind is not (2 or 3))return false;
        IntPtr message=IntPtr.Zero,detail=IntPtr.Zero;
        try{if(messageJSON!=null)message=ExtensionHostBridge.String(messageJSON);if(error!=null)detail=ExtensionHostBridge.String(error);return deliver(document,port,sequence,kind,message,detail);}
        finally{if(detail!=IntPtr.Zero)WK.WKRelease(detail);if(message!=IntPtr.Zero)WK.WKRelease(message);}
    }
}
