namespace SakerBrowser;

internal enum BrowserImportKind { Chrome, Edge, SafariArchive, BookmarksHtml, SafariHistory, ChromiumHistory, PasswordCsv, SafariPayments, SafariExtensions, ContactsVCard, ChromeSession, EdgeSession, ChromiumPreferences, ReadingListHtml, ReadingListCompanion, ChromiumSearchPreferences, ChromiumSearchEngines, ChromeFormHistory, EdgeFormHistory }
internal enum BrowserImportCategory { Bookmarks, History, Passwords, Cookies, Passkeys, PaymentMethods, Addresses, OpenTabs, Settings, Extensions, ReadingList, Downloads, SearchEngines, FormValues }
internal enum BrowserImportAvailability { Available, Unavailable, Protected, Unsupported }
internal sealed record BrowserImportCategoryStatus(BrowserImportCategory Category,BrowserImportAvailability Availability,string Detail);
internal sealed record BrowserImportCategoryCount(BrowserImportCategory Category,int Count);
internal sealed record BrowserImportSource(BrowserImportKind Kind,string DisplayName,string Path)
{
    internal IReadOnlyList<BrowserImportCategoryStatus> Categories {get;init;}=[];
}
internal sealed class BrowserImportPreview
{
    internal BrowserImportSource Source {get;}
    internal IReadOnlyList<BrowserImportCategoryCount> CategoryCounts {get;}
    internal int BookmarkCount=>Batch.Bookmarks.Count;
    internal int HistoryCount=>Batch.History.Count;
    internal int ExtensionCount=>Batch.Extensions?.Count??0;
    internal int ReadingListCount=>Batch.ReadingList?.Count??0;
    internal int DownloadCount=>Batch.Downloads?.Count??0;
    internal int DownloadOmissionCount {get;}
    internal int SearchEngineCount=>Batch.SearchEngines?.Count??0;
    internal IReadOnlyList<SearchEngineOmission> SearchEngineOmissions {get;}
    internal int SettingsCount=>Batch.Settings==null?0:1;
    internal IReadOnlyList<ImportPreferencesOmission> SettingsOmissions {get;}
    internal int SessionBundleCount=>Batch.SessionBundles?.Count??0;
    internal int SessionWindowCount=>Batch.SessionBundles?.Sum(bundle=>bundle.Snapshot.Windows.Count)??0;
    internal int SessionTabCount=>Batch.SessionBundles?.Sum(bundle=>bundle.Snapshot.Windows.Sum(window=>window.Tabs.Count))??0;
    internal int SessionNavigationCount=>Batch.SessionBundles?.Sum(bundle=>bundle.Snapshot.Windows.Sum(window=>window.Tabs.Sum(tab=>tab.Navigations.Count)))??0;
    internal int FormValueCount {get;}
    internal IReadOnlyList<FormHistoryOmissionCount> FormValueOmissions {get;}
    internal FormHistorySourceReceipt? FormValueSourceReceipt {get;}
    internal int PasswordCount {get;}
    internal int PaymentCount {get;}
    internal int AddressCount {get;}
    internal int OlderHistoryCount {get;}
    internal int SkippedCount {get;}
    internal IReadOnlyList<string> Warnings {get;}
    internal ProfileImportBatch Batch {get;}
    internal int RetentionDays {get;}
    internal BrowserImportPreview(BrowserImportSource source,ProfileImportBatch batch,int retentionDays,int skipped,IEnumerable<string> warnings,int passwordCount=0,int paymentCount=0,int addressCount=0,int downloadOmissionCount=0,IReadOnlyList<ImportPreferencesOmission>? settingsOmissions=null,IReadOnlyList<SearchEngineOmission>? searchEngineOmissions=null,int formValueCount=0,IReadOnlyList<FormHistoryOmissionCount>? formValueOmissions=null,FormHistorySourceReceipt? formValueSourceReceipt=null)
    {
        FormValueCount=formValueCount;FormValueOmissions=Array.AsReadOnly((formValueOmissions??Array.Empty<FormHistoryOmissionCount>()).ToArray());FormValueSourceReceipt=formValueSourceReceipt;
        SearchEngineOmissions=Array.AsReadOnly((searchEngineOmissions??Array.Empty<SearchEngineOmission>()).ToArray());
        if(batch.SearchEngines!=null)batch=batch with{SearchEngines=SearchEngineRegistry.CopyImports(batch.SearchEngines)};
        SettingsOmissions=Array.AsReadOnly((settingsOmissions??Array.Empty<ImportPreferencesOmission>()).ToArray());
        Source=source;Batch=batch;RetentionDays=retentionDays;SkippedCount=skipped;PasswordCount=passwordCount;PaymentCount=paymentCount;AddressCount=addressCount;DownloadOmissionCount=downloadOmissionCount;
        OlderHistoryCount=retentionDays==0 ? 0 : batch.History.Count(value=>value.VisitedUtc<DateTimeOffset.UtcNow.AddDays(-retentionDays));
        CategoryCounts=Array.AsReadOnly(new[]{new BrowserImportCategoryCount(BrowserImportCategory.Bookmarks,BookmarkCount),new BrowserImportCategoryCount(BrowserImportCategory.History,HistoryCount),new BrowserImportCategoryCount(BrowserImportCategory.Extensions,ExtensionCount),new BrowserImportCategoryCount(BrowserImportCategory.Passwords,PasswordCount),new BrowserImportCategoryCount(BrowserImportCategory.PaymentMethods,PaymentCount),new BrowserImportCategoryCount(BrowserImportCategory.ReadingList,ReadingListCount),new BrowserImportCategoryCount(BrowserImportCategory.Addresses,AddressCount),new BrowserImportCategoryCount(BrowserImportCategory.OpenTabs,SessionTabCount),new BrowserImportCategoryCount(BrowserImportCategory.Downloads,DownloadCount),new BrowserImportCategoryCount(BrowserImportCategory.Settings,SettingsCount),new BrowserImportCategoryCount(BrowserImportCategory.SearchEngines,SearchEngineCount),new BrowserImportCategoryCount(BrowserImportCategory.FormValues,FormValueCount)});
        Warnings=Array.AsReadOnly(warnings.Distinct().ToArray());
    }
    // A reviewed subset is detached from both the source file and caller-owned
    // checkbox lists; retaining exact destination snapshot guards publication.
    internal BrowserImportPreview WithSearchEngineSelection(IReadOnlySet<int> indexes)
    {
        if(Batch.SearchEngines==null||indexes==null||indexes.Count==0||indexes.Any(i=>i<0||i>=Batch.SearchEngines.Count))throw new InvalidDataException("Select at least one reviewed search engine");
        var selected=Array.AsReadOnly(Batch.SearchEngines.Where((_,i)=>indexes.Contains(i)).ToArray());
        return new(Source,Batch with{SearchEngines=selected},RetentionDays,SkippedCount,Warnings,PasswordCount,PaymentCount,AddressCount,DownloadOmissionCount,SettingsOmissions,SearchEngineOmissions,FormValueCount,FormValueOmissions,FormValueSourceReceipt);
    }
}
internal sealed record BrowserImportResult(int BookmarksImported,int HistoryImported,int FoldersCreated,int DuplicatesSkipped,int OlderHistoryExcluded,int ExtensionsImported=0,int PasswordsImported=0,int PaymentsImported=0,int ReadingListImported=0,int AddressesImported=0,int SessionBundlesImported=0,int DownloadsImported=0,int DownloadProvenanceAdded=0,int SettingsImported=0,int SearchEnginesImported=0,int SearchCitationsAdded=0,int FormValuesImported=0);
internal sealed class BrowserImportSaveException(BrowserImportResult committedResult,Exception cause):IOException("The import was merged into the current profile, but saving failed. Keep the browser open and retry saving. "+cause.Message,cause)
{
    internal BrowserImportResult CommittedResult {get;}=committedResult;
}

// Initial category selection is shared with the native dialog. New secret-bearing
// routes must opt in explicitly; source availability alone never selects them.
internal static class BrowserImportSelectionPolicy
{
    internal static bool InitiallySelected(BrowserImportCategory category,bool available)=>available && category is not
        (BrowserImportCategory.Passwords or BrowserImportCategory.PaymentMethods or BrowserImportCategory.Addresses or BrowserImportCategory.FormValues
        or BrowserImportCategory.OpenTabs or BrowserImportCategory.Downloads or BrowserImportCategory.Settings or BrowserImportCategory.SearchEngines);
}
