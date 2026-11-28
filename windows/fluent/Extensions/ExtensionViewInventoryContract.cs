namespace SakerBrowser.Extensions;

// Browser-owned roots only. These are metadata, never Window substitutes or
// document authority. Unknown legacy window/tab facts remain nullable.
internal sealed record ExtensionPrivateViewRoot(IntPtr Page,string Role,string Type,int? WindowId,int? TabId,InstalledExtension Owner,NativeCreationLease Lease);
