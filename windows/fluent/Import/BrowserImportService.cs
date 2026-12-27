using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Security.Cryptography;

namespace SakerBrowser;

// Preview captures an inert immutable batch on at most two workers. Apply does
// not reopen sources or retarget a selected profile after an await. Portable
// secrets are opt-in, worker-parsed and sealed before a preview is returned.
internal static class BrowserImportService
{
    private static readonly SemaphoreSlim Workers=new(2,2);
    internal static Task<IReadOnlyList<BrowserImportSource>> DiscoverAsync(CancellationToken cancellation=default)=>Worker<IReadOnlyList<BrowserImportSource>>(workerCancellation=>{
        cancellation=workerCancellation;
        var found=new List<BrowserImportSource>();var local=Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        foreach(var (kind,name,relative) in new[]{(BrowserImportKind.Chrome,"Chrome",@"Google\Chrome\User Data"),(BrowserImportKind.Edge,"Edge",@"Microsoft\Edge\User Data")}){
            var root=Path.Combine(local,relative);if(!Directory.Exists(root))continue;
            try {
                ImportFiles.Validate(root,true);
                foreach(var directory in Directory.EnumerateDirectories(root).Take(129)){
                    cancellation.ThrowIfCancellationRequested();var leaf=Path.GetFileName(directory);
                    if(leaf!="Default" && !Regex.IsMatch(leaf,@"^Profile [0-9]{1,6}$",RegexOptions.CultureInvariant,TimeSpan.FromMilliseconds(100)))continue;
                    if(found.Count>=128)break;
                    try{found.Add(Describe(directory,kind,name+" — "+leaf));}catch(IOException){}catch(UnauthorizedAccessException){}
                }
            }catch(IOException){}catch(UnauthorizedAccessException){}
        }
        return Array.AsReadOnly(found.ToArray());
    },cancellation);

    internal static Task<BrowserImportSource> DescribeFileAsync(string path,BrowserImportKind kind,CancellationToken cancellation=default)=>Worker(_=>Describe(path,kind,kind switch {BrowserImportKind.ContactsVCard=>"Contacts vCard3 export",BrowserImportKind.SafariArchive=>"Safari export ZIP",BrowserImportKind.SafariHistory=>"Safari history JSON",BrowserImportKind.ChromiumHistory=>"Chrome history JSON",BrowserImportKind.BookmarksHtml=>"Bookmarks / Safari Reading List HTML",BrowserImportKind.ReadingListHtml=>"Reading List HTML (Netscape-style links)",BrowserImportKind.ReadingListCompanion=>"Reading List companion JSON",BrowserImportKind.PasswordCsv=>"Password CSV export",BrowserImportKind.SafariPayments=>"Safari payment cards JSON",BrowserImportKind.SafariExtensions=>"Safari extensions JSON",BrowserImportKind.ChromeSession=>"Selected Chrome session snapshot",BrowserImportKind.EdgeSession=>"Selected Edge session snapshot",BrowserImportKind.ChromiumPreferences=>"Selected Chromium Preferences file",BrowserImportKind.ChromiumSearchPreferences=>"Selected Chromium stored search choice",BrowserImportKind.ChromiumSearchEngines=>"Selected Chromium custom search definitions",BrowserImportKind.ChromeFormHistory=>"Selected Chrome form-history file (unverified)",BrowserImportKind.EdgeFormHistory=>"Selected Edge form-history file (unverified)",_=>kind+" profile"}),cancellation);

    private static BrowserImportSource Describe(string path,BrowserImportKind kind,string label)
    {
        if(!Enum.IsDefined(kind))throw new ArgumentException("Unsupported browser source");
        var profile=kind is BrowserImportKind.Chrome or BrowserImportKind.Edge;
        var session=kind is BrowserImportKind.ChromeSession or BrowserImportKind.EdgeSession;
        var full=ImportFiles.Validate(path,profile);
        if(session){var match=Regex.Match(Path.GetFileName(full),@"\ASession_([0-9]{1,20})\z",RegexOptions.CultureInvariant,TimeSpan.FromMilliseconds(100));if(!match.Success||!long.TryParse(match.Groups[1].Value,NumberStyles.None,CultureInfo.InvariantCulture,out var stamp)||stamp<=0)throw new InvalidDataException("Choose an explicit Session_<time> snapshot, not a Tabs_ stream or profile directory");}
        else if(kind==BrowserImportKind.ChromiumPreferences){if(Path.GetFileName(full)!="Preferences" && !string.Equals(Path.GetExtension(full),".json",StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("Choose Preferences explicitly or a JSON copy; Secure Preferences is unsupported");}
        else if(kind==BrowserImportKind.ChromiumSearchPreferences){var name=Path.GetFileName(full);if(!name.Equals("Preferences",StringComparison.OrdinalIgnoreCase) && !name.Equals("Secure Preferences",StringComparison.OrdinalIgnoreCase) && !Path.GetExtension(full).Equals(".json",StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("Choose Preferences, Secure Preferences or a JSON copy explicitly for stored search-choice review");}
        else if(kind==BrowserImportKind.ChromiumSearchEngines){if(!Path.GetFileName(full).Equals("Web Data",StringComparison.OrdinalIgnoreCase)&&!Path.GetExtension(full).Equals(".sqlite",StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("Choose a closed Web Data160 snapshot or an explicit .sqlite copy; Account Web Data is unsupported");}
        else if(kind is BrowserImportKind.ChromeFormHistory or BrowserImportKind.EdgeFormHistory){if(!Path.GetFileName(full).Equals("Web Data",StringComparison.OrdinalIgnoreCase)&&!Path.GetExtension(full).Equals(".sqlite",StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("Choose a closed ordinary Web Data160 snapshot or an explicit .sqlite copy; Account Web Data is unsupported");}
        else if(!profile){var extension=Path.GetExtension(full).ToLowerInvariant();if(kind==BrowserImportKind.SafariArchive ? extension!=".zip" : kind is BrowserImportKind.BookmarksHtml or BrowserImportKind.ReadingListHtml ? extension is not (".html" or ".htm") : kind==BrowserImportKind.ContactsVCard ? extension!=".vcf" : kind==BrowserImportKind.PasswordCsv ? extension!=".csv" : extension!=".json")throw new InvalidDataException("Choose the matching browser export format");}
        var formHistoryFile=kind is BrowserImportKind.ChromeFormHistory or BrowserImportKind.EdgeFormHistory;
        var statuses=new List<BrowserImportCategoryStatus>();
        foreach(var category in Enum.GetValues<BrowserImportCategory>()){
            var availability=BrowserImportAvailability.Unsupported;var detail="Saker can't import this yet. The data you already have isn't changed.";
            if(category==BrowserImportCategory.FormValues){
                var hasFormSource=formHistoryFile || profile && File.Exists(Path.Combine(full,"Web Data"));
                availability=hasFormSource?BrowserImportAvailability.Available:profile?BrowserImportAvailability.Unavailable:BrowserImportAvailability.Unsupported;
                detail=hasFormSource?"The text you've typed into website forms, stored encrypted. Close the other browser first. Saker reads only database version 160 and refuses others. The preview shows only counts. Names, values, dates and use counts are kept where possible. Saker can't tell which site a value came from, so it asks you to confirm the site each time you fill one. Entries that depend on a field's label are left out. Saker can't confirm whether the file came from Chrome or Edge.":profile?"This profile has no saved form history.":"Choose a Chrome or Edge profile folder, or its Web Data file. Saker can't import form history from Safari.";
            }
            if(category==BrowserImportCategory.Settings && kind==BrowserImportKind.ChromiumPreferences){availability=BrowserImportAvailability.Available;detail="Imports the download folder only. Settings for startup, search, how long history is kept, download prompts, and anything set by an organisation or account are left out. This hasn't been confirmed to work with Edge's own files.";}
            if(category==BrowserImportCategory.Settings && kind==BrowserImportKind.ChromiumSearchPreferences){availability=BrowserImportAvailability.Available;detail="Imports the default search engine, if it's one Saker already has. Custom engines aren't imported here, and Saker can't tell whether an organisation, extension or account overrides the choice, or whether the setting was changed. Other settings stay as they are. This hasn't been confirmed to work with Chrome's and Edge's own files.";}
            if(category is BrowserImportCategory.Passwords or BrowserImportCategory.Cookies or BrowserImportCategory.Passkeys or BrowserImportCategory.PaymentMethods){
                availability=profile?BrowserImportAvailability.Protected:BrowserImportAvailability.Unavailable;
                detail=profile?"Saker can't read this from the browser's protected storage. Use an exported file if Saker supports one for it.":"This kind of file doesn't include this, or Saker can't read it.";
            }
            if(category==BrowserImportCategory.Passwords && kind is BrowserImportKind.SafariArchive or BrowserImportKind.PasswordCsv){availability=BrowserImportAvailability.Available;detail="Passwords, notes and one-time code details from the file, stored encrypted for your Windows account. You can fill a password yourself on the HTTPS site it was saved for, if Saker supports its sign-in form.";}
            if(category==BrowserImportCategory.PaymentMethods && kind is BrowserImportKind.SafariArchive or BrowserImportKind.SafariPayments){availability=BrowserImportAvailability.Available;detail="Payment cards from a Safari export, stored encrypted for your Windows account. Saker can't fill in cards yet.";}
            if(category==BrowserImportCategory.Extensions && (kind is BrowserImportKind.SafariArchive or BrowserImportKind.SafariExtensions || profile)){
                availability=profile && !Directory.Exists(Path.Combine(full,"Extensions"))?BrowserImportAvailability.Unavailable:BrowserImportAvailability.Available;
                detail="A list of your extensions, with their names, IDs and store details. The extensions themselves aren't installed.";
            }
            if(category==BrowserImportCategory.Bookmarks && (profile || kind is BrowserImportKind.BookmarksHtml or BrowserImportKind.SafariArchive)){
                availability=BrowserImportAvailability.Available;detail="Bookmarks and folders. If the same address is in the same folder twice, it's kept once.";
                if(profile && !File.Exists(Path.Combine(full,"Bookmarks")) && !File.Exists(Path.Combine(full,"AccountBookmarks"))){availability=File.Exists(Path.Combine(full,"EncryptedBookmarks2")) || File.Exists(Path.Combine(full,"EncryptedAccountBookmarks2")) ? BrowserImportAvailability.Protected : BrowserImportAvailability.Unavailable;detail="No bookmarks file that Saker can read was found. Export your bookmarks as HTML from the other browser instead.";}
                if(profile && (File.Exists(Path.Combine(full,"EncryptedBookmarks2")) || File.Exists(Path.Combine(full,"EncryptedAccountBookmarks2"))))detail+=" Encrypted bookmarks are left out, so an HTML export from the other browser may include more.";
            }
            if(category==BrowserImportCategory.History && (profile || kind is BrowserImportKind.SafariHistory or BrowserImportKind.ChromiumHistory or BrowserImportKind.SafariArchive)){
                availability=BrowserImportAvailability.Available;detail=profile ? "Each visit in your history, read from a private copy. Close the other browser before you preview." : "The visits in the file, with their times. If Safari gives only a total for a page, Saker doesn't make up the separate visits.";
                if(profile && !File.Exists(Path.Combine(full,"History"))){availability=BrowserImportAvailability.Unavailable;detail="No history database found.";}
            }
            if(category==BrowserImportCategory.Downloads){
                if(profile){availability=File.Exists(Path.Combine(full,"History"))?BrowserImportAvailability.Available:BrowserImportAvailability.Unavailable;detail=availability==BrowserImportAvailability.Available?"A list of past downloads. Close the other browser first. Saker reads only database version 70. File locations, redirects and the other browser's warnings are kept for reference, but the files aren't copied, opened, checked or resumed. Addresses that contain sign-in details or the file's own data are left out, as is the browser's internal data, with the reasons recorded.":"This profile has no download history.";}
                else if(kind==BrowserImportKind.SafariArchive){availability=BrowserImportAvailability.Unavailable;detail="Safari's export doesn't include download history, and Saker has no other way to import it from Safari.";}
                else detail="This kind of file has no download history that Saker can read. Choose a Chrome or Edge profile, and close that browser first.";
            }
            if(category==BrowserImportCategory.OpenTabs){
                if(session){availability=BrowserImportAvailability.Available;detail="The windows and tabs in the session file you chose (Session_<time>). Saker refuses encrypted files and formats it doesn't know. The addresses and window details are saved separately, and no tabs open. The file may not match what's open in the other browser now.";}
                else detail="To import open tabs, choose a Chrome or Edge file named Session_<time>. Saker doesn't look for the newest one, and it can't read Tabs_ files, encrypted files or Safari sessions. Only the addresses are imported.";
            }
            if(category==BrowserImportCategory.Addresses){
                if(kind==BrowserImportKind.ContactsVCard){availability=BrowserImportAvailability.Available;detail="Contacts from a vCard 3 file, stored encrypted for your Windows account. The preview shows only counts. Saker can't fill in addresses yet.";}
                else if(kind==BrowserImportKind.SafariArchive){availability=BrowserImportAvailability.Unavailable;detail="Safari's export doesn't include contacts or addresses. Export them from Contacts as a vCard 3 file instead.";}
                else if(profile){availability=File.Exists(Path.Combine(full,"Web Data"))?BrowserImportAvailability.Available:BrowserImportAvailability.Unavailable;detail=availability==BrowserImportAvailability.Available?"Saved addresses, stored encrypted. Close the other browser first. Saker reads only database version 161, and refuses the file if the browser is still using it or left temporary files beside it. The preview shows only counts. This hasn't been widely tested with real Chrome and Edge profiles.":"This profile has no saved addresses.";}
                else detail="This kind of file has no addresses that Saker can read. Choose a vCard 3 contacts file, or a Chrome or Edge profile with database version 161, and close that browser first.";
            }
            if(category==BrowserImportCategory.ReadingList){
                if(kind==BrowserImportKind.ReadingListCompanion){availability=BrowserImportAvailability.Available;detail="Your Reading List from Saker's own companion file (version 1), which isn't a Google export. Web pages keep their dates and whether you've read them. Offline copies and the date you first read a page aren't included. Saker can't confirm the browser name and version in the file.";}
                else if(kind==BrowserImportKind.ReadingListHtml){availability=BrowserImportAvailability.Available;detail="Every web link in the file becomes a Reading List entry. Dates and read status that aren't in the file show as unknown. Offline copies aren't imported. This hasn't been confirmed with every kind of Chrome and Edge export.";}
                else if(kind is BrowserImportKind.BookmarksHtml or BrowserImportKind.SafariArchive){availability=BrowserImportAvailability.Available;detail="Your Safari Reading List, kept separate from bookmarks. Dates are kept if the file has them. Whether you've read a page shows as Unknown if the file doesn't say. Offline copies aren't imported.";}
                else detail="Saker can't read the Reading List directly from a Chrome or Edge profile. A bookmarks folder with that name isn't treated as one.";
            }
            if(category==BrowserImportCategory.SearchEngines && kind==BrowserImportKind.ChromiumSearchEngines){availability=BrowserImportAvailability.Available;detail="Search engines you added yourself, from a Web Data file with database version 160. Close the other browser first. Only simple HTTPS search addresses work. Built-in engines and ones stored in an account aren't imported. Importing doesn't change the search engine you use, and Saker can't check where the file came from or whether it was changed.";}
            if(PasswordManagerPolicy.UsesExternalManagers && category is BrowserImportCategory.Passwords or BrowserImportCategory.PaymentMethods){availability=BrowserImportAvailability.Unsupported;detail="Use your password manager's extension to import and manage passwords and payment cards.";}
            statuses.Add(new(category,availability,detail));
        }
        return new(kind,label,full){Categories=Array.AsReadOnly(statuses.ToArray())};
    }

    internal static Task<BrowserImportPreview> PreviewAsync(BrowserImportSource source,IReadOnlySet<BrowserImportCategory> selection,int retentionDays,CancellationToken cancellation=default,WindowsDataVault? destinationVault=null,ImportedSessionArchiveSnapshot? destinationSessions=null,DownloadHistorySnapshot? destinationDownloads=null,BrowserSettings? destinationSettings=null,SearchEngineSnapshot? destinationSearchEngines=null)
    {
        if(retentionDays<0 || retentionDays>3650)throw new ArgumentOutOfRangeException(nameof(retentionDays));
        var requested=selection.ToHashSet();
        if(PasswordManagerPolicy.UsesExternalManagers && requested.Any(category=>category is BrowserImportCategory.Passwords or BrowserImportCategory.PaymentMethods))throw new NotSupportedException("Passwords and payment cards are managed by password manager extensions.");
        return WorkerAsync(async workerCancellation=>{
            cancellation=workerCancellation;
            var current=Describe(source.Path,source.Kind,source.DisplayName);
            if(requested.Count==0 || requested.Any(category=>!current.Categories.Any(value=>value.Category==category && value.Availability==BrowserImportAvailability.Available)))throw new InvalidDataException("Choose only available browser data categories");
            var bookmarks=new List<ProfileImportBookmark>();var history=new List<ProfileImportVisit>();var folders=new HashSet<string>(StringComparer.OrdinalIgnoreCase);var extensions=new List<ProfileImportExtension>();var reading=new List<ProfileImportReadingList>();var warnings=new List<string>();var skipped=0;
            using var secrets=new ImportPortableSecrets();
            using var addressInputs=new AddressInputs();
            var wantsSecrets=requested.Contains(BrowserImportCategory.Passwords)||requested.Contains(BrowserImportCategory.PaymentMethods)||requested.Contains(BrowserImportCategory.Addresses)||requested.Contains(BrowserImportCategory.FormValues);
            if(wantsSecrets && destinationVault==null)throw new InvalidOperationException("A destination profile is required to preview secure data");
            var wantsSessions=requested.Contains(BrowserImportCategory.OpenTabs);
            if(wantsSessions && destinationSessions==null)throw new InvalidOperationException("A destination session archive is required to preview a session snapshot");
            var sessions=new List<ImportedSessionBundleRecord>();
            var wantsDownloads=requested.Contains(BrowserImportCategory.Downloads);
            if(wantsDownloads && destinationDownloads==null)throw new InvalidOperationException("A destination download-history snapshot is required to preview downloads");
            IReadOnlyList<DownloadHistoryImportRecord>? downloads=null;var downloadOmissions=0;
            var wantsSettings=requested.Contains(BrowserImportCategory.Settings);
            if(wantsSettings && destinationSettings==null)throw new InvalidOperationException("A destination settings snapshot is required to preview preferences");
            ProfileImportSettingsPatch? settingsPatch=null;IReadOnlyList<ImportPreferencesOmission> settingsOmissions=Array.Empty<ImportPreferencesOmission>();
            var wantsSearch=requested.Contains(BrowserImportCategory.SearchEngines);
            if(wantsSearch&&destinationSearchEngines==null)throw new InvalidOperationException("A destination search registry is required to preview custom engines");
            IReadOnlyList<SearchEngineImportRecord>? searchEngines=null;IReadOnlyList<SearchEngineOmission> searchOmissions=Array.Empty<SearchEngineOmission>();
            ChromiumFormHistoryPreview? formHistory=null;
            void Inventory(InventoryImportResult imported){extensions.AddRange(imported.Entries);skipped+=imported.Skipped;warnings.AddRange(imported.Warnings);}
            void Html(string html){
                var parsed=ProfileStore.ParseBookmarksHtml(html,cancellation);
                if(requested.Contains(BrowserImportCategory.Bookmarks)){bookmarks.AddRange(parsed.Batch.Bookmarks);folders.UnionWith(parsed.Batch.Folders);}
                if(requested.Contains(BrowserImportCategory.ReadingList))reading.AddRange(parsed.Batch.ReadingList??Array.Empty<ProfileImportReadingList>());
                skipped+=parsed.Skipped;
                if(parsed.Batch.ReadingList?.Count>0)warnings.Add(requested.Contains(BrowserImportCategory.ReadingList)?"Your Safari Reading List is kept separate from bookmarks, with any dates in the file. The file doesn't say which pages you've read, so they show as Unknown. Offline copies aren't imported.":"You didn't choose Reading List, so its pages were left out. They weren't added to your bookmarks.");
            }
            if(source.Kind is BrowserImportKind.ChromeFormHistory or BrowserImportKind.EdgeFormHistory){
                // The reader seals and clears temporary values before returning.
                // Preserve its exact expected vault for the existing atomic commit;
                // Apply never reopens the source or reconstructs plaintext inputs.
                formHistory=await ImportChromiumFormHistory.ReadAsync(current.Path,source.Kind==BrowserImportKind.ChromeFormHistory?FormHistoryDeclaredBrowser.Chrome:FormHistoryDeclaredBrowser.Edge,destinationVault!,cancellation).ConfigureAwait(false);
                if(!ReferenceEquals(formHistory.ExpectedVault,destinationVault))throw new InvalidOperationException("Saved secure data changed; preview the import again");
                skipped+=formHistory.TypedOmissions.Sum(value=>value.Count);warnings.AddRange(formHistory.Warnings);
            }else if(source.Kind==BrowserImportKind.ChromiumSearchEngines){
                var imported=ImportCustomSearchChromium.Read(current.Path,cancellation);searchEngines=imported.Records;searchOmissions=imported.Omissions;skipped+=searchOmissions.Count;warnings.AddRange(imported.Warnings);
            }else if(source.Kind==BrowserImportKind.ChromiumSearchPreferences){
                var imported=ImportChromiumSearchPreferences.Read(current.Path,cancellation);settingsPatch=imported.Settings;settingsOmissions=imported.Omissions;
                warnings.Add("This is the search engine in the other browser's saved settings. It may not be the one that browser really uses, and Saker can't check it. Importing chooses Saker's own entry for that engine. Custom engines, search suggestions, and settings from an organisation, extension or account aren't imported. Your download folder, startup and history settings stay as they are. Nothing is searched while importing. This hasn't been confirmed with real Chrome and Edge files.");
            }else if(source.Kind==BrowserImportKind.ChromiumPreferences){
                var imported=ImportChromiumPreferences.Read(current.Path,cancellation);settingsPatch=imported.Settings;settingsOmissions=imported.Omissions;
                warnings.Add("This is the folder in the other browser's saved settings. An organisation or a synced account may override it there. Your startup, search, history and download prompt settings stay as they are. Saker doesn't check that the folder exists or create it, and its drive letter may lead to a network location. This hasn't been confirmed to work with Edge's own files.");
            }else if(source.Kind is BrowserImportKind.Chrome or BrowserImportKind.Edge){
                if(requested.Contains(BrowserImportCategory.Bookmarks))foreach(var name in new[]{"Bookmarks","AccountBookmarks"}){
                    var file=Path.Combine(current.Path,name);if(!File.Exists(file))continue;
                    using var input=ImportFiles.Open(file,ImportFiles.TextLimit);var parsed=ParseChromiumBookmarks(ImportFiles.Read(input,ImportFiles.TextLimit,cancellation),name=="AccountBookmarks" ? "Account bookmarks" : "",cancellation);
                    bookmarks.AddRange(parsed.Batch.Bookmarks);folders.UnionWith(parsed.Batch.Folders);skipped+=parsed.Skipped;
                }
                if(wantsDownloads){
                    // Both categories borrow the same closed, privately captured
                    // image. Apply consumes this immutable batch without source IO.
                    var captured=ImportDownloadChromium.ReadCombined(Path.Combine(current.Path,"History"),current.Kind==BrowserImportKind.Chrome?"Chrome":"Edge",requested.Contains(BrowserImportCategory.History),cancellation);
                    downloads=captured.Records;history.AddRange(captured.Visits);skipped+=captured.VisitsSkipped;
                    warnings.AddRange(captured.Warnings);downloadOmissions=captured.OmissionCount;
                }else if(requested.Contains(BrowserImportCategory.History)){history.AddRange(ImportSqlite.ReadChromium(Path.Combine(current.Path,"History"),cancellation,out var omitted));skipped+=omitted;}
                if(requested.Contains(BrowserImportCategory.Extensions))Inventory(ImportExtensionInventory.ReadChromiumProfile(current.Path,current.Kind,cancellation));
                if(requested.Contains(BrowserImportCategory.FormValues)){
                    // The folder route uses exactly the same bounded closed-file
                    // reader as explicit file selection. No directory scan or
                    // schema fallback extends its source authority.
                    formHistory=await ImportChromiumFormHistory.ReadAsync(Path.Combine(current.Path,"Web Data"),current.Kind==BrowserImportKind.Chrome?FormHistoryDeclaredBrowser.Chrome:FormHistoryDeclaredBrowser.Edge,destinationVault!,cancellation).ConfigureAwait(false);
                    if(!ReferenceEquals(formHistory.ExpectedVault,destinationVault))throw new InvalidOperationException("Saved secure data changed; preview the import again");
                    skipped+=formHistory.TypedOmissions.Sum(value=>value.Count);warnings.AddRange(formHistory.Warnings);
                }
                if(requested.Contains(BrowserImportCategory.Addresses)){
                    // Explicitly adopted closed/checkpointed WAL-header route:
                    // the adapter still holds deny-write/delete ownership,
                    // refuses every sidecar and verifies original identity/hash.
                    using var parsed=ImportAddressChromium.Read(Path.Combine(current.Path,"Web Data"),current.Kind==BrowserImportKind.Chrome?"Chrome":"Edge",cancellation,allowClosedCheckpointedWal:true);
                    warnings.AddRange(parsed.Warnings);warnings.Add("Addresses can be imported only from database version 161, with the other browser closed and no temporary files left beside it. Addresses stored in an account aren't imported.");
                    foreach(var record in parsed.Records){cancellation.ThrowIfCancellationRequested();addressInputs.Values.Add(new("Imported contact",record));}
                }
                if(File.Exists(Path.Combine(current.Path,"EncryptedBookmarks2")) || File.Exists(Path.Combine(current.Path,"EncryptedAccountBookmarks2")))warnings.Add("Encrypted bookmarks weren't read. To include them, export your bookmarks as HTML from the other browser.");
            } else if(source.Kind is BrowserImportKind.ChromeSession or BrowserImportKind.EdgeSession){
                // The frozen parser owns the bounded immutable native capture;
                // do not reopen it through the text-file route or scan siblings.
                var parsed=ImportSessionChromium.Preview(current.Path,cancellation);
                var browser=source.Kind==BrowserImportKind.ChromeSession?"Chrome":"Edge";
                sessions.Add(ImportedSessionBundles.Create(browser+" session snapshot — "+Path.GetFileName(current.Path),browser,Path.GetFileName(current.Path),parsed));
                skipped+=parsed.Exclusions.Count;warnings.AddRange(parsed.Warnings);
                warnings.Add("This "+browser+" session file may not match what's open there now. Importing saves the addresses separately. It doesn't open tabs or change the ones you have in Saker.");
                warnings.Add($"Left out: {parsed.Exclusions.Count} page or tab records and {parsed.ExcludedWindows.Count} special windows, such as app windows, and {parsed.OmittedSensitiveFields} sensitive details. Page contents, form text, stored site data and sign-ins aren't restored.");
            } else {
                using var input=ImportFiles.Open(current.Path,source.Kind==BrowserImportKind.SafariArchive ? 64L*1024*1024 : ImportFiles.TextLimit);
                if(source.Kind==BrowserImportKind.ContactsVCard){
                    var bytes=ImportFiles.ReadSensitive(input,ImportAddressVCard.MaxFileBytes,cancellation);
                    try{using var parsed=ImportAddressVCard.Parse(bytes,cancellation);warnings.AddRange(parsed.Warnings);foreach(var record in parsed.Records){cancellation.ThrowIfCancellationRequested();addressInputs.Values.Add(new("Imported contact",record));}}finally{CryptographicOperations.ZeroMemory(bytes);}
                }
                else if(source.Kind==BrowserImportKind.ReadingListCompanion){
                    var parsed=ImportReadingListCompanion.Parse(ImportFiles.Read(input,ImportFiles.TextLimit,cancellation),cancellation);
                    ImportFiles.VerifyOpenPath(input,current.Path);
                    reading.AddRange(parsed.Entries);skipped+=parsed.Skipped;
                    warnings.Add("Pages keep their dates and whether you've read them. The date you first read a page isn't in the file, so it shows as unknown. Entries Saker can't read are skipped, and a file with repeated fields is refused. Saker can't confirm the browser name and version in the file. Offline copies aren't imported. This is Saker's own companion format, which is different from Google's HTML export.");
                }
                else if(source.Kind==BrowserImportKind.ReadingListHtml){
                    // Explicit source selection assigns list membership. Keep
                    // Safari's identifier-based bookmark route unchanged.
                    var parsed=ImportReadingListHtml.Parse(ImportFiles.Text(ImportFiles.Read(input,ImportFiles.TextLimit,cancellation)),cancellation);
                    ImportFiles.VerifyOpenPath(input,current.Path);
                    reading.AddRange(parsed.Entries);skipped+=parsed.Skipped;
                    warnings.Add("Every web link in this file becomes a Reading List entry, whichever folder it's in. Dates are kept if Saker can read them. Missing dates and read status show as unknown. Comments, scripts and styles in the file are ignored, and offline copies aren't loaded. This hasn't been confirmed with real Chrome and Edge exports.");
                }
                else if(source.Kind==BrowserImportKind.BookmarksHtml)Html(ImportFiles.Text(ImportFiles.Read(input,ImportFiles.TextLimit,cancellation)));
                else if(source.Kind==BrowserImportKind.SafariArchive){
                    using var archive=new ZipArchive(input,ZipArchiveMode.Read,false);if(archive.Entries.Count>1024)throw new InvalidDataException("Export archive has too many entries");
                    long expanded=0;var selectedFiles=0;
                    foreach(var entry in archive.Entries){
                        cancellation.ThrowIfCancellationRequested();ValidateEntry(entry);expanded=checked(expanded+entry.Length);if(expanded>128L*1024*1024)throw new InvalidDataException("Export archive expands beyond 128 MiB");
                        if(entry.FullName.EndsWith('/'))continue;
                        var extension=Path.GetExtension(entry.FullName).ToLowerInvariant();
                        if(extension is ".html" or ".htm" && (requested.Contains(BrowserImportCategory.Bookmarks)||requested.Contains(BrowserImportCategory.ReadingList))){Html(ReadEntry(entry,cancellation));selectedFiles++;}
                        else if(extension==".csv" && requested.Contains(BrowserImportCategory.Passwords)){
                            var bytes=ReadEntryBytes(entry,cancellation);try{secrets.ReadPasswords(bytes,cancellation);selectedFiles++;}finally{CryptographicOperations.ZeroMemory(bytes);}
                        }
                        else if(extension==".json" && requested.Any(category=>category is BrowserImportCategory.History or BrowserImportCategory.Extensions or BrowserImportCategory.PaymentMethods)){
                            var bytes=ReadEntryBytes(entry,cancellation);
                            try {
                                var type=ImportPortableSecrets.SafariDataType(bytes,false);
                                if(type=="history" && requested.Contains(BrowserImportCategory.History) || type=="extensions" && requested.Contains(BrowserImportCategory.Extensions) || type=="payment_cards" && requested.Contains(BrowserImportCategory.PaymentMethods))ImportPortableSecrets.SafariDataType(bytes);
                                if(type=="history" && requested.Contains(BrowserImportCategory.History)){using var document=JsonDocument.Parse(JsonBytes(bytes),new(){MaxDepth=64});history.AddRange(ParseHistory(document.RootElement,true,ref skipped,warnings,cancellation));selectedFiles++;}
                                else if(type=="extensions" && requested.Contains(BrowserImportCategory.Extensions)){using var document=JsonDocument.Parse(JsonBytes(bytes),new(){MaxDepth=64});Inventory(ImportExtensionInventory.ReadSafari(document.RootElement,entry.FullName,cancellation));selectedFiles++;}
                                else if(type=="payment_cards" && requested.Contains(BrowserImportCategory.PaymentMethods)){secrets.ReadPayments(bytes,cancellation);selectedFiles++;}
                            }finally{CryptographicOperations.ZeroMemory(bytes);}
                        }
                    }
                    if(selectedFiles==0)throw new InvalidDataException("No selected supported data was found in this export archive");
                } else if(source.Kind==BrowserImportKind.PasswordCsv){var bytes=ImportFiles.ReadSensitive(input,ImportFiles.TextLimit,cancellation);try{secrets.ReadPasswords(bytes,cancellation);}finally{CryptographicOperations.ZeroMemory(bytes);}}
                else if(source.Kind is BrowserImportKind.SafariPayments or BrowserImportKind.SafariExtensions){
                    var bytes=ImportFiles.ReadSensitive(input,ImportFiles.TextLimit,cancellation);
                    try{var type=ImportPortableSecrets.SafariDataType(bytes);if(source.Kind==BrowserImportKind.SafariPayments){if(type!="payment_cards")throw new InvalidDataException("Choose a Safari payment-card export");secrets.ReadPayments(bytes,cancellation);}else{if(type!="extensions")throw new InvalidDataException("Choose a Safari extension export");using var document=JsonDocument.Parse(JsonBytes(bytes),new(){MaxDepth=64});Inventory(ImportExtensionInventory.ReadSafari(document.RootElement,Path.GetFileName(current.Path),cancellation));}}
                    finally{CryptographicOperations.ZeroMemory(bytes);}
                }else {using var document=JsonDocument.Parse(ImportFiles.Read(input,ImportFiles.TextLimit,cancellation),new(){MaxDepth=64});history.AddRange(ParseHistory(document.RootElement,source.Kind==BrowserImportKind.SafariHistory,ref skipped,warnings,cancellation));}
            }
            cancellation.ThrowIfCancellationRequested();
            if(bookmarks.Count>50000 || history.Count>200000 || folders.Count>10000 || extensions.Count>2000 || reading.Count>50000)throw new InvalidDataException("Browser import record limit exceeded");
            VaultImportPreparation? secure=null;
            if(formHistory is {} preparedForms){
                var forms=preparedForms.Preparation;
                if(secrets.Passwords.Count!=0 || secrets.Payments.Count!=0 || addressInputs.Values.Count!=0){
                    // Compose on the encrypted form candidate so a multi-category
                    // preview cannot drop either set of secure records. Publication
                    // still compares the original destinationVault, once, below.
                    var combined=await forms.Snapshot.PrepareImportAsync(secrets.Passwords,secrets.Payments,addressInputs.Values,cancellation).ConfigureAwait(false);
                    secure=combined with{DuplicatesSkipped=checked(combined.DuplicatesSkipped+forms.DuplicatesSkipped),FormValuesImported=forms.FormValuesImported};
                }else secure=new(forms.Snapshot,0,0,forms.DuplicatesSkipped,0,forms.FormValuesImported);
            }else if(wantsSecrets)secure=await destinationVault!.PrepareImportAsync(secrets.Passwords,secrets.Payments,addressInputs.Values,cancellation).ConfigureAwait(false);
            var batch=new ProfileImportBatch(Array.AsReadOnly(bookmarks.ToArray()),Array.AsReadOnly(history.ToArray()),Array.AsReadOnly(folders.ToArray()),Array.AsReadOnly(extensions.ToArray()),wantsSecrets?destinationVault:null,secure,Array.AsReadOnly(reading.ToArray()),wantsSessions?Array.AsReadOnly(sessions.ToArray()):null,wantsSessions?destinationSessions:null,downloads,wantsDownloads?destinationDownloads:null,settingsPatch,wantsSettings?destinationSettings:null,searchEngines,wantsSearch?destinationSearchEngines:null);
            warnings.Add("Only what you selected is imported. Your cookies, passkeys and tabs aren't changed. The only settings that can change are the download folder and the search engine, if you chose to import them. Addresses are imported only if you selected them, from a vCard 3 contacts file or a closed Chrome or Edge profile with database version 161.");
            if(extensions.Count>0)warnings.Add("Extensions are imported as a list only. They aren't installed.");
            if(secrets.Passwords.Count>0 || secrets.Payments.Count>0)warnings.Add("Imported passwords and cards are encrypted for your Windows account. You can fill a password yourself on the HTTPS site it was saved for, if Saker supports its sign-in form. Saker can't fill in cards yet.");
            if(source.Kind is BrowserImportKind.SafariArchive or BrowserImportKind.SafariPayments or BrowserImportKind.SafariExtensions)warnings.Add("Importing from Safari is still being tested. Check that everything arrived before you rely on it.");
            return new BrowserImportPreview(current,batch,retentionDays,skipped+secrets.Skipped,warnings,secrets.Passwords.Count,secrets.Payments.Count,addressInputs.Values.Count,downloadOmissions,settingsOmissions,searchOmissions,formHistory?.EligibleRows??0,formHistory?.TypedOmissions,formHistory?.SourceReceipt);
        },cancellation);
    }

    internal static async Task<BrowserImportResult> ApplyAsync(ProfileStore profile,BrowserImportPreview preview,bool keepAllHistory,CancellationToken cancellation=default)
    {
        cancellation.ThrowIfCancellationRequested();
        // No source IO after preview. The store publishes one validated union;
        // after this commit cancellation cannot roll it back: finish persistence.
        var merged=await Worker(workerCancellation=>{workerCancellation.ThrowIfCancellationRequested();return profile.MergeImportedData(preview.Batch,preview.RetentionDays,keepAllHistory,workerCancellation);},cancellation).ConfigureAwait(false);
        var result=new BrowserImportResult(merged.BookmarksImported,merged.HistoryImported,merged.FoldersCreated,merged.DuplicatesSkipped,merged.OlderHistoryExcluded,merged.ExtensionsImported,merged.PasswordsImported,merged.PaymentsImported,merged.ReadingListImported,merged.AddressesImported,merged.SessionBundlesImported,merged.DownloadsImported,merged.DownloadProvenanceAdded,merged.SettingsImported,merged.SearchEnginesImported,merged.SearchCitationsAdded,merged.FormValuesImported);
        try{await profile.FlushAsync().ConfigureAwait(false);}catch(Exception error){throw new BrowserImportSaveException(result,error);}
        return result;
    }

    internal static bool TryChromiumTime(long microseconds,out DateTimeOffset time)
    {try{time=new DateTimeOffset(1601,1,1,0,0,0,TimeSpan.Zero).AddTicks(checked(microseconds*10));return microseconds>0;}catch(ArgumentOutOfRangeException){time=default;return false;}catch(OverflowException){time=default;return false;}}
    private sealed class AddressInputs : IDisposable
    {internal List<VaultAddressInput> Values {get;}=[];public void Dispose(){foreach(var value in Values)value.Dispose();}}
    private static DateTimeOffset? BookmarkDate(JsonElement value,string name)
    {return value.TryGetProperty(name,out var property) && property.ValueKind==JsonValueKind.String && long.TryParse(property.GetString(),NumberStyles.None,CultureInfo.InvariantCulture,out var number) && TryChromiumTime(number,out var time) ? time : null;}
    private static ParsedBookmarkHtml ParseChromiumBookmarks(byte[] bytes,string prefix,CancellationToken cancellation)
    {
        using var document=JsonDocument.Parse(bytes,new(){MaxDepth=64});var root=document.RootElement;
        if(root.ValueKind!=JsonValueKind.Object || !root.TryGetProperty("version",out var version) || version.ValueKind!=JsonValueKind.Number || !version.TryGetInt32(out var schema) || schema!=1)throw new InvalidDataException("Unsupported Chromium bookmark schema; expected integer version 1");
        if(!root.TryGetProperty("roots",out var roots) || roots.ValueKind!=JsonValueKind.Object)throw new InvalidDataException("Unsupported Chromium bookmarks document");
        var bookmarks=new List<ProfileImportBookmark>();var folders=new HashSet<string>(StringComparer.OrdinalIgnoreCase);var skipped=0;
        void Visit(JsonElement node,string parent,int depth){
            cancellation.ThrowIfCancellationRequested();if(depth>=64)throw new InvalidDataException("Bookmark folders are nested too deeply");
            if(!node.TryGetProperty("type",out var type))throw new InvalidDataException("Bookmark type is missing");var name=node.TryGetProperty("name",out var title) ? title.GetString()??"" : "";
            if(type.GetString()=="url"){
                if(!node.TryGetProperty("url",out var link) || link.ValueKind!=JsonValueKind.String || !ProfileStore.IsImportUrl(link.GetString()??"",true)){skipped++;return;}
                if(bookmarks.Count>=50000)throw new InvalidDataException("Bookmark import exceeds its record limit");
                bookmarks.Add(new(name.Length>4096 ? name[..4096] : name,link.GetString()!,parent,BookmarkDate(node,"date_added"),BookmarkDate(node,"date_modified")));
            } else if(type.GetString()=="folder"){
                var folder=parent=="" ? name.Trim() : name.Trim()=="" ? parent : parent+" / "+name.Trim();
                if(folder.Length>512 || folder.Any(char.IsControl))throw new InvalidDataException("Unsupported bookmark folder name");if(folder!="")folders.Add(folder);if(folders.Count>10000)throw new InvalidDataException("Bookmark folder limit exceeded");
                if(!node.TryGetProperty("children",out var children) || children.ValueKind!=JsonValueKind.Array)throw new InvalidDataException("Bookmark folder children are missing");foreach(var child in children.EnumerateArray())Visit(child,folder,depth+1);
            } else throw new InvalidDataException("Unsupported bookmark node type");
        }
        foreach(var item in roots.EnumerateObject())Visit(item.Value,prefix,0);
        return new(new(Array.AsReadOnly(bookmarks.ToArray()),Array.Empty<ProfileImportVisit>(),Array.AsReadOnly(folders.ToArray())),skipped);
    }
    private static List<ProfileImportVisit> ParseHistory(JsonElement root,bool safari,ref int skipped,List<string> warnings,CancellationToken cancellation)
    {
        JsonElement entries;
        if(safari){
            if(!root.TryGetProperty("metadata",out var metadata) || !metadata.TryGetProperty("data_type",out var type) || type.GetString()!="history" || !metadata.TryGetProperty("schema_version",out var version) || !version.TryGetInt32(out var number) || number!=1)throw new InvalidDataException("Unsupported Safari history schema version; only provisional version 1 is recognized");
            if(!metadata.TryGetProperty("browser_name",out var browser) || browser.ValueKind!=JsonValueKind.String || !metadata.TryGetProperty("browser_version",out var browserVersion) || browserVersion.ValueKind!=JsonValueKind.String || !metadata.TryGetProperty("export_time_usec",out var exportTime) || !exportTime.TryGetInt64(out var exported) || exported<=0)throw new InvalidDataException("Safari export metadata is incomplete");
            if(!root.TryGetProperty("history",out entries))throw new InvalidDataException("Safari history array is missing");
            warnings.Add("Importing Safari history (version 1) has been tested only with sample files, not with a real Apple export. Where Safari gives a total for a page, only the latest visit is kept.");
        } else if(!root.TryGetProperty("Browser History",out entries))throw new InvalidDataException("Chrome export requires the Browser History array");
        if(entries.ValueKind!=JsonValueKind.Array || entries.GetArrayLength()>200000)throw new InvalidDataException("History array is invalid or exceeds 200,000 records");
        var result=new List<ProfileImportVisit>();
        foreach(var item in entries.EnumerateArray()){
            cancellation.ThrowIfCancellationRequested();
            if(safari && (!item.TryGetProperty("visits_count",out var visits) || !visits.TryGetInt64(out var visitCount) || visitCount<1)){skipped++;continue;}
            if(!item.TryGetProperty("url",out var link) || link.ValueKind!=JsonValueKind.String || !ProfileStore.IsImportUrl(link.GetString()??"",false) || !item.TryGetProperty("time_usec",out var timestamp) || !timestamp.TryGetInt64(out var microseconds)){skipped++;continue;}
            DateTimeOffset date;try{date=DateTimeOffset.UnixEpoch.AddTicks(checked(microseconds*10));}catch(ArgumentOutOfRangeException){skipped++;continue;}catch(OverflowException){skipped++;continue;}
            if(microseconds<=0 || date>DateTimeOffset.UtcNow.AddDays(1)){skipped++;continue;}
            var title=item.TryGetProperty("title",out var titleValue) && titleValue.ValueKind==JsonValueKind.String ? titleValue.GetString()??"" : "";
            result.Add(new(link.GetString()!,title.Length>4096 ? title[..4096] : title,date));
        }
        return result;
    }
    private static void ValidateEntry(ZipArchiveEntry entry)
    {
        var path=entry.FullName.Replace('\\','/');
        if(path.Length>1024 || path.StartsWith('/') || path.Contains(':') || path.Contains('\0') || path.Split('/').Any(part=>part is ".." or ".") || ((entry.ExternalAttributes>>16)&0xf000)==0xa000)throw new InvalidDataException("Export archive contains an unsafe entry path or link");
        if(entry.Length<0 || entry.Length>ImportFiles.TextLimit)throw new InvalidDataException("Export archive entry exceeds 20 MiB");
    }
    private static string ReadEntry(ZipArchiveEntry entry,CancellationToken cancellation)
    {
        using var input=entry.Open();using var output=new MemoryStream();var buffer=new byte[65536];int count;
        while((count=input.Read(buffer))!=0){cancellation.ThrowIfCancellationRequested();if(output.Length+count>ImportFiles.TextLimit)throw new InvalidDataException("Export entry expands beyond its limit");output.Write(buffer,0,count);}
        if(output.Length!=entry.Length)throw new InvalidDataException("Export entry length changed");return ImportFiles.Text(output.ToArray());
    }
    private static byte[] ReadEntryBytes(ZipArchiveEntry entry,CancellationToken cancellation)
    {
        var bytes=new byte[checked((int)entry.Length)];
        try{using var input=entry.Open();var cursor=0;while(cursor<bytes.Length){cancellation.ThrowIfCancellationRequested();var count=input.Read(bytes,cursor,bytes.Length-cursor);if(count==0)throw new InvalidDataException("Export entry length changed");cursor+=count;}if(input.ReadByte()!=-1)throw new InvalidDataException("Export entry expands beyond its declared length");return bytes;}
        catch{CryptographicOperations.ZeroMemory(bytes);throw;}
    }
    private static ReadOnlyMemory<byte> JsonBytes(byte[] bytes)=>bytes.AsMemory(bytes.AsSpan().StartsWith(new byte[]{0xef,0xbb,0xbf})?3:0);
    private static async Task<T> WorkerAsync<T>(Func<CancellationToken,Task<T>> action,CancellationToken cancellation)
    {
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(cancellation);deadline.CancelAfter(TimeSpan.FromSeconds(30));
        await Workers.WaitAsync(deadline.Token).ConfigureAwait(false);
        try{return await Task.Run(()=>action(deadline.Token),deadline.Token).ConfigureAwait(false);}catch(Exception) when(deadline.IsCancellationRequested){deadline.Token.ThrowIfCancellationRequested();throw;}finally{Workers.Release();}
    }
    private static async Task<T> Worker<T>(Func<CancellationToken,T> action,CancellationToken cancellation)
    {
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(cancellation);deadline.CancelAfter(TimeSpan.FromSeconds(15));
        await Workers.WaitAsync(deadline.Token).ConfigureAwait(false);
        try{return await Task.Run(()=>action(deadline.Token),deadline.Token).ConfigureAwait(false);}catch(Exception) when(deadline.IsCancellationRequested){deadline.Token.ThrowIfCancellationRequested();throw;}finally{Workers.Release();}
    }
}
