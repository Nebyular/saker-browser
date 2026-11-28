using System.Runtime.InteropServices;

namespace SakerBrowser.Extensions;

// The pure native parser supplies a policy answer, never owner/network authority.
// The caller remains on the UI thread and proves the real current endpoint and
// host permission independently for every destination/redirect hop.
internal sealed class ExtensionConnectPolicyNative
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    [return:MarshalAs(UnmanagedType.I1)]
    private delegate bool Check(IntPtr policy,IntPtr document,IntPtr destination,[MarshalAs(UnmanagedType.I1)]bool redirected);
    private readonly Check check;
    private ExtensionConnectPolicyNative(IntPtr function)=>check=Marshal.GetDelegateForFunctionPointer<Check>(function);
    internal static ExtensionConnectPolicyNative? TryCreate(IntPtr admittedModule)
        =>admittedModule!=IntPtr.Zero && NativeLibrary.TryGetExport(admittedModule,"WKCheckExtensionConnectPolicyV1",out var function)?new(function):null;
    internal bool Allows(string policy,string actualOwnedDocument,Uri destination,bool redirected)
    {
        IntPtr policyRef=IntPtr.Zero,documentRef=IntPtr.Zero,destinationRef=IntPtr.Zero;
        try{
            policyRef=ExtensionHostBridge.String(policy);documentRef=ExtensionHostBridge.String(actualOwnedDocument);destinationRef=ExtensionHostBridge.String(destination.AbsoluteUri);
            return check(policyRef,documentRef,destinationRef,redirected);
        }finally{if(destinationRef!=IntPtr.Zero)WK.WKRelease(destinationRef);if(documentRef!=IntPtr.Zero)WK.WKRelease(documentRef);if(policyRef!=IntPtr.Zero)WK.WKRelease(policyRef);}
    }
}
