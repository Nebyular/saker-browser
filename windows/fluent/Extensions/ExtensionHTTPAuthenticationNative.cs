using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace SakerBrowser.Extensions;

// The real UI callback identifies the target page. Ordinary renderer messages,
// public request labels and protection-space hosts never select a continuation.
internal sealed class ExtensionHTTPAuthenticationNative : IDisposable
{
    [StructLayout(LayoutKind.Sequential)] private struct Client {internal int Version;internal IntPtr Info,Callback;}
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void Challenge(IntPtr page,IntPtr json,IntPtr info);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] [return:MarshalAs(UnmanagedType.I1)] private delegate bool SetClient(IntPtr page,IntPtr client);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] [return:MarshalAs(UnmanagedType.I1)] private delegate bool CompleteChallenge(IntPtr page,ulong task,uint disposition,IntPtr credential);
    private readonly SetClient setClient;
    private readonly CompleteChallenge complete;
    private readonly Challenge callback;
    private readonly Action<IntPtr,JsonElement> deliver;
    private readonly HashSet<IntPtr> pages=[];
    private bool disposed;
    private ExtensionHTTPAuthenticationNative(IntPtr module,Action<IntPtr,JsonElement> deliver)
    {
        if(Marshal.SizeOf<Client>()!=24)throw new NotSupportedException("HTTP authentication client ABI differs.");
        this.deliver=deliver;callback=Receive;
        setClient=Marshal.GetDelegateForFunctionPointer<SetClient>(NativeLibrary.GetExport(module,"WKPageSetExtensionHTTPAuthenticationClientV1"));
        complete=Marshal.GetDelegateForFunctionPointer<CompleteChallenge>(NativeLibrary.GetExport(module,"WKPageCompleteExtensionHTTPAuthenticationV1"));
    }
    internal static ExtensionHTTPAuthenticationNative? TryCreate(IntPtr module,Action<IntPtr,JsonElement> deliver)
        =>module!=IntPtr.Zero && NativeLibrary.TryGetExport(module,"WKPageSetExtensionHTTPAuthenticationClientV1",out _) && NativeLibrary.TryGetExport(module,"WKPageCompleteExtensionHTTPAuthenticationV1",out _)?new(module,deliver):null;
    internal bool Contains(IntPtr page)=>!disposed && pages.Contains(page);
    internal bool Attach(IntPtr page)
    {
        ObjectDisposedException.ThrowIf(disposed,this);if(pages.Contains(page))return true;
        var record=new Client{Version=1,Callback=Marshal.GetFunctionPointerForDelegate(callback)};
        var pointer=Marshal.AllocHGlobal(Marshal.SizeOf<Client>());
        try{Marshal.StructureToPtr(record,pointer,false);if(!setClient(page,pointer))return false;pages.Add(page);return true;}finally{Marshal.FreeHGlobal(pointer);}
    }
    internal void Detach(IntPtr page){if(pages.Remove(page))setClient(page,IntPtr.Zero);}
    private void Receive(IntPtr page,IntPtr json,IntPtr info)
    {
        try{
            if(!Contains(page))return;
            if(WK.WKStringGetMaximumUTF8CStringSize(json).ToUInt64()>4*1024*1024+1)return;
            var text=WK.BorrowedString(json);if(Encoding.UTF8.GetByteCount(text)>1024*1024)return;
            using var parsed=JsonDocument.Parse(text,new JsonDocumentOptions{MaxDepth=32});
            deliver(page,parsed.RootElement.Clone());
        }catch{/* Independent UI/Net deadlines fall back; never log auth metadata. */}
    }
    internal bool Complete(IntPtr page,ulong task,uint disposition,string? username=null,string? password=null)
    {
        if(!Contains(page))return false;
        IntPtr user=IntPtr.Zero,secret=IntPtr.Zero,credential=IntPtr.Zero;
        try{
            if(disposition==2){
                ValidateCredential(username,password);
                user=ExtensionHostBridge.String(username!);secret=ExtensionHostBridge.String(password!);
                credential=AuthWK.WKCredentialCreate(user,secret,0); // Never persist.
                if(credential==IntPtr.Zero)throw new InvalidOperationException("Native authentication credential allocation failed.");
            }
            var accepted=complete(page,task,disposition,credential);
            if(!accepted && disposition!=0)complete(page,task,0,IntPtr.Zero);
            return accepted;
        }finally{if(credential!=IntPtr.Zero)WK.WKRelease(credential);if(secret!=IntPtr.Zero)WK.WKRelease(secret);if(user!=IntPtr.Zero)WK.WKRelease(user);}
    }
    internal static void ValidateCredential(string? username,string? password)
        =>ExtensionHTTPAuthenticationPolicy.Validate(username,password);
    public void Dispose(){if(disposed)return;foreach(var page in pages.ToArray())Detach(page);disposed=true;GC.KeepAlive(callback);}
}
