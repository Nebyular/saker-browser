using System.Runtime.InteropServices;
using System.Text;

namespace SakerBrowser;

internal sealed partial class WebKitHost
{
    // This existing WebKit callback is process-wide. Native module selection is
    // also fixed for this process; root the delegate until process exit and do
    // not clear it during an individual window/owner's ordinary disposal.
    private static readonly object invalidMessageDiagnosticGate=new();
    private static readonly NativeInvalidMessageCallback invalidMessageDiagnosticCallback=NativeInvalidMessageReceived;
    private static bool invalidMessageDiagnosticInstalled;
    private static int invalidMessageDiagnosticCount;
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void NativeInvalidMessageCallback(IntPtr borrowedMessageName);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void SetNativeInvalidMessageCallback(NativeInvalidMessageCallback callback);

    private static void InstallNativeInvalidMessageDiagnostics()
    {
        lock(invalidMessageDiagnosticGate){
            if(invalidMessageDiagnosticInstalled)return;
            if(nativeModule==IntPtr.Zero || !NativeLibrary.TryGetExport(nativeModule,"WKContextSetInvalidMessageFunction",out var address))
                throw new NotSupportedException("The existing native invalid-message diagnostic API is unavailable.");
            var setter=Marshal.GetDelegateForFunctionPointer<SetNativeInvalidMessageCallback>(address);
            setter(invalidMessageDiagnosticCallback);
            invalidMessageDiagnosticInstalled=true;
            Log.Write("NATIVE_INVALID_MESSAGE_DIAGNOSTIC installed process-wide; static message names only");
        }
    }
    private static void NativeInvalidMessageReceived(IntPtr borrowedMessageName)
    {
        if(Interlocked.Increment(ref invalidMessageDiagnosticCount)>16)return;
        var name="omitted";var retained=IntPtr.Zero;
        try{
            if(borrowedMessageName!=IntPtr.Zero){
                retained=WK.WKRetain(borrowedMessageName);
                if(retained!=IntPtr.Zero){
                    // WK reports up to three UTF-8 bytes per source character.
                    // Bound allocation before copying and accept only the actual
                    // ASCII enum-description alphabet, never arbitrary content.
                    var capacity=WK.WKStringGetMaximumUTF8CStringSize(retained).ToUInt64();
                    if(capacity is >=2 and <=769){
                        var bytes=new byte[(int)capacity];
                        var written=WK.WKStringGetUTF8CString(retained,bytes,(UIntPtr)capacity).ToUInt64();
                        if(written is >=2 and <=257 && written<=capacity && bytes[(int)written-1]==0){
                            var allowed=true;
                            for(var index=0;index<(int)written-1;index++){
                                if(bytes[index] is not (>= (byte)'A' and <= (byte)'Z') and not (>= (byte)'a' and <= (byte)'z') and not (>= (byte)'0' and <= (byte)'9') and not (byte)'_' and not (byte)':'){allowed=false;break;}
                            }
                            if(allowed)name=Encoding.ASCII.GetString(bytes,0,(int)written-1);
                        }
                    }
                }
            }
        }catch{/* No exception text or payload may cross this native callback. */}
        finally{if(retained!=IntPtr.Zero)try{WK.WKRelease(retained);}catch{}}
        try{Log.Write("NATIVE_INVALID_MESSAGE "+name);}catch{/* Best effort only: native rejection/termination continues unchanged. */}
    }
}
