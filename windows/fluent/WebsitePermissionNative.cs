using System.Runtime.InteropServices;

namespace SakerBrowser;

internal static class WebsitePermissionNative
{
    private const string Library="WebKit2.dll";
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate void LocationPermission(IntPtr page,IntPtr frame,IntPtr origin,IntPtr request,IntPtr context);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate void NotificationPermission(IntPtr page,IntPtr origin,IntPtr request,IntPtr context);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate void UserMediaPermission(IntPtr page,IntPtr frame,IntPtr documentOrigin,IntPtr topOrigin,IntPtr request,IntPtr context);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] internal static extern void WKGeolocationPermissionRequestAllow(IntPtr request);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] internal static extern void WKGeolocationPermissionRequestDeny(IntPtr request);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] internal static extern void WKNotificationPermissionRequestAllow(IntPtr request);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] internal static extern void WKNotificationPermissionRequestDeny(IntPtr request);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] internal static extern void WKUserMediaPermissionRequestDeny(IntPtr request,uint reason);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] internal static extern IntPtr WKContextGetGeolocationManager(IntPtr context);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] internal static extern IntPtr WKContextGetNotificationManager(IntPtr context);
    [StructLayout(LayoutKind.Sequential)] internal struct LocationProvider {internal int Version;internal IntPtr Info,Start,Stop,HighAccuracy;}
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate void LocationSignal(IntPtr manager,IntPtr context);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate void LocationAccuracy(IntPtr manager,[MarshalAs(UnmanagedType.I1)]bool enabled,IntPtr context);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] internal static extern void WKGeolocationManagerSetProvider(IntPtr manager,ref LocationProvider provider);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] internal static extern IntPtr WKGeolocationPositionCreate(double timestamp,double latitude,double longitude,double accuracy);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] internal static extern void WKGeolocationManagerProviderDidChangePosition(IntPtr manager,IntPtr position);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] internal static extern void WKGeolocationManagerProviderDidFailToDeterminePosition(IntPtr manager);
    [StructLayout(LayoutKind.Sequential)] internal struct NotificationProvider {internal int Version;internal IntPtr Info,Show,Cancel,Destroyed,AddManager,RemoveManager,Permissions,Clear;}
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate void NotificationShow(IntPtr page,IntPtr notification,IntPtr context);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate void NotificationSignal(IntPtr notification,IntPtr context);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate void NotificationClear(IntPtr ids,IntPtr context);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate IntPtr NotificationPermissions(IntPtr context);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] internal static extern void WKNotificationManagerSetProvider(IntPtr manager,ref NotificationProvider provider);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] internal static extern ulong WKNotificationGetID(IntPtr notification);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] internal static extern IntPtr WKNotificationGetSecurityOrigin(IntPtr notification);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] internal static extern IntPtr WKNotificationCopyTitle(IntPtr notification);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] internal static extern IntPtr WKNotificationCopyBody(IntPtr notification);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] [return:MarshalAs(UnmanagedType.I1)] internal static extern bool WKNotificationGetIsPersistent(IntPtr notification);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] internal static extern void WKNotificationManagerProviderDidShowNotification(IntPtr manager,ulong id);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] internal static extern void WKNotificationManagerProviderDidClickNotification(IntPtr manager,ulong id);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] internal static extern void WKNotificationManagerProviderDidCloseNotifications(IntPtr manager,IntPtr ids);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] internal static extern void WKNotificationManagerProviderDidUpdateNotificationPolicy(IntPtr manager,IntPtr origin,[MarshalAs(UnmanagedType.I1)]bool allowed);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] internal static extern void WKNotificationManagerProviderDidRemoveNotificationPolicies(IntPtr manager,IntPtr origins);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] internal static extern IntPtr WKSecurityOriginCreateFromString(IntPtr origin);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] internal static extern IntPtr WKUInt64Create(ulong value);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] internal static extern ulong WKUInt64GetValue(IntPtr value);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] internal static extern IntPtr WKBooleanCreate([MarshalAs(UnmanagedType.I1)]bool value);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] internal static extern void WKPageClearNotificationPermissionState(IntPtr page);
}
