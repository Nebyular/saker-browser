namespace SakerBrowser.Extensions;

internal sealed partial class ExtensionManager
{
    private readonly Dictionary<string,bool> toolbarPins=new(StringComparer.Ordinal);
    // Presentation changes must never raise Changed: that event retires native
    // authority and cancels active extension work. Live package references are
    // also preserved; only Save's detached registry DTO includes this setting.
    internal event Action? ToolbarPreferencesChanged;
    internal bool IsToolbarPinned(string id)
    {
        lock(gate)return toolbarPins.GetValueOrDefault(id);
    }
    internal void SetToolbarPinned(string id,bool pinned)
    {
        lock(gate){
            if(!installed.Any(value=>value.Id==id))throw new KeyNotFoundException("The extension is no longer installed.");
            var previous=toolbarPins.GetValueOrDefault(id,true);
            if(previous==pinned)return;
            toolbarPins[id]=pinned;
            try{Save();}catch{toolbarPins[id]=previous;throw;}
        }
        ToolbarPreferencesChanged?.Invoke();
    }
}
