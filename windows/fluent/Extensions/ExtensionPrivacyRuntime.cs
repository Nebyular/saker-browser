using System.Diagnostics;
using System.Text.Json;

namespace SakerBrowser.Extensions;

internal sealed partial class ExtensionRuntimeCoordinator
{
    private sealed record PrivacyContribution(InstalledExtension Owner,bool Value);
    private sealed class PrivacyControl(bool original)
    {
        internal readonly bool Original=original;
        internal readonly Dictionary<string,PrivacyContribution> Contributions=new(StringComparer.Ordinal);
        internal InstalledExtension? AppliedOwner;
        internal bool AppliedValue=original;
        internal PrivacyControl Copy(){var copy=new PrivacyControl(Original){AppliedOwner=AppliedOwner,AppliedValue=AppliedValue};foreach(var pair in Contributions)copy.Contributions.Add(pair.Key,pair.Value);return copy;}
    }
    private sealed record PrivacyListener(Endpoint Sender,InstalledExtension Owner,string Setting,string Token);
    private readonly Dictionary<string,PrivacyControl> privacyControls=new(StringComparer.Ordinal);
    private readonly Dictionary<(Endpoint Sender,string Setting,string Token),PrivacyListener> privacyListeners=[];
    private long privacyRevision;
    private bool privacyReconcileQueued;
    private static readonly HashSet<string> PrivacySettings=["websites.hyperlinkAuditingEnabled","network.networkPredictionEnabled","network.webRTCIPHandlingPolicy","services.passwordSavingEnabled","services.autofillEnabled"];
    private static void PrivacyKeys(JsonElement value,params string[] allowed)
    {
        if(value.ValueKind!=JsonValueKind.Object)throw new ArgumentException("Expected privacy setting details.");
        var seen=new HashSet<string>(StringComparer.Ordinal);
        foreach(var field in value.EnumerateObject())if(!allowed.Contains(field.Name,StringComparer.Ordinal) || !seen.Add(field.Name))throw new ArgumentException("Unknown or duplicate privacy property.");
    }
    private bool CurrentPrivacyOwner(InstalledExtension owner)=>!disposed && manager.Installed.Any(value=>ReferenceEquals(value,owner) && value.Enabled && value.Unsupported.Length==0) && manager.HasPermission(owner,"privacy");
    // The registry preserves installation order on load/save, and appends new
    // installations. Updating a package preserves its index. A later installed
    // eligible contributor wins; lower-priority wishes remain until cleared.
    private int PrivacyPriority(InstalledExtension owner)
    {var installed=manager.Installed;for(var i=0;i<installed.Count;i++)if(ReferenceEquals(installed[i],owner))return i;return -1;}
    private PrivacyContribution? PrivacyWinner(PrivacyControl control)
        =>control.Contributions.Values.Where(value=>CurrentPrivacyOwner(value.Owner)).OrderByDescending(value=>PrivacyPriority(value.Owner)).FirstOrDefault();
    private static void PrivacyScope(JsonElement details)
    {
        if(details.TryGetProperty("scope",out var scope) && (scope.ValueKind!=JsonValueKind.String || scope.GetString()!="regular"))throw new NotSupportedException("Only the regular privacy scope is supported.");
    }
    private static void PrivacyGetScope(JsonElement details)
    {
        if(details.TryGetProperty("incognito",out var value) && value.ValueKind!=JsonValueKind.False)throw new NotSupportedException("Private privacy-setting overrides are not supported.");
    }
    private object PrivacyResult(InstalledExtension owner,string setting)
    {
        if(ExtensionExternalPasswordPolicy.Contains(setting))return ExtensionExternalPasswordPolicy.Read();
        var current=host.ReadExtensionPrivacy(setting);
        var winner=privacyControls.TryGetValue(setting,out var control)?PrivacyWinner(control):null;
        var level=!current.Controllable?"not_controllable":winner==null?"controllable_by_this_extension"
            :ReferenceEquals(winner.Owner,owner)?"controlled_by_this_extension"
            :PrivacyPriority(winner.Owner)>PrivacyPriority(owner)?"controlled_by_other_extensions":"controllable_by_this_extension";
        return new {value=current.Value,levelOfControl=level,incognitoSpecific=false};
    }
    private object? DispatchPrivacy(Endpoint sender,string method,JsonElement args)
    {
        if(sender.Role is not ("background" or "popup" or "options"))throw new UnauthorizedAccessException("Privacy APIs require an authenticated extension page.");
        var owner=EnabledExtension(sender.Id);if(!manager.HasPermission(owner,"privacy"))throw new UnauthorizedAccessException("The privacy permission is required.");
        var setting=Text(args,"setting");if(!PrivacySettings.Contains(setting))throw new NotSupportedException("This privacy setting is not implemented.");
        if(method=="privacy.listen"){
            PrivacyKeys(args,"setting","enabled","token");var enabled=Boolean(args,"enabled")??throw new ArgumentException("Expected privacy listener state.");
            var listener=Text(args,"token");if(listener.Length is <1 or >128 || listener.Any(char.IsControl))throw new ArgumentException("Invalid privacy listener token.");
            var key=(sender,setting,listener);
            if(enabled){if(privacyListeners.Count>=4096 || privacyListeners.Values.Count(value=>value.Owner.Id==owner.Id)>=256)throw new InvalidOperationException("Too many privacy listeners.");privacyListeners[key]=new(sender,owner,setting,listener);}else privacyListeners.Remove(key);
            return null;
        }
        if(method is not ("privacy.get" or "privacy.set" or "privacy.clear"))throw new NotSupportedException("This privacy method is not implemented.");
        PrivacyKeys(args,"setting","details");var details=args.TryGetProperty("details",out var value)?value:JsonSerializer.SerializeToElement(new {});
        PrivacyKeys(details,method=="privacy.get"?["incognito"]:method=="privacy.set"?["value","scope"]:["scope"]);
        if(method=="privacy.get")PrivacyGetScope(details);else PrivacyScope(details);
        if(method=="privacy.set"){
            if(!details.TryGetProperty("value",out var desired))throw new ArgumentException("A privacy value is required.");
            if(setting=="network.webRTCIPHandlingPolicy"){
                if(desired.ValueKind!=JsonValueKind.String || desired.GetString() is not ("default" or "default_public_and_private_interfaces" or "default_public_interface_only" or "disable_non_proxied_udp"))throw new ArgumentException("Invalid WebRTC IP handling policy.");
            }else if(desired.ValueKind is not (JsonValueKind.True or JsonValueKind.False))throw new ArgumentException("Expected a Boolean privacy value.");
        }
        if(pending.Count>=1024)throw new InvalidOperationException("Too many pending extension operations.");
        var token=Token();pending[token]=new(sender,Stopwatch.GetTimestamp()+IdleTicks){DiagnosticName=StartupDiagnosticOperation(method)};var copied=details.Clone();var revision=Volatile.Read(ref privacyRevision);
        // Preferences can update existing native pages. Never re-enter WebKit
        // while its injected bundle is waiting for synchronous host IPC.
        if(!TryQueueCreationWork(()=>RunPrivacyOperation(token,sender,owner,setting,method,copied,revision),()=>{if(!disposed && pending.ContainsKey(token))Reply(token,null,"The native privacy caller was retired.");})){pending.Remove(token);throw new InvalidOperationException("The privacy operation could not be queued.");}
        return new {pendingId=token};
    }
    private void RunPrivacyOperation(string token,Endpoint sender,InstalledExtension owner,string setting,string method,JsonElement details,long revision)
    {
        try{
            if(!pending.ContainsKey(token))return;
            if(revision!=Volatile.Read(ref privacyRevision) || !CurrentPrivacyOwner(owner) || !endpoints.TryGetValue(sender.DocumentId,out var live) || live!=sender)throw new UnauthorizedAccessException("The privacy caller or permission has changed.");
            ReconcilePrivacyControls();
            if(method=="privacy.get"){Reply(token,PrivacyResult(owner,setting),null);return;}
            if(ExtensionExternalPasswordPolicy.Contains(setting)){
                // There is no browser service to enable, claim or clear. Keep
                // this separate from the live native hyperlink preference.
                Reply(token,method=="privacy.set"?ExtensionExternalPasswordPolicy.Set(details.GetProperty("value").GetBoolean()):ExtensionExternalPasswordPolicy.Clear(),null);return;
            }
            var native=host.ReadExtensionPrivacy(setting);if(!native.Controllable)throw new NotSupportedException("This engine cannot control "+setting+".");
            if(setting!="websites.hyperlinkAuditingEnabled")throw new NotSupportedException("This privacy setting cannot be changed by this engine.");
            privacyControls.TryGetValue(setting,out var control);var next=control?.Copy()??new PrivacyControl((bool)native.Value);
            bool result;
            if(method=="privacy.clear"){
                if(!next.Contributions.TryGetValue(owner.Id,out var own) || !ReferenceEquals(own.Owner,owner)){Reply(token,false,null);return;}
                next.Contributions.Remove(owner.Id);result=true;
            }else{
                next.Contributions[owner.Id]=new(owner,details.GetProperty("value").GetBoolean());
                result=ReferenceEquals(PrivacyWinner(next)?.Owner,owner);
            }
            var winner=PrivacyWinner(next);var desired=winner?.Value??next.Original;
            try{host.WriteExtensionHyperlinkAuditing(desired);}catch{try{host.WriteExtensionHyperlinkAuditing(control?.AppliedValue??next.Original);}catch(Exception rollback){Log.Write("Privacy rollback failed: "+rollback.GetType().Name);}throw;}
            var changed=control==null || control.AppliedValue!=desired || !ReferenceEquals(control.AppliedOwner,winner?.Owner);
            next.AppliedOwner=winner?.Owner;next.AppliedValue=desired;
            if(next.Contributions.Count==0)privacyControls.Remove(setting);else privacyControls[setting]=next;
            if(changed)NotifyPrivacy(setting);Reply(token,result,null);Schedule();
        }catch(Exception error){Reply(token,null,error is UnauthorizedAccessException?"Privacy access denied.":error.Message,failure:PendingFailureForException(error));}
    }
    private void NotifyPrivacy(string setting)
    {
        foreach(var pair in privacyListeners.Where(value=>value.Value.Setting==setting).ToArray()){
            var listener=pair.Value;
            if(!CurrentPrivacyOwner(listener.Owner) || !endpoints.TryGetValue(listener.Sender.DocumentId,out var live) || live!=listener.Sender){privacyListeners.Remove(pair.Key);continue;}
            Touch(listener.Owner.Id);bridge.SendEvent(new {target=listener.Sender.Target,type="privacy.changed",setting,token=listener.Token,details=PrivacyResult(listener.Owner,setting)});
        }
    }
    private void ReconcilePrivacyControls()
    {
        foreach(var pair in privacyControls.ToArray()){
            var next=pair.Value.Copy();foreach(var id in next.Contributions.Where(value=>!CurrentPrivacyOwner(value.Value.Owner)).Select(value=>value.Key).ToArray())next.Contributions.Remove(id);
            var winner=PrivacyWinner(next);var desired=winner?.Value??next.Original;
            var changed=pair.Value.AppliedValue!=desired || !ReferenceEquals(pair.Value.AppliedOwner,winner?.Owner);
            try{
                if(changed || next.Contributions.Count==0)host.WriteExtensionHyperlinkAuditing(desired);
                next.AppliedOwner=winner?.Owner;next.AppliedValue=desired;
                if(next.Contributions.Count==0)privacyControls.Remove(pair.Key);else privacyControls[pair.Key]=next;
                if(changed)NotifyPrivacy(pair.Key);
            }catch(Exception error){Log.Write("Privacy restoration failed: "+error.GetType().Name);}
        }
        foreach(var pair in privacyListeners.Where(value=>!CurrentPrivacyOwner(value.Value.Owner) || !endpoints.TryGetValue(value.Value.Sender.DocumentId,out var live) || live!=value.Value.Sender).ToArray())privacyListeners.Remove(pair.Key);
    }
    private void InvalidatePrivacy()
    {
        Interlocked.Increment(ref privacyRevision);
        if(privacyReconcileQueued || disposed)return;privacyReconcileQueued=true;
        // Restoration is allowed during a creation barrier: it removes an
        // obsolete extension's policy and grants no new extension authority.
        if(!dispatcher.TryEnqueue(()=>{privacyReconcileQueued=false;if(!disposed)ReconcilePrivacyControls();}))privacyReconcileQueued=false;
    }
    private void ReconcilePrivacy(Dictionary<string,InstalledExtension> enabled)=>ReconcilePrivacyControls();
    private void RemovePrivacyEndpoint(Endpoint endpoint)
    {foreach(var key in privacyListeners.Keys.Where(value=>value.Sender==endpoint).ToArray())privacyListeners.Remove(key);}
    private void DisposePrivacy()
    {
        Interlocked.Increment(ref privacyRevision);
        foreach(var control in privacyControls.Values)try{host.WriteExtensionHyperlinkAuditing(control.Original);}catch(Exception error){Log.Write("Privacy shutdown restoration: "+error.GetType().Name);}
        privacyControls.Clear();privacyListeners.Clear();
    }
}
