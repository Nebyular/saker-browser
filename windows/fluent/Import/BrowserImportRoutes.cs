namespace SakerBrowser;

internal enum ImportBrowserChoice { Chrome, Edge, Safari, Other }
internal sealed record BrowserImportRoute(string Name,BrowserImportKind Kind,string Help);

// Presentation routes share the existing strict readers. A browser choice only
// filters the UI; it never changes format validation or grants source access.
internal static class BrowserImportRoutes
{
    internal static IReadOnlyList<BrowserImportRoute> For(ImportBrowserChoice browser)
    {
        var routes=new List<BrowserImportRoute>();
        if(browser==ImportBrowserChoice.Safari){
            routes.Add(new("Safari browsing-data ZIP",BrowserImportKind.SafariArchive,"Choose the browsing-data ZIP exported from Safari on your Mac."));
            routes.Add(new("Safari history JSON",BrowserImportKind.SafariHistory,"Choose the history JSON from a supported Safari export."));
            routes.Add(new("Safari extension list JSON",BrowserImportKind.SafariExtensions,"Transfers the extension list for reference. Safari extension packages cannot be installed here."));
        }
        if(browser is ImportBrowserChoice.Chrome or ImportBrowserChoice.Edge){
            var chrome=browser==ImportBrowserChoice.Chrome;var name=chrome?"Chrome":"Edge";
            routes.Add(new("Bookmarks HTML",BrowserImportKind.BookmarksHtml,"Choose the HTML bookmarks export from "+name+"."));
            routes.Add(new("Saved form history · Web Data",chrome?BrowserImportKind.ChromeFormHistory:BrowserImportKind.EdgeFormHistory,"Close "+name+" and choose its Web Data file. Compatible saved text values are imported into encrypted storage; site origins remain unknown."));
            routes.Add(new("Saved tabs · Session snapshot",chrome?BrowserImportKind.ChromeSession:BrowserImportKind.EdgeSession,"Close "+name+" and choose an explicit Session_… file. Imported tabs are saved in Library → Imported sessions; they do not open immediately."));
            routes.Add(new("Download folder · Preferences",BrowserImportKind.ChromiumPreferences,"Choose Preferences to review the stored download-folder choice."));
            routes.Add(new("Default search · Preferences",BrowserImportKind.ChromiumSearchPreferences,"Choose Preferences or Secure Preferences to review a supported stored search choice."));
            routes.Add(new("Custom search engines · Web Data",BrowserImportKind.ChromiumSearchEngines,"Close "+name+" and choose Web Data. Select the search definitions to keep after preview."));
            if(chrome)routes.Add(new("Chrome history JSON",BrowserImportKind.ChromiumHistory,"Choose a supported Chrome history JSON export."));
        }
        if(!routes.Any(route=>route.Kind==BrowserImportKind.BookmarksHtml))routes.Add(new("Bookmarks / Safari Reading List HTML",BrowserImportKind.BookmarksHtml,"Choose an HTML bookmarks export. A supported Safari Reading List is kept separately."));
        routes.Add(new("Reading List HTML",BrowserImportKind.ReadingListHtml,"Choose a Reading List HTML file. Missing read state and dates remain unknown."));
        if(browser!=ImportBrowserChoice.Safari)routes.Add(new("Reading List companion JSON",BrowserImportKind.ReadingListCompanion,"Choose a version 1 export from the project's Reading List Transfer companion."));
        routes.Add(new("Contacts vCard 3",BrowserImportKind.ContactsVCard,"Choose a separate .vcf Contacts export. Addresses are stored encrypted."));
        return routes.AsReadOnly();
    }

    internal static bool Includes(ImportBrowserChoice browser,BrowserImportKind kind)=>kind switch {
        BrowserImportKind.Chrome or BrowserImportKind.ChromeSession or BrowserImportKind.ChromeFormHistory=>browser==ImportBrowserChoice.Chrome,
        BrowserImportKind.Edge or BrowserImportKind.EdgeSession or BrowserImportKind.EdgeFormHistory=>browser==ImportBrowserChoice.Edge,
        _=>For(browser).Any(route=>route.Kind==kind)};
}
