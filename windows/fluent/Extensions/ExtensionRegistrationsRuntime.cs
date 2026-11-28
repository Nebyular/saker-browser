using System.Diagnostics;
using System.Text.Json;

namespace SakerBrowser.Extensions;

internal sealed partial class ExtensionRuntimeCoordinator
{
    private readonly HashSet<Endpoint> registrationOwners=[];
    private object DispatchContentScripts(Endpoint sender,string method,JsonElement args)
    {
        if(sender.Role is not ("background" or "popup" or "options"))throw new UnauthorizedAccessException("Content-script registration requires an extension page.");
        if(method is not ("contentScripts.register" or "contentScripts.unregister"))throw new NotSupportedException("This registration API is not implemented.");
        Keys(args,method=="contentScripts.register"?"options":"registrationId");
        if(pending.Count>=1024)throw new InvalidOperationException("Too many extension operations.");
        var request=Token();pending[request]=new(sender,Stopwatch.GetTimestamp()+IdleTicks){DiagnosticName=StartupDiagnosticOperation(method)};
        var arguments=args.Clone();Queue(()=>RunRegistrationOperation(request,sender,method,arguments));return new {pendingId=request};
    }
    private void RunRegistrationOperation(string request,Endpoint sender,string method,JsonElement args)
    {
        try {
            if(!pending.ContainsKey(request) || !endpoints.TryGetValue(sender.DocumentId,out var current) || current!=sender)return;
            object? result=null;
            // Both manager mutation and Changed/native publication occur only
            // here, after the synchronous IPC caller received its pending ID.
            if(method=="contentScripts.register") {
                var id=manager.RegisterContentScripts(sender.Id,sender.DocumentId,Value(args,"options"));registrationOwners.Add(sender);result=new {registrationId=id};
            } else {
                var id=Text(args,"registrationId");if(id=="")throw new ArgumentException("A registration identifier is required.");
                manager.UnregisterContentScripts(sender.Id,sender.DocumentId,id);
                if(!manager.HasContentScriptOwner(sender.DocumentId))registrationOwners.Remove(sender);
            }
            Reply(request,result,null);
        }catch(Exception error){Reply(request,null,error.Message,failure:PendingFailureForException(error));}
    }
    private void RemoveRegistrationOwner(Endpoint endpoint)
    {
        registrationOwners.Remove(endpoint);manager.RemoveContentScriptOwner(endpoint.DocumentId);Schedule();
    }
    private bool HasRegistrationKeepalive(string id)=>registrationOwners.Any(owner=>owner.Id==id && owner.Role=="background" && manager.HasContentScriptOwner(owner.DocumentId));
    private void ReconcileRegistrations(Dictionary<string,InstalledExtension> enabled)
    {
        foreach(var owner in registrationOwners.ToArray())
            if(!enabled.ContainsKey(owner.Id) || !endpoints.TryGetValue(owner.DocumentId,out var current) || current!=owner){registrationOwners.Remove(owner);manager.RemoveContentScriptOwner(owner.DocumentId);}
            else if(!manager.HasContentScriptOwner(owner.DocumentId))registrationOwners.Remove(owner);
    }
    private void DisposeRegistrations(){registrationOwners.Clear();manager.ClearContentScriptRegistrations();}
}
