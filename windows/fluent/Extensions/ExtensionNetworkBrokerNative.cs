using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace SakerBrowser.Extensions;

// UIProcess-only binding. Header fields and original filtered bytes are never
// posted to an ordinary renderer or accepted back from its injected bundle.
internal sealed class ExtensionNetworkBrokerNative : IDisposable
{
    [StructLayout(LayoutKind.Sequential)] private struct Client {internal int Version;internal IntPtr Info,Event;}
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void EventCallback(IntPtr page,IntPtr json,IntPtr bytes,IntPtr info);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] [return:MarshalAs(UnmanagedType.I1)] private delegate bool SetClient(IntPtr page,IntPtr client);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr Command(IntPtr page,IntPtr json,IntPtr bytes);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate UIntPtr DataSize(IntPtr data);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr DataBytes(IntPtr data);
    private readonly SetClient setClient;
    private readonly Command command;
    private readonly DataSize dataSize;
    private readonly DataBytes dataBytes;
    private readonly EventCallback callback;
    private readonly Action<IntPtr,JsonElement,byte[]> deliver;
    private readonly HashSet<IntPtr> pages=[];
    private bool disposed;
    private static readonly string[] Required=["WKPageSetExtensionNetworkClientV2","WKPageExtensionNetworkCommandV2","WKDataGetSize","WKDataGetBytes","WKDataCreate"];
    private ExtensionNetworkBrokerNative(IntPtr module,Action<IntPtr,JsonElement,byte[]> deliver)
    {
        T Bind<T>(string name)where T:Delegate=>Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(module,name));
        setClient=Bind<SetClient>(Required[0]);command=Bind<Command>(Required[1]);dataSize=Bind<DataSize>(Required[2]);dataBytes=Bind<DataBytes>(Required[3]);this.deliver=deliver;callback=Receive;
        if(Marshal.SizeOf<Client>()!=24)throw new PlatformNotSupportedException("Pinned x64 UI network client ABI differs.");
    }
    internal static ExtensionNetworkBrokerNative? TryCreate(IntPtr module,Action<IntPtr,JsonElement,byte[]> deliver)
        =>module!=IntPtr.Zero && Required.All(name=>NativeLibrary.TryGetExport(module,name,out _))?new(module,deliver):null;
    internal bool Attach(IntPtr page)
    {
        ObjectDisposedException.ThrowIf(disposed,this);if(pages.Contains(page))return true;
        var client=new Client{Version=2,Event=Marshal.GetFunctionPointerForDelegate(callback)};var pointer=Marshal.AllocHGlobal(Marshal.SizeOf<Client>());
        try{Marshal.StructureToPtr(client,pointer,false);if(!setClient(page,pointer))return false;pages.Add(page);return true;}finally{Marshal.FreeHGlobal(pointer);}
    }
    internal void Detach(IntPtr page){if(pages.Remove(page))setClient(page,IntPtr.Zero);}
    private void Receive(IntPtr page,IntPtr json,IntPtr nativeBytes,IntPtr info)
    {
        try{
            if(disposed || !pages.Contains(page))return;
            var capacity=WK.WKStringGetMaximumUTF8CStringSize(json).ToUInt64();if(capacity>4*1024*1024+1)throw new InvalidDataException("Network event exceeds allocation bound.");
            var text=WK.BorrowedString(json);if(Encoding.UTF8.GetByteCount(text)>1024*1024)throw new InvalidDataException("Network event exceeds wire bound.");
            byte[] bytes=[];
            if(nativeBytes!=IntPtr.Zero){var size=dataSize(nativeBytes).ToUInt64();if(size>32768)throw new InvalidDataException("Native response input exceeds32KiB.");bytes=new byte[(int)size];if(bytes.Length!=0)Marshal.Copy(dataBytes(nativeBytes),bytes,0,bytes.Length);}
            using var parsed=JsonDocument.Parse(text,new JsonDocumentOptions{MaxDepth=32});var value=parsed.RootElement.Clone();
            if(value.TryGetProperty("eventName",out var name) && name.GetString()=="client.retired")pages.Remove(page);
            deliver(page,value,bytes);
        }catch(Exception error){Log.Write("UI network event rejected: "+error.GetType().Name);/* Native one-shot deadlines settle unreadable tasks. */}
    }
    internal JsonElement Send(IntPtr page,object value,byte[]? bytes=null)
    {
        ObjectDisposedException.ThrowIf(disposed,this);if(!pages.Contains(page))throw new InvalidOperationException("The UI network page is not registered.");
        if(bytes?.Length>32768)throw new InvalidDataException("Response output exceeds32KiB.");
        var text=JsonSerializer.Serialize(value);if(Encoding.UTF8.GetByteCount(text)>131072)throw new InvalidDataException("Native network command exceeds its limit.");
        var json=ExtensionHostBridge.String(text);IntPtr body=IntPtr.Zero,result=IntPtr.Zero;
        try{
            if(bytes!=null)body=Native.WKDataCreate(bytes,(nuint)bytes.Length);
            result=command(page,json,body);if(result==IntPtr.Zero)throw new InvalidDataException("Native network command returned no result.");
            var reply=WK.BorrowedString(result);if(reply.Length>65536)throw new InvalidDataException("Native network result exceeds its limit.");
            using var parsed=JsonDocument.Parse(reply);var root=parsed.RootElement;if(!root.TryGetProperty("ok",out var ok) || ok.ValueKind!=JsonValueKind.True)throw new InvalidOperationException("The native network operation was rejected.");return root.Clone();
        }finally{WK.WKRelease(json);if(body!=IntPtr.Zero)WK.WKRelease(body);if(result!=IntPtr.Zero)WK.WKRelease(result);}
    }
    public void Dispose(){if(disposed)return;foreach(var page in pages.ToArray())Detach(page);disposed=true;GC.KeepAlive(callback);}
    private static class Native{[DllImport("WebKit2.dll",CallingConvention=CallingConvention.Cdecl)]internal static extern IntPtr WKDataCreate(byte[] bytes,nuint length);}
}
