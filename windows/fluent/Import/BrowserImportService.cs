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
            var availability=BrowserImportAvailability.Unsupported;var detail="This category has no supported destination/import format yet; existing data is unchanged.";
            if(category==BrowserImportCategory.FormValues){
                var hasFormSource=formHistoryFile || profile && File.Exists(Path.Combine(full,"Web Data"));
                availability=hasFormSource?BrowserImportAvailability.Available:profile?BrowserImportAvailability.Unavailable:BrowserImportAvailability.Unsupported;
                detail=hasFormSource?"Opt in to encrypted saved form values from this closed browser's ordinary Chromium Web Data160 file. Preview verifies the exact supported schema and shows counts only; other versions are refused. Exact names, literal values, dates and use counts are retained where supported; website origin is unknown. Label-sensitive context is omitted separately. Filling is an explicit later action with one-use site consent. Chrome/Edge labels are descriptive, not authenticated.":profile?"No ordinary Web Data form-history database was found in this selected profile.":"Choose a Chrome or Edge profile folder or the separate form-history Web Data160 file route. Safari form-history export has no supported adapter.";
            }
            if(category==BrowserImportCategory.Settings && kind==BrowserImportKind.ChromiumPreferences){availability=BrowserImportAvailability.Available;detail="Opt in to review one stored download-folder choice. Startup, search, retention, prompting and effective policy/account settings are unsupported. Edge raw-file compatibility is not vendor-validated.";}
            if(category==BrowserImportCategory.Settings && kind==BrowserImportKind.ChromiumSearchPreferences){availability=BrowserImportAvailability.Available;detail="Opt in to review one stored builtin default search choice. Only exact supported templates are recognized; custom engines, source policy/extension/account precedence and protected-state verification are unsupported. Other settings stay unchanged; Chrome/Edge raw-file behavior needs separate vendor validation.";}
            if(category is BrowserImportCategory.Passwords or BrowserImportCategory.Cookies or BrowserImportCategory.Passkeys or BrowserImportCategory.PaymentMethods){
                availability=profile?BrowserImportAvailability.Protected:BrowserImportAvailability.Unavailable;
                detail=profile?"Direct browser/account protected stores are not imported. Use a supported portable export; other categories require additional migration support.":"This portable format does not include a supported representation of this category.";
            }
            if(category==BrowserImportCategory.Passwords && kind is BrowserImportKind.SafariArchive or BrowserImportKind.PasswordCsv){availability=BrowserImportAvailability.Available;detail="Opt in to import portable password CSV, notes and OTP data into Windows-user-bound encrypted storage. Manual password fill is available for supported same-origin HTTPS sign-in forms.";}
            if(category==BrowserImportCategory.PaymentMethods && kind is BrowserImportKind.SafariArchive or BrowserImportKind.SafariPayments){availability=BrowserImportAvailability.Available;detail="Opt in to import portable Safari card records into Windows-user-bound encrypted storage. Payment autofill is not yet implemented.";}
            if(category==BrowserImportCategory.Extensions && (kind is BrowserImportKind.SafariArchive or BrowserImportKind.SafariExtensions || profile)){
                availability=profile && !Directory.Exists(Path.Combine(full,"Extensions"))?BrowserImportAvailability.Unavailable:BrowserImportAvailability.Available;
                detail="Extension inventory only. Names, source identifiers and marketplace metadata are retained; packages are not installed, converted or enabled.";
            }
            if(category==BrowserImportCategory.Bookmarks && (profile || kind is BrowserImportKind.BookmarksHtml or BrowserImportKind.SafariArchive)){
                availability=BrowserImportAvailability.Available;detail="Inert bookmarks/folders; duplicate URL and folder pairs are kept once.";
                if(profile && !File.Exists(Path.Combine(full,"Bookmarks")) && !File.Exists(Path.Combine(full,"AccountBookmarks"))){availability=File.Exists(Path.Combine(full,"EncryptedBookmarks2")) || File.Exists(Path.Combine(full,"EncryptedAccountBookmarks2")) ? BrowserImportAvailability.Protected : BrowserImportAvailability.Unavailable;detail="No readable plain bookmark file found. Use the source browser's HTML export.";}
                if(profile && (File.Exists(Path.Combine(full,"EncryptedBookmarks2")) || File.Exists(Path.Combine(full,"EncryptedAccountBookmarks2"))))detail+=" Protected bookmark variants are omitted; HTML export may contain additional bookmarks.";
            }
            if(category==BrowserImportCategory.History && (profile || kind is BrowserImportKind.SafariHistory or BrowserImportKind.ChromiumHistory or BrowserImportKind.SafariArchive)){
                availability=BrowserImportAvailability.Available;detail=profile ? "Individual visits from a read-only private snapshot. Close the source browser before preview." : "Exported visit timestamps; Safari aggregate counts do not invent individual visits.";
                if(profile && !File.Exists(Path.Combine(full,"History"))){availability=BrowserImportAvailability.Unavailable;detail="No history database found.";}
            }
            if(category==BrowserImportCategory.Downloads){
                if(profile){availability=File.Exists(Path.Combine(full,"History"))?BrowserImportAvailability.Available:BrowserImportAvailability.Unavailable;detail=availability==BrowserImportAvailability.Available?"Opt in to historical records from a closed Chromium History schema70 database. Paths, redirects and source flags stay as metadata. Files are not copied, opened, checked or resumed. Opaque embedder data and credential-bearing/inline-data URLs are omitted with recorded reasons.":"No History database was found in this selected profile.";}
                else if(kind==BrowserImportKind.SafariArchive){availability=BrowserImportAvailability.Unavailable;detail="Safari's documented browsing-data ZIP has no download-history payload. A supported native Safari download-history format has not yet been established.";}
                else detail="This format has no supported download-history representation. Choose an eligible closed Chrome or Edge profile.";
            }
            if(category==BrowserImportCategory.OpenTabs){
                if(session){availability=BrowserImportAvailability.Available;detail="Only this explicitly selected Session_<time> SNSS v3 snapshot is reviewed. Unknown/encrypted formats are refused. Eligible URL histories and window metadata are saved as a separate bundle; import does not open tabs or establish the source browser's current state.";}
                else detail="Choose an explicit Chrome or Edge Session_<time> snapshot for URL-only session import. Profiles are not scanned for a newest session; Tabs_ streams, encrypted versions and Safari session formats are unsupported.";
            }
            if(category==BrowserImportCategory.Addresses){
                if(kind==BrowserImportKind.ContactsVCard){availability=BrowserImportAvailability.Available;detail="Explicit Contacts vCard3 export into Windows-user encrypted address storage. Preview shows counts only; address autofill is not implemented.";}
                else if(kind==BrowserImportKind.SafariArchive){availability=BrowserImportAvailability.Unavailable;detail="Safari's documented browsing-data ZIP has no Contacts/address payload. Choose a separate Contacts vCard3 export.";}
                else if(profile){availability=File.Exists(Path.Combine(full,"Web Data"))?BrowserImportAvailability.Available:BrowserImportAvailability.Unavailable;detail=availability==BrowserImportAvailability.Available?"Opt in to encrypted address import from a closed browser's exact Chromium Web Data schema161. Live handles, WAL/SHM/journal sidecars and unsupported schemas are refused. Preview shows counts only; actual Chrome/Edge profile compatibility is not broadly verified.":"No Web Data address database was found in this selected profile.";}
                else detail="This portable format has no supported address representation. Choose Contacts vCard3 or an eligible closed Chromium161 profile.";
            }
            if(category==BrowserImportCategory.ReadingList){
                if(kind==BrowserImportKind.ReadingListCompanion){availability=BrowserImportAvailability.Available;detail="Explicit version 1 Reading List companion JSON: eligible HTTP(S) entries retain read/unread and millisecond source dates. Browser/version labels are descriptive; offline content and a first-read date are not supplied. This is the project companion format, not a native Google portability export.";}
                else if(kind==BrowserImportKind.ReadingListHtml){availability=BrowserImportAvailability.Available;detail="Explicit Netscape-style Reading List HTML: all supported HTTP(S) links become separate Reading List entries. Missing dates and read state remain unknown. Actual Chrome/Edge export breadth is unverified; offline content is not imported.";}
                else if(kind is BrowserImportKind.BookmarksHtml or BrowserImportKind.SafariArchive){availability=BrowserImportAvailability.Available;detail="Safari's exact com.apple.ReadingList folder marker imports a separate Reading List. Available source dates are retained; unspecified read status remains Unknown. Offline content is not imported.";}
                else detail="Direct Chromium Reading List uses a separate model/sync store; this importer does not read it. A generic bookmark folder name is not Reading List membership.";
            }
            if(category==BrowserImportCategory.SearchEngines && kind==BrowserImportKind.ChromiumSearchEngines){availability=BrowserImportAvailability.Available;detail="Opt in to review saved custom HTTPS GET definitions from a selected closed Web Data160 snapshot. Source origin and encrypted row hashes are unverified. Import does not select an engine or establish source defaults/policy. POST, builtins, other macros/encodings and account stores are unsupported.";}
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
                if(parsed.Batch.ReadingList?.Count>0)warnings.Add(requested.Contains(BrowserImportCategory.ReadingList)?"Safari Reading List membership and available dates are retained separately. Portable HTML does not establish read/unread status; imported status is Unknown. Offline page content is not imported.":"Reading List was not selected; its entries were omitted rather than flattened into bookmarks.");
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
                warnings.Add("This is an unverified stored default-search choice, not the source browser's effective provider. Import selects this app's builtin provider. Custom engines, source templates/parameters, suggestions, policy, extensions and account precedence are not transferred or authenticated. Download folder, startup/session and retention stay unchanged. No search request is sent during import; actual Chrome/Edge source compatibility remains separately unverified.");
            }else if(source.Kind==BrowserImportKind.ChromiumPreferences){
                var imported=ImportChromiumPreferences.Read(current.Path,cancellation);settingsPatch=imported.Settings;settingsOmissions=imported.Omissions;
                warnings.Add("This is a stored folder candidate, not the source browser's effective policy or synced settings. Startup, search, retention and download prompting stay unchanged. Edge raw Preferences compatibility is not vendor-validated. No destination folder is checked or created; a drive letter may be mapped to a network location.");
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
                    warnings.AddRange(parsed.Warnings);warnings.Add("Address capture supports only a closed source browser and exact Chromium Web Data schema161. Account services, live/sidecar-bearing WAL and other versions are not imported.");
                    foreach(var record in parsed.Records){cancellation.ThrowIfCancellationRequested();addressInputs.Values.Add(new("Imported contact",record));}
                }
                if(File.Exists(Path.Combine(current.Path,"EncryptedBookmarks2")) || File.Exists(Path.Combine(current.Path,"EncryptedAccountBookmarks2")))warnings.Add("Encrypted bookmark variants were not read. Use source-browser HTML export to include additional bookmarks.");
            } else if(source.Kind is BrowserImportKind.ChromeSession or BrowserImportKind.EdgeSession){
                // The frozen parser owns the bounded immutable native capture;
                // do not reopen it through the text-file route or scan siblings.
                var parsed=ImportSessionChromium.Preview(current.Path,cancellation);
                var browser=source.Kind==BrowserImportKind.ChromeSession?"Chrome":"Edge";
                sessions.Add(ImportedSessionBundles.Create(browser+" session snapshot — "+Path.GetFileName(current.Path),browser,Path.GetFileName(current.Path),parsed));
                skipped+=parsed.Exclusions.Count;warnings.AddRange(parsed.Warnings);
                warnings.Add("This explicitly selected "+browser+"-labelled file is a source snapshot, not authoritative current browser state. Import saves a separate URL-only bundle and does not open tabs or change this browser's saved/live session.");
                warnings.Add($"Snapshot exclusions: {parsed.Exclusions.Count} navigation/tab records and {parsed.ExcludedWindows.Count} non-normal windows; {parsed.OmittedSensitiveFields} sensitive fields were omitted. Live DOM, form/page/session-storage contents and source browser authentication are not restored.");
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
                    warnings.Add("Reading List companion JSON preserves eligible entries' explicit read/unread values and integer millisecond source dates. A first-read date is not supplied and remains unknown. Malformed or unsupported records are skipped; ambiguous duplicate JSON fields refuse the file. Browser/version labels are descriptive, not authenticated provenance. This project companion format is separate from native Google portability HTML; offline content is not imported.");
                }
                else if(source.Kind==BrowserImportKind.ReadingListHtml){
                    // Explicit source selection assigns list membership. Keep
                    // Safari's identifier-based bookmark route unchanged.
                    var parsed=ImportReadingListHtml.Parse(ImportFiles.Text(ImportFiles.Read(input,ImportFiles.TextLimit,cancellation)),cancellation);
                    ImportFiles.VerifyOpenPath(input,current.Path);
                    reading.AddRange(parsed.Entries);skipped+=parsed.Skipped;
                    warnings.Add("All supported HTTP(S) links in this explicitly selected Netscape-style HTML file become Reading List entries. Folder names are not membership evidence. Recognized Unix-second dates are retained; missing dates and read state remain unknown. Comments, scripts, styles and template content are omitted. No offline content is loaded. Actual Chrome/Edge vendor-export compatibility is unverified.");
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
            warnings.Add("Only selected available categories are imported. Cookies, passkeys and live/saved tabs are unchanged. Settings change only for an explicitly reviewed download-folder or builtin default-search candidate. Addresses require explicit selection and a supported Contacts vCard3 export or closed Chromium161 profile.");
            if(extensions.Count>0)warnings.Add("Imported extension lists are an inventory, not runnable or automatically installed packages.");
            if(secrets.Passwords.Count>0 || secrets.Payments.Count>0)warnings.Add("Imported passwords and cards are encrypted for this Windows user. Manual password fill is available for supported same-origin HTTPS sign-in forms; payment autofill is not implemented.");
            if(source.Kind is BrowserImportKind.SafariArchive or BrowserImportKind.SafariPayments or BrowserImportKind.SafariExtensions)warnings.Add("Safari export support is provisional; verify imported records before relying on this migration.");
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
            warnings.Add("Safari schema version 1 is provisionally supported using synthetic fixtures; an actual Apple export remains to be verified. Aggregate visit counts retain only the supplied latest timestamp.");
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
