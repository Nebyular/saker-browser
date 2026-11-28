using System.Runtime.InteropServices;

namespace SakerBrowser;

// Browser-owned V1 presentation, separate from the website PiP API. The native
// UI process validates the real page/frame/Document and owns all surface sizes.
internal sealed class PictureInPictureNative
{
    internal const int Width=1280,Height=720,Bytes=Width*Height*4;
    internal const uint Paused=1,Muted=2,Ended=4,Seekable=8;
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate void Eligibility(IntPtr page,ulong candidate,uint width,uint height,uint flags,IntPtr context);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate void Frame(IntPtr page,ulong session,IntPtr pixels,UIntPtr bytes,double currentTime,double duration,uint flags,IntPtr context);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate void Closed(IntPtr page,ulong session,IntPtr context);
    [StructLayout(LayoutKind.Sequential)] internal struct Client
    {
        internal uint Size,Version;
        internal IntPtr Context,EligibilityChanged,FrameReady,Closed;
    }
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] [return:MarshalAs(UnmanagedType.I1)] private delegate bool SetClient(IntPtr page,IntPtr client);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate ulong Open(IntPtr page,ulong candidate);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] [return:MarshalAs(UnmanagedType.I1)] private delegate bool RequestFrame(IntPtr page,ulong session);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] [return:MarshalAs(UnmanagedType.I1)] private delegate bool Command(IntPtr page,ulong session,uint command,double value);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void Close(IntPtr page,ulong session);
    private readonly SetClient setClient;
    private readonly Open open;
    private readonly RequestFrame request;
    private readonly Command command;
    private readonly Close close;
    private PictureInPictureNative(IntPtr[] exports)
    {
        setClient=Marshal.GetDelegateForFunctionPointer<SetClient>(exports[0]);open=Marshal.GetDelegateForFunctionPointer<Open>(exports[1]);
        request=Marshal.GetDelegateForFunctionPointer<RequestFrame>(exports[2]);command=Marshal.GetDelegateForFunctionPointer<Command>(exports[3]);close=Marshal.GetDelegateForFunctionPointer<Close>(exports[4]);
        if(Marshal.SizeOf<Client>()!=40 || Marshal.OffsetOf<Client>(nameof(Client.FrameReady)).ToInt32()!=24)throw new PlatformNotSupportedException("Picture-in-picture requires the reviewed x64 layout.");
    }
    internal static PictureInPictureNative? TryCreate(IntPtr module)
    {
        if(module==IntPtr.Zero)return null;
        string[] names=["WKPageSetBrowserPictureInPictureClientV1","WKPageOpenBrowserPictureInPictureV1","WKPageRequestBrowserPictureInPictureFrameV1","WKPageCommandBrowserPictureInPictureV1","WKPageCloseBrowserPictureInPictureV1"];
        var addresses=new IntPtr[names.Length];for(int i=0;i<names.Length;i++)if(!NativeLibrary.TryGetExport(module,names[i],out addresses[i]))return null;
        return new(addresses);
    }
    internal bool Attach(IntPtr page,Eligibility eligibility,Frame frame,Closed ended)
    {
        var client=new Client {Size=40,Version=1,EligibilityChanged=Marshal.GetFunctionPointerForDelegate(eligibility),FrameReady=Marshal.GetFunctionPointerForDelegate(frame),Closed=Marshal.GetFunctionPointerForDelegate(ended)};
        var memory=Marshal.AllocHGlobal(40);
        try{Marshal.StructureToPtr(client,memory,false);return setClient(page,memory);}finally{Marshal.FreeHGlobal(memory);}
    }
    internal void Detach(IntPtr page)
    {if(!setClient(page,IntPtr.Zero))throw new InvalidOperationException("Picture-in-picture callbacks could not be retired.");}
    internal ulong Start(IntPtr page,ulong candidate)=>open(page,candidate);
    internal bool Pull(IntPtr page,ulong session)=>request(page,session);
    internal bool Send(IntPtr page,ulong session,uint action,double value)=>command(page,session,action,value);
    internal void End(IntPtr page,ulong session)=>close(page,session);
}
