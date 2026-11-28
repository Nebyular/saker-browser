using System.Net;

namespace SakerBrowser;

internal sealed record CredentialFillBinding(int TabId,string DocumentId,string NavigationId,long Generation,string CommittedUrl,bool IsMainFrame,bool IsActive,bool IsDiscarded,bool RendererTerminated);
internal sealed record CredentialFormMetadata(string FormId,string UsernameFieldId,string PasswordFieldId,string DocumentId,string NavigationId,string DocumentUrl,string ActionUrl,bool UsernamePresent,bool PasswordPresent,bool UsernameNonempty,bool PasswordNonempty,bool IsMainFrame);
internal sealed record CredentialFillIntent(bool UserInitiated,string? ApprovedLoopbackOrigin,bool AllowOverwrite);
internal enum CredentialFillReason { Allowed,NotUserInitiated,InvalidCredential,InvalidBinding,InactiveTab,SubframeNotAllowed,InvalidForm,StaleBinding,StaleProbe,InsecureOrigin,OriginMismatch,CrossOriginAction,ExistingFieldsRequireConsent }
internal sealed record CredentialFillDecision(bool Allowed,CredentialFillReason Reason,string? Origin=null);

// Pure metadata policy: no decryption, DOM access, DNS or navigation. The native
// one-use probe must still recheck its actual document/fields immediately at fill.
internal static class CredentialSelectionPolicy
{
    internal static CredentialFillDecision Evaluate(VaultPasswordMetadata credential,CredentialFillBinding binding,CredentialFormMetadata form,CredentialFillIntent intent)
    {
        static CredentialFillDecision Deny(CredentialFillReason reason)=>new(false,reason);
        if(!intent.UserInitiated)return Deny(CredentialFillReason.NotUserInitiated);
        if(credential.Id==Guid.Empty || !WebUrl(credential.Url,out var source,out var sourceOrigin) || !WebUrl(credential.Origin,out var declared,out var declaredOrigin) || !OriginOnly(declared!) || sourceOrigin!=declaredOrigin)return Deny(CredentialFillReason.InvalidCredential);
        if(binding.TabId<=0 || binding.Generation<0 || !Guid.TryParse(binding.DocumentId,out var document) || document==Guid.Empty || !Opaque(binding.NavigationId) || !WebUrl(binding.CommittedUrl,out var committed,out var origin))return Deny(CredentialFillReason.InvalidBinding);
        if(!binding.IsActive || binding.IsDiscarded || binding.RendererTerminated)return Deny(CredentialFillReason.InactiveTab);
        if(!binding.IsMainFrame || !form.IsMainFrame)return Deny(CredentialFillReason.SubframeNotAllowed);
        if(form.DocumentId!=binding.DocumentId || form.NavigationId!=binding.NavigationId || form.DocumentUrl!=binding.CommittedUrl)return Deny(CredentialFillReason.StaleBinding);
        if(!Opaque(form.FormId) || !form.PasswordPresent || !Opaque(form.PasswordFieldId) || (form.UsernamePresent ? !Opaque(form.UsernameFieldId) : form.UsernameFieldId!="" || form.UsernameNonempty) || (form.UsernamePresent && form.UsernameFieldId==form.PasswordFieldId) || !WebUrl(form.ActionUrl,out _,out var actionOrigin))return Deny(CredentialFillReason.InvalidForm);
        if(sourceOrigin!=origin)return Deny(CredentialFillReason.OriginMismatch);
        if(committed!.Scheme!="https" && !ApprovedLoopback(intent.ApprovedLoopbackOrigin,origin!))return Deny(CredentialFillReason.InsecureOrigin);
        if(actionOrigin!=origin)return Deny(CredentialFillReason.CrossOriginAction);
        if(!intent.AllowOverwrite && (form.UsernameNonempty || form.PasswordNonempty))return Deny(CredentialFillReason.ExistingFieldsRequireConsent);
        return new(true,CredentialFillReason.Allowed,origin);
    }

    // Called after the await/decrypt boundary with the SAME native probe grant.
    // Even a same-origin navigation or a new probe must not retarget this request.
    internal static CredentialFillDecision Revalidate(VaultPasswordMetadata credential,CredentialFillBinding capturedBinding,CredentialFormMetadata capturedForm,CredentialFillBinding currentBinding,CredentialFormMetadata currentForm,CredentialFillIntent intent)
    {
        if(capturedBinding.TabId!=currentBinding.TabId || capturedBinding.DocumentId!=currentBinding.DocumentId || capturedBinding.NavigationId!=currentBinding.NavigationId || capturedBinding.Generation!=currentBinding.Generation || capturedBinding.CommittedUrl!=currentBinding.CommittedUrl)return new(false,CredentialFillReason.StaleBinding);
        if(capturedForm.FormId!=currentForm.FormId || capturedForm.UsernameFieldId!=currentForm.UsernameFieldId || capturedForm.PasswordFieldId!=currentForm.PasswordFieldId || capturedForm.ActionUrl!=currentForm.ActionUrl || capturedForm.UsernamePresent!=currentForm.UsernamePresent || capturedForm.PasswordPresent!=currentForm.PasswordPresent)return new(false,CredentialFillReason.StaleProbe);
        return Evaluate(credential,currentBinding,currentForm,intent);
    }

    private static bool Opaque(string value)=>!string.IsNullOrEmpty(value) && value.Length<=512 && !value.Any(char.IsControl);
    private static bool OriginOnly(Uri value)=>value.AbsolutePath=="/" && value.Query.Length==0 && value.Fragment.Length==0;
    private static bool WebUrl(string value,out Uri? url,out string? origin)
    {
        url=null;origin=null;
        if(string.IsNullOrEmpty(value) || value.Length>32768 || value.Any(char.IsControl) || !Uri.TryCreate(value,UriKind.Absolute,out var parsed) || parsed.Scheme is not ("http" or "https") || parsed.UserInfo.Length!=0 || parsed.Host.Length==0)return false;
        var host=parsed.IdnHost.ToLowerInvariant();if(parsed.HostNameType==UriHostNameType.IPv6)host="["+host.Trim('[',']')+"]";
        origin=parsed.Scheme+"://"+host+(parsed.IsDefaultPort ? "" : ":"+parsed.Port);url=parsed;return true;
    }
    private static bool ApprovedLoopback(string? approved,string origin)
    {
        // This exception is explicit and fixture-scoped. DNS names, including
        // localhost, cannot turn HTTP into an implicitly approved fill target.
        return approved!=null && WebUrl(approved,out var url,out var approvedOrigin) && OriginOnly(url!) && url!.Scheme=="http" && approvedOrigin==origin && url.HostNameType is UriHostNameType.IPv4 or UriHostNameType.IPv6 && IPAddress.TryParse(url.IdnHost.Trim('[',']'),out var address) && (address.Equals(IPAddress.Loopback) || address.Equals(IPAddress.IPv6Loopback));
    }
}
