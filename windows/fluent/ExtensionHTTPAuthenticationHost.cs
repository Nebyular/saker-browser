using System.Text.Json;
using SakerBrowser.Extensions;

namespace SakerBrowser;

internal sealed partial class WebKitHost
{
    private ExtensionHTTPAuthenticationNative? extensionHTTPAuthentication;
    private bool extensionHTTPAuthenticationInterests;
    internal bool SupportsExtensionHTTPAuthentication=>extensionHTTPAuthentication!=null && SupportsExtensionNetworkFiltering;
    // Snapshot of actual current ordinary-page publication, not future pages.
    // Attach returns true for a previously accepted page; a rejection is not cached.
    internal bool SetHTTPAuthenticationInterests(bool enabled)
    {
        extensionHTTPAuthenticationInterests=enabled;
        var accepted=!enabled || SupportsExtensionHTTPAuthentication;
        foreach(var tab in tabs.Where(value=>!value.IsExtensionHost && !value.Closed && !value.RendererTerminated && value.Page!=IntPtr.Zero).ToArray()){
            if(enabled){if(extensionHTTPAuthentication?.Attach(tab.Page)!=true)accepted=false;}
            else extensionHTTPAuthentication?.Detach(tab.Page);
        }
        return accepted;
    }
    private void HTTPAuthenticationEvent(IntPtr page,JsonElement data)
    {
        // Leave the borrowed native callback before waking a privileged realm.
        networkBrokerDispatcher.TryEnqueue(()=>{
            var tab=tabs.SingleOrDefault(value=>value.Page==page && !value.IsExtensionHost && !value.Closed && !value.RendererTerminated);
            if(disposed || tab==null || extensionRuntime==null)return;
            extensionRuntime.HTTPAuthenticationNotification(tab,data);
        });
    }
    internal bool HTTPAuthenticationCurrent(EngineTab tab,IntPtr page,long generation)
        =>!disposed && !tab.Closed && !tab.RendererTerminated && !tab.IsExtensionHost && tab.Page==page
            && tab.DocumentGeneration==generation && extensionHTTPAuthentication?.Contains(page)==true;
    internal void CompleteHTTPAuthentication(IntPtr page,string task,uint disposition,string? username=null,string? password=null)
    {
        if(!ulong.TryParse(task,System.Globalization.NumberStyles.None,System.Globalization.CultureInfo.InvariantCulture,out var token) || token==0)return;
        try{extensionHTTPAuthentication?.Complete(page,token,disposition,username,password);}
        catch{try{extensionHTTPAuthentication?.Complete(page,token,0);}catch{}}
    }
}
