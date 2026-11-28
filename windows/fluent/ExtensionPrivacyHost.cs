using System.Runtime.InteropServices;

namespace SakerBrowser;

internal readonly record struct ExtensionPrivacyValue(object Value,bool Controllable);

internal sealed partial class WebKitHost
{
    private ExtensionPrivacyNative? extensionPrivacyNative;
    private bool extensionPrivacyProbed;
    private ExtensionPrivacyNative? PrivacyNative
    {
        get {
            if(!extensionPrivacyProbed){extensionPrivacyProbed=true;extensionPrivacyNative=ExtensionPrivacyNative.TryCreate(nativeModule,preferences);}
            return extensionPrivacyNative;
        }
    }
    internal bool SupportsExtensionPrivacy=>!disposed && PrivacyNative?.HyperlinkAuditingAvailable==true;
    internal ExtensionPrivacyValue ReadExtensionPrivacy(string setting)=>setting switch {
        "websites.hyperlinkAuditingEnabled"=>new(PrivacyNative?.ReadHyperlinkAuditing()??true,PrivacyNative?.HyperlinkAuditingAvailable==true),
        // The active profile permits speculative networking. Its obsolete DNS
        // preference is a no-op and its session preconnect policy is not a
        // live setting, so a few link-hint preferences cannot claim control.
        "network.networkPredictionEnabled"=>throw new NotSupportedException("This engine cannot report or control one complete network-prediction policy."),
        // ENABLE_WEB_RTC=0 in this pinned Curl runtime. No Firefox IP policy is
        // implemented: report the default policy, never a fabricated restriction.
        "network.webRTCIPHandlingPolicy"=>new("default",false),
        _=>throw new NotSupportedException("This privacy setting is not implemented.")
    };
    internal void WriteExtensionHyperlinkAuditing(bool enabled)
        =>(PrivacyNative??throw new NotSupportedException("Native hyperlink-auditing control is unavailable.")).WriteHyperlinkAuditing(enabled);

    // The borrowed preferences object belongs to this host. Runtime disposal
    // restores settings before WebKitHost releases it; no DLL/global Windows
    // policy is changed and no obsolete placebo preference is called.
    private sealed class ExtensionPrivacyNative
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]private delegate uint Capabilities();
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)][return:MarshalAs(UnmanagedType.I1)]private delegate bool GetBool(IntPtr preferences);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]private delegate void SetBool(IntPtr preferences,[MarshalAs(UnmanagedType.I1)]bool value);
        private readonly IntPtr preferences;
        private readonly GetBool get;
        private readonly SetBool set;
        private readonly int ownerThread=Environment.CurrentManagedThreadId;
        internal bool HyperlinkAuditingAvailable {get;}
        private ExtensionPrivacyNative(IntPtr module,IntPtr preferences)
        {
            T Bind<T>(string name)where T:Delegate=>Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(module,name));
            this.preferences=preferences;get=Bind<GetBool>("WKPreferencesGetExtensionHyperlinkAuditingEnabledV1");set=Bind<SetBool>("WKPreferencesSetExtensionHyperlinkAuditingEnabledV1");
            HyperlinkAuditingAvailable=(Bind<Capabilities>("WKPreferencesGetExtensionPrivacyCapabilitiesV1")()&1)!=0;
        }
        internal static ExtensionPrivacyNative? TryCreate(IntPtr module,IntPtr preferences)
            =>module!=IntPtr.Zero && preferences!=IntPtr.Zero && new[]{"WKPreferencesGetExtensionPrivacyCapabilitiesV1","WKPreferencesGetExtensionHyperlinkAuditingEnabledV1","WKPreferencesSetExtensionHyperlinkAuditingEnabledV1"}.All(name=>NativeLibrary.TryGetExport(module,name,out _))?new(module,preferences):null;
        private void RequireOwner(){if(Environment.CurrentManagedThreadId!=ownerThread)throw new InvalidOperationException("Privacy preferences require the owning UI thread.");if(!HyperlinkAuditingAvailable)throw new NotSupportedException("Native hyperlink-auditing control is unavailable.");}
        internal bool ReadHyperlinkAuditing(){RequireOwner();return get(preferences);}
        internal void WriteHyperlinkAuditing(bool enabled){RequireOwner();set(preferences,enabled);if(get(preferences)!=enabled)throw new InvalidOperationException("The native privacy preference was not accepted.");}
    }
}
