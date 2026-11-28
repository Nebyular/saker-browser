using SakerBrowser.Extensions;

namespace SakerBrowser;

public sealed partial class MainWindow
{
    private ExtensionManager? toolbarPreferencesManager;
    private void InitializeExtensionToolbarPreferences(ExtensionManager manager)
    {
        DisposeExtensionToolbarPreferences();toolbarPreferencesManager=manager;
        manager.ToolbarPreferencesChanged+=ExtensionToolbarPreferencesChanged;manager.Changed+=ExtensionToolbarPreferencesChanged;
    }
    private void DisposeExtensionToolbarPreferences()
    {
        if(toolbarPreferencesManager is {} manager){manager.ToolbarPreferencesChanged-=ExtensionToolbarPreferencesChanged;manager.Changed-=ExtensionToolbarPreferencesChanged;}
        toolbarPreferencesManager=null;
    }
    private void ExtensionToolbarPreferencesChanged()=>DispatcherQueue.TryEnqueue(()=>{
        if(!closing&&ReferenceEquals(extensions,toolbarPreferencesManager))RefreshExtensionToolbar();
    });
    private bool IsExtensionPinned(string id)=>extensions?.IsToolbarPinned(id)==true;
    private void SetExtensionPinned(string id,bool pinned)
    {
        if(closing||extensions is not {} manager)return;
        try{manager.SetToolbarPinned(id,pinned);}
        catch(Exception error){Log.Write("Extension toolbar preference save: "+error.GetType().Name);StatusText.Text="Couldn't save the extension pin. Try again.";}
    }
}
