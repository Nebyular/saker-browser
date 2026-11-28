namespace SakerBrowser.Extensions;

// Browser-owned snapshots, not the wire object exposed to extension JavaScript.
// The coordinator must redact URL/title fields and shape standard Tab properties
// for each authorized recipient. IDs describe logical tabs, not native views.
internal sealed record ExtensionBrowserTab(int Id,int WindowId,int Index,bool Active,bool Pinned,bool Muted,bool Audible,bool Discarded,string Status,string Url,string Title,int? OpenerTabId=null);
internal sealed record ExtensionTabCreate(string Url,bool Active=true,bool Pinned=false,int? Index=null,int? OpenerTabId=null);
internal sealed record ExtensionTabUpdate(string? Url=null,bool? Active=null,bool? Pinned=null,bool? Muted=null);

// Presentation purpose is independent of API role. Browser popup editors use
// trusted options-page authority, but must not inherit action-widget blur close
// or manifest-options singleton/reuse policy.
internal enum ExtensionPagePurpose { ActionPopup, ManifestOptions, BrowserPopup, BrowserTab }
internal sealed record ExtensionBrowserWindow(int Id,string Type,bool Focused,int Left,int Top,int Width,int Height,string State,bool AlwaysOnTop);
internal sealed record ExtensionPopupCreate(string OwnerId,string Name,string Url,string Prefix,string Epoch,int WindowId,int TabId,int Width,int Height);

// This command is constructed only after the runtime has reserved a logical ID
// and registered the exact current package/epoch. It is not a JS wire DTO and
// cannot convert an ordinary website view into a privileged extension page.
internal sealed record ExtensionOwnedTabCreate(string OwnerId,string Name,string Url,string Prefix,string Epoch,int TabId,bool Active);

// Every call is deferred onto the original UI dispatcher. Create returns an
// actual main-window TabView/native-page snapshot; it may still be loading.
// The UI installs retiring before RegisterPage/initial navigation and invokes
// it once before native unregister/destruction, after accepted or forced close.
// Its bool records actual main-window-close intent, not completed HWND teardown.
// Stay returns false and leaves registry/page/identity untouched. ForceClose is
// only for owner/configuration/renderer invalidation or final host disposal.
internal interface IExtensionOwnedTabBrowser
{
    ExtensionBrowserTab CreateOwnedTab(ExtensionOwnedTabCreate properties,Action<bool> retiring);
    ExtensionBrowserTab GetOwnedTab(int id);
    ExtensionBrowserTab ActivateOwnedTab(int id);
    Task<bool> CloseOwnedTabAsync(int id);
    void ForceCloseOwnedTab(int id);
}

// UI-thread native facts and mutations. CreatePopup binds the supplied logical
// identities before navigation. The final-close callback retires authority
// before native destruction. ClosePopupAsync awaits the existing beforeunload
// negotiation and throws OperationCanceledException when the user chooses Stay.
// ForceClosePopup is reserved for package revocation or application disposal.
internal interface IExtensionWindowBrowser
{
    ExtensionBrowserWindow GetWindow(int id);
    ExtensionBrowserTab GetPopupTab(int windowId);
    int LastFocusedWindowId {get;}
    void CreatePopup(ExtensionPopupCreate properties,Action closed);
    ExtensionBrowserWindow Focus(int id);
    Task ClosePopupAsync(int id);
    void ForceClosePopup(int id);
}

// Every call and event belongs to the original WinUI/WebKit dispatcher. Remove
// completes after the existing native close decision, never on request alone.
internal interface IExtensionTabBrowser
{
    // Readiness only: no tab/permission/native identity is created here. The
    // caller owns a finite token and rechecks its exact admitted lifetime before
    // actual creation. The UI may wait only for explicitly safe browser modals.
    Task WaitForTabCreationAsync(Func<bool> stillCurrent,CancellationToken cancellation);
    IReadOnlyList<ExtensionBrowserTab> GetTabs();
    Task<ExtensionBrowserTab> CreateAsync(ExtensionTabCreate properties);
    Task<ExtensionBrowserTab> UpdateAsync(int id,ExtensionTabUpdate properties);
    Task RemoveAsync(int id);
    Task ReloadAsync(int id,bool bypassCache);
    Task<IReadOnlyList<ExtensionBrowserTab>> MoveAsync(IReadOnlyList<int> ids,int index);
}
