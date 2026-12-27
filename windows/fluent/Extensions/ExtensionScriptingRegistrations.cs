using System.Text.Json;

namespace SakerBrowser.Extensions;

internal sealed partial class ExtensionManager
{
    private sealed record ScriptingRegistration(string Owner,string Token,JsonElement Description,ConfiguredContentScript Script);
    private sealed record StoredScriptingRegistration(string Owner,JsonElement Description);
    private readonly Dictionary<(string Owner,string Id),ScriptingRegistration> scriptingRegistrations=[];
    // Saved rows whose package files could not be read this session, or that
    // are over a limit. They grant nothing now, but saving another row must
    // not erase them.
    private readonly Dictionary<(string Owner,string Id),StoredScriptingRegistration> unreadScriptingRows=[];
    private bool scriptingRegistrationsLoaded,scriptingRegistrationsUnreadable,scriptingRegistrationsInvalid;
    internal event Action<string>? ScriptRegistrationsChanged;

    internal void RequireScriptingPermission(string id)
    {
        lock(gate){
            if(!runtimeCapabilities.Contains("permission:scripting"))throw new NotSupportedException("The scripting runtime is unavailable.");
            var owner=installed.SingleOrDefault(value=>value.Id==id && value.Enabled && value.Unsupported.Length==0)??throw new UnauthorizedAccessException("The extension is not enabled.");
            if(!HasPermission(owner,"scripting"))throw new UnauthorizedAccessException("Missing scripting permission.");
        }
    }
    // A legacy alias must not turn an MV3 host/activeTab grant into scripting
    // authority. API grants and website grants remain independent checks.
    internal void RequireScriptApiAccess(string id,bool legacy)
    {
        lock(gate){
            var owner=installed.SingleOrDefault(value=>value.Id==id && value.Enabled && value.Unsupported.Length==0)??throw new UnauthorizedAccessException("The extension is not enabled.");
            if(legacy){
                if(localizedManifests[id].GetProperty("manifest_version").GetInt32()!=2)throw new NotSupportedException("Manifest V3 requires the scripting API.");
                if(!runtimeCapabilities.Contains("tabs.executeScript"))throw new NotSupportedException("Legacy scripting is unavailable.");
            }else RequireScriptingPermission(owner.Id);
        }
    }
    private static string ScriptingId(JsonElement value)
    {
        var id=RegistrationText(value,"id",128);if(id.StartsWith('_') || id.Any(char.IsControl))throw new ArgumentException("Script IDs must be nonempty and cannot start with an underscore.");return id;
    }
    private ScriptingRegistration ParseScriptingRegistration(string owner,JsonElement description,string? token=null,Action? described=null)
    {
        RegistrationKeys(description,"id","matches","excludeMatches","includeGlobs","excludeGlobs","allFrames","matchAboutBlank","matchOriginAsFallback","runAt","js","css","cssOrigin","world","persistAcrossSessions");
        var id=ScriptingId(description);var matches=RegistrationStrings(description,"matches",required:true);
        var excludes=RegistrationStrings(description,"excludeMatches");var includeGlobs=RegistrationStrings(description,"includeGlobs");var excludeGlobs=RegistrationStrings(description,"excludeGlobs");
        foreach(var pattern in matches.Concat(excludes))if(!DeclaredPattern(pattern))throw new ArgumentException("Invalid registered HTTP(S) match pattern.");
        var js=RegistrationStrings(description,"js");var css=RegistrationStrings(description,"css");
        if(js.Length+css.Length==0 || js.Length>32 || css.Length>32)throw new ArgumentException("Register one to 32 JavaScript or CSS files.");
        var world=description.TryGetProperty("world",out _)?RegistrationText(description,"world",32):"ISOLATED";
        if(world!="ISOLATED")throw new NotSupportedException("MAIN-world registered scripts are not implemented.");
        var origin=description.TryGetProperty("cssOrigin",out _)?RegistrationText(description,"cssOrigin",32).ToLowerInvariant():"author";
        if(origin!="author")throw new NotSupportedException("Registered USER-origin CSS is not implemented; programmatic insertCSS supports USER origin.");
        if(RegistrationBoolean(description,"matchOriginAsFallback"))throw new NotSupportedException("Origin-fallback registered scripts are not implemented.");
        var runAt=description.TryGetProperty("runAt",out _)?RegistrationText(description,"runAt",32):"document_idle";
        if(runAt is not ("document_start" or "document_end" or "document_idle"))throw new ArgumentException("Invalid registered script phase.");
        var all=RegistrationBoolean(description,"allFrames");var about=RegistrationBoolean(description,"matchAboutBlank");
        var persist=!description.TryGetProperty("persistAcrossSessions",out _) || RegistrationBoolean(description,"persistAcrossSessions");
        described?.Invoke();
        var sources=js.Select(path=>ReadRegistrationSource(owner,path)).ToArray();var styles=css.Select(path=>ReadRegistrationSource(owner,path)).ToArray();
        if(sources.Concat(styles).Sum(registrationUtf8.GetByteCount)>1024*1024)throw new InvalidDataException("Registered source exceeds 1 MiB.");
        token??="scripting:"+Guid.NewGuid().ToString("N");
        var normalized=new Dictionary<string,object?>{{"id",id},{"matches",matches},{"excludeMatches",excludes},{"includeGlobs",includeGlobs},{"excludeGlobs",excludeGlobs},{"allFrames",all},{"matchAboutBlank",about},{"runAt",runAt},{"js",js},{"css",css},{"cssOrigin",origin},{"world",world},{"persistAcrossSessions",persist}};
        return new(owner,token,JsonSerializer.SerializeToElement(normalized),new(token,token,about,matches,runAt,all,excludes,includeGlobs,excludeGlobs,sources,styles,world));
    }
    // Durable rows contain package-relative filenames and API metadata, never
    // executable source. Each startup revalidates and reads the owned package.
    // Disabled packages keep their registrations; native configuration includes
    // only enabled owners and independently checks current host permission.
    // Owners with saved rows that could not be read at load. Before such an
    // owner is turned on, its unread rows are read again; if one still cannot
    // be read, turning it on is refused (OF1, OF8). Rows over a limit stay unread.
    private readonly HashSet<string> lockedScriptingOwners=new(StringComparer.Ordinal);
    private void RereadLockedScriptingRows(string owner)
    {
        LoadScriptingRegistrations();if(!lockedScriptingOwners.Contains(owner))return;
        registrationRetryUntil=Environment.TickCount64+200;
        var bytes=contentScriptRegistrations.Values.Sum(value=>value.Bytes)+scriptingRegistrations.Values.Sum(value=>registrationUtf8.GetByteCount(JsonSerializer.Serialize(value.Script)));
        foreach(var (key,row) in unreadScriptingRows.Where(pair=>pair.Key.Owner==owner).ToArray()){
            ScriptingRegistration registration;
            try{registration=ParseScriptingRegistration(owner,row.Description);}
            catch(Exception error) when(error is IOException or UnauthorizedAccessException){throw UncheckedChange();}
            // A file that is missing or damaged will not come back by itself (OF8).
            catch(Exception error) when(PackageFailure(error)){throw new InvalidDataException("A saved script of this extension is missing or damaged. Remove the extension, then install it again.");}
            var size=registrationUtf8.GetByteCount(JsonSerializer.Serialize(registration.Script));if(bytes+size>MaximumRegisteredBytes)continue;
            unreadScriptingRows.Remove(key);scriptingRegistrations.Add(key,registration);bytes+=size;
        }
        lockedScriptingOwners.Remove(owner);
    }
    private void LoadScriptingRegistrations()
    {
        if(scriptingRegistrationsLoaded)return;scriptingRegistrationsLoaded=true;registrationRetryUntil=Environment.TickCount64+200;
        var path=Path.Combine(root,"scripting-registrations.json");
        try{
            if(new FileInfo(path).Length>1024*1024)throw new InvalidDataException("Scripting registration metadata exceeds 1 MiB.");
            var rows=JsonSerializer.Deserialize<JsonElement[]>(RetryShared(()=>File.ReadAllText(path),4))??[];
            if(rows.Length>256)throw new InvalidDataException("Too many persisted content scripts.");
            var bytes=contentScriptRegistrations.Values.Sum(value=>value.Bytes);
            // Rows over an extension's share (an older Saker had no shares) load
            // last, so that they cannot take the room of other extensions.
            var overShare=new List<((string Owner,string Id) Key,StoredScriptingRegistration Row,ScriptingRegistration Registration,int Size)>();
            foreach(var element in rows){
                (string Owner,string Id) key=default;StoredScriptingRegistration? row=null;var described=false;
                try{
                    row=element.Deserialize<StoredScriptingRegistration>();
                    if(row?.Owner==null || !IsId(row.Owner) || !installed.Any(value=>value.Id==row.Owner))continue;
                    if(row.Description.ValueKind!=JsonValueKind.Object)throw new ArgumentException("Expected registration properties.");key=(row.Owner,ScriptingId(row.Description));var registration=ParseScriptingRegistration(row.Owner,row.Description,described:()=>described=true);if(scriptingRegistrations.ContainsKey(key) || overShare.Any(value=>value.Key==key))throw new InvalidDataException("Duplicate persisted script ID.");
                    var size=RegisteredBytes(registration.Script);
                    if(overShare.Any(value=>value.Key.Owner==key.Owner) || OwnerRegisteredBytes(key.Owner,scriptingRegistrations.Values)+size>MaximumOwnerRegisteredBytes){overShare.Add((key,row,registration,size));continue;}
                    if(bytes+size>MaximumRegisteredBytes || ContentScriptCount(row.Owner)>=64){unreadScriptingRows.TryAdd(key,row);Log.Write("Extension scripting registration kept but not loaded: limit reached");continue;}
                    scriptingRegistrations.Add(key,registration);bytes+=size;
                }
                catch(Exception error) when(PackageFailure(error)){
                    // A valid row whose files did not read is kept. Any other
                    // row is dropped, after a copy (SaveScriptingRegistrations).
                    var kept=described && row!=null && !scriptingRegistrations.ContainsKey(key) && !overShare.Any(value=>value.Key==key);
                    if(kept)unreadScriptingRows.TryAdd(key,row!);else scriptingRegistrationsInvalid=true;
                    // A running package must not keep running without a saved
                    // script it cannot read, as for its manifest scripts (A8):
                    // locked, unreadable, or missing from the package (OF8). Only a
                    // row that is kept: a dropped one (a duplicate ID) grants nothing (OF11).
                    if(kept
                        && installed.Any(value=>value.Id==row!.Owner && value.Enabled && value.Unsupported.Length==0))MarkUnavailable(row!.Owner,error);
                    // An owner that is off is read again when it is turned on (OF1).
                    if(kept)lockedScriptingOwners.Add(row!.Owner);
                    Log.Write("Skipped invalid extension scripting registration: "+error.GetType().Name);
                }
            }
            foreach(var (key,row,registration,size) in overShare){
                if(bytes+size>MaximumRegisteredBytes || ContentScriptCount(key.Owner)>=64){unreadScriptingRows.TryAdd(key,row);Log.Write("Extension scripting registration kept but not loaded: limit reached");continue;}
                scriptingRegistrations.Add(key,registration);bytes+=size;
            }
        }catch(Exception error) when(error is FileNotFoundException or DirectoryNotFoundException){}
        catch(Exception error) when(PackageFailure(error)){scriptingRegistrations.Clear();unreadScriptingRows.Clear();if(error is IOException or UnauthorizedAccessException)scriptingRegistrationsUnreadable=true;else scriptingRegistrationsInvalid=true;Log.Write("Extension scripting registrations unavailable: "+error.GetType().Name);}
    }
    private IEnumerable<ConfiguredContentScript> ScriptingConfigurationContentScripts(InstalledExtension extension)
    {
        LoadScriptingRegistrations();
        if(!runtimeCapabilities.Contains("permission:scripting") || !HasPermission(extension,"scripting"))return [];
        return scriptingRegistrations.Values.Where(value=>value.Owner==extension.Id).Select(value=>value.Script).ToArray();
    }
    private int ContentScriptCount(string owner)
        =>scriptingRegistrations.Keys.Union(unreadScriptingRows.Keys).Count(key=>key.Owner==owner)+installed.Single(value=>value.Id==owner).ContentScripts.Length+contentScriptRegistrations.Values.Count(value=>value.ExtensionId==owner);
    // Only the owner being changed is held to its own limit: kept rows of one
    // package must not stop another from registering.
    private const int MaximumOwnerMetadataBytes=256*1024;
    private int OwnerMetadataBytes(string owner,IReadOnlyDictionary<(string Owner,string Id),ScriptingRegistration> scripting)
        =>registrationUtf8.GetByteCount(JsonSerializer.Serialize(scripting.Values.Where(value=>value.Owner==owner && Persistent(value)).Select(value=>new StoredScriptingRegistration(value.Owner,value.Description))
            .Concat(unreadScriptingRows.Where(pair=>pair.Key.Owner==owner && !scripting.ContainsKey(pair.Key)).Select(pair=>pair.Value)).ToArray()));
    private void CheckScriptingRegistrationQuota(string owner,IReadOnlyDictionary<(string Owner,string Id),ScriptingRegistration> before)
    {
        // Its own shares first, so that one extension cannot use up what all
        // extensions share. Saved rows of an older Saker may be over a share:
        // they can change, but not grow.
        var own=OwnerRegisteredBytes(owner,scriptingRegistrations.Values);
        if(own>MaximumOwnerRegisteredBytes && own>OwnerRegisteredBytes(owner,before.Values))throw new InvalidOperationException("Registered content-script data of this extension exceeds 3 MiB.");
        var metadata=OwnerMetadataBytes(owner,scriptingRegistrations);
        if(metadata>MaximumOwnerMetadataBytes && metadata>OwnerMetadataBytes(owner,before))throw new InvalidOperationException("Saved content-script registrations of this extension exceed 256 KiB.");
        if(scriptingRegistrations.Keys.Union(unreadScriptingRows.Keys).Count()>256 || ContentScriptCount(owner)>64)throw new InvalidOperationException("Content-script registration quota reached.");
        var bytes=scriptingRegistrations.Values.Sum(value=>registrationUtf8.GetByteCount(JsonSerializer.Serialize(value.Script)));
        if(bytes+contentScriptRegistrations.Values.Sum(value=>value.Bytes)>MaximumRegisteredBytes)throw new InvalidOperationException("Registered content-script data exceeds 8 MiB.");
    }
    private void SaveScriptingRegistrations(bool copy=true)
    {
        var path=Path.Combine(root,"scripting-registrations.json");
        if(scriptingRegistrationsUnreadable)throw UnreadableRegistrations();
        var rows=scriptingRegistrations.Values.Where(Persistent).Select(value=>new StoredScriptingRegistration(value.Owner,value.Description)).Concat(unreadScriptingRows.Where(pair=>!scriptingRegistrations.ContainsKey(pair.Key)).Select(pair=>pair.Value)).ToArray();
        var json=JsonSerializer.Serialize(rows);if(registrationUtf8.GetByteCount(json)>1024*1024)throw new InvalidDataException("Scripting registration metadata exceeds 1 MiB.");
        if(copy && scriptingRegistrationsInvalid){try{File.Copy(path,path+"."+Guid.NewGuid().ToString("N")+".invalid");}catch(FileNotFoundException){}scriptingRegistrationsInvalid=false;}
        AtomicWrite(path,json);scriptingRegistrationsInvalid=false;
    }
    // False only for saved rows that can be read and do not name the extension.
    // "owned" also requires every row to belong to an installed extension.
    private bool MayName(string path,string id,bool owned)
    {
        try{
            if(new FileInfo(path).Length>1024*1024)return true;
            return JsonSerializer.Deserialize<JsonElement[]>(File.ReadAllText(path)) is not {} rows || rows.Any(row=>Names(row,id))
                || owned && rows.Any(row=>row.Deserialize<StoredScriptingRegistration>()?.Owner is not {} owner || !installed.Any(value=>value.Id==owner));
        }
        catch(FileNotFoundException){return false;}
        catch(Exception error) when(PackageFailure(error)){return true;}
    }
    private static bool Names(JsonElement value,string id)=>value.ValueKind switch{
        JsonValueKind.String=>value.GetString()!.Contains(id,StringComparison.Ordinal),
        JsonValueKind.Array=>value.EnumerateArray().Any(item=>Names(item,id)),
        JsonValueKind.Object=>value.EnumerateObject().Any(item=>item.Name.Contains(id,StringComparison.Ordinal) || Names(item.Value,id)),
        _=>false};
    private static IOException UnreadableRegistrations()=>new("Saved content-script registrations could not be read. Restart Saker.");
    private static bool Persistent(ScriptingRegistration value)=>value.Description.GetProperty("persistAcrossSessions").GetBoolean();
    internal void ChangeScriptingRegistrations(string owner,JsonElement scripts,bool update)
    {
        lock(gate){
            RequireScriptingPermission(owner);LoadScriptingRegistrations();registrationRetryUntil=Environment.TickCount64+200;
            if(scripts.ValueKind!=JsonValueKind.Array || scripts.GetArrayLength() is <1 or >64)throw new ArgumentException("Supply one to 64 registered scripts.");
            var before=new Dictionary<(string Owner,string Id),ScriptingRegistration>(scriptingRegistrations);var batch=new List<ScriptingRegistration>();var seen=new HashSet<string>(StringComparer.Ordinal);
            foreach(var supplied in scripts.EnumerateArray()){
                RegistrationKeys(supplied,"id","matches","excludeMatches","includeGlobs","excludeGlobs","allFrames","matchAboutBlank","matchOriginAsFallback","runAt","js","css","cssOrigin","world","persistAcrossSessions");
                var id=ScriptingId(supplied);if(!seen.Add(id))throw new ArgumentException("Duplicate script ID in batch.");
                var key=(owner,id);var exists=scriptingRegistrations.TryGetValue(key,out var existing);if(update!=exists)throw new ArgumentException(update?"The script ID is not registered.":"The script ID is already registered.");
                var merged=supplied;
                if(update){
                    var values=existing!.Description.EnumerateObject().ToDictionary(value=>value.Name,value=>(object?)value.Value.Clone(),StringComparer.Ordinal);
                    foreach(var field in supplied.EnumerateObject())values[field.Name]=field.Value.Clone();merged=JsonSerializer.SerializeToElement(values);
                }
                batch.Add(ParseScriptingRegistration(owner,merged));
            }
            try{
                foreach(var registration in batch)scriptingRegistrations[(owner,ScriptingId(registration.Description))]=registration;
                CheckScriptingRegistrationQuota(owner,before);BuildConfiguration(owner,publish:false);
                if(batch.Any(value=>{var key=(owner,ScriptingId(value.Description));return Persistent(value) || before.TryGetValue(key,out var old) && Persistent(old) || unreadScriptingRows.ContainsKey(key);}))SaveScriptingRegistrations();
            }catch{scriptingRegistrations.Clear();foreach(var pair in before)scriptingRegistrations.Add(pair.Key,pair.Value);throw;}
        }
        ScriptRegistrationsChanged?.Invoke(owner);
    }
    internal JsonElement[] GetScriptingRegistrations(string owner,string[]? ids)
    {
        lock(gate){RequireScriptingPermission(owner);LoadScriptingRegistrations();return scriptingRegistrations.Where(pair=>pair.Key.Owner==owner && (ids==null || ids.Contains(pair.Key.Id,StringComparer.Ordinal))).Select(pair=>pair.Value.Description.Clone()).ToArray();}
    }
    internal void UnregisterScriptingRegistrations(string owner,string[]? ids)
    {
        bool changed=false;lock(gate){
            RequireScriptingPermission(owner);LoadScriptingRegistrations();
            // A saved row that could not be read would return at the next launch.
            if(scriptingRegistrationsUnreadable && (ids==null || ids.Any(id=>!scriptingRegistrations.ContainsKey((owner,id)))))throw UnreadableRegistrations();
            var removed=scriptingRegistrations.Where(pair=>pair.Key.Owner==owner && (ids==null || ids.Contains(pair.Key.Id,StringComparer.Ordinal))).ToArray();
            var unread=unreadScriptingRows.Where(pair=>pair.Key.Owner==owner && (ids==null || ids.Contains(pair.Key.Id,StringComparer.Ordinal))).ToArray();
            foreach(var pair in removed)changed|=scriptingRegistrations.Remove(pair.Key);
            foreach(var pair in unread)changed|=unreadScriptingRows.Remove(pair.Key);
            if(unread.Length!=0 || removed.Any(pair=>Persistent(pair.Value)))try{SaveScriptingRegistrations();}catch{foreach(var pair in removed)scriptingRegistrations.Add(pair.Key,pair.Value);foreach(var pair in unread)unreadScriptingRows.Add(pair.Key,pair.Value);throw;}
        }
        if(changed)ScriptRegistrationsChanged?.Invoke(owner);
    }
    private bool IsScriptingRegisteredContent(string owner,string token,string effectiveUrl)
    {
        var extension=installed.SingleOrDefault(value=>value.Id==owner && value.Enabled && value.Unsupported.Length==0);
        if(extension==null || !runtimeCapabilities.Contains("permission:scripting") || !HasPermission(extension,"scripting") || !HasHostPermission(owner,effectiveUrl))return false;
        var value=scriptingRegistrations.Values.SingleOrDefault(value=>value.Owner==owner && value.Token==token);if(value==null)return false;
        var script=value.Script;return ScriptMatches(new(script.Matches,[],[],script.RunAt,script.AllFrames,script.ExcludeMatches,script.IncludeGlobs,script.ExcludeGlobs),effectiveUrl);
    }
    // A browser-only bundle command replaces dynamic definitions within the
    // existing package epoch; ordinary manager Changed would retire the very
    // background document that is performing registerContentScripts.
    internal object BuildRegisteredScriptsUpdate(string owner)
    {
        lock(gate){LoadScriptingRegistrations();var extension=installed.SingleOrDefault(value=>value.Id==owner && value.Enabled && value.Unsupported.Length==0);return JsonSerializer.SerializeToElement(new {id=owner,scripts=contentScriptRegistrations.Values.Where(value=>value.ExtensionId==owner).Select(value=>value.Script).Concat(extension==null?[]:ScriptingConfigurationContentScripts(extension)).ToArray()},new JsonSerializerOptions{PropertyNamingPolicy=JsonNamingPolicy.CamelCase});}
    }
    private void RemoveScriptingRegistrationExtension(string id)
    {
        LoadScriptingRegistrations();var rows=scriptingRegistrations.Keys.Union(unreadScriptingRows.Keys).Where(key=>key.Owner==id).ToArray();
        // An unusable file or a copy of one can name the removed extension's
        // sites: the file is replaced without a copy, copies are deleted.
        var save=scriptingRegistrationsInvalid && MayName(Path.Combine(root,"scripting-registrations.json"),id,owned:false);
        foreach(var key in rows){save|=scriptingRegistrations.TryGetValue(key,out var value) && Persistent(value);scriptingRegistrations.Remove(key);save|=unreadScriptingRows.Remove(key);}
        try{if(save)SaveScriptingRegistrations(copy:false);}
        finally{
            Exception? first=null;
            foreach(var copy in Directory.GetFiles(root,"scripting-registrations.json.*.invalid"))try{if(MayName(copy,id,owned:true))File.Delete(copy);}catch(Exception error){first??=error;}
            if(first!=null)throw first;
        }
    }
}
