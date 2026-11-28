using System.Runtime.InteropServices;

namespace SakerBrowser;

internal static class AuthWK
{
    private const string Dll="WebKit2.dll";
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate void Challenge(IntPtr page,IntPtr challenge,IntPtr info);
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] internal static extern IntPtr WKAuthenticationChallengeGetDecisionListener(IntPtr challenge);
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] internal static extern IntPtr WKAuthenticationChallengeGetProtectionSpace(IntPtr challenge);
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] internal static extern int WKAuthenticationChallengeGetPreviousFailureCount(IntPtr challenge);
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] internal static extern IntPtr WKProtectionSpaceCopyHost(IntPtr space);
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] internal static extern IntPtr WKProtectionSpaceCopyRealm(IntPtr space);
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] internal static extern int WKProtectionSpaceGetPort(IntPtr space);
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] internal static extern uint WKProtectionSpaceGetAuthenticationScheme(IntPtr space);
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] [return:MarshalAs(UnmanagedType.I1)] internal static extern bool WKProtectionSpaceGetIsProxy(IntPtr space);
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] [return:MarshalAs(UnmanagedType.I1)] internal static extern bool WKProtectionSpaceGetReceivesCredentialSecurely(IntPtr space);
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] internal static extern IntPtr WKCredentialCreate(IntPtr user,IntPtr password,uint persistence);
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] internal static extern void WKAuthenticationDecisionListenerUseCredential(IntPtr listener,IntPtr credential);
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] internal static extern void WKAuthenticationDecisionListenerCancel(IntPtr listener);
}
