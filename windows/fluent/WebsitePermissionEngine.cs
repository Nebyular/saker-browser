using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Windows.Devices.Geolocation;

namespace SakerBrowser;

internal sealed class WebsitePermissionRequest
{
    private IntPtr listener;
    private readonly Action<WebsitePermissionRequest,bool> completed;
    private readonly int thread=Environment.CurrentManagedThreadId;
    internal EngineTab Tab {get;}
    internal long Generation {get;}
    internal WebsiteCapability Capability {get;}
    internal string Origin {get;}
    internal bool IsCompleted=>listener==IntPtr.Zero;
    internal Action? CancelPrompt;
    internal WebsitePermissionRequest(EngineTab tab,WebsiteCapability capability,string origin,IntPtr request,Action<WebsitePermissionRequest,bool> completed)
    {Tab=tab;Generation=tab.DocumentGeneration;Capability=capability;Origin=origin;listener=WK.WKRetain(request);this.completed=completed;}
    internal bool Current=>!Tab.Closed && !Tab.RendererTerminated && !Tab.CloseNegotiationPending && Tab.Page!=IntPtr.Zero && Tab.DocumentGeneration==Generation && WebsitePermissionStore.OriginFromUrl(Tab.Committed)==Origin;
    internal void Complete(bool allowed)
    {
        if(Environment.CurrentManagedThreadId!=thread)throw new InvalidOperationException("Website permissions must complete on their native UI thread.");
        var owned=Interlocked.Exchange(ref listener,IntPtr.Zero);if(owned==IntPtr.Zero)return;
        allowed&=Current;
        try {
            if(Capability==WebsiteCapability.Location){if(allowed)WebsitePermissionNative.WKGeolocationPermissionRequestAllow(owned);else WebsitePermissionNative.WKGeolocationPermissionRequestDeny(owned);}
            else {if(allowed)WebsitePermissionNative.WKNotificationPermissionRequestAllow(owned);else WebsitePermissionNative.WKNotificationPermissionRequestDeny(owned);}
        }finally{WK.WKRelease(owned);completed(this,allowed);if(!allowed)CancelPrompt?.Invoke();}
    }
}

internal sealed record WebsiteNotificationView(ulong Id,EngineTab Tab,long Generation,string Origin,string Title,string Body);
internal sealed partial class EngineTab
{
    internal WebsitePermissionNative.LocationPermission? WebsiteLocationPermission;
    internal WebsitePermissionNative.NotificationPermission? WebsiteNotificationPermission;
    internal WebsitePermissionNative.UserMediaPermission? WebsiteUserMediaPermission;
    internal int WebsitePromptCount;
}

internal sealed partial class WebKitHost
{
    private WebsitePermissionStore? websitePermissions;
    private readonly HashSet<WebsitePermissionRequest> websitePermissionRequests=[];
    private readonly Dictionary<ulong,WebsiteNotificationView> websiteNotifications=[];
    private readonly HashSet<(EngineTab Tab,string Origin,WebsiteCapability Capability)> websiteGrantedDocuments=[];
    // Both sets describe the document a tab shows. That document stays alive until
    // another one commits, so a navigation that only starts must not clear them.
    private readonly HashSet<EngineTab> websiteRevokedLocationDocuments=[];
    private bool websiteLocationRequested;
    private IntPtr websiteNotificationManager,websiteLocationManager;
    private WebsitePermissionNative.NotificationShow? websiteShow;
    private WebsitePermissionNative.NotificationSignal? websiteCancel,websiteDestroyed;
    private WebsitePermissionNative.NotificationClear? websiteClear;
    private WebsitePermissionNative.NotificationPermissions? websitePermissionSnapshot;
    private WebsitePermissionNative.LocationSignal? websiteLocationStart,websiteLocationStop;
    private WebsitePermissionNative.LocationAccuracy? websiteLocationAccuracy;
    private Geolocator? websiteGeolocator;
    private DispatcherQueue? websiteDispatcher;
    private long websiteLocationGeneration;
    private bool websiteHighAccuracy;
    internal Action<WebsitePermissionRequest>? WebsitePermissionRequested;
    internal Action<WebsiteNotificationView>? WebsiteNotificationShown;
    internal Action<ulong>? WebsiteNotificationRemoved;
    internal bool WebsitePermissionsAvailable=>websitePermissions?.Available==true;
    internal void ConfigureWebsitePermissions(WebsitePermissionStore? permissions)
    {
        websitePermissions=permissions;websiteDispatcher=DispatcherQueue.GetForCurrentThread();
        if(permissions==null)return;
        websiteNotificationManager=WebsitePermissionNative.WKContextGetNotificationManager(context);
        websiteLocationManager=WebsitePermissionNative.WKContextGetGeolocationManager(context);
        websiteShow=(page,notification,_)=>ReceiveWebsiteNotification(page,notification);
        websiteCancel=(notification,_)=>RemoveWebsiteNotification(WebsitePermissionNative.WKNotificationGetID(notification),true);
        websiteDestroyed=(notification,_)=>RemoveWebsiteNotification(WebsitePermissionNative.WKNotificationGetID(notification),false);
        websiteClear=(ids,_)=>{for(ulong i=0;i<PageToolsNative.WKArrayGetSize(ids).ToUInt64();i++)RemoveWebsiteNotification(WebsitePermissionNative.WKUInt64GetValue(PageToolsNative.WKArrayGetItemAtIndex(ids,(UIntPtr)i)),false);};
        // Seed actual native Notification.permission state from this profile's
        // saved exact-origin decisions. The dictionary owns all copied values;
        // callback-borrowed handles never cross an await or a new process.
        websitePermissionSnapshot=_=>CopyWebsiteNotificationPermissions();
        var notificationProvider=new WebsitePermissionNative.NotificationProvider{Version=0,Show=Marshal.GetFunctionPointerForDelegate(websiteShow),Cancel=Marshal.GetFunctionPointerForDelegate(websiteCancel),Destroyed=Marshal.GetFunctionPointerForDelegate(websiteDestroyed),Permissions=Marshal.GetFunctionPointerForDelegate(websitePermissionSnapshot),Clear=Marshal.GetFunctionPointerForDelegate(websiteClear)};
        WebsitePermissionNative.WKNotificationManagerSetProvider(websiteNotificationManager,ref notificationProvider);
        websiteLocationStart=(_,_)=>{websiteLocationRequested=true;StartWebsiteLocation();};websiteLocationStop=(_,_)=>{websiteLocationRequested=false;StopWebsiteLocation();};
        websiteLocationAccuracy=(_,high,_)=>{websiteHighAccuracy=high;if(websiteGeolocator!=null)websiteGeolocator.DesiredAccuracy=high?PositionAccuracy.High:PositionAccuracy.Default;};
        var locationProvider=new WebsitePermissionNative.LocationProvider{Version=1,Start=Marshal.GetFunctionPointerForDelegate(websiteLocationStart),Stop=Marshal.GetFunctionPointerForDelegate(websiteLocationStop),HighAccuracy=Marshal.GetFunctionPointerForDelegate(websiteLocationAccuracy)};
        WebsitePermissionNative.WKGeolocationManagerSetProvider(websiteLocationManager,ref locationProvider);
    }
    private IntPtr CopyWebsiteNotificationPermissions()
    {
        var rows=websitePermissions?.NotificationSnapshot()??[];if(rows.Length==0)return WK.WKDictionaryCreate(IntPtr.Zero,IntPtr.Zero,UIntPtr.Zero);
        var keys=Marshal.AllocHGlobal(rows.Length*IntPtr.Size);var values=Marshal.AllocHGlobal(rows.Length*IntPtr.Size);var owned=new List<IntPtr>(rows.Length*2);
        try {
            for(var index=0;index<rows.Length;index++){
                var key=WK.WKStringCreateWithUTF8CString(System.Text.Encoding.UTF8.GetBytes(rows[index].Origin+"\0"));owned.Add(key);Marshal.WriteIntPtr(keys,index*IntPtr.Size,key);
                var value=WebsitePermissionNative.WKBooleanCreate(rows[index].Allowed);owned.Add(value);Marshal.WriteIntPtr(values,index*IntPtr.Size,value);
            }
            return WK.WKDictionaryCreate(keys,values,(UIntPtr)rows.Length);
        }catch{Log.Write("Website notification permission snapshot failed");return WK.WKDictionaryCreate(IntPtr.Zero,IntPtr.Zero,UIntPtr.Zero);}
        finally{foreach(var value in owned)WK.WKRelease(value);Marshal.FreeHGlobal(values);Marshal.FreeHGlobal(keys);}
    }
    private void AttachWebsitePermissionClients(EngineTab tab,IntPtr[] pointers)
    {
        tab.WebsiteLocationPermission=(page,frame,origin,request,_)=>ReceiveWebsitePermission(tab,page,frame,origin,request,WebsiteCapability.Location);
        tab.WebsiteNotificationPermission=(page,origin,request,_)=>ReceiveWebsitePermission(tab,page,IntPtr.Zero,origin,request,WebsiteCapability.Notifications);
        // Missing real per-page capture/current-request proof still denies.
        // Global capability labels remain unavailable until backend adoption.
        tab.WebsiteUserMediaPermission=(page,frame,documentOrigin,topOrigin,request,_)=>ReceiveWebsiteMediaPermission(tab,page,frame,documentOrigin,topOrigin,request);
        pointers[29]=Marshal.GetFunctionPointerForDelegate(tab.WebsiteLocationPermission);
        pointers[41]=Marshal.GetFunctionPointerForDelegate(tab.WebsiteNotificationPermission);
        pointers[51]=Marshal.GetFunctionPointerForDelegate(tab.WebsiteUserMediaPermission);
    }
    private void ReceiveWebsitePermission(EngineTab tab,IntPtr page,IntPtr frame,IntPtr nativeOrigin,IntPtr listener,WebsiteCapability capability)
    {
        WebsitePermissionRequest? request=null;
        try {
            var origin=WebsitePermissionStore.NormalizeOrigin(WK.TakeString(WK.WKSecurityOriginCopyToString(nativeOrigin)));
            // Top-level-only permission scope is deliberate. The V7 notification
            // callback has no frame identity; cross-origin delegation is refused.
            var current=!disposed && !tab.Closed && !tab.RendererTerminated && !tab.IsExtensionHost && tab.Page==page && Selected==tab && !tab.Loading && !tab.CloseNegotiationPending && origin!=null && WebsitePermissionStore.IsSecureOrigin(origin) && origin==WebsitePermissionStore.OriginFromUrl(tab.Committed) && (frame==IntPtr.Zero || frame==PageToolsNative.WKPageGetMainFrame(page));
            if(!current || websitePermissions?.Available!=true || websitePermissionRequests.Count+websiteMediaRequests.Count>=16){DenyWebsitePermission(listener,capability);return;}
            var decision=websitePermissions.Get(origin!,capability);
            request=new WebsitePermissionRequest(tab,capability,origin!,listener,(value,allowed)=>{websitePermissionRequests.Remove(value);if(allowed)websiteGrantedDocuments.Add((value.Tab,value.Origin,value.Capability));});websitePermissionRequests.Add(request);
            if(decision!=WebsitePermissionDecision.Ask){request.Complete(decision==WebsitePermissionDecision.Allow);return;}
            if(tab.WebsitePromptCount++>=3 || WebsitePermissionRequested==null){request.Complete(false);return;}
            WebsitePermissionRequested(request);ExpireWebsitePermission(request);
        }catch(Exception error){Log.Write("Website permission callback: "+error.GetType().Name);if(request!=null)request.Complete(false);else DenyWebsitePermission(listener,capability);}
    }
    private static void DenyWebsitePermission(IntPtr listener,WebsiteCapability capability)
    {if(capability==WebsiteCapability.Location)WebsitePermissionNative.WKGeolocationPermissionRequestDeny(listener);else WebsitePermissionNative.WKNotificationPermissionRequestDeny(listener);}
    private async void ExpireWebsitePermission(WebsitePermissionRequest request)
    {await Task.Delay(TimeSpan.FromSeconds(45)).ConfigureAwait(false);websiteDispatcher?.TryEnqueue(()=>{if(!disposed && !request.IsCompleted)request.Complete(false);});}
    internal void ResetWebsitePermission(string origin,WebsiteCapability capability)
    {
        foreach(var request in websitePermissionRequests.Where(value=>value.Origin==origin && value.Capability==capability).ToArray())request.Complete(false);
        if(capability==WebsiteCapability.Location){
            foreach(var grant in websiteGrantedDocuments.Where(value=>value.Origin==origin && value.Capability==capability).ToArray()){websiteRevokedLocationDocuments.Add(grant.Tab);websiteGrantedDocuments.Remove(grant);}
            // The pin has no Windows per-document revoke API. Stop the shared
            // sensor and fail closed until every revoked document navigates or
            // closes, preventing another site's restart from reviving its watch.
            if(websiteRevokedLocationDocuments.Count!=0){StopWebsiteLocation();if(websiteLocationManager!=IntPtr.Zero)WebsitePermissionNative.WKGeolocationManagerProviderDidFailToDeterminePosition(websiteLocationManager);}
        }
        else if(websiteNotificationManager!=IntPtr.Zero){
            websiteGrantedDocuments.RemoveWhere(value=>value.Origin==origin && value.Capability==capability);
            WithNativeOrigin(origin,native=>{var array=PageToolsNative.WKArrayCreate(new[]{native},(UIntPtr)1);try{WebsitePermissionNative.WKNotificationManagerProviderDidRemoveNotificationPolicies(websiteNotificationManager,array);}finally{WK.WKRelease(array);}});
            foreach(var row in websiteNotifications.Values.Where(value=>value.Origin==origin).ToArray())RemoveWebsiteNotification(row.Id,true);
        }
        foreach(var tab in tabs.Where(value=>!value.Closed && !value.IsExtensionHost)){tab.WebsitePromptCount=0;WebsitePermissionNative.WKPageClearNotificationPermissionState(tab.Page);}
    }
    private static void WithNativeOrigin(string origin,Action<IntPtr> action)
    {var text=WK.WKStringCreateWithUTF8CString(System.Text.Encoding.UTF8.GetBytes(origin+"\0"));try{var native=WebsitePermissionNative.WKSecurityOriginCreateFromString(text);try{action(native);}finally{WK.WKRelease(native);}}finally{WK.WKRelease(text);}}
    private void ReceiveWebsiteNotification(IntPtr page,IntPtr notification)
    {
        try {
            var tab=tabs.FirstOrDefault(value=>!value.Closed && !value.IsExtensionHost && value.Page==page);
            var origin=WebsitePermissionStore.NormalizeOrigin(WK.TakeString(WK.WKSecurityOriginCopyToString(WebsitePermissionNative.WKNotificationGetSecurityOrigin(notification))));
            if(disposed || tab==null || origin==null || origin!=WebsitePermissionStore.OriginFromUrl(tab.Committed) || !WebsiteNotificationAllowed(tab,origin) || WebsitePermissionNative.WKNotificationGetIsPersistent(notification) || websiteNotifications.Count>=16 || WebsiteNotificationShown==null){CloseNativeWebsiteNotification(WebsitePermissionNative.WKNotificationGetID(notification));return;}
            var id=WebsitePermissionNative.WKNotificationGetID(notification);var row=new WebsiteNotificationView(id,tab,tab.DocumentGeneration,origin,LimitNotificationText(WK.TakeString(WebsitePermissionNative.WKNotificationCopyTitle(notification)),160),LimitNotificationText(WK.TakeString(WebsitePermissionNative.WKNotificationCopyBody(notification)),2048));
            websiteNotifications[id]=row;WebsiteNotificationShown(row);WebsitePermissionNative.WKNotificationManagerProviderDidShowNotification(websiteNotificationManager,id);
        }catch(Exception error){Log.Write("Website notification callback: "+error.GetType().Name);}
    }
    // A saved Block wins over an earlier one-time permission.
    private bool WebsiteNotificationAllowed(EngineTab tab,string origin)=>websitePermissions?.Get(origin,WebsiteCapability.Notifications) switch{
        WebsitePermissionDecision.Allow=>true,
        WebsitePermissionDecision.Ask=>websiteGrantedDocuments.Contains((tab,origin,WebsiteCapability.Notifications)),
        _=>false};
    private static string LimitNotificationText(string text,int max)=>text.Length>max?text[..max]:text;
    internal void ClickWebsiteNotification(ulong id)
    {if(websiteNotifications.TryGetValue(id,out var row) && !row.Tab.Closed && row.Tab.DocumentGeneration==row.Generation){WebsitePermissionNative.WKNotificationManagerProviderDidClickNotification(websiteNotificationManager,id);RemoveWebsiteNotification(id,true);}}
    internal void RemoveWebsiteNotification(ulong id,bool notify)
    {
        if(!websiteNotifications.Remove(id))return;
        WebsiteNotificationRemoved?.Invoke(id);
        if(notify)CloseNativeWebsiteNotification(id);
    }
    private void CloseNativeWebsiteNotification(ulong id)
    {if(websiteNotificationManager!=IntPtr.Zero){var value=WebsitePermissionNative.WKUInt64Create(id);try{var array=PageToolsNative.WKArrayCreate(new[]{value},(UIntPtr)1);try{WebsitePermissionNative.WKNotificationManagerProviderDidCloseNotifications(websiteNotificationManager,array);}finally{WK.WKRelease(array);}}finally{WK.WKRelease(value);}}}
    private async void StartWebsiteLocation()
    {
        StopWebsiteLocation();var generation=++websiteLocationGeneration;
        if(websiteRevokedLocationDocuments.Count!=0){if(websiteLocationManager!=IntPtr.Zero)WebsitePermissionNative.WKGeolocationManagerProviderDidFailToDeterminePosition(websiteLocationManager);return;}
        try {
            // Access is requested only after the genuine native site permission
            // callback allowed a request. OS privacy denial is never bypassed.
            var access=await Geolocator.RequestAccessAsync();
            if(disposed || generation!=websiteLocationGeneration)return;
            if(access!=GeolocationAccessStatus.Allowed){WebsitePermissionNative.WKGeolocationManagerProviderDidFailToDeterminePosition(websiteLocationManager);return;}
            var locator=new Geolocator{DesiredAccuracy=websiteHighAccuracy?PositionAccuracy.High:PositionAccuracy.Default,ReportInterval=1000};websiteGeolocator=locator;locator.PositionChanged+=WebsiteLocationChanged;locator.StatusChanged+=WebsiteLocationStatusChanged;
            var position=await locator.GetGeopositionAsync(TimeSpan.FromSeconds(30),TimeSpan.FromSeconds(12));
            if(!disposed && generation==websiteLocationGeneration)PublishWebsiteLocation(position);
        }catch{if(!disposed && generation==websiteLocationGeneration)WebsitePermissionNative.WKGeolocationManagerProviderDidFailToDeterminePosition(websiteLocationManager);}
    }
    private void WebsiteLocationChanged(Geolocator sender,PositionChangedEventArgs args)=>websiteDispatcher?.TryEnqueue(()=>{if(!disposed && ReferenceEquals(sender,websiteGeolocator))PublishWebsiteLocation(args.Position);});
    private void WebsiteLocationStatusChanged(Geolocator sender,StatusChangedEventArgs args)=>websiteDispatcher?.TryEnqueue(()=>{if(!disposed && ReferenceEquals(sender,websiteGeolocator) && args.Status is PositionStatus.Disabled or PositionStatus.NotAvailable)WebsitePermissionNative.WKGeolocationManagerProviderDidFailToDeterminePosition(websiteLocationManager);});
    private void PublishWebsiteLocation(Geoposition position)
    {var point=position.Coordinate.Point.Position;var native=WebsitePermissionNative.WKGeolocationPositionCreate(position.Coordinate.Timestamp.ToUnixTimeMilliseconds()/1000d,point.Latitude,point.Longitude,position.Coordinate.Accuracy);try{WebsitePermissionNative.WKGeolocationManagerProviderDidChangePosition(websiteLocationManager,native);}finally{WK.WKRelease(native);}}
    private void StopWebsiteLocation()
    {websiteLocationGeneration++;if(websiteGeolocator is {} locator){websiteGeolocator=null;locator.PositionChanged-=WebsiteLocationChanged;locator.StatusChanged-=WebsiteLocationStatusChanged;}}
    private void CancelWebsitePermissionRequests(EngineTab tab)
    {
        CancelWebsiteMediaPermissions(tab);
        tab.WebsitePromptCount=0;foreach(var request in websitePermissionRequests.Where(value=>value.Tab==tab).ToArray())request.Complete(false);foreach(var row in websiteNotifications.Values.Where(value=>value.Tab==tab).ToArray())RemoveWebsiteNotification(row.Id,true);
        if(tab.Closed || tab.RendererTerminated)ForgetWebsiteDocument(tab);
    }
    // Only when the tab's document is gone: another committed, its process ended
    // or the tab closed.
    private void ForgetWebsiteDocument(EngineTab tab)
    {
        websiteGrantedDocuments.RemoveWhere(value=>value.Tab==tab);
        var unblocked=websiteRevokedLocationDocuments.Remove(tab);
        if(unblocked && websiteRevokedLocationDocuments.Count==0 && websiteLocationRequested && !disposed)StartWebsiteLocation();
    }
    private void DisposeWebsitePermissions()
    {
        DisposeWebsiteMediaPermissions();
        foreach(var request in websitePermissionRequests.ToArray())request.Complete(false);
        foreach(var row in websiteNotifications.Keys.ToArray())RemoveWebsiteNotification(row,true);websiteLocationRequested=false;websiteGrantedDocuments.Clear();websiteRevokedLocationDocuments.Clear();StopWebsiteLocation();
        if(websiteNotificationManager!=IntPtr.Zero){var provider=new WebsitePermissionNative.NotificationProvider();WebsitePermissionNative.WKNotificationManagerSetProvider(websiteNotificationManager,ref provider);websiteNotificationManager=IntPtr.Zero;}
        if(websiteLocationManager!=IntPtr.Zero){var provider=new WebsitePermissionNative.LocationProvider();WebsitePermissionNative.WKGeolocationManagerSetProvider(websiteLocationManager,ref provider);websiteLocationManager=IntPtr.Zero;}
    }
}
