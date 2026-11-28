using System.Text.Json;

namespace SakerBrowser.Extensions;

internal sealed partial class ExtensionRuntimeCoordinator
{
    // Reuse the bounded FIFO/background-wake queue, exact installed-owner and
    // creator-lease checks already used by tab events. No additional timer.
    private static readonly HashSet<string> windowLifecycleNames=["windows.onCreated","windows.onRemoved"];
    private object? ListenWindowLifecycle(Endpoint sender,JsonElement args)
    {
        Keys(args,"name","enabled");var name=Text(args,"name");
        if(!windowLifecycleNames.Contains(name))throw new ArgumentException("Unknown window event.");
        var enabled=Boolean(args,"enabled")??throw new ArgumentException("Expected listener state.");
        var key=(sender.Id,name);if(!tabListeners.TryGetValue(key,out var listeners))tabListeners[key]=listeners=[];
        if(enabled)listeners.Add(sender);else listeners.Remove(sender);
        if(sender.Role=="background"){
            if(!backgroundTabInterests.TryGetValue(sender.Id,out var interests))backgroundTabInterests[sender.Id]=interests=[];
            if(enabled)interests.Add(name);else interests.Remove(name);
        }
        return null;
    }
    private static (bool Populate,HashSet<string>? Types) WindowGetInfo(JsonElement args)
    {
        var info=Value(args,"getInfo");Keys(info,"populate","windowTypes");
        var populate=Boolean(info,"populate")??false;HashSet<string>? types=null;
        if(info.ValueKind==JsonValueKind.Object && info.TryGetProperty("windowTypes",out var values)){
            if(values.ValueKind!=JsonValueKind.Array || values.GetArrayLength()>5)throw new ArgumentException("Expected bounded window types.");
            types=[];
            foreach(var value in values.EnumerateArray()){
                if(value.ValueKind!=JsonValueKind.String || value.GetString() is not ("normal" or "popup" or "panel" or "app" or "devtools"))throw new ArgumentException("Unknown window type.");
                if(value.GetString()=="devtools")throw new NotSupportedException("Developer-tool windows are not enumerated by this host.");
                types.Add(value.GetString()!);
            }
        }
        return (populate,types);
    }
    private static void ValidateWindowQuery(string method,JsonElement args)
    {
        if(method=="windows.get"){
            Keys(args,"windowId","getInfo");var id=Integer(args,"windowId",0);
            if(id<=0 && id!=-2)throw new ArgumentException("Expected a window ID.");
        }else Keys(args,"getInfo");
        _=WindowGetInfo(args);
    }
    private ExtensionBrowserWindow ReadVisibleWindow(InstalledExtension owner,int id)
    {
        if(windowBrowser==null || !CurrentOwnedPackage(owner) || id!=1 && (!ownedPopups.TryGetValue(id,out var popup) || !ReferenceEquals(popup.Owner,owner) || !HasPopupOwner(popup)))throw new KeyNotFoundException("The window is not available to this extension.");
        var snapshot=windowBrowser.GetWindow(id);
        // Native UI getters can synchronously retire an owning surface. Its
        // registry/identity must still be current after the native snapshot.
        if(snapshot.Id!=id || !CurrentOwnedPackage(owner) || id!=1 && (!ownedPopups.TryGetValue(id,out var current) || !ReferenceEquals(current.Owner,owner) || !HasPopupOwner(current)))throw new InvalidOperationException("The window changed during the query.");
        return snapshot;
    }
    private object ReadWindowQuery(InstalledExtension owner,Endpoint sender,string method,JsonElement args)
    {
        var (populate,types)=WindowGetInfo(args);
        Dictionary<string,object?> Project(ExtensionBrowserWindow window){
            var result=WindowValue(owner.Id,window);
            if(populate)result["tabs"]=VisibleTabs(owner.Id).Where(tab=>tab.WindowId==window.Id).Select(tab=>TabValue(owner.Id,tab)).ToArray();
            return result;
        }
        if(method=="windows.getAll"){
            var ids=new[]{1}.Concat(ownedPopups.Values.ToArray().Where(popup=>ReferenceEquals(popup.Owner,owner) && HasPopupOwner(popup)).Select(popup=>popup.WindowId)).Order().ToArray();
            return ids.Select(id=>ReadVisibleWindow(owner,id)).Where(window=>types==null || types.Contains(window.Type)).Select(Project).ToArray();
        }
        var target=method switch {
            "windows.get"=>ResolveWindow(sender,Integer(args,"windowId",0)),
            "windows.getCurrent"=>CurrentWindow(sender),
            "windows.getLastFocused"=>windowBrowser!.LastFocusedWindowId,
            _=>throw new NotSupportedException("Unknown window query.")
        };
        // Firefox ignores the deprecated windowTypes field for single-window
        // reads. Background current/last-focused with no visible native owner
        // fails rather than manufacturing a focused main window.
        return Project(ReadVisibleWindow(owner,target));
    }
}
