using System.Runtime.InteropServices;

namespace SakerBrowser;

// The native production client owns WebCore authorization and pending completion
// handlers. This scalar ABI only negotiates browser-owned window presentation.
internal sealed class DOMFullscreenNative
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void Notify(IntPtr page,ulong session,ulong transition,uint phase,IntPtr context);
    [StructLayout(LayoutKind.Sequential)] internal struct Client
    {
        internal uint Version,Size;
        internal IntPtr Context,Notification;
    }
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] [return:MarshalAs(UnmanagedType.I1)]
    private delegate bool SetClient(IntPtr page,IntPtr client);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] [return:MarshalAs(UnmanagedType.I1)]
    private delegate bool CompleteTransition(IntPtr page,ulong transition,[MarshalAs(UnmanagedType.I1)]bool succeeded);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void SetEnabled(IntPtr preferences,[MarshalAs(UnmanagedType.I1)]bool enabled);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void ExitFullscreen(IntPtr page);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] [return:MarshalAs(UnmanagedType.I1)]
    private delegate bool GetEnabled(IntPtr preferences);
    // Optional observation only: this export is not a new admission condition.
    private GetEnabled? diagnosticGetEnabled;
    private readonly SetClient setClient;
    private readonly CompleteTransition complete;
    private readonly SetEnabled setEnabled;
    private readonly ExitFullscreen exit;
    private DOMFullscreenNative(IntPtr[] addresses)
    {
        ValidateLayout();
        setClient=Marshal.GetDelegateForFunctionPointer<SetClient>(addresses[0]);
        complete=Marshal.GetDelegateForFunctionPointer<CompleteTransition>(addresses[1]);
        setEnabled=Marshal.GetDelegateForFunctionPointer<SetEnabled>(addresses[2]);
        exit=Marshal.GetDelegateForFunctionPointer<ExitFullscreen>(addresses[3]);
    }
    internal static void ValidateLayout()
    {
        if(IntPtr.Size!=8 || Marshal.SizeOf<Client>()!=24 || Marshal.OffsetOf<Client>(nameof(Client.Version)).ToInt32()!=0
            || Marshal.OffsetOf<Client>(nameof(Client.Size)).ToInt32()!=4 || Marshal.OffsetOf<Client>(nameof(Client.Context)).ToInt32()!=8
            || Marshal.OffsetOf<Client>(nameof(Client.Notification)).ToInt32()!=16)
            throw new PlatformNotSupportedException("Website fullscreen requires the reviewed x64 client layout.");
    }
    internal static DOMFullscreenNative? TryCreate(IntPtr module)
    {
        if(module==IntPtr.Zero)return null;
        string[] names=["WKPageSetDOMFullscreenClientV1","WKPageCompleteDOMFullscreenTransitionV1","WKPreferencesSetFullScreenEnabled","WKPageRequestExitFullScreen"];
        var addresses=new IntPtr[names.Length];
        for(int i=0;i<names.Length;i++)if(!NativeLibrary.TryGetExport(module,names[i],out addresses[i]))return null;
        var result=new DOMFullscreenNative(addresses);
        try{
            if(NativeLibrary.TryGetExport(module,"WKPreferencesGetFullScreenEnabled",out var getter))
                result.diagnosticGetEnabled=Marshal.GetDelegateForFunctionPointer<GetEnabled>(getter);
        }catch{} // Diagnostics must not turn successful client admission into failure.
        return result;
    }
    internal bool Attach(IntPtr page,Notify notify)
    {
        var client=new Client{Version=1,Size=24,Notification=Marshal.GetFunctionPointerForDelegate(notify)};
        var memory=Marshal.AllocHGlobal(24);
        try{Marshal.StructureToPtr(client,memory,false);return setClient(page,memory);}
        finally{Marshal.FreeHGlobal(memory);GC.KeepAlive(notify);}
    }
    // The caller must retain its delegate until this returns true. Native clear
    // invalidates queued notifications, then synchronously sends its final Reset.
    internal bool Detach(IntPtr page)=>setClient(page,IntPtr.Zero);
    internal bool Complete(IntPtr page,ulong transition,bool succeeded)=>complete(page,transition,succeeded);
    internal void Enable(IntPtr preferences,bool enabled)=>setEnabled(preferences,enabled);
    internal bool? ReadEnabledForDiagnostic(IntPtr preferences)
    {
        try{return preferences==IntPtr.Zero?null:diagnosticGetEnabled?.Invoke(preferences);}
        catch{return null;}
    }
    internal void RequestExit(IntPtr page)=>exit(page);
}
