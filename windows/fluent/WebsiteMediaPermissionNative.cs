using System.Runtime.InteropServices;

namespace SakerBrowser;

[Flags] internal enum WebsiteMediaKind:uint {None=0,Camera=1,Microphone=2}

// Optional calls bind only the already-admitted engine module. Export presence
// is not readiness: each prompt/grant repeats the real per-page route mask and
// native pending-request/current-Document join. Missing proof fails closed.
internal sealed class WebsiteMediaPermissionNative
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate uint Capabilities(IntPtr page);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] [return:MarshalAs(UnmanagedType.I1)] private delegate bool RequestCurrent(IntPtr page,IntPtr frame,IntPtr request);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] [return:MarshalAs(UnmanagedType.I1)] private delegate bool Requires(IntPtr request);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr Object(IntPtr value);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void ReleaseObject(IntPtr value);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate UIntPtr Size(IntPtr value);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr Item(IntPtr array,UIntPtr index);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate UIntPtr TypeOf(IntPtr value);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate UIntPtr TypeID();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void Allow(IntPtr request,IntPtr audio,IntPtr video);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void Deny(IntPtr request,uint reason);
    private readonly Capabilities capabilities;
    private readonly RequestCurrent current;
    private readonly Requires camera,microphone,display;
    private readonly Object audio,video,retain;
    private readonly ReleaseObject release;
    private readonly Size count,stringLength;
    private readonly Item item;
    private readonly TypeOf typeOf;
    private readonly TypeID stringType;
    private readonly Allow allow;
    private readonly Deny deny;
    private static readonly string[] Exports=["WKPageGetBrowserMediaCaptureCapabilitiesV1","WKPageIsBrowserMediaPermissionRequestCurrentV1","WKUserMediaPermissionRequestRequiresCameraCapture","WKUserMediaPermissionRequestRequiresMicrophoneCapture","WKUserMediaPermissionRequestRequiresDisplayCapture","WKUserMediaPermissionRequestAudioDeviceUIDs","WKUserMediaPermissionRequestVideoDeviceUIDs","WKRetain","WKRelease","WKArrayGetSize","WKArrayGetItemAtIndex","WKStringGetLength","WKGetTypeID","WKStringGetTypeID","WKUserMediaPermissionRequestAllow","WKUserMediaPermissionRequestDeny"];
    private WebsiteMediaPermissionNative(IntPtr module)
    {
        T Get<T>(string name)where T:Delegate=>Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(module,name));
        capabilities=Get<Capabilities>(Exports[0]);current=Get<RequestCurrent>(Exports[1]);camera=Get<Requires>(Exports[2]);microphone=Get<Requires>(Exports[3]);display=Get<Requires>(Exports[4]);
        audio=Get<Object>(Exports[5]);video=Get<Object>(Exports[6]);retain=Get<Object>(Exports[7]);release=Get<ReleaseObject>(Exports[8]);count=Get<Size>(Exports[9]);item=Get<Item>(Exports[10]);stringLength=Get<Size>(Exports[11]);typeOf=Get<TypeOf>(Exports[12]);stringType=Get<TypeID>(Exports[13]);allow=Get<Allow>(Exports[14]);deny=Get<Deny>(Exports[15]);
    }
    internal static WebsiteMediaPermissionNative? TryCreate(IntPtr module)=>module!=IntPtr.Zero && RuntimeInformation.ProcessArchitecture==Architecture.X64
        && Exports.All(name=>NativeLibrary.TryGetExport(module,name,out _))?new(module):null;
    internal bool Current(IntPtr page,IntPtr frame,IntPtr request,WebsiteMediaKind kinds)
    {
        if(page==IntPtr.Zero || frame==IntPtr.Zero || request==IntPtr.Zero || kinds==WebsiteMediaKind.None)return false;
        uint actual=capabilities(page),required=(uint)kinds;
        return (actual&~15u)==0 && (actual&required)==required && current(page,frame,request);
    }
    internal WebsiteMediaKind Kinds(IntPtr request,out bool requiresDisplay)
    {requiresDisplay=display(request);return (camera(request)?WebsiteMediaKind.Camera:WebsiteMediaKind.None)|(microphone(request)?WebsiteMediaKind.Microphone:WebsiteMediaKind.None);}
    internal IntPtr Retain(IntPtr value)
    {if(value==IntPtr.Zero || retain(value)!=value)throw new InvalidOperationException("A real native media object could not be retained.");return value;}
    internal void Release(IntPtr value){if(value!=IntPtr.Zero)release(value);}
    internal void DenyRequest(IntPtr request){if(request!=IntPtr.Zero)deny(request,5);}
    internal void AllowRequest(IntPtr request,Choices choices)=>allow(request,choices.Audio,choices.Video);
    internal sealed class Choices(WebsiteMediaPermissionNative owner,WebsiteMediaKind kinds):IDisposable
    {
        internal readonly WebsiteMediaKind Kinds=kinds;
        internal IntPtr Audio,Video;
        public void Dispose(){owner.Release(Interlocked.Exchange(ref Audio,IntPtr.Zero));owner.Release(Interlocked.Exchange(ref Video,IntPtr.Zero));}
    }
    private IntPtr FirstCandidate(IntPtr array)
    {
        if(array==IntPtr.Zero)throw new InvalidDataException("Native media candidates are unavailable.");
        var size=count(array).ToUInt64();if(size is 0 or >256)throw new InvalidDataException("Native media candidate count is unavailable or exceeds its bound.");
        // Keep the backend's eligible-constraint order. Microphone selection
        // ranks communications-default first; camera is first eligible, not a
        // claimed Windows default. IDs never become UI/log/renderer data.
        var selected=item(array,UIntPtr.Zero);
        if(selected==IntPtr.Zero || typeOf(selected)!=stringType() || stringLength(selected).ToUInt64() is 0 or >4096)throw new InvalidDataException("Native media candidate is invalid.");
        return Retain(selected);
    }
    internal Choices Select(IntPtr request,WebsiteMediaKind kinds)
    {
        var result=new Choices(this,kinds);IntPtr audioArray=IntPtr.Zero,videoArray=IntPtr.Zero;
        try{
            if((kinds&WebsiteMediaKind.Microphone)!=0){audioArray=audio(request);result.Audio=FirstCandidate(audioArray);}
            if((kinds&WebsiteMediaKind.Camera)!=0){videoArray=video(request);result.Video=FirstCandidate(videoArray);}
            return result;
        }catch{result.Dispose();throw;}
        finally{Release(videoArray);Release(audioArray);} // These C getters return owned arrays.
    }
}
