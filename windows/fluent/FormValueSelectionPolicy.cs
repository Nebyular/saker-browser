using System.Net;

namespace SakerBrowser;

internal sealed record FormValueFillBinding(int TabId,int WindowId,string DocumentId,string NavigationId,long Generation,string CommittedUrl,bool IsMainFrame,bool IsActive,bool IsDiscarded,bool RendererTerminated);
internal sealed record FormValueFieldMetadata(string FormId,string FieldId,string DocumentId,string NavigationId,string DocumentUrl,string ActionUrl,string Type,string NameHint,string IdHint,int MaxLength,bool Nonempty,bool IsMainFrame);
internal sealed record FormValueSavedScope(Guid RecordId,string? Origin);
internal sealed record FormValueFillIntent(bool UserInitiated,bool AllowOverwrite,string? UnknownOriginConsentOrigin,string? UnknownOriginConsentFieldId,string? ApprovedLoopbackOrigin=null);
internal enum FormValueFillReason { Allowed,NotUserInitiated,InvalidSavedScope,InvalidBinding,InactiveTab,SubframeNotAllowed,InvalidField,StaleBinding,StaleProbe,InsecureOrigin,OriginMismatch,CrossOriginAction,UnknownOriginRequiresConsent,ExistingValueRequiresConsent }
internal sealed record FormValueFillDecision(bool Allowed,FormValueFillReason Reason,string? Origin=null);
internal enum FormValueFillStatus { Changed,NoChange,Refused,Expired }
internal sealed record FormValueFillResult(FormValueFillStatus Status);

// Metadata policy is deliberately independent of the vault and DOM authority.
// A name/id hint never identifies a target: only the native one-use field grant does.
internal static class FormValueSelectionPolicy
{
    // UI displays this canonical value and echoes it only after explicit unknown-
    // scope consent. It is metadata, not proof of renderer/document authority.
    internal static bool TryGetCurrentOrigin(FormValueFillBinding binding,out string? origin)=>WebUrl(binding.CommittedUrl,out _,out origin);
    internal static FormValueFillDecision Evaluate(FormValueSavedScope saved,FormValueFillBinding binding,FormValueFieldMetadata field,FormValueFillIntent intent)
    {
        static FormValueFillDecision Deny(FormValueFillReason reason)=>new(false,reason);
        if(!intent.UserInitiated)return Deny(FormValueFillReason.NotUserInitiated);
        if(saved.RecordId==Guid.Empty || (saved.Origin!=null && !CanonicalOrigin(saved.Origin,out _)))return Deny(FormValueFillReason.InvalidSavedScope);
        if(binding.TabId<=0 || binding.WindowId!=1 || binding.Generation<0 || !Guid.TryParse(binding.DocumentId,out var doc) || doc==Guid.Empty || !Opaque(binding.NavigationId) || !WebUrl(binding.CommittedUrl,out var url,out var origin))return Deny(FormValueFillReason.InvalidBinding);
        if(!binding.IsActive || binding.IsDiscarded || binding.RendererTerminated)return Deny(FormValueFillReason.InactiveTab);
        if(!binding.IsMainFrame || !field.IsMainFrame)return Deny(FormValueFillReason.SubframeNotAllowed);
        if(field.DocumentId!=binding.DocumentId || field.NavigationId!=binding.NavigationId || field.DocumentUrl!=binding.CommittedUrl)return Deny(FormValueFillReason.StaleBinding);
        if(!Opaque(field.FormId) || !Opaque(field.FieldId) || field.Type is not ("text" or "search") || !Hint(field.NameHint) || !Hint(field.IdHint) || field.MaxLength< -1 || !WebUrl(field.ActionUrl,out _,out var actionOrigin))return Deny(FormValueFillReason.InvalidField);
        if(url!.Scheme!="https" && !ApprovedLoopback(intent.ApprovedLoopbackOrigin,origin!))return Deny(FormValueFillReason.InsecureOrigin);
        if(actionOrigin!=origin)return Deny(FormValueFillReason.CrossOriginAction);
        if(saved.Origin is {} known){if(known!=origin)return Deny(FormValueFillReason.OriginMismatch);}
        else if(intent.UnknownOriginConsentOrigin!=origin || intent.UnknownOriginConsentFieldId!=field.FieldId)return Deny(FormValueFillReason.UnknownOriginRequiresConsent);
        if(field.Nonempty && !intent.AllowOverwrite)return Deny(FormValueFillReason.ExistingValueRequiresConsent);
        return new(true,FormValueFillReason.Allowed,origin);
    }

    // The caller must also compare the exact vault snapshot after decrypt. This
    // pure check binds the SAME chooser/probe across awaits, not a fresh DOM query.
    internal static FormValueFillDecision Revalidate(FormValueSavedScope saved,FormValueFillBinding captured,FormValueFieldMetadata capturedField,FormValueFillBinding current,FormValueFieldMetadata currentField,FormValueFillIntent intent)
    {
        if(captured.TabId!=current.TabId || captured.WindowId!=current.WindowId || captured.DocumentId!=current.DocumentId || captured.NavigationId!=current.NavigationId || captured.Generation!=current.Generation || captured.CommittedUrl!=current.CommittedUrl)return new(false,FormValueFillReason.StaleBinding);
        if(capturedField!=currentField)return new(false,FormValueFillReason.StaleProbe);
        return Evaluate(saved,current,currentField,intent);
    }

    private static bool Opaque(string value)=>value.Length is >0 and <=128 && !value.Any(char.IsControl);
    private static bool Hint(string value)=>value.Length<=128 && !value.Any(char.IsControl);
    private static bool CanonicalOrigin(string value,out string? origin)=>WebUrl(value,out var uri,out origin) && uri!.AbsolutePath=="/" && uri.Query.Length==0 && uri.Fragment.Length==0 && value==origin;
    private static bool WebUrl(string value,out Uri? url,out string? origin)
    {
        url=null;origin=null;
        if(string.IsNullOrEmpty(value) || value.Length>32768 || value.Any(char.IsControl) || !Uri.TryCreate(value,UriKind.Absolute,out var parsed) || parsed.Scheme is not ("http" or "https") || parsed.UserInfo.Length!=0 || parsed.Host.Length==0)return false;
        var host=parsed.IdnHost.ToLowerInvariant();if(parsed.HostNameType==UriHostNameType.IPv6)host="["+host.Trim('[',']')+"]";
        origin=parsed.Scheme+"://"+host+(parsed.IsDefaultPort?"":":"+parsed.Port);url=parsed;return true;
    }
    private static bool ApprovedLoopback(string? approved,string origin)=>approved!=null && CanonicalOrigin(approved,out var canonical) && canonical==origin && WebUrl(approved,out var uri,out _) && uri!.Scheme=="http" && uri.HostNameType is UriHostNameType.IPv4 or UriHostNameType.IPv6 && IPAddress.TryParse(uri.IdnHost.Trim('[',']'),out var address) && (address.Equals(IPAddress.Loopback)||address.Equals(IPAddress.IPv6Loopback));
}
