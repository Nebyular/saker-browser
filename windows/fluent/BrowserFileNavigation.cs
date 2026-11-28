namespace SakerBrowser;

// A saved URL is data. Only an explicit browser action can select the native
// one-file grant entry; website navigation and generic loadURL never do so.
internal static class BrowserFileNavigation
{
    internal static string? IntentFor(string url,string? browserIntent)
    {
        if(browserIntent==null || !Uri.TryCreate(url,UriKind.Absolute,out var current) || !current.IsFile || current.UserInfo.Length!=0
            || !Uri.TryCreate(browserIntent,UriKind.Absolute,out var approved) || !approved.IsFile || approved.UserInfo.Length!=0)return null;
        // Fragment navigation changes the page position, not the chosen file.
        // Keep query/path/host differences significant; no new file is approved.
        var currentResource=new UriBuilder(current){Fragment=""}.Uri.AbsoluteUri;
        var approvedResource=new UriBuilder(approved){Fragment=""}.Uri.AbsoluteUri;
        return currentResource==approvedResource?url:null;
    }
}
