using System.Diagnostics;
using System.Text.Json;

namespace SakerBrowser.Extensions;

internal sealed partial class ExtensionRuntimeCoordinator
{
    private object? DispatchManagement(Endpoint sender,string method,JsonElement args,bool userGesture)
    {
        if(sender.Role is not ("background" or "popup" or "options"))throw new UnauthorizedAccessException("Management APIs require an authenticated extension page.");
        var owner=EnabledExtension(sender.Id);
        if(method is "management.getSelf" or "management.getAll"){
            Keys(args);
            var all=method=="management.getAll";
            var entries=manager.ReadManagement(owner,all);
            return all?entries.Select(value=>value.Info).ToArray():entries.Single().Info;
        }
        if(method!="management.setEnabled")throw new NotSupportedException("This management method is not implemented.");
        Keys(args,"id","enabled");
        var id=Text(args,"id");if(id.Length is <1 or >256 || id.Any(char.IsControl))throw new ArgumentException("Invalid add-on ID.");
        var enabled=Boolean(args,"enabled")??throw new ArgumentException("Expected an add-on enabled state.");
        var target=manager.ResolveManagedTheme(owner,id);
        if(!userGesture)throw new UnauthorizedAccessException("Changing an installed theme requires a user action.");
        if(pending.Count>=1024)throw new InvalidOperationException("Too many pending extension operations.");
        var token=Token();pending[token]=new(sender,Stopwatch.GetTimestamp()+IdleTicks){DiagnosticName="management.setEnabled"};
        // Management mutations can revoke background pages and apply native
        // presentation. Never perform them inside synchronous bundle IPC.
        if(!TryQueueCreationWork(()=>RunManagementTheme(token,sender,owner,target,enabled),()=>{if(!disposed)Reply(token,null,"The management caller was retired.");})){
            pending.Remove(token);throw new InvalidOperationException("The management mutation could not be queued.");
        }
        return new{pendingId=token};
    }
    private void RunManagementTheme(string token,Endpoint sender,InstalledExtension owner,ExtensionManagementEntry target,bool enabled)
    {
        try{
            if(!pending.ContainsKey(token))return;
            if(disposed || !endpoints.TryGetValue(sender.DocumentId,out var live) || live!=sender || !bridge.IsCurrentNativeIdentity(sender.NativeCreation))throw new UnauthorizedAccessException("The management document changed.");
            manager.SetManagedThemeEnabled(owner,target,enabled);
            Reply(token,null,null,true);Schedule();
        }catch(Exception error){Reply(token,null,error is UnauthorizedAccessException?"Management access denied.":error.Message,failure:PendingFailureForException(error));}
    }
}
