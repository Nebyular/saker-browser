using System.Runtime.InteropServices;
using System.Text;

namespace SakerBrowser.Extensions;

// These delegates bind only the WebKit module already admitted and loaded by
// WebKitHost. Never load another engine by basename or infer trust from a URL.
internal sealed class ExtensionResourceSchemeNative
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void StartTask(IntPtr page,ulong taskId,IntPtr request,IntPtr frame,IntPtr origin,IntPtr info);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void StopTask(ulong taskId,uint reason,IntPtr info);
    [StructLayout(LayoutKind.Sequential)]
    internal struct Client
    {
        internal int Version;
        internal IntPtr Info,Start,Stop;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct Header {internal IntPtr Name,Value;}
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] [return:MarshalAs(UnmanagedType.I1)]
    private delegate bool SetClient(IntPtr page,ref Client client);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] [return:MarshalAs(UnmanagedType.I1)]
    private delegate bool SetOriginClient(IntPtr page,IntPtr privateOwnerHost,ref Client client);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void InvalidateClient(IntPtr page);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] [return:MarshalAs(UnmanagedType.I1)]
    private delegate bool CompleteTask(ulong taskId,uint status,IntPtr mime,IntPtr encoding,IntPtr headers,nuint headerCount,IntPtr body);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] [return:MarshalAs(UnmanagedType.I1)]
    private delegate bool AbortTask(ulong taskId);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr CopyValue(IntPtr value);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate ushort OriginPort(IntPtr origin);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] [return:MarshalAs(UnmanagedType.I1)] private delegate bool FrameMain(IntPtr frame);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate ulong FrameIdentity(IntPtr frame);
    private readonly SetClient setClient;
    private readonly InvalidateClient invalidate;
    private readonly SetOriginClient? setOriginClient;
    private readonly InvalidateClient? invalidateOrigin;
    internal bool SupportsOrigins=>setOriginClient!=null && invalidateOrigin!=null;
    private readonly CompleteTask complete;
    private readonly AbortTask abort;
    private readonly CopyValue copyRequestUrl,copyRequestMethod,copyFrameRequest,copyOriginText,copyOriginProtocol,copyOriginHost;
    private readonly OriginPort originPort;
    private readonly CopyValue frameHandle;
    private readonly FrameMain frameMain;
    private readonly FrameIdentity frameIdentity;
    private static readonly UTF8Encoding Utf8=new(false,true);
    private static readonly string[] RequiredExports=[
        "WKPageSetExtensionResourceSchemeClientV1","WKPageInvalidateExtensionResourceSchemeV1",
        "WKExtensionResourceSchemeTaskCompleteV1","WKExtensionResourceSchemeTaskAbortV1","WKFrameInfoCopyExtensionResourceRequestV1",
        "WKURLRequestCopyURL","WKURLRequestCopyHTTPMethod","WKSecurityOriginCopyToString","WKSecurityOriginCopyProtocol","WKSecurityOriginCopyHost","WKSecurityOriginGetPort","WKDataCreate",
        "WKFrameInfoCreateFrameHandleRef","WKFrameInfoGetIsMainFrame","WKFrameHandleGetFrameID"
    ];
    private ExtensionResourceSchemeNative(IntPtr module)
    {
        T Get<T>(string name) where T:Delegate=>Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(module,name));
        setClient=Get<SetClient>(RequiredExports[0]);invalidate=Get<InvalidateClient>(RequiredExports[1]);
        complete=Get<CompleteTask>(RequiredExports[2]);abort=Get<AbortTask>(RequiredExports[3]);
        copyFrameRequest=Get<CopyValue>(RequiredExports[4]);copyRequestUrl=Get<CopyValue>(RequiredExports[5]);copyRequestMethod=Get<CopyValue>(RequiredExports[6]);
        copyOriginText=Get<CopyValue>(RequiredExports[7]);copyOriginProtocol=Get<CopyValue>(RequiredExports[8]);copyOriginHost=Get<CopyValue>(RequiredExports[9]);originPort=Get<OriginPort>(RequiredExports[10]);
        frameHandle=Get<CopyValue>(RequiredExports[12]);frameMain=Get<FrameMain>(RequiredExports[13]);frameIdentity=Get<FrameIdentity>(RequiredExports[14]);
        if(NativeLibrary.TryGetExport(module,"WKPageSetExtensionOriginSchemeClientV1",out var originSet) && NativeLibrary.TryGetExport(module,"WKPageInvalidateExtensionOriginSchemeV1",out var originInvalidate)){
            setOriginClient=Marshal.GetDelegateForFunctionPointer<SetOriginClient>(originSet);invalidateOrigin=Marshal.GetDelegateForFunctionPointer<InvalidateClient>(originInvalidate);
        }
    }
    internal static ExtensionResourceSchemeNative? TryCreate(IntPtr loadedWebKit)
        =>loadedWebKit!=IntPtr.Zero && RequiredExports.All(name=>NativeLibrary.TryGetExport(loadedWebKit,name,out _))?new(loadedWebKit):null;
    internal bool Attach(IntPtr page,StartTask start,StopTask stop,string? privateOwnerHost=null)
    {
        var client=new Client{Version=1,Start=Marshal.GetFunctionPointerForDelegate(start),Stop=Marshal.GetFunctionPointerForDelegate(stop)};
        if(SupportsOrigins){
            var owner=privateOwnerHost==null?IntPtr.Zero:ExtensionHostBridge.String(privateOwnerHost);
            try{return setOriginClient!(page,owner,ref client);}finally{if(owner!=IntPtr.Zero)WK.WKRelease(owner);}
        }
        return setClient(page,ref client);
    }
    internal void Detach(IntPtr page){if(SupportsOrigins)invalidateOrigin!(page);else invalidate(page);}
    internal bool Abort(ulong taskId)=>abort(taskId);
    private static string OwnedText(IntPtr value,int maximum)
    {
        if(value==IntPtr.Zero)throw new InvalidDataException("Missing native extension resource metadata.");
        try{
            var capacity=WK.WKStringGetMaximumUTF8CStringSize(value).ToUInt64();
            if(capacity is <1 || capacity>(ulong)maximum*4+1)throw new InvalidDataException("Native extension resource metadata exceeds its limit.");
            var bytes=new byte[(int)capacity];var written=WK.WKStringGetUTF8CString(value,bytes,(UIntPtr)capacity).ToUInt64();
            if(written is <1 || written>capacity || bytes[(int)written-1]!=0)throw new InvalidDataException("Invalid native extension resource text.");
            var text=Utf8.GetString(bytes,0,(int)written-1);
            if(text.Length>maximum || text.Any(char.IsControl))throw new InvalidDataException("Invalid native extension resource text.");
            return text;
        }finally{WK.WKRelease(value);}
    }
    private string RequestUrl(IntPtr request)
    {
        var url=copyRequestUrl(request);if(url==IntPtr.Zero)throw new InvalidDataException("Missing native resource URL.");
        try{return OwnedText(WK.WKURLCopyString(url),8192);}finally{WK.WKRelease(url);}
    }
    internal ExtensionResourceRequestFacts Facts(IntPtr request,IntPtr frame,IntPtr origin,string? privateOwnerHost=null)
    {
        if(request==IntPtr.Zero || frame==IntPtr.Zero || origin==IntPtr.Zero)throw new InvalidDataException("Missing native extension resource request facts.");
        var url=RequestUrl(request);var method=OwnedText(copyRequestMethod(request),16);
        var protocol=OwnedText(copyOriginProtocol(origin),64);var host=OwnedText(copyOriginHost(origin),2048);var port=originPort(origin);
        var text=OwnedText(copyOriginText(origin),8192);
        var frameRequest=copyFrameRequest(frame);if(frameRequest==IntPtr.Zero)throw new InvalidDataException("Missing native requesting document.");
        string document;try{document=RequestUrl(frameRequest);}finally{WK.WKRelease(frameRequest);}
        var handle=frameHandle(frame);if(handle==IntPtr.Zero)throw new InvalidDataException("Missing native requesting frame handle.");
        try{
            var main=frameMain(frame);var opaque=text.Length==0 || text=="null";
            // Preserve the native opaque fact only for this already owner-bound
            // excluded page's initial main navigation. No origin is invented.
            if(opaque){
                if(!SupportsOrigins || privateOwnerHost==null || !main || document is not ("" or "about:blank") || !Uri.TryCreate(url,UriKind.Absolute,out var target)
                    || target.Scheme!="moz-extension" || target.Host!=privateOwnerHost || target.UserInfo.Length!=0 || !target.IsDefaultPort)throw new UnauthorizedAccessException("An opaque requester is not an owned initial extension page.");
            }else if(!Uri.TryCreate(text,UriKind.Absolute,out var principal) || principal.Scheme!=protocol || !principal.IdnHost.Equals(host,StringComparison.OrdinalIgnoreCase)
                || principal.UserInfo.Length!=0 || (port!=0 && principal.Port!=port))throw new UnauthorizedAccessException("The resource requesting origin is opaque or invalid.");
            return new(url,method,text,document,frameIdentity(handle).ToString(System.Globalization.CultureInfo.InvariantCulture),main);
        }
        finally{WK.WKRelease(handle);}
    }
    internal bool Complete(ulong taskId,uint status,string mime,byte[] body,string? policy=null,bool privateResponse=false)
    {
        var maximum=privateResponse && SupportsOrigins && (mime.StartsWith("text/",StringComparison.OrdinalIgnoreCase) || mime=="application/wasm")?16*1024*1024:8*1024*1024;
        if(body.Length>maximum)throw new InvalidDataException("Extension resource response exceeds its bounded read limit.");
        var type=ExtensionHostBridge.String(mime.Split(';',2)[0]);var encoding=ExtensionHostBridge.String(mime.Contains("charset=utf-8",StringComparison.OrdinalIgnoreCase)?"utf-8":"");
        IntPtr nativeBody=IntPtr.Zero,headers=IntPtr.Zero,name=IntPtr.Zero,value=IntPtr.Zero;
        try{
            nativeBody=WKDataCreate(body,(nuint)body.Length);
            // The native handler owns Cache-Control:no-store. Its C API only
            // accepts the documented restrictive response-policy headers here.
            if(policy!=null){name=ExtensionHostBridge.String("Content-Security-Policy");value=ExtensionHostBridge.String(policy);headers=Marshal.AllocHGlobal(Marshal.SizeOf<Header>());Marshal.StructureToPtr(new Header{Name=name,Value=value},headers,false);}
            return complete(taskId,status,type,encoding,headers,policy==null?0u:1u,nativeBody);
        }finally{
            if(headers!=IntPtr.Zero)Marshal.FreeHGlobal(headers);if(name!=IntPtr.Zero)WK.WKRelease(name);if(value!=IntPtr.Zero)WK.WKRelease(value);
            if(nativeBody!=IntPtr.Zero)WK.WKRelease(nativeBody);WK.WKRelease(type);WK.WKRelease(encoding);
        }
    }
    [DllImport("WebKit2.dll",CallingConvention=CallingConvention.Cdecl)] private static extern IntPtr WKDataCreate(byte[] bytes,nuint length);
}

// All strings are copied synchronously from engine-created borrowed objects.
// No WK reference escapes the callback and no HTTP/referrer header is authority.
internal sealed record ExtensionResourceRequestFacts(string Url,string Method,string RequestingOrigin,string RequestingDocumentUrl,string NativeFrameId,bool IsMainFrame);
