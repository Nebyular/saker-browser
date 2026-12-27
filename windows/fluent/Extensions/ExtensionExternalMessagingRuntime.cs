using System.Diagnostics;
using System.Text.Json;

namespace SakerBrowser.Extensions;

internal sealed partial class ExtensionManager
{
    private static void ValidateExternalMessaging(JsonElement manifest,List<string> unsupported)
    {
        // Firefox ignores externally_connectable (FF1). Saker keeps ids as a
        // limit on which extensions may message this one; it has no website
        // messaging, so matches and the other fields grant nothing and do not disable.
        if(!manifest.TryGetProperty("externally_connectable",out var value) || value.ValueKind==JsonValueKind.Null)return;
        if(value.ValueKind!=JsonValueKind.Object)throw new InvalidDataException("Invalid externally_connectable declaration.");
        var seen=new HashSet<string>(StringComparer.Ordinal);
        foreach(var field in value.EnumerateObject()){
            if(!seen.Add(field.Name))throw new InvalidDataException("Duplicate external messaging declaration.");
            if(field.Name=="ids"){
                var ids=Strings(value,"ids");if(ids.Any(id=>id.Length>256 || id.Any(char.IsControl)))throw new InvalidDataException("Invalid external extension identifier.");
            }
        }
    }
    internal bool AllowsExternalExtension(InstalledExtension recipient,string sourceId)
    {
        lock(gate){if(sourceId.Length==0 || !installed.Any(value=>ReferenceEquals(value,recipient) && value.Enabled))return false;
            var manifest=localizedManifests[recipient.Id];
            return !manifest.TryGetProperty("externally_connectable",out var external) || external.ValueKind==JsonValueKind.Null || Strings(external,"ids").Any(id=>id=="*" || id==sourceId);}
    }
}

internal sealed partial class ExtensionRuntimeCoordinator
{
    private readonly Dictionary<Endpoint,HashSet<string>> externalListeners=[];
    private readonly Dictionary<string,string> externalMessages=[],externalPortTargets=[];
    // recipient: the extension that receives the value. Its own permissions
    // decide whether it may see the tab's address and title.
    private object MessageSender(Endpoint sender,bool external,string recipient)
    {
        if(!external)return SenderValue(sender,sender.Id);
        if(sender.Role=="content"){
            var value=(Dictionary<string,object?>)SenderValue(sender,recipient);value["id"]=manager.ExternalMessageIdentity(EnabledExtension(sender.Id));return value;
        }
        // Other extensions must never receive the private loopback bearer URL
        // of an owned background/popup/options page in sender metadata.
        var owner=EnabledExtension(sender.Id);return new {id=manager.ExternalMessageIdentity(owner),documentId=sender.DocumentId};
    }
    private string MessageRecipient(Endpoint sender,JsonElement args)
    {
        var id=Text(args,"extensionId");var owner=EnabledExtension(sender.Id);
        // The package's own compatibility ID is only a self-addressing alias;
        // it is never used to authenticate an external sender or recipient.
        if(id.Length==0 || id==sender.Id || id==owner.SourceId)return sender.Id;
        // Public Firefox IDs and native host IDs are deliberately separate.
        // A caller never chooses another package's native document principal.
        var matching=manager.Installed.Where(value=>value.Enabled && value.Unsupported.Length==0 && manager.ExternalMessageIdentity(value)==id).ToArray();
        if(matching.Length!=1 || !manager.AllowsExternalExtension(matching[0],manager.ExternalMessageIdentity(owner)))throw new UnauthorizedAccessException("No permitted external extension receiver is available.");
        return matching[0].Id;
    }
    private object? DispatchExternalListener(Endpoint sender,JsonElement args)
    {
        if(sender.Role is not ("background" or "popup" or "options"))throw new UnauthorizedAccessException("External listeners require an extension page.");
        Keys(args,"name","enabled");var name=Text(args,"name");if(name is not ("onMessageExternal" or "onConnectExternal"))throw new ArgumentException("Unknown external messaging event.");
        var enabled=Boolean(args,"enabled")??throw new ArgumentException("Expected listener state.");
        if(enabled){if(!externalListeners.TryGetValue(sender,out var names))externalListeners[sender]=names=[];names.Add(name);}
        else if(externalListeners.TryGetValue(sender,out var names)){names.Remove(name);if(names.Count==0)externalListeners.Remove(sender);}
        RouteExternalInterest(sender,name=="onMessageExternal",enabled);
        return null;
    }
    private object DispatchRuntimeMessage(Endpoint sender,JsonElement args)
    {
        var recipient=MessageRecipient(sender,args);RequirePendingSpace(sender);
        var request=Token();var awaiting=new Pending(sender,Stopwatch.GetTimestamp()+IdleTicks){DiagnosticOperation=PendingDiagnosticOperation.RuntimeSendMessage,Route=BeginMessageRoute(sender),StartupGate=startupGateDiagnostics.Begin(sender.Role,recipient==sender.Id,args)};pending[request]=awaiting;
        if(recipient!=sender.Id)externalMessages[request]=recipient;
        var message=Value(args,"message");var queued=TryQueueCreationWork(()=>DeliverMessage(request,message),()=>{startupGateDiagnostics.Abandon(awaiting.StartupGate,ExtensionStartupGateDiagnostics.Outcome.QueueRejected);Route(awaiting.Route,RouteEvent.QueueRejected,terminal:true);});Route(awaiting.Route,queued?RouteEvent.Queued:RouteEvent.QueueRejected);if(!queued)startupGateDiagnostics.Abandon(awaiting.StartupGate,ExtensionStartupGateDiagnostics.Outcome.QueueRejected);var startupGate=ExtensionStartupGateDiagnostics.WireTag(awaiting.StartupGate);if(startupGate!=null)return new {pendingId=request,startupGate};return new {pendingId=request};
    }
    private object DispatchRuntimeConnect(Endpoint sender,JsonElement args)
    {
        var recipient=MessageRecipient(sender,args);RequirePortSpace(sender);
        var port=Token();ports[port]=new(sender,Text(args,"name"));if(recipient!=sender.Id)externalPortTargets[port]=recipient;
        Queue(()=>ConnectPort(port));return new {portId=port};
    }
    private async Task<Endpoint[]> ExternalReceivers(Endpoint sender,string recipient,string eventName)
    {
        var target=EnabledExtension(recipient);var source=EnabledExtension(sender.Id);
        if(!manager.AllowsExternalExtension(target,manager.ExternalMessageIdentity(source)))throw new UnauthorizedAccessException("External extension access changed.");
        if(target.Background!=null){var background=EnsureBackground(recipient);await background.Ready.Task.WaitAsync(TimeSpan.FromSeconds(15));}
        if(!manager.Installed.Any(value=>ReferenceEquals(value,target) && value.Enabled) || !manager.AllowsExternalExtension(target,manager.ExternalMessageIdentity(source)))throw new UnauthorizedAccessException("The external receiver changed.");
        var receivers=endpoints.Values.Where(endpoint=>endpoint.Id==recipient && externalListeners.TryGetValue(endpoint,out var names) && names.Contains(eventName)
            && (endpoint.Role=="background" && backgrounds.TryGetValue(recipient,out var background) && background.Endpoint==endpoint || endpoint.Role is "popup" or "options" && contentReady.Contains(endpoint.DocumentId))).ToArray();
        if(receivers.Length==0)throw new InvalidOperationException("No external extension listener is available.");return receivers;
    }
}
