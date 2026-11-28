using System.Text.Json;

namespace SakerBrowser.Extensions;

internal sealed partial class ExtensionRuntimeCoordinator
{
    private readonly HashSet<Endpoint> windowFocusListeners=[];
    private readonly HashSet<string> backgroundWindowFocusInterests=[];
    private long windowFocusRevision;
    private object? ListenWindowFocus(Endpoint sender,JsonElement args)
    {
        if(sender.Role=="content" || windowBrowser==null)throw new UnauthorizedAccessException();
        Keys(args,"enabled");var enabled=Boolean(args,"enabled")??throw new ArgumentException();
        if(enabled)windowFocusListeners.Add(sender);else windowFocusListeners.Remove(sender);
        if(sender.Role=="background"){if(enabled)backgroundWindowFocusInterests.Add(sender.Id);else backgroundWindowFocusInterests.Remove(sender.Id);}
        return null;
    }
    // Fed by actual WinUI activation, never by a caller-supplied window ID.
    // An unrelated package sees NONE when another owner's editor is focused.
    internal void WindowFocusChanged(int windowId,string? owner=null)
    {
        var revision=++windowFocusRevision;Queue(()=>{
            foreach(var package in manager.Installed.Where(p=>p.Enabled && p.Unsupported.Length==0).ToArray())
                if(backgroundWindowFocusInterests.Contains(package.Id) || windowFocusListeners.Any(e=>e.Id==package.Id))
                    DeliverWindowFocus(package,owner==null || owner==package.Id?windowId:-1,revision);
        });
    }
    private async void DeliverWindowFocus(InstalledExtension package,int windowId,long revision)
    {
        try{
            if(backgroundWindowFocusInterests.Contains(package.Id) && package.Background!=null)
                await EnsureBackground(package.Id).Ready.Task.WaitAsync(TimeSpan.FromSeconds(15));
            if(disposed || revision!=windowFocusRevision || !CurrentOwnedPackage(package))return;
            foreach(var endpoint in windowFocusListeners.Where(e=>e.Id==package.Id).ToArray())
                if(endpoints.TryGetValue(endpoint.DocumentId,out var live) && live==endpoint)
                    bridge.SendEvent(new {target=endpoint.Target,type="windows.focusChanged",windowId});
        }catch(Exception error){if(!disposed)Log.Write("Extension window focus: "+error.GetType().Name);}
    }
    private void ReconcileWindowFocus(IReadOnlyDictionary<string,InstalledExtension> enabled)
    {
        windowFocusListeners.RemoveWhere(e=>!enabled.ContainsKey(e.Id) || !endpoints.ContainsKey(e.DocumentId));
        backgroundWindowFocusInterests.RemoveWhere(id=>!enabled.ContainsKey(id));
    }
}
