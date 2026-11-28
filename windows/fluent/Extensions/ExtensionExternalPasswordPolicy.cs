namespace SakerBrowser.Extensions;

// This browser has no password-saving service and performs no automatic form
// filling. Explicit user-triggered saved-address/form-value commands are a
// separate feature; this policy neither deletes those records nor disables them.
// Keep these facts tied to the product policy, not the selected provider or a
// claimed successful desktop connection. A future automatic implementation must
// replace this invariant and implement real BrowserSetting ownership/onChange.
internal static class ExtensionExternalPasswordPolicy
{
    internal static bool Contains(string setting)=>setting is "services.passwordSavingEnabled" or "services.autofillEnabled";
    internal static object Read()=>new{value=false,levelOfControl="not_controllable",incognitoSpecific=false};
    // BrowserSetting.set/clear resolves true only for an actual change/clear.
    // This permanently unavailable service cannot be enabled or owned, even by
    // a privacy-permitted extension. False never reports a fabricated success.
    internal static bool Set(bool requested)=>false;
    internal static bool Clear()=>false;
}
