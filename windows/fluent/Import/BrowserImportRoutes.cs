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
            routes.Add(new("Safari history JSON",BrowserImportKind.SafariHistory,"Choose the history JSON file from a Safari export."));
            routes.Add(new("Safari extension list JSON",BrowserImportKind.SafariExtensions,"Imports your list of extensions for reference. Safari extensions can't be installed here."));
        }
        if(browser is ImportBrowserChoice.Chrome or ImportBrowserChoice.Edge){
            var chrome=browser==ImportBrowserChoice.Chrome;var name=chrome?"Chrome":"Edge";
            routes.Add(new("Bookmarks HTML",BrowserImportKind.BookmarksHtml,"Choose the HTML bookmarks export from "+name+"."));
            routes.Add(new("Saved form history · Web Data",chrome?BrowserImportKind.ChromeFormHistory:BrowserImportKind.EdgeFormHistory,"Close "+name+" and choose its Web Data file. The text you've typed into forms is imported and encrypted. Saker can't tell which sites it came from."));
            routes.Add(new("Saved tabs · Session snapshot",chrome?BrowserImportKind.ChromeSession:BrowserImportKind.EdgeSession,"Close "+name+" and choose a file whose name starts with Session_. The tabs are saved in Library → Imported sessions and don't open straight away."));
            routes.Add(new("Download folder · Preferences",BrowserImportKind.ChromiumPreferences,"Choose the Preferences file to import the download folder."));
            routes.Add(new("Default search · Preferences",BrowserImportKind.ChromiumSearchPreferences,"Choose the Preferences or Secure Preferences file to import the default search engine."));
            routes.Add(new("Custom search engines · Web Data",BrowserImportKind.ChromiumSearchEngines,"Close "+name+" and choose Web Data. After the preview, choose which search engines to keep."));
            if(chrome)routes.Add(new("Chrome history JSON",BrowserImportKind.ChromiumHistory,"Choose a history JSON file exported from Chrome."));
        }
        if(!routes.Any(route=>route.Kind==BrowserImportKind.BookmarksHtml))routes.Add(new("Bookmarks / Safari Reading List HTML",BrowserImportKind.BookmarksHtml,"Choose a bookmarks HTML file. If it has a Safari Reading List, that is imported separately."));
        routes.Add(new("Reading List HTML",BrowserImportKind.ReadingListHtml,"Choose a Reading List HTML file. If it doesn't say when you saved a page or whether you've read it, that shows as unknown."));
        if(browser!=ImportBrowserChoice.Safari)routes.Add(new("Reading List companion JSON",BrowserImportKind.ReadingListCompanion,"Choose a file exported by Saker's Reading List Transfer companion (version 1)."));
        routes.Add(new("Contacts vCard 3",BrowserImportKind.ContactsVCard,"Choose a contacts file (.vcf). Addresses are stored encrypted."));
        return routes.AsReadOnly();
    }

    internal static bool Includes(ImportBrowserChoice browser,BrowserImportKind kind)=>kind switch {
        BrowserImportKind.Chrome or BrowserImportKind.ChromeSession or BrowserImportKind.ChromeFormHistory=>browser==ImportBrowserChoice.Chrome,
        BrowserImportKind.Edge or BrowserImportKind.EdgeSession or BrowserImportKind.EdgeFormHistory=>browser==ImportBrowserChoice.Edge,
        _=>For(browser).Any(route=>route.Kind==kind)};
}
