using System.Runtime.InteropServices;
using System.Text;

namespace SakerBrowser.Extensions;

// Bind only the already admitted WebKit module. Borrowed requests are copied
// inside callbacks; the custom owner reference is never passed to WKRelease.
internal sealed class ExtensionFrameResourceNative
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void StartTask(IntPtr page,IntPtr owner,ulong taskId,IntPtr request,uint kind,IntPtr info);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void StopTask(ulong taskId,uint reason,IntPtr info);
    [StructLayout(LayoutKind.Sequential)]
    private struct Policy {internal uint Version,ManifestVersion;internal ulong Revision;internal IntPtr CSP;}
    [StructLayout(LayoutKind.Sequential)]
    private struct Client {internal uint Version;internal IntPtr Info,Start,Stop;}
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] [return:MarshalAs(UnmanagedType.I1)]
    private delegate bool SetPolicy(IntPtr owner,ref Policy policy);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] [return:MarshalAs(UnmanagedType.I1)]
    private delegate bool SetClient(IntPtr page,IntPtr client);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void OwnerAction(IntPtr owner);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr OwnerRetain(IntPtr owner);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr Copy(IntPtr value);
    private readonly SetPolicy setPolicy;
    private readonly SetClient setClient;
    private readonly OwnerRetain retain;
    private readonly OwnerAction release,invalidate;
    private readonly Copy requestURL,requestMethod,urlString;
    private static readonly UTF8Encoding Utf8=new(false,true);
    private static readonly string[] Exports=["WKExtensionFrameOwnerSetResourcePolicyV1","WKPageSetExtensionFrameResourceClientV1","WKExtensionFrameOwnerRetainV1","WKExtensionFrameOwnerReleaseV1","WKExtensionFrameOwnerInvalidateV1","WKURLRequestCopyURL","WKURLRequestCopyHTTPMethod","WKURLCopyString"];
    private ExtensionFrameResourceNative(IntPtr module)
    {
        if(IntPtr.Size!=8 || Marshal.SizeOf<Policy>()!=24 || Marshal.SizeOf<Client>()!=32)throw new PlatformNotSupportedException("Private frame resource ABI requires x64 layout.");
        T Get<T>(string name)where T:Delegate=>Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(module,name));
        setPolicy=Get<SetPolicy>(Exports[0]);setClient=Get<SetClient>(Exports[1]);retain=Get<OwnerRetain>(Exports[2]);release=Get<OwnerAction>(Exports[3]);invalidate=Get<OwnerAction>(Exports[4]);
        requestURL=Get<Copy>(Exports[5]);requestMethod=Get<Copy>(Exports[6]);urlString=Get<Copy>(Exports[7]);
    }
    internal static ExtensionFrameResourceNative? TryCreate(IntPtr admittedModule)=>admittedModule!=IntPtr.Zero && Exports.All(name=>NativeLibrary.TryGetExport(admittedModule,name,out _))?new(admittedModule):null;
    internal void Retain(IntPtr owner){if(owner==IntPtr.Zero || retain(owner)!=owner)throw new InvalidOperationException("The native owner could not be retained.");}
    internal void Release(IntPtr owner)=>release(owner);
    internal void Invalidate(IntPtr owner)=>invalidate(owner);
    internal bool Configure(IntPtr owner,ulong revision,ExtensionFrameManifestPolicy policy)
    {
        if(owner==IntPtr.Zero || revision==0)throw new ArgumentException("An actual owner and policy revision are required.");
        var text=ExtensionHostBridge.String(policy.ContentSecurityPolicy);
        try{var descriptor=new Policy{Version=1,ManifestVersion=2,Revision=revision,CSP=text};return setPolicy(owner,ref descriptor);}finally{WK.WKRelease(text);}
    }
    internal bool Attach(IntPtr page,StartTask start,StopTask stop)
    {
        var value=new Client{Version=1,Start=Marshal.GetFunctionPointerForDelegate(start),Stop=Marshal.GetFunctionPointerForDelegate(stop)};
        var buffer=Marshal.AllocHGlobal(Marshal.SizeOf<Client>());
        try{Marshal.StructureToPtr(value,buffer,false);return setClient(page,buffer);}finally{Marshal.FreeHGlobal(buffer);}
    }
    internal void Detach(IntPtr page)=>setClient(page,IntPtr.Zero);
    private static string Text(IntPtr value,int maximum)
    {
        if(value==IntPtr.Zero)throw new InvalidDataException("Missing native request metadata.");
        try{
            var capacity=WK.WKStringGetMaximumUTF8CStringSize(value).ToUInt64();
            if(capacity<1 || capacity>(ulong)maximum*4+1)throw new InvalidDataException("Native request metadata exceeds its limit.");
            var bytes=new byte[(int)capacity];var count=WK.WKStringGetUTF8CString(value,bytes,(UIntPtr)capacity).ToUInt64();
            if(count<1 || count>capacity || bytes[(int)count-1]!=0)throw new InvalidDataException("Invalid native request text.");
            var result=Utf8.GetString(bytes,0,(int)count-1);
            if(result.Length>maximum || result.Any(char.IsControl))throw new InvalidDataException("Invalid native request text.");return result;
        }finally{WK.WKRelease(value);}
    }
    internal (string URL,string Method) Request(IntPtr request)
    {
        if(request==IntPtr.Zero)throw new InvalidDataException("Missing native request.");
        var url=requestURL(request);if(url==IntPtr.Zero)throw new InvalidDataException("Missing native request URL.");
        string address;try{address=Text(urlString(url),8192);}finally{WK.WKRelease(url);}
        return(address,Text(requestMethod(request),16));
    }
}
