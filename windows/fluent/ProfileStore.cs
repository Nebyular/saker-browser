using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading.Channels;

namespace SakerBrowser;

internal sealed record BookmarkRecord(Guid Id,string Title,string Url,string Folder,DateTimeOffset? AddedUtc=null,DateTimeOffset? ModifiedUtc=null);
internal sealed record HistoryRecord(Guid Id,string Url,string Title,DateTimeOffset VisitedUtc);
internal sealed record ReadingListRecord(Guid Id,string Title,string Url,bool? IsRead,DateTimeOffset? AddedUtc,DateTimeOffset? ModifiedUtc,DateTimeOffset? LastReadUtc,string Source);
internal sealed record ProfileImportReadingList(string Title,string Url,bool? IsRead=null,DateTimeOffset? AddedUtc=null,DateTimeOffset? ModifiedUtc=null,DateTimeOffset? LastReadUtc=null,string Source="Safari HTML");
// Optional additive metadata defaults to no file authority for older/imported
// sessions. It is valid only for this exact URL, never for a changed destination.
internal sealed record SessionTab(string Url,double Zoom=1,string Title="",bool Pinned=false,string? BrowserFileIntentUrl=null,[property:JsonConverter(typeof(OptionalTabShare))]SavedTabShare? Shared=null);
internal sealed record SavedSessionRecord(IReadOnlyList<SessionTab> Tabs,int SelectedIndex,DateTimeOffset SavedUtc,[property:JsonConverter(typeof(OptionalTabGroups))]IReadOnlyList<TabGroupInfo>? Groups=null)
{
    internal bool Holds(IEnumerable<SessionTab> tabs,int selected,IReadOnlyList<TabGroupInfo>? groups)=>SelectedIndex==selected && Tabs.SequenceEqual(tabs) && (Groups??[]).SequenceEqual(groups??[]);
}
// What Saker Sync reads and changes, taken together. `Revision` changes with any of it.
internal sealed record ProfileContent(long Revision,IReadOnlyList<BookmarkRecord> Bookmarks,IReadOnlyList<ReadingListRecord> ReadingList,IReadOnlyList<HistoryRecord> History,BrowserSettings Settings,SearchEngineSnapshot SearchEngines);
internal sealed record BookmarkImportResult(int Imported,int Skipped,int FoldersCreated);
internal sealed record ProfileImportBookmark(string Title,string Url,string Folder,DateTimeOffset? AddedUtc=null,DateTimeOffset? ModifiedUtc=null);
internal sealed record ProfileImportVisit(string Url,string Title,DateTimeOffset VisitedUtc);
internal sealed record ExtensionMarketplaceLookup(string StoreIdentifier="",string IosExtensionBundleIdentifier="",string IosAppBundleIdentifier="",string MacosExtensionBundleIdentifier="",string MacosAppBundleIdentifier="");
internal sealed record ProfileImportExtension(string Browser,string SourceProfile,string SourceIdentifier,string Name,string Version,string Developer,ExtensionMarketplaceLookup Marketplace);
internal sealed record ImportedExtensionRecord(Guid Id,string Browser,string SourceProfile,string SourceIdentifier,string Name,string Version,string Developer,ExtensionMarketplaceLookup Marketplace);
internal sealed record ProfileImportSettingsPatch(string? DownloadDirectory,string? SearchProvider=null)
{
    // Lexical validation only: no directory creation, stat, drive probing or
    // environment expansion during review/commit. A mapped drive cannot be
    // distinguished from a physical drive without probing the host.
    internal static string NormalizeDownloadDirectory(string value)
    {
        if(string.IsNullOrEmpty(value) || value.Length>1024 || value.Length<3 || !char.IsAsciiLetter(value[0]) || value[1]!=':' || value[2] is not ('\\' or '/') || value.Skip(2).Any(c=>char.IsControl(c) || c is ':' or '*' or '?' or '"' or '<' or '>' or '|'))throw new InvalidDataException("Choose a fully qualified Windows drive folder; UNC, device and relative paths are unsupported");
        try{_ = new System.Text.UTF8Encoding(false,true).GetByteCount(value);}catch(System.Text.EncoderFallbackException){throw new InvalidDataException("Download folder contains invalid text");}
        foreach(var segment in value[3..].Replace('/','\\').Split('\\')){
            if(segment is "" or "." or "..")continue;
            if(segment.EndsWith(' ') || segment.EndsWith('.'))throw new InvalidDataException("Download folder contains an ambiguous Windows path segment");
            var stem=segment.Split('.')[0].TrimEnd(' ');
            if(new[]{"CON","PRN","AUX","NUL","CONIN$","CONOUT$","COM1","COM2","COM3","COM4","COM5","COM6","COM7","COM8","COM9","LPT1","LPT2","LPT3","LPT4","LPT5","LPT6","LPT7","LPT8","LPT9","COMÂ¹","COMÂ²","COMÂ³","LPTÂ¹","LPTÂ²","LPTÂ³"}.Contains(stem,StringComparer.OrdinalIgnoreCase))throw new InvalidDataException("Download folder contains a reserved Windows device name");
        }
        var normalized=Path.GetFullPath(value.Replace('/','\\'));
        return char.ToUpperInvariant(normalized[0])+normalized[1..];
    }
}
internal sealed record ProfileImportBatch(IReadOnlyList<ProfileImportBookmark> Bookmarks,IReadOnlyList<ProfileImportVisit> History,IReadOnlyList<string> Folders,IReadOnlyList<ProfileImportExtension>? Extensions=null,WindowsDataVault? ExpectedVault=null,VaultImportPreparation? SecureData=null,IReadOnlyList<ProfileImportReadingList>? ReadingList=null,IReadOnlyList<ImportedSessionBundleRecord>? SessionBundles=null,ImportedSessionArchiveSnapshot? ExpectedSessionArchive=null,IReadOnlyList<DownloadHistoryImportRecord>? Downloads=null,DownloadHistorySnapshot? ExpectedDownloadHistory=null,ProfileImportSettingsPatch? Settings=null,BrowserSettings? ExpectedSettings=null,IReadOnlyList<SearchEngineImportRecord>? SearchEngines=null,SearchEngineSnapshot? ExpectedSearchEngines=null);
internal sealed record ProfileImportMergeResult(int BookmarksImported,int HistoryImported,int FoldersCreated,int DuplicatesSkipped,int OlderHistoryExcluded,int ExtensionsImported=0,int PasswordsImported=0,int PaymentsImported=0,int ReadingListImported=0,int AddressesImported=0,int SessionBundlesImported=0,int DownloadsImported=0,int DownloadProvenanceAdded=0,int SettingsImported=0,int SearchEnginesImported=0,int SearchCitationsAdded=0,int FormValuesImported=0);
internal sealed record ParsedBookmarkHtml(ProfileImportBatch Batch,int Skipped);
internal sealed record BrowserSettings
{
    public string SearchProvider {get;init;}="None";
    public Guid? CustomSearchEngineId {get;init;}
    public bool RestoreSession {get;init;}=true;
    public string DownloadDirectory {get;init;}=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),"Downloads");
    public int HistoryRetentionDays {get;init;}=90;
    // These with what a dialog that showed `before` changed to `after`. The rest may have changed meanwhile, and stays.
    internal BrowserSettings Edited(BrowserSettings before,BrowserSettings after)
    {
        bool search=(after.SearchProvider,after.CustomSearchEngineId)!=(before.SearchProvider,before.CustomSearchEngineId);
        return this with{SearchProvider=search?after.SearchProvider:SearchProvider,CustomSearchEngineId=search?after.CustomSearchEngineId:CustomSearchEngineId,
            RestoreSession=after.RestoreSession==before.RestoreSession?RestoreSession:after.RestoreSession,DownloadDirectory=after.DownloadDirectory==before.DownloadDirectory?DownloadDirectory:after.DownloadDirectory,
            HistoryRetentionDays=after.HistoryRetentionDays==before.HistoryRetentionDays?HistoryRetentionDays:after.HistoryRetentionDays};
    }
}

// Ordinary-profile application metadata, independent of WebKit's cookie/cache
// paths. Mutations only touch memory; one background writer batches snapshots.
// Call FlushAsync before window teardown. Native session history, DOM and site
// data are not serialized. Portable credentials/cards exist only in a DPAPI
// ciphertext envelope; no plaintext secret enters the profile serializer.
internal sealed class ProfileStore : IDisposable,IAsyncDisposable
{
    // Schema8 admits the fourth encrypted saved-form-value kind. Schemas1..7
    // migrate in memory without an eager write; older schema7 readers refuse8.
    // The schema7 custom-engine registry and every other section remain intact.
    private const int SchemaVersion=8;
    private static readonly JsonSerializerOptions JsonOptions=new(){WriteIndented=true,PropertyNamingPolicy=JsonNamingPolicy.CamelCase};
    private readonly object gate=new();
    private readonly string path;
    private readonly FileStream ownership;
    private readonly Channel<bool> writes=Channel.CreateBounded<bool>(new BoundedChannelOptions(1){SingleReader=true,FullMode=BoundedChannelFullMode.DropWrite});
    private readonly List<(long Revision,TaskCompletionSource Completion)> flushes=[];
    private readonly Task writer;
    private List<BookmarkRecord> bookmarks=[];
    private List<HistoryRecord> history=[];
    private List<ReadingListRecord> readingList=[];
    private HashSet<string> folders=new(StringComparer.OrdinalIgnoreCase);
    private List<ImportedExtensionRecord> extensionInventory=[];
    private readonly Guid profileId;
    private WindowsDataVault secureVault;
    private BrowserSettings settings=new();
    private SavedSessionRecord session=new([],0,DateTimeOffset.MinValue);
    private ImportedSessionArchiveSnapshot importedSessions=new(Array.Empty<ImportedSessionBundleRecord>());
    private DownloadHistorySnapshot downloadHistory=new(Array.Empty<DownloadHistoryRecord>());
    private Dictionary<Guid,long> downloadHistoryRedactions=[];
    private SearchEngineSnapshot searchEngines=new(Array.Empty<CustomSearchEngineRecord>());
    private Dictionary<Guid,long> searchEngineRedactions=[];
    private long clearBackupDownloadsRevision,clearBackupSessionsRevision;
    private long revision,persistedRevision,contentRevision=1;
    private readonly Dictionary<Guid,long> historyRedactions=[];
    private long clearBackupHistoryRevision;
    private long clearBackupVaultRevision;
    private bool stopping;
    private Task? disposal;
    internal string DirectoryPath {get;}
    internal string? RecoveryNotice {get;private set;}
    internal string? LastWriteError {get;private set;}
    // Raised outside the store lock on the mutating caller's thread. UI consumers
    // must marshal when calling the store from a background task.
    internal event Action? Changed;
    // The user deleted this visit, or all history (null). Not raised for visits that are only too old.
    internal event Action<Guid?>? HistoryErased;
    internal long ContentRevision {get {lock(gate)return contentRevision;}}
    // Null when nothing changed since `known`.
    internal ProfileContent? ContentSince(long known){lock(gate)return known==contentRevision?null:Content();}
    private ProfileContent Content()=>new(contentRevision,bookmarks.ToArray(),readingList.ToArray(),history.ToArray(),settings,searchEngines);
    internal BrowserSettings Settings {get {lock(gate)return settings;}}
    internal IReadOnlyList<BookmarkRecord> Bookmarks {get {lock(gate)return bookmarks.ToArray();}}
    internal IReadOnlyList<HistoryRecord> History {get {lock(gate)return history.OrderByDescending(value=>value.VisitedUtc).ToArray();}}
    internal IReadOnlyList<ReadingListRecord> ReadingList {get {lock(gate)return readingList.ToArray();}}
    internal IReadOnlyList<string> Folders {get {lock(gate)return folders.Order(StringComparer.OrdinalIgnoreCase).ToArray();}}
    internal SavedSessionRecord SavedSession {get {lock(gate)return session with {Tabs=session.Tabs.ToArray()};}}
    // Exact immutable identity for a prepared explicit-open transaction. Unlike
    // SavedSession's defensive value copy, this can be compared after an await.
    internal SavedSessionRecord SavedSessionSnapshot {get {lock(gate)return session;}}
    internal IReadOnlyList<ImportedExtensionRecord> ExtensionInventory {get {lock(gate)return extensionInventory.ToArray();}}
    internal ImportedSessionArchiveSnapshot ImportedSessionArchive {get {lock(gate)return importedSessions;}}
    internal IReadOnlyList<ImportedSessionBundleRecord> ImportedSessionBundles {get {lock(gate)return importedSessions.Bundles;}}
    internal DownloadHistorySnapshot DownloadHistorySnapshot {get {lock(gate)return downloadHistory;}}
    internal SearchEngineSnapshot SearchEngines {get {lock(gate)return searchEngines;}}
    // Immutable, ciphertext-backed snapshot: capture is memory-only on UI. All
    // DPAPI preparation/decryption happens on workers before the merge lock.
    internal WindowsDataVault SecureDataSnapshot {get {lock(gate)return secureVault;}}

    private ProfileStore(string directory,ProfileDocument? document,FileStream ownership,Guid profileId,WindowsDataVault vault)
    {
        DirectoryPath=directory;path=Path.Combine(directory,"profile.json");this.ownership=ownership;this.profileId=profileId;secureVault=vault;
        if(document!=null){settings=document.Settings;bookmarks.AddRange(document.Bookmarks);history.AddRange(document.History);readingList.AddRange(document.ReadingList);folders.UnionWith(document.Folders);extensionInventory.AddRange(document.ExtensionInventory);session=document.Session with {Tabs=Array.AsReadOnly(document.Session.Tabs.ToArray())};importedSessions=new(document.ImportedSessionBundles);downloadHistory=new(document.DownloadHistory);searchEngines=new(document.SearchEngines);}
        if(PruneHistory())revision++;
        writer=Task.Run(WriteLoop);
        if(revision!=0)writes.Writer.TryWrite(true);
    }
    internal static async Task<ProfileStore> OpenAsync(string? directory=null)
    {
        directory=Path.GetFullPath(directory??Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"WebKitForWindows","Profile"));
        // Even first-run directory creation and JSON recovery are off the UI thread.
        var loaded=await Task.Run(async()=>{
            Directory.CreateDirectory(directory);
            // Exclusive profile ownership prevents two application instances from
            // independently overwriting each other's application metadata.
            var ownership=new FileStream(Path.Combine(directory,"profile.lock"),FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None,1,FileOptions.Asynchronous);
            try {
            // Copies of the whole profile that an interrupted save left behind.
            try{ProfileRecoveryFiles.RemoveInterruptedSaves(directory);}catch(Exception error) when(error is IOException or UnauthorizedAccessException){Log.Write("Interrupted profile saves were not removed: "+error.Message);}
            var file=Path.Combine(directory,"profile.json");ProfileDocument? document=null;string? notice=null;
            if(File.Exists(file)){
                try {document=await ReadDocument(file);}
                catch(UnsupportedProfileVersionException){throw;}
                catch(Exception error) when(error is JsonException or InvalidDataException){
                    var backup=file+".corrupt-"+DateTimeOffset.UtcNow.ToString("yyyyMMddTHHmmssfff",System.Globalization.CultureInfo.InvariantCulture)+"-"+Guid.NewGuid().ToString("N")+".json";
                    MarkRestored(directory);File.Move(file,backup);
                    notice="Saker could not read your profile. The old file was kept as "+Path.GetFileName(backup)+". ";
                    if(File.Exists(file+".bak")){
                        try {document=await ReadDocument(file+".bak");notice+="Your previous saved copy was opened instead.";}
                        catch(UnsupportedProfileVersionException){throw;}
                        catch(Exception backupError) when(backupError is JsonException or InvalidDataException){notice+="The saved copy could not be read either, so an empty profile was opened. Clearing browsing data deletes the old file.";}
                    }else notice+="An empty profile was opened. Clearing browsing data deletes the old file.";
                }
                if(document is {LeftOut:>0})MarkRestored(directory);
                if(notice==null && document is {LeftOut:>0})notice=document.LeftOut==1?"One saved address was damaged and has been left out of your profile.":$"{document.LeftOut:N0} saved addresses were damaged and have been left out of your profile.";
            }
            // A future schema is never renamed, overwritten or silently reset.
            var profileId=document is {ProfileId:var storedId} && storedId!=Guid.Empty ? storedId : Guid.NewGuid();
            // Decryption failure preserves the primary file. It is deliberately
            // outside JSON recovery: changing Windows user must never reset it.
            var vault=WindowsDataVault.OpenSnapshot(profileId,document?.SecureData??Array.Empty<byte>());
            return (document,notice,ownership,profileId,vault);
            }catch {await ownership.DisposeAsync();throw;}
        });
        var store=new ProfileStore(directory,loaded.document,loaded.ownership,loaded.profileId,loaded.vault){RecoveryNotice=loaded.notice};
        if(loaded.notice!=null){lock(store.gate){store.revision++;store.writes.Writer.TryWrite(true);}}
        return store;
    }
    // Tells Saker Sync (SyncSession) that something may be missing here that the user didn't delete. Written before the restored profile is
    // saved over the damaged one: after that nothing else would say so.
    private static void MarkRestored(string directory)
    {
        if(!File.Exists(Path.Combine(directory,"sync.json")))return;
        try{using var mark=new FileStream(Path.Combine(directory,"sync.restored"),FileMode.Create,FileAccess.Write,FileShare.None);mark.WriteByte((byte)'1');mark.Flush(true);}
        catch(Exception error) when(error is IOException or UnauthorizedAccessException){Log.Write("Sync could not be told about the restored profile: "+error.GetType().Name);}
    }
    private static async Task<ProfileDocument> ReadDocument(string file)
    {
        // Saker 0.1.2 could write more than it accepted back. Read such a profile:
        // its history is shortened before the next save.
        if(new FileInfo(file).Length>4*ProfileByteLimit)throw new InvalidDataException("Profile exceeds the supported size limit");
        await using var input=new FileStream(file,FileMode.Open,FileAccess.Read,FileShare.Read,65536,true);
        using var json=await JsonDocument.ParseAsync(input);
        var root=json.RootElement;
        if(root.ValueKind!=JsonValueKind.Object || !root.TryGetProperty("schemaVersion",out var schema) || schema.ValueKind!=JsonValueKind.Number || !schema.TryGetInt32(out var version))throw new InvalidDataException("Profile schema version is missing");
        if(version is not (1 or 2 or 3 or 4 or 5 or 6 or 7 or SchemaVersion))throw new UnsupportedProfileVersionException("Unsupported profile schema "+version+"; this file was not changed");
        if(version>=3){
            // A damaged secure envelope/binding must not enter metadata backup
            // recovery and silently replace credentials with an older snapshot.
            if(!root.TryGetProperty("profileId",out var id) || id.ValueKind!=JsonValueKind.String || !id.TryGetGuid(out var storedId) || storedId==Guid.Empty || !root.TryGetProperty("secureData",out var sealedValue) || sealedValue.ValueKind!=JsonValueKind.String || !sealedValue.TryGetBytesFromBase64(out var cipher) || cipher.Length>20*1024*1024)throw new VaultDataException("Encrypted profile data or binding is invalid; this file was not changed");
        }
        foreach(var section in new[]{"settings","bookmarks","history","folders","session"})if(!root.TryGetProperty(section,out _)){if(version>=7)throw new UnsupportedProfileVersionException("Current profile section is missing: "+section+"; this file was not changed");throw new InvalidDataException("Profile section is missing: "+section);}
        if(version>=7){
            try{
                var seen=new HashSet<string>(StringComparer.Ordinal);foreach(var p in root.EnumerateObject())if(!seen.Add(p.Name))throw new InvalidDataException("Duplicate profile field");
                if(!root.TryGetProperty("searchEngines",out var engines)||!root.TryGetProperty("settings",out var selection)||selection.ValueKind!=JsonValueKind.Object)throw new InvalidDataException("Search registry or settings missing");
                SearchEngineRegistry.ValidateJson(engines);var fields=new HashSet<string>(StringComparer.Ordinal);foreach(var p in selection.EnumerateObject())if(!fields.Add(p.Name))throw new InvalidDataException("Duplicate settings field");
                if(!fields.SetEquals(new[]{"searchProvider","customSearchEngineId","restoreSession","downloadDirectory","historyRetentionDays"}))throw new InvalidDataException("Current browser settings fields are missing or unsupported");
            }catch(InvalidDataException e){throw new UnsupportedProfileVersionException(e.Message+"; this file was not changed");}
        }else if(root.TryGetProperty("searchEngines",out var downgraded)&&(downgraded.ValueKind!=JsonValueKind.Array||downgraded.GetArrayLength()!=0)||root.TryGetProperty("settings",out var oldSettings)&&oldSettings.ValueKind==JsonValueKind.Object&&oldSettings.TryGetProperty("customSearchEngineId",out var oldId)&&oldId.ValueKind!=JsonValueKind.Null)throw new UnsupportedProfileVersionException("Profile version does not match custom search data; this file was not changed");
        ProfileDocument result;
        try{result=root.Deserialize<ProfileDocument>(JsonOptions)??throw new InvalidDataException("Empty profile");}
        catch(JsonException e) when(version>=7){throw new UnsupportedProfileVersionException("Invalid current profile: "+e.Message+"; this file was not changed");}
        try{result.SearchEngines=SearchEngineRegistry.CopyRecords(result.SearchEngines).ToList();ValidateSettings(result.Settings,new SearchEngineSnapshot(result.SearchEngines));}
        catch(InvalidDataException e) when(version>=7){throw new UnsupportedProfileVersionException(e.Message+"; this file was not changed");}
        if(version>=3 && !root.TryGetProperty("extensionInventory",out _))throw new InvalidDataException("Profile migration sections are missing");
        // Never let a version edit erase a new category or recover an older
        // snapshot over an incomplete current-format reading list.
        if(version>=4 && !root.TryGetProperty("readingList",out _))throw new UnsupportedProfileVersionException("Profile reading list section is missing; this file was not changed");
        if(version<4 && (result.ReadingList==null || result.ReadingList.Count!=0))throw new UnsupportedProfileVersionException("Profile version does not match reading list data; this file was not changed");
        if(version>=5 && !root.TryGetProperty("importedSessionBundles",out _))throw new UnsupportedProfileVersionException("Profile session archive section is missing; this file was not changed");
        if(version<5 && (result.ImportedSessionBundles==null || result.ImportedSessionBundles.Count!=0))throw new UnsupportedProfileVersionException("Profile version does not match session archive data; this file was not changed");
        result.ImportedSessionBundles=SakerBrowser.ImportedSessionBundles.CopyArchive(result.ImportedSessionBundles).ToList();
        if(version>=6 && !root.TryGetProperty("downloadHistory",out _))throw new UnsupportedProfileVersionException("Profile download history section is missing; this file was not changed");
        if(version<6 && (result.DownloadHistory==null || result.DownloadHistory.Count!=0))throw new UnsupportedProfileVersionException("Profile version does not match download history; this file was not changed");
        result.DownloadHistory=DownloadHistoryStore.CopyRecords(result.DownloadHistory).ToList();
        // One address that this version does not accept must not cost the user the
        // whole profile. Leave out only that entry.
        result.LeftOut+=result.ReadingList?.RemoveAll(value=>value!=null && value.Url!=null && !TryUrl(value.Url,false,out _))??0;
        if(result.ReadingList==null || result.ReadingList.Count>50000 || result.ReadingList.Any(value=>value==null || value.Id==Guid.Empty || !ValidReadingList(value.Title,value.Url,value.Source) || !ValidReadingDates(value.AddedUtc,value.ModifiedUtc,value.LastReadUtc)) || result.ReadingList.Select(value=>value.Id).Distinct().Count()!=result.ReadingList.Count || result.ReadingList.Select(value=>value.Url).Distinct(StringComparer.Ordinal).Count()!=result.ReadingList.Count)throw new InvalidDataException("Invalid reading list records");
        if(version<3){if(result.SecureData?.Length>0 || result.ExtensionInventory?.Count>0)throw new VaultDataException("Profile version does not match imported data sections; this file was not changed");result.ProfileId=Guid.Empty;result.SecureData=[];result.ExtensionInventory=[];}
        if(result.SecureData==null || result.SecureData.Length>20*1024*1024 || result.ExtensionInventory==null || result.ExtensionInventory.Count>2000 || result.ExtensionInventory.Any(value=>value==null || value.Id==Guid.Empty || !ValidInventory(value.Browser,value.SourceProfile,value.SourceIdentifier,value.Name,value.Version,value.Developer,value.Marketplace)) || result.ExtensionInventory.Select(value=>value.Id).Distinct().Count()!=result.ExtensionInventory.Count)throw new InvalidDataException("Invalid imported data sections");
        if(result.Settings==null || result.Bookmarks==null || result.History==null || result.Folders==null || result.Session?.Tabs==null)throw new InvalidDataException("Profile sections are missing");
        ValidateSettings(result.Settings,new SearchEngineSnapshot(result.SearchEngines));
        if(version==1 && result.Settings.HistoryRetentionDays==0)throw new InvalidDataException("Schema1 history retention must be positive");
        result.LeftOut+=result.Bookmarks.RemoveAll(value=>value!=null && !TryUrl(value.Url,true,out _));
        result.LeftOut+=result.History.RemoveAll(value=>value!=null && !TryUrl(value.Url,false,out _));
        if(result.Session.Tabs.Any(value=>value!=null && !TryUrl(value.Url,true,out _)))
            result.Session=result.Session with {Tabs=result.Session.Tabs.Select(value=>value==null || TryUrl(value.Url,true,out _)?value!:value with {Url=SessionUrl(value.Url),BrowserFileIntentUrl=null}).ToArray()};
        var folderNames=new HashSet<string>(result.Folders.Where(value=>value!=null),StringComparer.OrdinalIgnoreCase);
        if(result.Bookmarks.Count>50000 || result.History.Count>200000 || result.Folders.Count>10000 || result.Session.Tabs.Count>500)throw new InvalidDataException("Profile record limit exceeded");
        if(result.Bookmarks.Any(value=>value==null || value.Id==Guid.Empty || !TryUrl(value.Url,true,out _) || value.Title==null || value.Folder==null) || result.Bookmarks.Select(value=>value.Id).Distinct().Count()!=result.Bookmarks.Count)throw new InvalidDataException("Invalid bookmark records");
        if(result.History.Any(value=>value==null || value.Id==Guid.Empty || !TryUrl(value.Url,false,out _) || value.Title==null) || result.History.Select(value=>value.Id).Distinct().Count()!=result.History.Count)throw new InvalidDataException("Invalid history records");
        if(result.Folders.Any(value=>string.IsNullOrWhiteSpace(value) || value.Length>512 || value.Any(char.IsControl)) || result.Bookmarks.Any(value=>value.Folder!="" && !folderNames.Contains(value.Folder)) || result.Session.Tabs.Any(value=>value==null || !TryUrl(value.Url,true,out _) || value.Title==null || !double.IsFinite(value.Zoom) || value.Zoom<0.25 || value.Zoom>5 || value.BrowserFileIntentUrl!=null && BrowserFileNavigation.IntentFor(value.Url,value.BrowserFileIntentUrl)==null) || result.Session.SelectedIndex<0 || result.Session.SelectedIndex>=Math.Max(1,result.Session.Tabs.Count))throw new InvalidDataException("Invalid folder or session records");
        return result;
    }

    internal BookmarkRecord UpsertBookmark(string title,string url,string folder="",Guid? id=null)
    {
        if(!TryUrl(url,true,out var normalized))throw new ArgumentException("Bookmarks require an HTTP, HTTPS, file or about:blank URL without embedded credentials",nameof(url));
        folder=Folder(folder);title=Text(title,4096);
        BookmarkRecord record;
        lock(gate){EnsureOpen();record=new(id??Guid.NewGuid(),title,normalized,folder);if(record.Id==Guid.Empty)throw new ArgumentException("Bookmark ID must not be empty");if(folder!="" && !folders.Contains(folder) && folders.Count>=10000)throw new InvalidOperationException("Folder limit reached");var index=bookmarks.FindIndex(value=>value.Id==record.Id);if(index<0){if(bookmarks.Count>=50000)throw new InvalidOperationException("Bookmark limit reached");bookmarks.Add(record);}else {record=record with {AddedUtc=bookmarks[index].AddedUtc,ModifiedUtc=bookmarks[index].ModifiedUtc};if(bookmarks[index]==record)return record;bookmarks[index]=record;}if(folder!="")folders.Add(folder);MarkDirty();}
        Changed?.Invoke();return record;
    }
    internal bool RemoveBookmark(Guid id)=>Mutate(()=>bookmarks.RemoveAll(value=>value.Id==id)!=0);
    internal IReadOnlyList<BookmarkRecord> QueryBookmarks(string query)=>Bookmarks.Where(value=>Match(query,value.Title,value.Url,value.Folder)).ToArray();
    internal ReadingListRecord UpsertReadingList(string title,string url,Guid? id=null)
    {
        if(!TryUrl(url,false,out var normalized))throw new ArgumentException("Use an HTTP or HTTPS reading list address without embedded credentials",nameof(url));
        title=Text(title,4096);
        // Local page titles and editor text must satisfy the same contract as
        // the persisted reader before any mutation can publish a new snapshot.
        if(!ValidReadingList(title,normalized,"This browser"))throw new ArgumentException("Invalid reading list metadata",nameof(title));
        ReadingListRecord record;
        lock(gate){
            EnsureOpen();if(id==Guid.Empty)throw new ArgumentException("Reading list ID must not be empty");
            var index=id.HasValue ? readingList.FindIndex(value=>value.Id==id.Value) : readingList.FindIndex(value=>value.Url==normalized);
            if(id.HasValue && index<0)throw new KeyNotFoundException("Reading list entry no longer exists");
            if(readingList.Any(value=>value.Url==normalized && (index<0 || value.Id!=readingList[index].Id)))throw new ArgumentException("This address is already in the reading list");
            var now=DateTimeOffset.UtcNow;
            if(index>=0){var old=readingList[index];if(old.Title==title && old.Url==normalized)return old;record=old with{Title=title,Url=normalized,ModifiedUtc=now};readingList[index]=record;}
            else{if(readingList.Count>=50000)throw new InvalidOperationException("Reading list limit reached");record=new(Guid.NewGuid(),title,normalized,false,now,now,null,"This browser");readingList.Add(record);}
            MarkDirty();
        }
        Changed?.Invoke();return record;
    }
    internal bool SetReadingListRead(Guid id,bool read)=>Mutate(()=>{var index=readingList.FindIndex(value=>value.Id==id);if(index<0 || readingList[index].IsRead==read)return false;var now=DateTimeOffset.UtcNow;readingList[index]=readingList[index] with{IsRead=read,ModifiedUtc=now,LastReadUtc=read?now:readingList[index].LastReadUtc};return true;});
    internal bool RemoveReadingList(Guid id)=>Mutate(()=>readingList.RemoveAll(value=>value.Id==id)!=0);
    internal IReadOnlyList<ReadingListRecord> QueryReadingList(string query)=>ReadingList.Where(value=>Match(query,value.Title,value.Url,value.Source)).ToArray();
    private static bool ValidReadingList(string? title,string? url,string? source)=>title!=null && title.Length<=4096 && !title.Any(char.IsControl) && source!=null && source.Length<=512 && !source.Any(char.IsControl) && url!=null && TryUrl(url,false,out var canonical) && canonical==url;
    private static bool ValidReadingDates(params DateTimeOffset?[] dates)=>dates.All(value=>value==null || value<=DateTimeOffset.UtcNow.AddDays(1));
    internal bool CreateFolder(string name)
    {name=Folder(name);if(name=="")return false;return Mutate(()=>{if(folders.Count>=10000)throw new InvalidOperationException("Folder limit reached");return folders.Add(name);});}
    internal bool RenameFolder(string oldName,string newName)
    {
        oldName=Folder(oldName);newName=Folder(newName);if(oldName=="" || newName=="")throw new ArgumentException("Named folders are required");
        return Mutate(()=>{if(!folders.Contains(oldName))return false;if(!StringComparer.OrdinalIgnoreCase.Equals(oldName,newName) && folders.Contains(newName))throw new ArgumentException("Folder already exists");folders.Remove(oldName);folders.Add(newName);for(var index=0;index<bookmarks.Count;index++)if(StringComparer.OrdinalIgnoreCase.Equals(bookmarks[index].Folder,oldName))bookmarks[index]=bookmarks[index] with {Folder=newName};return true;});
    }
    internal bool DeleteFolder(string name,bool deleteBookmarks=false)
    {
        name=Folder(name);if(name=="")return false;
        return Mutate(()=>{if(!folders.Remove(name))return false;if(deleteBookmarks)bookmarks.RemoveAll(value=>StringComparer.OrdinalIgnoreCase.Equals(value.Folder,name));else for(var index=0;index<bookmarks.Count;index++)if(StringComparer.OrdinalIgnoreCase.Equals(bookmarks[index].Folder,name))bookmarks[index]=bookmarks[index] with {Folder=""};return true;});
    }
    internal HistoryRecord? AddVisit(string url,string title,Guid? visitId=null)
    {
        // Very long addresses only serve to fill the profile.
        if(!TryUrl(url,false,out var normalized) || normalized.Length>8192)return null;
        HistoryRecord record;
        lock(gate){EnsureOpen();var id=visitId??Guid.NewGuid();if(id==Guid.Empty)throw new ArgumentException("Visit ID must not be empty");var existing=visitId==null ? -1 : history.FindLastIndex(value=>value.Id==id);record=existing>=0 ? history[existing] with {Title=Text(title,4096),Url=normalized} : new(id,normalized,Text(title,4096),DateTimeOffset.UtcNow);
            historyBytes+=HistoryCost(record)-(existing>=0 ? HistoryCost(history[existing]) : 0);
            if(existing>=0)history[existing]=record;else history.Add(record);
            // A page can add visits quickly. Age only needs a look now and then;
            // the count and size limits are exact.
            if(history.Count>200000 || historyBytes>HistoryByteLimit || DateTimeOffset.UtcNow-historyPruned>TimeSpan.FromMinutes(1))PruneHistory();
            MarkDirty();}
        Changed?.Invoke();return record;
    }
    internal bool UpdateVisitTitle(Guid id,string title)=>Mutate(()=>{var index=history.FindLastIndex(value=>value.Id==id);if(index<0)return false;var updated=Text(title,4096);if(history[index].Title==updated)return false;var renamed=history[index] with {Title=updated};historyBytes+=HistoryCost(renamed)-HistoryCost(history[index]);history[index]=renamed;return true;});
    internal IReadOnlyList<HistoryRecord> QueryHistory(string query)=>History.Where(value=>Match(query,value.Title,value.Url)).ToArray();
    internal bool DeleteVisit(Guid id)
    {
        bool removed;lock(gate){
            EnsureOpen();if(id==Guid.Empty)return false;
            removed=history.RemoveAll(value=>value.Id==id)!=0;
            // A stale/currently absent row may still exist in recovery data.
            historyRedactions[id]=revision+1;MarkDirty();
        }
        if(removed){HistoryErased?.Invoke(id);Changed?.Invoke();}return removed;
    }
    internal void ClearImportedSessions()
    {
        lock(gate){EnsureOpen();if(importedSessions.Bundles.Count!=0)importedSessions=new(Array.Empty<ImportedSessionBundleRecord>());clearBackupSessionsRevision=revision+1;MarkDirty();}
        NotifySessionCommitted();
    }
    internal void ClearHistory(){Mutate(()=>{history.Clear();historyBytes=0;clearBackupHistoryRevision=revision+1;return true;});HistoryErased?.Invoke(null);}
    // Changes that came from the user's other devices, all at once. `change` runs under the lock with the content as it is now, so nothing the
    // user did meanwhile is lost. An item this profile could not store is left out. Changed is not raised: it stands for the user's changes.
    internal void CommitSynced(Func<ProfileContent,ProfileContent> change)
    {
        lock(gate){
            EnsureOpen();var now=Content();var next=change(now);if(ReferenceEquals(now,next))return;
            ValidateSettings(next.Settings,searchEngines);
            var names=new HashSet<string>(folders,StringComparer.OrdinalIgnoreCase);long size=0;
            bool Fits(string url,string title)=>(size+=400+JsonCost(url)+JsonCost(title))<=SyncedByteLimit && title.Length<=4096;
            var nextBookmarks=Accepted(next.Bookmarks,bookmarks,b=>b.Id,50000,b=>Fits(b.Url,b.Title) && TryUrl(b.Url,true,out var canonical) && canonical==b.Url && (b.Folder=="" || names.Contains(b.Folder) || names.Count<10000 && ValidFolder(b.Folder) && names.Add(b.Folder)));
            var nextReading=Accepted(next.ReadingList,readingList,r=>r.Id,50000,r=>Fits(r.Url,r.Title) && ValidReadingList(r.Title,r.Url,r.Source) && ValidReadingDates(r.AddedUtc,r.ModifiedUtc,r.LastReadUtc)).DistinctBy(r=>r.Url).ToList();
            var nextHistory=Accepted(next.History,history,v=>v.Id,int.MaxValue,v=>v.Url.Length<=8192 && v.Title.Length<=4096 && TryUrl(v.Url,false,out var canonical) && canonical==v.Url);
            var ids=nextHistory.Select(v=>v.Id).ToHashSet();
            foreach(var visit in history)if(!ids.Contains(visit.Id))historyRedactions[visit.Id]=revision+1;
            bookmarks=nextBookmarks;readingList=nextReading;history=nextHistory;folders=names;settings=next.Settings;
            PruneHistory();MarkDirty();
        }
    }
    // The new list, with the old item where a changed one is not valid. What was here before always stays valid.
    private static List<T> Accepted<T>(IReadOnlyList<T> next,List<T> old,Func<T,Guid> id,int limit,Func<T,bool> valid) where T:class
    {
        if(next.Count==old.Count && next.SequenceEqual(old,ReferenceEqualityComparer.Instance))return old;
        var before=new Dictionary<Guid,T>();foreach(var item in old)before[id(item)]=item;
        var seen=new HashSet<Guid>{Guid.Empty};var result=new List<T>(next.Count);
        foreach(var item in next){
            if(!seen.Add(id(item)))continue;var was=before.GetValueOrDefault(id(item));
            if(ReferenceEquals(was,item) || (was!=null || result.Count<limit) && valid(item))result.Add(item);else if(was!=null)result.Add(was);
        }
        return result;
    }
    private static bool ValidFolder(string value)=>value.Length is >0 and <=512 && value.Trim()==value && !value.Any(char.IsControl);
    internal void UpdateSettings(BrowserSettings value,BrowserSettings expected,SearchEngineSnapshot expectedSearchEngines)
    {
        // A dialog may only replace the exact immutable settings it reviewed.
        // The registry guard also prevents a stale selection after removal/import.
        Mutate(()=>{if(!ReferenceEquals(expectedSearchEngines,searchEngines))throw new InvalidOperationException("Custom search engines changed; reopen Settings and try again");ValidateSettings(value,searchEngines);if(!ReferenceEquals(expected,settings))throw new InvalidOperationException("Browser settings changed; reopen Settings and try again");if(settings==value)return false;
            using(var size=new ImportSizeStream(CancellationToken.None))JsonSerializer.Serialize(size,new ProfileDocument{ProfileId=profileId,SecureData=secureVault.ExportEncryptedBlob(),ExtensionInventory=extensionInventory.ToList(),ReadingList=readingList.ToList(),ImportedSessionBundles=importedSessions.Bundles.ToList(),DownloadHistory=downloadHistory.Records.ToList(),SearchEngines=searchEngines.Records.ToList(),Settings=value,Bookmarks=bookmarks.ToList(),History=history.ToList(),Folders=folders.ToList(),Session=session},JsonOptions);
            settings=value;PruneHistory();return true;});
    }
    internal void SaveSession(IEnumerable<SessionTab> tabs,int selectedIndex,IReadOnlyList<TabGroupInfo>? groups=null)
    {
        var saved=tabs.Select(value=>{
            var url=SessionUrl(value.Url);
            if(!double.IsFinite(value.Zoom) || value.Zoom<0.25 || value.Zoom>5)throw new ArgumentException("Invalid session zoom");
            if(value.BrowserFileIntentUrl!=null && BrowserFileNavigation.IntentFor(value.Url,value.BrowserFileIntentUrl)==null)throw new ArgumentException("The saved file intent differs from its tab.");
            return value with {Url=url,Title=Text(value.Title,4096),BrowserFileIntentUrl=value.BrowserFileIntentUrl!=null && url!="about:blank"?url:null};
        }).Take(501).ToArray();
        if(saved.Length>500)throw new ArgumentException("Session tab limit reached");
        var selection=saved.Length==0 ? 0 : Math.Clamp(selectedIndex,0,saved.Length-1);
        var frozen=Array.AsReadOnly(saved);
        Mutate(()=>{if(session.Holds(saved,selection,groups))return false;session=new(frozen,selection,DateTimeOffset.UtcNow,groups);return true;},false);
    }
    // Explicit archive-open publication is separate from archive import. UI
    // prepares inert items first; this method atomically publishes only their
    // URL/zoom snapshot and never performs source/native/filesystem IO. Callers
    // flush after the commit; a disk failure is not a rolled-back UI operation.
    internal SavedSessionRecord CommitSessionSnapshot(SavedSessionRecord expectedSession,ImportedSessionArchiveSnapshot expectedArchive,IReadOnlyList<SessionTab> tabs,int selectedIndex,IReadOnlyList<TabGroupInfo>? groups=null)
    {
        SavedSessionRecord result;bool changed;
        lock(gate){
            EnsureOpen();
            if(!ReferenceEquals(expectedSession,session)||!ReferenceEquals(expectedArchive,importedSessions))throw new InvalidOperationException("Saved session or archives changed; open the archive again");
            if(tabs==null||tabs.Count>500||selectedIndex<0||selectedIndex>=Math.Max(1,tabs.Count))throw new InvalidDataException("Invalid prepared session snapshot");
            var copied=new List<SessionTab>(tabs.Count);
            var titleEncoding=new UTF8Encoding(false,true);
            foreach(var t in tabs){
                if(t==null||!TryUrl(t.Url,true,out var url)||!double.IsFinite(t.Zoom)||t.Zoom<.25||t.Zoom>5||t.Title==null||t.Title.Length>4096||t.Title.Any(char.IsControl))throw new InvalidDataException("Invalid prepared session tab");
                try{titleEncoding.GetByteCount(t.Title);}catch(EncoderFallbackException){throw new InvalidDataException("Invalid prepared session title");}
                if(t.BrowserFileIntentUrl!=null && BrowserFileNavigation.IntentFor(t.Url,t.BrowserFileIntentUrl)==null)throw new InvalidDataException("The prepared file intent differs from its tab.");
                copied.Add(t with{Url=url,BrowserFileIntentUrl=t.BrowserFileIntentUrl!=null?url:null});
            }
            changed=!session.Holds(copied,selectedIndex,groups);
            result=changed?new SavedSessionRecord(Array.AsReadOnly(copied.ToArray()),selectedIndex,DateTimeOffset.UtcNow,groups):session;
            if(changed){
                using var size=new ImportSizeStream(CancellationToken.None);
                JsonSerializer.Serialize(size,new ProfileDocument{ProfileId=profileId,SecureData=secureVault.ExportEncryptedBlob(),ExtensionInventory=extensionInventory.ToList(),ReadingList=readingList.ToList(),ImportedSessionBundles=importedSessions.Bundles.ToList(),DownloadHistory=downloadHistory.Records.ToList(),SearchEngines=searchEngines.Records.ToList(),Settings=settings,Bookmarks=bookmarks.ToList(),History=history.ToList(),Folders=folders.ToList(),Session=result},JsonOptions);
                session=result;MarkDirty();
            }
        }
        if(changed)NotifySessionCommitted();return result;
    }
    private void NotifySessionCommitted()
    {
        // A notification failure after publication is not a rejected commit.
        // Inert UI callers must retain their prepared items once this returns.
        // Capture/invoke/diagnostics are all best-effort after the commit point.
        try{
            var handlers=Changed?.GetInvocationList();
            if(handlers!=null)foreach(Action handler in handlers){try{handler();}catch(Exception){try{System.Diagnostics.Trace.TraceError("A profile-commit observer failed after publication.");}catch(Exception){}}}
        }catch(Exception){try{System.Diagnostics.Trace.TraceError("Profile-commit notifications failed after publication.");}catch(Exception){}}
    }
    private bool Mutate(Func<bool> action,bool content=true)
    {bool changed;lock(gate){EnsureOpen();changed=action();if(changed)MarkDirty(content);}if(changed)Changed?.Invoke();return changed;}
    private void MarkDirty(bool content=true){revision++;if(content)contentRevision++;writes.Writer.TryWrite(true);}
    private void EnsureOpen(){if(stopping)throw new ObjectDisposedException(nameof(ProfileStore));}
    // Websites choose the addresses and titles in history, so it has a size limit
    // as well as a count. It stays well below the profile's own limit, which
    // also has to hold saved passwords and bookmarks.
    private const long ProfileByteLimit=64L*1024*1024,HistoryByteLimit=48L*1024*1024,SyncedByteLimit=24L*1024*1024;
    private long historyBytes;
    private DateTimeOffset historyPruned;
    private static long HistoryCost(HistoryRecord value)=>180+JsonCost(value.Url)+JsonCost(value.Title);
    // An upper bound: the profile's JSON writes some characters as \uXXXX.
    private static long JsonCost(string value){long size=0;foreach(var c in value)size+=char.IsAsciiLetterOrDigit(c) || c is ' ' or '/' or ':' or '.' or '-' or '_' or '?' or '=' or '%' or '#' or ',' or ';'?1:6;return size;}
    private bool PruneHistory()
    {
        historyPruned=DateTimeOffset.UtcNow;
        var cutoff=settings.HistoryRetentionDays==0 ? DateTimeOffset.MinValue : DateTimeOffset.UtcNow.AddDays(-settings.HistoryRetentionDays);
        var expired=history.Where(value=>value.VisitedUtc<cutoff).Select(value=>value.Id).ToArray();
        foreach(var id in expired)historyRedactions[id]=revision+1;
        var removed=history.RemoveAll(value=>value.VisitedUtc<cutoff);
        if(history.Count>200000){history.Sort((left,right)=>right.VisitedUtc.CompareTo(left.VisitedUtc));foreach(var item in history.Skip(200000))historyRedactions[item.Id]=revision+1;history.RemoveRange(200000,history.Count-200000);removed++;}
        historyBytes=history.Sum(HistoryCost);
        // Go some way below the limit, so that this does not run for each visit.
        if(historyBytes>HistoryByteLimit && DropOldestHistory(HistoryByteLimit/10*9))removed++;
        return removed!=0;
    }
    private bool DropOldestHistory(long budget)
    {
        history.Sort((left,right)=>right.VisitedUtc.CompareTo(left.VisitedUtc));
        long size=0;var keep=0;while(keep<history.Count && (size+=HistoryCost(history[keep]))<=budget)keep++;
        if(keep==history.Count)return false;
        foreach(var item in history.Skip(keep))historyRedactions[item.Id]=revision+1;
        history.RemoveRange(keep,history.Count-keep);historyBytes=history.Sum(HistoryCost);return true;
    }
    private static void ValidateSettings(BrowserSettings value,SearchEngineSnapshot engines)
    {
        if(value==null || value.SearchProvider is not ("None" or "DuckDuckGo" or "Google" or "Bing" or "Brave" or "Custom") || value.HistoryRetentionDays<0 || value.HistoryRetentionDays>3650 || string.IsNullOrWhiteSpace(value.DownloadDirectory) || !Path.IsPathFullyQualified(value.DownloadDirectory))throw new InvalidDataException("Invalid browser settings");
        if(value.SearchProvider=="Custom" ? value.CustomSearchEngineId==null||!engines.Records.Any(r=>r.Id==value.CustomSearchEngineId) : value.CustomSearchEngineId!=null)throw new InvalidDataException("The selected custom search engine is invalid");
    }
    private static bool TryUrl(string? value,bool allowBlank,out string result)
    {
        result="";if(value==null || value.Length>32768 || !Uri.TryCreate(value,UriKind.Absolute,out var uri) || uri.UserInfo!="")return false;
        if(uri.Scheme is not ("http" or "https" or "file") && !(allowBlank && uri.AbsoluteUri=="about:blank"))return false;
        // Escaping makes an address longer. The stored form must pass this same
        // check again when the profile is read.
        var canonical=uri.AbsoluteUri;if(canonical.Length>32768)return false;
        result=canonical;return true;
    }
    // A page can have an address that is too long to save. Keep its tab with the
    // longest leading part that still is an address of the same site.
    private static string SessionUrl(string? value)
    {
        if(TryUrl(value,true,out var url))return url;
        if(Uri.TryCreate(value,UriKind.Absolute,out var uri) && uri.Scheme is "http" or "https"){
            if(uri.UserInfo!="")uri=new UriBuilder(uri){UserName="",Password=""}.Uri;
            if(TryUrl(uri.AbsoluteUri,false,out url) || TryUrl(uri.GetLeftPart(UriPartial.Path),false,out url) || TryUrl(uri.GetLeftPart(UriPartial.Authority)+"/",false,out url))return url;
        }
        return "about:blank";
    }
    private static string Text(string? value,int maximum)=>value==null ? "" : value.Length>maximum ? value[..maximum] : value;
    private static string Folder(string? value){value=(value??"").Trim();if(value.Length>512 || value.Any(char.IsControl))throw new ArgumentException("Invalid folder name");return value;}
    private static bool Match(string? query,params string[] values)=>string.IsNullOrWhiteSpace(query) || values.Any(value=>value.Contains(query.Trim(),StringComparison.OrdinalIgnoreCase));
    private static bool ValidInventory(string? browser,string? sourceProfile,string? identifier,string? name,string? version,string? developer,ExtensionMarketplaceLookup? marketplace)
    {
        static bool Field(string? value,int limit,bool required=false)=>value!=null && value.Length<=limit && (!required || !string.IsNullOrWhiteSpace(value)) && !value.Any(char.IsControl);
        return browser is "Safari" or "Chrome" or "Edge" && Field(sourceProfile,1024,true) && Field(identifier,512,true) && Field(name,512,true) && Field(version,128) && Field(developer,512) && marketplace!=null && Field(marketplace.StoreIdentifier,512) && Field(marketplace.IosExtensionBundleIdentifier,512) && Field(marketplace.IosAppBundleIdentifier,512) && Field(marketplace.MacosExtensionBundleIdentifier,512) && Field(marketplace.MacosAppBundleIdentifier,512);
    }

    // Validate and construct the entire union before changing any profile list.
    // Source parsing is already finished; no filesystem/native IO occurs here.
    // A settings change after preview requires another preview, not silent loss.
    internal ProfileImportMergeResult MergeImportedData(ProfileImportBatch batch,int expectedRetentionDays,bool keepAllHistory,CancellationToken cancellation=default)
    {
        ProfileImportMergeResult result;bool changed;
        lock(gate){
            EnsureOpen();if(settings.HistoryRetentionDays!=expectedRetentionDays)throw new InvalidOperationException("History policy changed; preview the import again");
            if(batch.Settings!=null && !ReferenceEquals(batch.ExpectedSettings,settings))throw new InvalidOperationException("Browser settings changed; preview the import again");
            if(batch.Bookmarks.Count>50000 || batch.History.Count>200000 || batch.Folders.Count>10000 || batch.Extensions?.Count>2000 || batch.ReadingList?.Count>50000 || batch.SessionBundles?.Count>SakerBrowser.ImportedSessionBundles.MaxBundles)throw new InvalidDataException("Import record limit exceeded");
            if(batch.SessionBundles?.Count>0 && !ReferenceEquals(batch.ExpectedSessionArchive,importedSessions))throw new InvalidOperationException("Saved session archives changed; preview the import again");
            if(batch.Downloads?.Count>0 && !ReferenceEquals(batch.ExpectedDownloadHistory,downloadHistory))throw new InvalidOperationException("Download history changed; preview the import again");
            if(batch.SearchEngines!=null && !ReferenceEquals(batch.ExpectedSearchEngines,searchEngines))throw new InvalidOperationException("Custom search engines changed; preview the import again");
            if(batch.SecureData!=null && (batch.ExpectedVault==null || !ReferenceEquals(batch.ExpectedVault,secureVault) || batch.SecureData.Snapshot.ProfileId!=profileId))throw new InvalidOperationException("Saved secure data changed; preview the import again");
            var nextVault=batch.SecureData?.Snapshot??secureVault;
            var searchMerge=SearchEngineRegistry.Merge(searchEngines,batch.SearchEngines??Array.Empty<SearchEngineImportRecord>(),cancellation);
            var downloadMerge=DownloadHistoryStore.Merge(downloadHistory,batch.Downloads??Array.Empty<DownloadHistoryImportRecord>(),cancellation);
            var nextBookmarks=bookmarks.ToList();var nextHistory=history.ToList();var nextFolders=new HashSet<string>(folders,StringComparer.OrdinalIgnoreCase);
            var nextInventory=extensionInventory.ToList();
            var nextReadingList=readingList.ToList();var readingKeys=readingList.Select(value=>value.Url).ToHashSet(StringComparer.Ordinal);var readingAdded=0;
            var nextSessionBundles=importedSessions.Bundles.ToList();var sessionHashes=nextSessionBundles.Select(value=>value.Snapshot.Source.SHA256).ToHashSet(StringComparer.OrdinalIgnoreCase);var sessionsAdded=0;
            var inventoryKeys=extensionInventory.Select(value=>(value.Browser,value.SourceProfile.ToUpperInvariant(),value.SourceIdentifier)).ToHashSet();
            var bookmarkKeys=bookmarks.Select(value=>(value.Url,value.Folder.ToUpperInvariant())).ToHashSet();
            var historyKeys=history.Select(value=>(value.Url,value.VisitedUtc.UtcTicks)).ToHashSet();
            var bookmarkAdded=0;var historyAdded=0;var inventoryAdded=0;var duplicates=(batch.SecureData?.DuplicatesSkipped??0)+downloadMerge.Duplicates+searchMerge.Duplicates;var excluded=0;
            foreach(var value in batch.SessionBundles??Array.Empty<ImportedSessionBundleRecord>()){
                cancellation.ThrowIfCancellationRequested();
                // Validate even duplicate candidates before ignoring them. No
                // caller-owned nested array is ever installed in the store.
                var copy=SakerBrowser.ImportedSessionBundles.Copy(value);
                if(!sessionHashes.Add(copy.Snapshot.Source.SHA256)){duplicates++;continue;}
                nextSessionBundles.Add(copy);sessionsAdded++;
            }
            var nextSessionArchive=sessionsAdded==0?importedSessions:new ImportedSessionArchiveSnapshot(nextSessionBundles);
            foreach(var value in batch.ReadingList??Array.Empty<ProfileImportReadingList>()){
                cancellation.ThrowIfCancellationRequested();
                if(!TryUrl(value.Url,false,out var url) || !ValidReadingList(value.Title,url,value.Source) || !ValidReadingDates(value.AddedUtc,value.ModifiedUtc,value.LastReadUtc))throw new InvalidDataException("Invalid imported reading list record");
                if(!readingKeys.Add(url)){duplicates++;continue;}
                nextReadingList.Add(new(Guid.NewGuid(),value.Title,url,value.IsRead,value.AddedUtc?.ToUniversalTime(),value.ModifiedUtc?.ToUniversalTime(),value.LastReadUtc?.ToUniversalTime(),value.Source));readingAdded++;
            }
            foreach(var value in batch.Extensions??Array.Empty<ProfileImportExtension>()){
                cancellation.ThrowIfCancellationRequested();
                if(!ValidInventory(value.Browser,value.SourceProfile,value.SourceIdentifier,value.Name,value.Version,value.Developer,value.Marketplace))throw new InvalidDataException("Invalid extension inventory record");
                if(!inventoryKeys.Add((value.Browser,value.SourceProfile.ToUpperInvariant(),value.SourceIdentifier))){duplicates++;continue;}
                nextInventory.Add(new(Guid.NewGuid(),value.Browser,value.SourceProfile,value.SourceIdentifier,value.Name,value.Version,value.Developer,value.Marketplace));inventoryAdded++;
            }
            foreach(var name in batch.Folders)nextFolders.Add(Folder(name));
            nextFolders.Remove("");
            foreach(var value in batch.Bookmarks){
                cancellation.ThrowIfCancellationRequested();
                if(!TryUrl(value.Url,true,out var url))throw new InvalidDataException("Invalid imported bookmark URL");
                var folder=Folder(value.Folder);if(folder!="")nextFolders.Add(folder);
                if(!bookmarkKeys.Add((url,folder.ToUpperInvariant()))){duplicates++;continue;}
                nextBookmarks.Add(new(Guid.NewGuid(),Text(value.Title,4096),url,folder,value.AddedUtc?.ToUniversalTime(),value.ModifiedUtc?.ToUniversalTime()));bookmarkAdded++;
            }
            var cutoff=keepAllHistory || settings.HistoryRetentionDays==0 ? DateTimeOffset.MinValue : DateTimeOffset.UtcNow.AddDays(-settings.HistoryRetentionDays);
            foreach(var value in batch.History){
                cancellation.ThrowIfCancellationRequested();
                if(!TryUrl(value.Url,false,out var url) || value.VisitedUtc>DateTimeOffset.UtcNow.AddDays(1))throw new InvalidDataException("Invalid imported visit");
                if(value.VisitedUtc<cutoff){excluded++;continue;}
                if(!historyKeys.Add((url,value.VisitedUtc.UtcTicks))){duplicates++;continue;}
                nextHistory.Add(new(Guid.NewGuid(),url,Text(value.Title,4096),value.VisitedUtc.ToUniversalTime()));historyAdded++;
            }
            if(nextBookmarks.Count>50000 || nextHistory.Count>200000 || nextFolders.Count>10000 || nextInventory.Count>2000 || nextReadingList.Count>50000)throw new InvalidDataException("The merged profile would exceed its record limits; no data was imported");
            var retentionChanged=keepAllHistory && batch.History.Count!=0 && settings.HistoryRetentionDays!=0;
            var nextSettings=retentionChanged?settings with {HistoryRetentionDays=0}:settings;
            if(batch.Settings is {} patch){
                if(patch.DownloadDirectory==null && patch.SearchProvider==null)throw new InvalidDataException("The settings patch has no selected value");
                if(patch.DownloadDirectory!=null){var directory=ProfileImportSettingsPatch.NormalizeDownloadDirectory(patch.DownloadDirectory);if(!StringComparer.Ordinal.Equals(nextSettings.DownloadDirectory,directory))nextSettings=nextSettings with {DownloadDirectory=directory};}
                // Import only an explicitly reviewed builtin. None/unknown source
                // values never infer disabling search, and other fields retain
                // the same immutable settings snapshot's values.
                if(patch.SearchProvider is {} provider){if(provider is not ("Bing" or "Google" or "DuckDuckGo" or "Brave"))throw new InvalidDataException("Unsupported imported search provider");if(provider!=nextSettings.SearchProvider||nextSettings.CustomSearchEngineId!=null)nextSettings=nextSettings with {SearchProvider=provider,CustomSearchEngineId=null};}
            }
            ValidateSettings(nextSettings,searchMerge.Snapshot);
            var settingsImported=batch.Settings!=null && (!StringComparer.Ordinal.Equals(settings.DownloadDirectory,nextSettings.DownloadDirectory) || settings.SearchProvider!=nextSettings.SearchProvider)?1:0;
            var settingsChanged=retentionChanged || settingsImported!=0;
            changed=bookmarkAdded!=0 || historyAdded!=0 || nextFolders.Count!=folders.Count || settingsChanged || inventoryAdded!=0 || readingAdded!=0 || sessionsAdded!=0 || downloadMerge.Changed || searchMerge.Changed || batch.SecureData?.PasswordsImported>0 || batch.SecureData?.PaymentsImported>0 || batch.SecureData?.AddressesImported>0 || batch.SecureData?.FormValuesImported>0;
            result=new(bookmarkAdded,historyAdded,nextFolders.Count-folders.Count,duplicates,excluded,inventoryAdded,batch.SecureData?.PasswordsImported??0,batch.SecureData?.PaymentsImported??0,readingAdded,batch.SecureData?.AddressesImported??0,sessionsAdded,downloadMerge.Added,downloadMerge.ProvenanceAdded,settingsImported,searchMerge.Added,searchMerge.CitationsAdded,batch.SecureData?.FormValuesImported??0);
            // Record limits alone do not guarantee the existing 64 MiB profile
            // format limit. Count exact escaped JSON without allocating a full
            // serialized copy, before publishing lists or retention settings.
            if(changed){using var size=new ImportSizeStream(cancellation);JsonSerializer.Serialize(size,new ProfileDocument{ProfileId=profileId,SecureData=nextVault.ExportEncryptedBlob(),ExtensionInventory=nextInventory,ReadingList=nextReadingList,ImportedSessionBundles=nextSessionArchive.Bundles.ToList(),DownloadHistory=downloadMerge.Snapshot.Records.ToList(),SearchEngines=searchMerge.Snapshot.Records.ToList(),Settings=nextSettings,Bookmarks=nextBookmarks,History=nextHistory,Folders=nextFolders.ToList(),Session=session},JsonOptions);}
            cancellation.ThrowIfCancellationRequested();
            // Every collection/settings allocation and the exact JSON preflight
            // precedes publication. Only references change under this gate: an
            // allocation failure cannot leave a cleared, half-repopulated union.
            if(changed){bookmarks=nextBookmarks;history=nextHistory;historyBytes=history.Sum(HistoryCost);folders=nextFolders;extensionInventory=nextInventory;readingList=nextReadingList;secureVault=nextVault;importedSessions=nextSessionArchive;downloadHistory=downloadMerge.Snapshot;searchEngines=searchMerge.Snapshot;settings=nextSettings;MarkDirty();}
        }
        if(changed)NotifySessionCommitted();return result;
    }

    internal static bool IsImportUrl(string value,bool allowBlank)=>TryUrl(value,allowBlank,out _);

    internal bool RemoveSearchEngine(Guid id,SearchEngineSnapshot expectedEngines,BrowserSettings expectedSettings,bool resetSelectedToNone)
    {
        bool changed=false;
        lock(gate){
            EnsureOpen();if(!ReferenceEquals(expectedEngines,searchEngines)||!ReferenceEquals(expectedSettings,settings))throw new InvalidOperationException("Search engines or settings changed; review removal again");
            if(!searchEngines.Records.Any(e=>e.Id==id)){if(id!=Guid.Empty){searchEngineRedactions[id]=revision+1;MarkDirty();}return false;}
            if(settings.CustomSearchEngineId==id&&!resetSelectedToNone)throw new InvalidOperationException("Removing the selected engine requires choosing None");
            var next=new SearchEngineSnapshot(searchEngines.Records.Where(e=>e.Id!=id).ToArray());
            var nextSettings=settings.CustomSearchEngineId==id?settings with{SearchProvider="None",CustomSearchEngineId=null}:settings;
            ValidateSettings(nextSettings,next);var redactions=new Dictionary<Guid,long>(searchEngineRedactions){[id]=revision+1};
            using(var size=new ImportSizeStream(CancellationToken.None))JsonSerializer.Serialize(size,new ProfileDocument{ProfileId=profileId,SecureData=secureVault.ExportEncryptedBlob(),ExtensionInventory=extensionInventory.ToList(),ReadingList=readingList.ToList(),ImportedSessionBundles=importedSessions.Bundles.ToList(),DownloadHistory=downloadHistory.Records.ToList(),SearchEngines=next.Records.ToList(),Settings=nextSettings,Bookmarks=bookmarks.ToList(),History=history.ToList(),Folders=folders.ToList(),Session=session},JsonOptions);
            searchEngines=next;settings=nextSettings;searchEngineRedactions=redactions;MarkDirty();changed=true;
        }
        if(changed)NotifySessionCommitted();return changed;
    }

    internal bool RemoveDownloadHistory(Guid id)
    {
        lock(gate){
            EnsureOpen();if(!downloadHistory.Records.Any(r=>r.Id==id)){if(id!=Guid.Empty){downloadHistoryRedactions[id]=revision+1;MarkDirty();}return false;}
            var next=new DownloadHistorySnapshot(downloadHistory.Records.Where(r=>r.Id!=id).ToArray());
            var redactions=new Dictionary<Guid,long>(downloadHistoryRedactions){[id]=revision+1};
            downloadHistory=next;downloadHistoryRedactions=redactions;MarkDirty();
        }
        NotifySessionCommitted();return true;
    }
    internal void ClearDownloadHistory()
    {
        lock(gate){
            EnsureOpen();
            if(downloadHistory.Records.Count!=0)downloadHistory=new DownloadHistorySnapshot(Array.Empty<DownloadHistoryRecord>());
            // Explicit clear also covers copies containing rows absent here.
            clearBackupDownloadsRevision=revision+1;MarkDirty();
        }
        NotifySessionCommitted();
    }

    // Crypto prepares an immutable candidate off-thread. Publication is one
    // profile transaction, guarded against an editor overwriting a newer import
    // or deletion. Recovery must not resurrect an edited/deleted credential.
    internal async Task CommitSecureDataAsync(WindowsDataVault expected,WindowsDataVault prepared,CancellationToken cancellation=default)
    {
        bool changed;
        lock(gate){
            EnsureOpen();cancellation.ThrowIfCancellationRequested();
            if(!ReferenceEquals(expected,secureVault) || prepared.ProfileId!=profileId)throw new InvalidOperationException("Saved data changed; reopen the entry and try again");
            changed=!ReferenceEquals(expected,prepared);
            if(changed){
                using var size=new ImportSizeStream(cancellation);
                JsonSerializer.Serialize(size,new ProfileDocument{ProfileId=profileId,SecureData=prepared.ExportEncryptedBlob(),ExtensionInventory=extensionInventory.ToList(),ReadingList=readingList.ToList(),ImportedSessionBundles=importedSessions.Bundles.ToList(),DownloadHistory=downloadHistory.Records.ToList(),SearchEngines=searchEngines.Records.ToList(),Settings=settings,Bookmarks=bookmarks.ToList(),History=history.ToList(),Folders=folders.ToList(),Session=session},JsonOptions);
                cancellation.ThrowIfCancellationRequested();secureVault=prepared;
            }
            // A no-op removal/publication can still leave an older recovery
            // vault behind. Complete its privacy transaction before success.
            clearBackupVaultRevision=revision+1;MarkDirty();
        }
        if(changed)Changed?.Invoke();await FlushAsync().ConfigureAwait(false);
    }

    internal async Task ClearSecureDataAsync(bool passwords,bool payments,CancellationToken cancellation=default)
        =>await ClearSecureDataAsync(passwords,payments,false,cancellation).ConfigureAwait(false);
    internal async Task ClearSecureDataAsync(bool passwords,bool payments,bool addresses,CancellationToken cancellation=default)
        =>await ClearSecureDataAsync(passwords,payments,addresses,false,cancellation).ConfigureAwait(false);
    internal async Task ClearSecureDataAsync(bool passwords,bool payments,bool addresses,bool formValues,CancellationToken cancellation=default)
    {
        WindowsDataVault before;lock(gate){EnsureOpen();before=secureVault;}
        var prepared=await before.PrepareClearAsync(passwords,payments,addresses,formValues,cancellation).ConfigureAwait(false);
        bool changed;
        lock(gate){
            EnsureOpen();cancellation.ThrowIfCancellationRequested();
            if(!ReferenceEquals(before,secureVault))throw new InvalidOperationException("Saved data changed; retry clearing the selected categories");
            changed=!ReferenceEquals(before,prepared);
            if(changed)secureVault=prepared;
            if(passwords || payments || addresses || formValues){clearBackupVaultRevision=revision+1;MarkDirty();}
        }
        if(changed)Changed?.Invoke();await FlushAsync().ConfigureAwait(false);
    }

    private sealed class ImportSizeStream(CancellationToken cancellation):Stream
    {
        private long size;
        public override void Write(byte[] buffer,int offset,int count)=>Write(buffer.AsSpan(offset,count));
        public override void Write(ReadOnlySpan<byte> buffer){cancellation.ThrowIfCancellationRequested();size+=buffer.Length;if(size>64L*1024*1024)throw new InvalidDataException("The merged profile would exceed its 64 MiB file limit; no data was imported");}
        public override bool CanRead=>false;public override bool CanSeek=>false;public override bool CanWrite=>true;public override long Length=>size;public override long Position{get=>size;set=>throw new NotSupportedException();}
        public override void Flush(){}public override int Read(byte[] buffer,int offset,int count)=>throw new NotSupportedException();public override long Seek(long offset,SeekOrigin origin)=>throw new NotSupportedException();public override void SetLength(long value)=>throw new NotSupportedException();
    }

    internal Task FlushAsync()
    {
        lock(gate){if(persistedRevision>=revision)return Task.CompletedTask;var completion=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);flushes.Add((revision,completion));writes.Writer.TryWrite(true);return completion.Task;}
    }
    private async Task WriteLoop()
    {
        while(await writes.Reader.WaitToReadAsync().ConfigureAwait(false)){
            while(writes.Reader.TryRead(out _)){}
            // Coalesce bursts of commit/title/session changes without UI IO.
            await Task.Delay(250).ConfigureAwait(false);while(writes.Reader.TryRead(out _)){}
            ProfileDocument snapshot;long target;HashSet<Guid> redactIds,redactDownloads,redactEngines;bool clearBackup,redactVault,clearDownloads,clearSessions;
            lock(gate){target=revision;if(target<=persistedRevision)continue;snapshot=new(){ProfileId=profileId,SecureData=secureVault.ExportEncryptedBlob(),ExtensionInventory=extensionInventory.ToList(),ReadingList=readingList.ToList(),ImportedSessionBundles=importedSessions.Bundles.ToList(),DownloadHistory=downloadHistory.Records.ToList(),SearchEngines=searchEngines.Records.ToList(),Settings=settings,Bookmarks=bookmarks.ToList(),History=history.ToList(),Folders=folders.ToList(),Session=session with {Tabs=session.Tabs.ToArray()}};redactIds=historyRedactions.Keys.ToHashSet();clearBackup=clearBackupHistoryRevision!=0;redactVault=clearBackupVaultRevision!=0;redactDownloads=downloadHistoryRedactions.Keys.ToHashSet();clearDownloads=clearBackupDownloadsRevision!=0;clearSessions=clearBackupSessionsRevision!=0;redactEngines=searchEngineRedactions.Keys.ToHashSet();}
            Exception? failure=null;
            try {
                if(clearBackup || clearSessions || redactIds.Count!=0 || redactVault || clearDownloads || redactDownloads.Count!=0 || redactEngines.Count!=0){
                    // Damaged snapshots can contain arbitrary intact sensitive
                    // bytes. Do not parse them to decide what is safe to retain.
                    // Purge only our exact owned filenames and surface failure
                    // through FlushAsync before acknowledging any deletion.
                    ProfileRecoveryFiles.RemoveOwned(DirectoryPath);
                    // Redact the recovery copy BEFORE committing the cleared
                    // primary. Normal File.Replace backup rotation would retain
                    // deleted visits and could resurrect them after corruption.
                    ProfileDocument? previous=null;
                    try{previous=File.Exists(path) ? await ReadDocument(path).ConfigureAwait(false) : File.Exists(path+".bak") ? await ReadDocument(path+".bak").ConfigureAwait(false) : null;}
                    // An old file that cannot be read must not block the user's
                    // deletion: remove the recovery copy and save the new state.
                    catch(Exception error) when(error is JsonException or InvalidDataException or UnsupportedProfileVersionException or VaultDataException){File.Delete(path+".bak");}
                    // First persistence has no recovery snapshot to redact.
                    // Never alias the new primary here: clearing that alias
                    // would silently erase a successfully committed first vault.
                    if(previous!=null){
                        previous.History.RemoveAll(value=>clearBackup || redactIds.Contains(value.Id));
                        previous.DownloadHistory.RemoveAll(value=>clearDownloads || redactDownloads.Contains(value.Id));
                        previous.SearchEngines.RemoveAll(value=>redactEngines.Contains(value.Id));
                        if(clearSessions)previous.ImportedSessionBundles=[];
                        if(previous.Settings.CustomSearchEngineId is {} selected&&!previous.SearchEngines.Any(e=>e.Id==selected))previous.Settings=previous.Settings with{SearchProvider="None",CustomSearchEngineId=null};
                        // Redact every secure kind in the old recovery vault.
                        // Surviving current records remain in the new primary.
                        if(redactVault)previous.SecureData=[];
                        await SaveSnapshot(previous,path+".bak",null,false).ConfigureAwait(false);
                    }
                    await SaveSnapshot(snapshot,path,null,true).ConfigureAwait(false);
                }else await SaveSnapshot(snapshot,path,path+".bak",true).ConfigureAwait(false);
            }catch(Exception error){failure=error;}
            lock(gate){LastWriteError=failure?.Message;if(failure==null){persistedRevision=target;foreach(var id in historyRedactions.Where(pair=>pair.Value<=target).Select(pair=>pair.Key).ToArray())historyRedactions.Remove(id);foreach(var id in downloadHistoryRedactions.Where(pair=>pair.Value<=target).Select(pair=>pair.Key).ToArray())downloadHistoryRedactions.Remove(id);foreach(var id in searchEngineRedactions.Where(pair=>pair.Value<=target).Select(pair=>pair.Key).ToArray())searchEngineRedactions.Remove(id);if(clearBackupHistoryRevision<=target)clearBackupHistoryRevision=0;if(clearBackupVaultRevision<=target)clearBackupVaultRevision=0;if(clearBackupDownloadsRevision<=target)clearBackupDownloadsRevision=0;if(clearBackupSessionsRevision<=target)clearBackupSessionsRevision=0;}for(var index=flushes.Count-1;index>=0;index--)if(flushes[index].Revision<=target){if(failure==null)flushes[index].Completion.TrySetResult();else flushes[index].Completion.TrySetException(failure);flushes.RemoveAt(index);}}
        }
    }
    // The reader refuses a file above the limit, so never replace the profile
    // with one. History is what grows without the user, so shorten that.
    private async Task SaveSnapshot(ProfileDocument snapshot,string destination,string? backup,bool current)
    {
        while(true){
            try{await WriteSnapshot(snapshot,destination,backup).ConfigureAwait(false);return;}
            catch(ProfileTooLargeException) when(snapshot.History.Count!=0){
                snapshot.History=snapshot.History.OrderByDescending(value=>value.VisitedUtc).Take(snapshot.History.Count/2).ToList();
                if(current)lock(gate){var kept=snapshot.History.Select(value=>value.Id).ToHashSet();var oldest=snapshot.History.Count==0?DateTimeOffset.MaxValue:snapshot.History[^1].VisitedUtc;history.RemoveAll(value=>value.VisitedUtc<oldest && !kept.Contains(value.Id));historyBytes=history.Sum(HistoryCost);}
            }
        }
    }
    private static async Task WriteSnapshot(ProfileDocument snapshot,string destination,string? backup)
    {
        snapshot.SchemaVersion=SchemaVersion;SearchEngineRegistry.CopyRecords(snapshot.SearchEngines);ValidateSettings(snapshot.Settings,new SearchEngineSnapshot(snapshot.SearchEngines));
        var temporary=destination+".pending-"+Guid.NewGuid().ToString("N");
        try {
            await using(var output=new FileStream(temporary,FileMode.CreateNew,FileAccess.Write,FileShare.None,65536,FileOptions.Asynchronous|FileOptions.WriteThrough)){
                await JsonSerializer.SerializeAsync(output,snapshot,JsonOptions).ConfigureAwait(false);
                await output.FlushAsync().ConfigureAwait(false);output.Flush(true);
                if(output.Length>ProfileByteLimit)throw new ProfileTooLargeException();
            }
            if(File.Exists(destination))File.Replace(temporary,destination,backup,true);else File.Move(temporary,destination);
        }finally {if(File.Exists(temporary))File.Delete(temporary);}
    }
    public ValueTask DisposeAsync()
    {lock(gate){if(disposal!=null)return new(disposal);stopping=true;disposal=FinishDisposal();return new(disposal);}}
    private async Task FinishDisposal()
    {try {await FlushAsync().ConfigureAwait(false);}finally {writes.Writer.TryComplete();try {await writer.ConfigureAwait(false);}finally {await ownership.DisposeAsync().ConfigureAwait(false);}}}
    // Shutdown-only fallback for non-async owners. UI integrations should await
    // FlushAsync/DisposeAsync so a slow disk cannot block normal page input.
    public void Dispose()=>DisposeAsync().AsTask().GetAwaiter().GetResult();

    internal async Task ExportBookmarksHtmlAsync(string file,bool overwrite=false)
    {
        var values=Bookmarks;var names=Folders;
        var html=new StringBuilder("<!DOCTYPE NETSCAPE-Bookmark-file-1>\n<META HTTP-EQUIV=\"Content-Type\" CONTENT=\"text/html; charset=UTF-8\">\n<TITLE>Bookmarks</TITLE><H1>Bookmarks</H1>\n<DL><p>\n");
        void Append(IEnumerable<BookmarkRecord> list){foreach(var value in list)html.Append("<DT><A HREF=\"").Append(WebUtility.HtmlEncode(value.Url)).Append("\">").Append(WebUtility.HtmlEncode(value.Title)).Append("</A>\n");}
        var byFolder=values.ToLookup(value=>value.Folder,StringComparer.OrdinalIgnoreCase);
        Append(byFolder[""]);
        foreach(var folder in names){html.Append("<DT><H3>").Append(WebUtility.HtmlEncode(folder)).Append("</H3>\n<DL><p>\n");Append(byFolder[folder]);html.Append("</DL><p>\n");}
        html.Append("</DL><p>\n");
        await Task.Run(async()=>{
            await using var output=new FileStream(Path.GetFullPath(file),overwrite ? FileMode.Create : FileMode.CreateNew,FileAccess.Write,FileShare.None,65536,true);
            await using var writer=new StreamWriter(output,new UTF8Encoding(false));await writer.WriteAsync(html.ToString());
        }).ConfigureAwait(false);
    }
    internal async Task<BookmarkImportResult> ImportBookmarksHtmlAsync(string file)
    {
        var html=await Task.Run(async()=>{if(new FileInfo(file).Length>20*1024*1024)throw new InvalidDataException("Bookmark import exceeds 20 MiB");return await File.ReadAllTextAsync(file);}).ConfigureAwait(false);
        var parsed=await Task.Run(()=>ParseBookmarksHtml(html)).ConfigureAwait(false);
        var result=MergeImportedData(parsed.Batch,Settings.HistoryRetentionDays,false);
        return new(result.BookmarksImported,parsed.Skipped,result.FoldersCreated);
    }
    internal static ParsedBookmarkHtml ParseBookmarksHtml(string html,CancellationToken cancellation=default)
    {
        if(html.Length>20*1024*1024)throw new InvalidDataException("Bookmark import exceeds 20 MiB");
        // Parse only inert Netscape-bookmark data. No WebView, script evaluation,
        // document loading or network requests are involved. Regexes are bounded.
            var imported=new List<ProfileImportBookmark>();var reading=new List<ProfileImportReadingList>();var importedFolders=new HashSet<string>(StringComparer.OrdinalIgnoreCase);var skipped=0;var stack=new Stack<(string Folder,bool Reading)>();stack.Push(("",false));string? pending=null;bool pendingReading=false;
            var tokens=Regex.Matches(html,"<H3\\b(?<folderAttrs>[^>]*)>(?<folder>.*?)</H3>|<(?<close>/)?DL\\b[^>]*>|<A\\b(?<attrs>[^>]*)>(?<title>.*?)</A>",RegexOptions.IgnoreCase|RegexOptions.Singleline,TimeSpan.FromSeconds(2));
            string Plain(string value)=>WebUtility.HtmlDecode(Regex.Replace(value,"<[^>]*>","",RegexOptions.Singleline,TimeSpan.FromMilliseconds(100)));
            string? Attribute(string attributes,string name){
                // Consume complete quoted values so text inside another
                // attribute cannot masquerade as a semantic ID/HREF/date.
                string? result=null;var found=false;
                foreach(Match match in Regex.Matches(attributes,"(?:^|\\s+)(?<name>[A-Za-z_:][A-Za-z0-9_:.-]*)(?:\\s*=\\s*(?:\"(?<value>[^\"]*)\"|'(?<value>[^']*)'|(?<value>[^\\s\"'=<>`]+)))?",RegexOptions.CultureInvariant,TimeSpan.FromMilliseconds(100))){
                    if(!string.Equals(match.Groups["name"].Value,name,StringComparison.OrdinalIgnoreCase))continue;
                    if(found)return null;found=true;result=match.Groups["value"].Success?WebUtility.HtmlDecode(match.Groups["value"].Value):null;
                }
                return result;
            }
            foreach(Match token in tokens){
                cancellation.ThrowIfCancellationRequested();
                if(token.Groups["folder"].Success){pending=Folder(Plain(token.Groups["folder"].Value));pendingReading=Attribute(token.Groups["folderAttrs"].Value,"ID")=="com.apple.ReadingList" || pending=="com.apple.ReadingList";continue;}
                if(token.Groups["title"].Success){
                    var href=Attribute(token.Groups["attrs"].Value,"HREF");
                    if(href==null || !TryUrl(href,!stack.Peek().Reading,out var url)){skipped++;continue;}
                    if(imported.Count>=50000 || reading.Count>=50000)throw new InvalidDataException("Bookmark or reading list import record limit exceeded");
                    DateTimeOffset? Date(string attribute){if(!long.TryParse(Attribute(token.Groups["attrs"].Value,attribute),out var number))return null;try{var value=DateTimeOffset.FromUnixTimeSeconds(number);return value>DateTimeOffset.UtcNow.AddDays(1)?null:value;}catch(ArgumentOutOfRangeException){return null;}}
                    var title=Text(Plain(token.Groups["title"].Value),4096);
                    // Apple's portable format identifies membership, but does
                    // not document a read-state field. Preserve unknown rather
                    // than invent unread/read or infer it from localized text.
                    if(stack.Peek().Reading)reading.Add(new(title,url,null,Date("ADD_DATE"),Date("LAST_MODIFIED"),null,"Safari HTML"));
                    else imported.Add(new(title,url,stack.Peek().Folder,Date("ADD_DATE"),Date("LAST_MODIFIED")));continue;
                }
                if(token.Groups["close"].Success){if(stack.Count>1)stack.Pop();}
                else {if(stack.Count>=64)throw new InvalidDataException("Bookmark folders are nested too deeply");var parent=stack.Peek();var isReading=parent.Reading||pendingReading;var folder=pending==null || isReading ? parent.Folder : Folder(parent.Folder=="" ? pending : parent.Folder+" / "+pending);stack.Push((folder,isReading));if(folder!="" && !isReading)importedFolders.Add(folder);pending=null;pendingReading=false;}
            }
            if(importedFolders.Count>10000)throw new InvalidDataException("Bookmark folder import limit exceeded");
            return new(new(Array.AsReadOnly(imported.ToArray()),Array.Empty<ProfileImportVisit>(),Array.AsReadOnly(importedFolders.ToArray()),ReadingList:Array.AsReadOnly(reading.ToArray())),skipped);
    }
    private sealed class ProfileDocument
    {
        [System.Text.Json.Serialization.JsonIgnore] public int LeftOut {get;set;}
        public int SchemaVersion {get;set;}=ProfileStore.SchemaVersion;
        public Guid ProfileId {get;set;}
        public byte[] SecureData {get;set;}=[];
        public List<ImportedExtensionRecord> ExtensionInventory {get;set;}=[];
        public BrowserSettings Settings {get;set;}=new();
        public List<BookmarkRecord> Bookmarks {get;set;}=[];
        public List<HistoryRecord> History {get;set;}=[];
        public List<ReadingListRecord> ReadingList {get;set;}=[];
        public List<ImportedSessionBundleRecord> ImportedSessionBundles {get;set;}=[];
        public List<DownloadHistoryRecord> DownloadHistory {get;set;}=[];
        public List<CustomSearchEngineRecord> SearchEngines {get;set;}=[];
        public List<string> Folders {get;set;}=[];
        public SavedSessionRecord Session {get;set;}=new([],0,DateTimeOffset.MinValue);
    }
    private sealed class ProfileTooLargeException():IOException("The profile is too large to save. Remove some imported data and try again.");
    private sealed class UnsupportedProfileVersionException(string message):IOException(message);
}
