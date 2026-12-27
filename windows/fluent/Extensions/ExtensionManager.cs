using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text;
using System.Runtime.InteropServices;

namespace SakerBrowser.Extensions;

internal sealed record ExtensionContentScript(string[] Matches,string[] JavaScript,string[] Css,string RunAt,bool AllFrames=false,string[]? ExcludeMatches=null,string[]? IncludeGlobs=null,string[]? ExcludeGlobs=null,string World="ISOLATED",bool MatchAboutBlank=false);
internal sealed record ExtensionBackground(string[] Scripts,string? Page,bool Persistent);
internal sealed record ExtensionAction(string DefaultTitle,string? DefaultPopup,Dictionary<string,string> DefaultIcons);
internal sealed record ExtensionOptions(string Page,bool OpenInTab);
internal readonly record struct ExtensionCommandKey(uint Key,bool Control,bool Shift,bool Alt);
// Manifest definitions never become mutable shortcut overrides. The current
// dispatcher derives assignments from these package-owned, ordered values.
internal sealed record ExtensionCommand(string Name,string Description,string Shortcut,ExtensionCommandKey? Key);
internal static class ExtensionCommandManifest
{
    private static readonly Dictionary<string,uint> NamedKeys=new(StringComparer.Ordinal){
        ["Comma"]=0xBC,["Period"]=0xBE,["Home"]=0x24,["End"]=0x23,["PageUp"]=0x21,["PageDown"]=0x22,["Space"]=0x20,["Insert"]=0x2D,["Delete"]=0x2E,["Up"]=0x26,["Down"]=0x28,["Left"]=0x25,["Right"]=0x27,
        ["MediaNextTrack"]=0xB0,["MediaPlayPause"]=0xB3,["MediaPrevTrack"]=0xB1,["MediaStop"]=0xB2
    };
    // Firefox's manifest grammar allows at most two modifiers, F1..F12 without
    // modifiers (also Shift alone), and four bare media keys. Command is the
    // platform accelerator, so Command/Ctrl/MacCtrl all use Control on Windows;
    // this never registers a Windows-key or global OS shortcut.
    internal static (string Text,ExtensionCommandKey Key) ParseShortcut(string value)
    {
        if(value.Length>128 || value.Contains('\0'))throw new InvalidDataException("Invalid extension command shortcut.");
        var parts=value.Split('+').Select(value=>value.Trim()).ToArray();
        var key=parts[^1];var modifiers=parts[..^1];
        var function=key.Length>=2 && key[0]=='F' && int.TryParse(key[1..],out var number) && number is >=1 and <=12 && key=="F"+number;
        var media=key is "MediaNextTrack" or "MediaPlayPause" or "MediaPrevTrack" or "MediaStop";
        if(modifiers.Length>2 || media && modifiers.Length!=0 || modifiers.Length==0 && !function && !media || modifiers.Length==1 && modifiers[0]=="Shift" && !function)throw new InvalidDataException("Invalid extension command modifier combination.");
        var roles=new HashSet<string>(StringComparer.Ordinal);bool control=false,shift=false,alt=false;
        foreach(var modifier in modifiers){
            var role=modifier switch {"Ctrl" or "Command"=>"accel","MacCtrl"=>"control","Alt"=>"alt","Shift"=>"shift",_=>throw new InvalidDataException("Invalid extension command modifier.")};
            if(!roles.Add(role))throw new InvalidDataException("Duplicate extension command modifier.");
            if(role is "accel" or "control")control=true;else if(role=="alt")alt=true;else shift=true;
        }
        uint code;
        if(function)code=0x70+(uint)(int.Parse(key[1..])-1);
        else if(key.Length==1 && key[0] is >= 'A' and <= 'Z' or >= '0' and <= '9')code=key[0];
        else if(!NamedKeys.TryGetValue(key,out code))throw new InvalidDataException("Invalid extension command key.");
        return (string.Join('+',parts),new(code,control,shift,alt));
    }
    internal static IReadOnlyList<ExtensionCommand>? Read(JsonElement manifest,int version,bool hasAction,List<string> unsupported)
    {
        if(!manifest.TryGetProperty("commands",out var commands))return null;
        if(commands.ValueKind!=JsonValueKind.Object)throw new InvalidDataException("Invalid commands declaration.");
        var result=new List<ExtensionCommand>();var names=new HashSet<string>(StringComparer.Ordinal);
        foreach(var entry in commands.EnumerateObject()) {
            if(result.Count>=64 || entry.Name.Length is <1 or >128 || entry.Name.Any(char.IsControl) || !names.Add(entry.Name) || entry.Value.ValueKind!=JsonValueKind.Object)throw new InvalidDataException("Invalid or duplicate command name, declaration or quota.");
            string description="",shortcut="";ExtensionCommandKey? key=null;var fields=new HashSet<string>(StringComparer.Ordinal);
            foreach(var field in entry.Value.EnumerateObject()) {
                if(!fields.Add(field.Name))throw new InvalidDataException("Duplicate command field.");
                if(field.Name=="description") {
                    if(field.Value.ValueKind!=JsonValueKind.String || field.Value.GetString() is not {Length:<=1024} text || text.Contains('\0'))throw new InvalidDataException("Invalid command description.");
                    description=text;
                } else if(field.Name=="suggested_key") {
                    if(field.Value.ValueKind!=JsonValueKind.Object)throw new InvalidDataException("Invalid suggested command keys.");
                    string? fallback=null,windows=null;var platforms=new HashSet<string>(StringComparer.Ordinal);
                    foreach(var platform in field.Value.EnumerateObject()) {
                        if(platform.Name.Length>64 || !platforms.Add(platform.Name) || platform.Value.ValueKind!=JsonValueKind.String || platform.Value.GetString() is not {Length:<=128} text)throw new InvalidDataException("Invalid or duplicate command platform shortcut.");
                        // Firefox validates these desktop entries even off-platform.
                        // Other platform strings remain metadata, never a fallback.
                        if(platform.Name is "default" or "windows" or "mac" or "linux")_ = ParseShortcut(text);
                        if(platform.Name=="default")fallback=text;else if(platform.Name=="windows")windows=text;
                    }
                    var selected=windows??fallback;
                    if(selected!=null){var parsed=ParseShortcut(selected);shortcut=parsed.Text;key=parsed.Key;}
                } else unsupported.Add("commands."+field.Name);
            }
            if(entry.Name is "_execute_browser_action" or "_execute_action") {
                if(!hasAction || entry.Name!="_execute_"+(version==2?"browser_action":"action"))unsupported.Add("commands."+entry.Name+" requires its matching toolbar action and manifest version");
            } else if(entry.Name is "_execute_page_action" or "_execute_sidebar_action")unsupported.Add("commands."+entry.Name);
            result.Add(new(entry.Name,description,shortcut,key));
        }
        return result.AsReadOnly();
    }
}
internal sealed record ExtensionCommandBinding(InstalledExtension Owner,ExtensionCommand Command);
internal sealed class ExtensionCommandBindings
{
    private readonly Dictionary<ExtensionCommandKey,ExtensionCommandBinding> assigned=[];
    private readonly Dictionary<(string Id,string Name),string> shortcuts=[];
    internal ExtensionCommandBindings(IEnumerable<InstalledExtension> extensions,Func<uint,bool,bool,bool,bool> reserved,Func<InstalledExtension,IReadOnlyList<ExtensionCommand>>? effectiveCommands=null)
    {
        // Persisted package order, then manifest order, owns each available
        // chord. Collisions keep the command listed, with no active shortcut.
        foreach(var extension in extensions.Where(value=>value.Enabled && value.Unsupported.Length==0))foreach(var command in effectiveCommands?.Invoke(extension)??extension.Commands??Array.Empty<ExtensionCommand>()) {
            var shortcut="";
            if(command.Key is {} key && !reserved(key.Key,key.Control,key.Shift,key.Alt) && assigned.TryAdd(key,new(extension,command)))shortcut=command.Shortcut;
            shortcuts[(extension.Id,command.Name)]=shortcut;
        }
    }
    internal ExtensionCommandBinding? Find(uint key,bool control,bool shift,bool alt)
    {
        // Firefox creates a second key binding for numpad digits. This mapping
        // is local to extension commands and does not alter browser shortcuts.
        if(key is >=0x60 and <=0x69)key=key-0x60+0x30;
        return assigned.GetValueOrDefault(new(key,control,shift,alt));
    }
    internal string Shortcut(string id,string name)=>shortcuts.GetValueOrDefault((id,name),"");
}
internal sealed record ExtensionStyleSource(bool IsFile,string Identity,string? Source,string? RelativePath,string? SourceLoadError=null);
// An opaque, memory-only read authority. The installed entry reference and
// capability generation bind it to one enabled package incarnation; holding a
// permit never keeps that incarnation enabled or grants document authority.
internal sealed class ExtensionStyleReadPermit
{
    internal ExtensionManager Owner {get;}
    internal InstalledExtension Entry {get;}
    internal long Generation {get;}
    internal string Package {get;}
    internal bool Remove {get;}
    internal ExtensionStyleSource Candidate {get;}
    internal ExtensionStyleReadPermit(ExtensionManager owner,InstalledExtension entry,long generation,string package,bool remove,ExtensionStyleSource candidate)
    {Owner=owner;Entry=entry;Generation=generation;Package=package;Remove=remove;Candidate=candidate;}
}
// Commands are rebuilt from the owned localized manifest on every inspection,
// never copied into the bounded registry or mistaken for persisted overrides.
internal sealed record InstalledExtension(string Id,string Name,string Version,string SourceId,bool Enabled,string[] Unsupported,string[] Permissions,ExtensionContentScript[] ContentScripts,ExtensionBackground? Background=null,string[]? HostPermissions=null,ExtensionAction? Action=null,ExtensionOptions? Options=null,[property:System.Text.Json.Serialization.JsonIgnore]IReadOnlyList<ExtensionCommand>? Commands=null,ExtensionInstallState? InstallState=null,[property:System.Text.Json.Serialization.JsonIgnore]string[]? OptionalPermissions=null,[property:System.Text.Json.Serialization.JsonIgnore]string[]? OptionalHostPermissions=null,[property:System.Text.Json.Serialization.JsonIgnore]ExtensionWebAccessibleResource[]? WebAccessibleResources=null,bool? ToolbarPinned=null,bool? ReceiptRequired=null)
{
    // Not a constructor parameter, so the record's shape stays as it was (FF2b).
    [System.Text.Json.Serialization.JsonIgnore] internal string? VersionWarning {get;init;}
}

// The browser owns package copies. Neither a ZIP entry nor a manifest script path
// may escape its package. This initial host is deliberately a small, explicit
// content-script subset; unsupported required capabilities prevent enabling.
internal sealed partial class ExtensionManager
{
    private const int MaximumFiles=2048;
    // Stored data entries may be larger than executable/public resources. The
    // original uBO package includes a12MiB private text filter list; admitting
    // it must not enlarge script, native resource or injected-message quotas.
    // The original Firefox 1Password package expands to about44MB. This disk
    // admission bound is separate from executable/public/private read quotas
    // and does not make any unsupported manifest capability available.
    private const long MaximumPackageBytes=64*1024*1024,MaximumPackageEntryBytes=16*1024*1024,MaximumFileBytes=8*1024*1024;
    // Compressed downloads and individual resources retain their smaller caps.
    // Official Bitwarden 2026.10.2 expands to 85,817,605 bytes, including source
    // maps; extraction and retained-provenance verification use the same finite
    // 128 MiB aggregate budget without changing permissions or API admission.
    private const long MaximumExtractedPackageBytes=128L*1024*1024;
    private readonly string root,packages,registry;
    private readonly string browserInfoJson,platformInfoJson;
    private readonly List<InstalledExtension> installed=[];
    // Registry Enabled is the user's intent. Installed.Enabled is the actual
    // capability-validated runtime state; temporarily absent coordinator
    // capabilities at startup must not erase the user's saved enable choice.
    private readonly Dictionary<string,bool> wantedEnabled=new(StringComparer.Ordinal);
    // Catalogs and localized manifest views belong to an inspected package, not
    // the persisted registry. Revalidation rebuilds them before configuration.
    private readonly Dictionary<string,ExtensionLocaleCatalog> localeCatalogs=new(StringComparer.Ordinal);
    private readonly Dictionary<string,JsonElement> localizedManifests=new(StringComparer.Ordinal);
    private readonly object gate=new();
    private readonly HashSet<string> runtimeCapabilities=new(StringComparer.Ordinal);
    private long styleReadGeneration;
    // Acquisition is asynchronous; only four metadata/open/read jobs may run
    // per manager. Waiting requests do not consume Task.Run/thread-pool jobs.
    private readonly SemaphoreSlim styleReadSlots=new(4,4);
    // Registration source is a snapshot owned by this browser run. It is never
    // persisted with enable intent or allowed to outlive its creating endpoint.
    private sealed record ConfiguredContentScript(string Key,string RegistrationId,bool MatchAboutBlank,string[] Matches,string RunAt,bool AllFrames,string[] ExcludeMatches,string[] IncludeGlobs,string[] ExcludeGlobs,string[] Js,string[] Css,string World="ISOLATED");
    private sealed record ContentScriptRegistration(string Id,string ExtensionId,string OwnerDocumentId,ConfiguredContentScript Script,int Bytes);
    private readonly Dictionary<string,ContentScriptRegistration> contentScriptRegistrations=new(StringComparer.Ordinal);
    private static readonly UTF8Encoding registrationUtf8=new(false,true);
    private const int MaximumRegisteredBytes=8*1024*1024;
    // One extension's share, checked before the limit for all extensions.
    private const int MaximumOwnerRegisteredBytes=3*1024*1024;
    private static int RegisteredBytes(ConfiguredContentScript script)=>registrationUtf8.GetByteCount(JsonSerializer.Serialize(script));
    private long OwnerRegisteredBytes(string owner,IEnumerable<ScriptingRegistration> scripting)
        =>contentScriptRegistrations.Values.Where(value=>value.ExtensionId==owner).Sum(value=>(long)value.Bytes)+scripting.Where(value=>value.Owner==owner).Sum(value=>(long)RegisteredBytes(value.Script));
    internal event Action? Changed;
    private void RaiseChanged()
    {
        Exception? first=null;
        foreach(var handler in Changed?.GetInvocationList()??[])
            try{((Action)handler)();}catch(Exception error){Log.Write("Extension change notification: "+error.GetType().Name);first??=error;}
        if(first!=null)System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
    }
    // Invoked synchronously before package/provenance mutation. Subscribers may
    // only cancel/release captured read leases and queue later work: no manager
    // re-entry, verification, Task wait or UI wait while this gate is held.
    // Any future in-place package update must invoke this before its first write.
    internal event Action<InstalledExtension>? PackageMutating;
    internal IReadOnlyList<InstalledExtension> Installed {get {lock(gate)return installed.ToArray();}}
    // Startup blocking follows persisted user intent and real granted API
    // permissions, before transient runtime capabilities project Enabled=false.
    // Return the current package objects themselves so the barrier can recheck
    // exact references after capability/configuration changes.
    // A blocker that is out of service this session is not waited for: pages
    // load without its protection (D108, F5).
    internal IReadOnlyList<InstalledExtension> StartupBlockingRequirements {get {lock(gate)return installed.Where(value=>WantedBlocker(value) && !IsOutOfService(value.Id)).ToArray();}}
    private bool WantedBlocker(InstalledExtension value)=>wantedEnabled.GetValueOrDefault(value.Id) && value.Background!=null && HoldPermission(value,"webRequest") && HoldPermission(value,"webRequestBlocking");
    internal bool IsRunning(string id){lock(gate)return installed.Any(value=>value.Id==id && value.Enabled && value.Unsupported.Length==0);}
    internal bool IsBlockerOutOfService(string id){lock(gate)return IsOutOfService(id) && installed.Any(value=>value.Id==id && WantedBlocker(value));}
    internal string ProfileRoot=>root;
    // Presentation can distinguish host patterns from named API permissions
    // without duplicating the parser or granting the requested host access.
    internal static bool IsHostPermissionPattern(string value)=>ValidPattern(value);
    // Host match declarations here authorize URL disclosure/target selection,
    // not request interception, cross-origin fetch or script execution APIs.
    internal bool HasHostPermission(string id,string url,int grantTabId=-1)
    {
        lock(gate){var extension=installed.SingleOrDefault(value=>value.Id==id && value.Enabled && value.Unsupported.Length==0);return extension!=null && (EffectiveHostPatterns(extension).Any(pattern=>Matches(pattern,url)) || ActiveTabAllows(extension,url,grantTabId));}
    }
    // Runtime features are enabled by the owning coordinator only after its
    // real host exists. Manifest recognition alone cannot authorize execution.
    internal void SetRuntimeCapabilities(params string[] capabilities)
        =>SetRuntimeCapabilitiesCore(capabilities,null);
    private void SetRuntimeCapabilitiesCore(string[] capabilities,StartupProvenancePreparation? prepared)
    {
        using var capabilityWork=StartupWorkDiagnostics.Begin(StartupWorkDiagnostics.Stage.ExtensionCapabilities,capabilities.Length);
        if(DeferStartupCapabilities(capabilities))return;
        lock(gate) {
            using var packageWork=StartupWorkDiagnostics.Begin(StartupWorkDiagnostics.Stage.ExtensionPackageRevalidation,installed.Count);
            styleReadGeneration++;
            activeTabGrants.Clear();
            runtimeCapabilities.Clear();foreach(var capability in capabilities)runtimeCapabilities.Add(capability);
            for(var index=0;index<installed.Count;index++){
                var prior=installed[index];prepared?.RequireBeforeParse(this,index,prior);
                InstalledExtension current;
                if(IsUnavailable(prior.Id))current=Retired(prior);
                else try{
                    current=ReadManifest(PackagePath(prior.Id),prior.Id);
                    current=current with {Enabled=wantedEnabled.GetValueOrDefault(prior.Id) && current.Unsupported.Length==0};
                }catch(Exception error) when(PackageFailure(error)){current=Unavailable(prior,error);}
                installed[index]=current;
                if(prepared==null)RefreshPackageProvenance(current);
                else try{prepared.BindCurrent(this,index,prior,current);}
                catch(InvalidDataException error){
                    // Its held tree changed after preparation (R2): this package
                    // only is published retired, without authority.
                    MarkUnavailable(prior.Id,error);nativeProvenance.Remove(current.Id);installed[index]=Retired(current);
                }
            }
            PruneContentScriptRegistrations();
        }
        RaiseChanged();
    }
    internal string ReadManifestText(string id)
    {
        lock(gate){if(!installed.Any(value=>value.Id==id))throw new KeyNotFoundException();return Files(PackagePath(id),id).ReadText("manifest.json");}
    }
    internal byte[] ReadResource(string id,string relative)
    {
        lock(gate){
            var owner=installed.SingleOrDefault(value=>value.Id==id && value.Enabled)??throw new UnauthorizedAccessException();
            relative=NormalizeResourcePath(relative);
            // This reader serves both private UI/data and loopback WAR fallback.
            // Keep every declared public asset at8MiB, even through a private
            // URL. Only non-public text data gets the package-entry allowance.
            var declaredPublic=(owner.WebAccessibleResources??[]).Any(group=>group.Resources.Any(pattern=>Wildcard(pattern,relative)));
            var maximum=!declaredPublic && Path.GetExtension(relative).Equals(".txt",StringComparison.OrdinalIgnoreCase)?MaximumPackageEntryBytes:MaximumFileBytes;
            return WithoutPath(()=>Files(owner).Read(relative,maximum));
        }
    }
    // Extensions see these errors: the system's own text names the profile folder.
    private static byte[] WithoutPath(Func<byte[]> read)
    {
        const string text="An extension file could not be read. Try again.";
        try{return read();}
        catch(IOException error){throw new IOException(text,error.HResult);}
        catch(UnauthorizedAccessException){throw new UnauthorizedAccessException(text);}
    }
    internal Task<byte[]> ReadPrivateResourceAsync(string id,string relative,CancellationToken cancellation)
    {
        InstalledExtension owner;lock(gate)owner=installed.SingleOrDefault(value=>value.Id==id && value.Enabled && value.Unsupported.Length==0)??throw new UnauthorizedAccessException("The private resource owner changed.");
        return ReadPrivateResourceAsync(owner,relative,cancellation);
    }
    // Called only by the native excluded-page transport after actual page/frame
    // admission. Hold one file unchanged and repeat owner/path checks after I/O.
    internal async Task<byte[]> ReadPrivateResourceAsync(InstalledExtension owner,string relative,CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();string path;long maximum;PackageFiles files;
        lock(gate){
            if(!installed.Any(value=>ReferenceEquals(value,owner) && value.Enabled && value.Unsupported.Length==0))throw new UnauthorizedAccessException("The private resource owner changed.");
            relative=NormalizeResourcePath(relative);
            var declaredPublic=(owner.WebAccessibleResources??[]).Any(group=>group.Resources.Any(pattern=>Wildcard(pattern,relative)));
            // The genuine owner-bound scheme may carry one large packaged
            // Wasm module. Public assets and the loopback fallback retain8MiB;
            // the paired native handler independently enforces this bound.
            var resourceType=Path.GetExtension(relative);
            maximum=!declaredPublic && (resourceType.Equals(".txt",StringComparison.OrdinalIgnoreCase) || resourceType.Equals(".wasm",StringComparison.OrdinalIgnoreCase))?MaximumPackageEntryBytes:MaximumFileBytes;
            files=Files(owner);path=files.Require(relative,maximum);
        }
        // IO and hashing stay outside the gate; the owner/path recheck follows.
        byte[] bytes;
        for(var attempt=0;;attempt++)
            try{bytes=await files.ReadAsync(relative,maximum,cancellation).ConfigureAwait(false);break;}
            catch(IOException error) when(attempt<4 && SharingViolation(error)){await Task.Delay(50,cancellation).ConfigureAwait(false);}
        cancellation.ThrowIfCancellationRequested();
        lock(gate){
            if(!installed.Any(value=>ReferenceEquals(value,owner) && value.Enabled && value.Unsupported.Length==0)
                || !SafeFile(PackagePath(owner.Id),relative,maximum).Equals(path,StringComparison.OrdinalIgnoreCase))throw new UnauthorizedAccessException("The private resource owner changed.");
        }
        return bytes;
    }
    internal ExtensionManager(string profileRoot,bool retainStartupVerification=false,CancellationToken cancellation=default)
    {
        using var registryDiagnostics=StartupWorkDiagnostics.RegistryDiagnostics(retainStartupVerification);
        using var registrySetup=StartupWorkDiagnostics.MeasureRegistry(StartupWorkDiagnostics.RegistryStep.ManagerSetup);
        // Capture loaded host metadata once, before bridge traffic. Dispatch
        // returns these JSON snapshots without file IO or native engine calls.
        // MVID identifies this loaded application build; it is not a Firefox
        // timestamp, Gecko version or claim of Mozilla/Apple product identity.
        var assembly=typeof(ExtensionManager).Assembly;
        browserInfoJson=JsonSerializer.Serialize(new {name="WebKit for Windows",vendor="WebKit for Windows project",version=assembly.GetName().Version?.ToString()??"0.0.0.0",buildID=assembly.ManifestModule.ModuleVersionId.ToString("N")});
        if(!OperatingSystem.IsWindows())throw new PlatformNotSupportedException("This extension host requires Windows.");
        platformInfoJson=JsonSerializer.Serialize(new {os="win",arch=RuntimeArchitecture(RuntimeInformation.ProcessArchitecture)});
        root=Path.GetFullPath(profileRoot);packages=Path.Combine(root,"packages");registry=Path.Combine(root,"extensions.json");
        Directory.CreateDirectory(packages);
        StartupRegistryVerification? retained=null;
        try{
        if(File.Exists(registry)) {
            var registryBytes=new FileInfo(registry).Length;if(registryBytes>1024*1024)throw new InvalidDataException("Extension registry is too large.");
            registrySetup?.Dispose();
            List<InstalledExtension> entries;
            using(StartupWorkDiagnostics.MeasureRegistry(StartupWorkDiagnostics.RegistryStep.RegistryRead,bytes:registryBytes))
                entries=JsonSerializer.Deserialize<List<InstalledExtension>>(File.ReadAllText(registry))??[];
            if(entries.Count>64 || entries.Select(value=>value.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count()!=entries.Count)throw new InvalidDataException("Invalid extension registry entries.");
            if(retainStartupVerification)retained=new(this,entries.Count,cancellation);
            var receiptMarksNeedSave=false;
            for(var index=0;index<entries.Count;index++) {
                cancellation.ThrowIfCancellationRequested();var entry=entries[index];
                using var packageDiagnostics=StartupWorkDiagnostics.RegistryPackage(index);
                if(!IsId(entry.Id))throw new InvalidDataException("Invalid extension identifier in registry.");
                wantedEnabled[entry.Id]=entry.Enabled;
                // Missing metadata is the legacy automatically visible toolbar.
                // Keep preferences outside live package records/authority.
                toolbarPins[entry.Id]=entry.ToolbarPinned??true;
                InstalledExtension loaded;
                try{
                    // Only a store install has a provenance directory. Saved, so that
                    // deleting the directory later does not remove the requirement.
                    if(entry.ReceiptRequired==true || Directory.Exists(ExtensionPackageProvenance.DirectoryFor(root,entry.Id))){
                        RequireReceipt(entry.Id);receiptMarksNeedSave|=entry.ReceiptRequired!=true;
                    }
                    if(entry.InstallState is {} savedState && !ValidInstallState(savedState))throw new InstallStateException("Invalid extension lifecycle metadata.");
                    retained?.AcquireBeforeParse(index,entry.Id,PackagePath(entry.Id));
                    InstalledExtension checkedManifest;
                    using(StartupWorkDiagnostics.MeasureRegistry(StartupWorkDiagnostics.RegistryStep.ManifestParse))
                        checkedManifest=ReadManifest(PackagePath(entry.Id),entry.Id);
                    if(entry.Enabled)RequireBackground(checkedManifest);
                    PinIntegrity(entry.Id);
                    loaded=checkedManifest with {Enabled=entry.Enabled && checkedManifest.Unsupported.Length==0};
                    using(StartupWorkDiagnostics.MeasureRegistry(StartupWorkDiagnostics.RegistryStep.ProvenanceVerify)){
                        if(retained==null)RefreshPackageProvenance(loaded);else retained.VerifyParsed(index,loaded);
                    }
                }catch(Exception error) when(PackageFailure(error)){
                    cancellation.ThrowIfCancellationRequested();
                    loaded=Unavailable(entry,error);retained?.MarkUnavailable(index,loaded);
                }
                installed.Add(loaded);
                using(StartupWorkDiagnostics.MeasureRegistry(StartupWorkDiagnostics.RegistryStep.InstallState))
                    LoadInstallState(entry,loaded);
            }
            // Upgrades of an existing owned package create a durable update
            // before any runtime is allowed to start. Old registries migrate
            // quietly: they are not evidence of a new installation.
            // New receipt marks alone must not stop every extension: they apply
            // now and are found again at the next launch, or saved by a later save.
            if(installStateNeedsSave || receiptMarksNeedSave){using(StartupWorkDiagnostics.MeasureRegistry(StartupWorkDiagnostics.RegistryStep.RegistryPersist))
                try{Save();}catch(Exception error) when(!installStateNeedsSave && PackageFailure(error)){Log.Write("Extension receipt marks not saved: "+error.GetType().Name);}}
        }
        registrySetup?.Dispose();
        if(retainStartupVerification){
            using var registrySeal=StartupWorkDiagnostics.MeasureRegistry(StartupWorkDiagnostics.RegistryStep.RegistrySeal);
            retained??=new(this,0,cancellation);retained.Seal();
            startupRegistryVerification=retained;retained=null;
        }
        }finally{retained?.Dispose();}
    }
    // Firefox reports the running browser binary ABI, including x64 emulation
    // on an ARM64 OS. Native Client is not supported and nacl_arch is omitted.
    private static string RuntimeArchitecture(Architecture architecture)=>architecture switch {
        Architecture.X64=>"x86-64",Architecture.X86=>"x86-32",
        Architecture.Arm64=>"arm64",Architecture.Arm=>"arm",
        _=>throw new PlatformNotSupportedException("Unsupported browser process architecture.")
    };
    // Review uses the same bounded extractor and capability parser as install,
    // but its files and temporary localization caches never enter the profile
    // registry. The caller keeps the downloaded archive held unchanged between
    // this inspection and the later explicitly approved installation.
    internal InstalledExtension InspectPackage(string source,CancellationToken cancellation=default)
    {
        source=Path.GetFullPath(source);var id=Guid.NewGuid().ToString("N");
        var temporary=Directory.CreateTempSubdirectory("SakerBrowser-extension-review-").FullName;
        try{
            ExtractPackage(source,temporary,cancellation);cancellation.ThrowIfCancellationRequested();
            lock(gate){cancellation.ThrowIfCancellationRequested();return ReadManifest(temporary,id) with {Enabled=false};}
        }finally{
            lock(gate){localeCatalogs.Remove(id);localizedManifests.Remove(id);}
            try{Directory.Delete(temporary,true);}catch(Exception error){Log.Write("Extension review cleanup: "+error.GetType().Name);}
        }
    }
    internal InstalledExtension Install(string source)
    {
        lock(gate)if(installed.Count>=64)throw new InvalidOperationException("This developer host supports at most 64 installed extensions.");
        source=Path.GetFullPath(source);var id=Guid.NewGuid().ToString("N");var target=PackagePath(id);
        InstalledExtension extension;
        try {
            Directory.CreateDirectory(target);
            if(Directory.Exists(source))CopyDirectory(source,target);else ExtractPackage(source,target);
            extension=ReadManifest(target,id) with {Enabled=false};PinIntegrity(id);
            lock(gate){installed.Add(extension);wantedEnabled[id]=false;toolbarPins[id]=false;installStates[id]=NewInstallState(extension.Version);try {Save(grows:true);}catch{installed.Remove(extension);wantedEnabled.Remove(id);toolbarPins.Remove(id);installStates.Remove(id);throw;}}
        } catch {lock(gate){localeCatalogs.Remove(id);localizedManifests.Remove(id);}ForgetIntegrity(id);if(Directory.Exists(target))Directory.Delete(target,true);throw;}
        RaiseChanged();return extension;
    }
    internal void SetEnabled(string id,bool enabled)
    {
        var saved=true;
        lock(gate) {
            var index=installed.FindIndex(value=>value.Id==id);if(index<0)throw new KeyNotFoundException("Extension is not installed.");
            var old=installed[index];if(enabled && old.Unsupported.Length!=0)throw new InvalidOperationException("Required capabilities are unavailable: "+string.Join(", ",old.Unsupported));
            var priorIntent=wantedEnabled.GetValueOrDefault(id);wantedEnabled[id]=enabled;
            installed[index]=old with {Enabled=enabled};try{if(enabled){RereadLockedScriptingRows(id);BuildConfiguration(id,publish:false);if(IsTampered(id))throw IntegrityFailure();if(IsUnavailable(id))throw new InvalidDataException(UnavailableText(id));}Save();}
            // Turning off always works for this session, even when it cannot be saved.
            catch(Exception error) when(!enabled && PackageFailure(error)){saved=false;Log.Write("Extension turned off but not saved: "+error.GetType().Name);}
            catch{installed[index]=old;wantedEnabled[id]=priorIntent;throw;}
            RebindPackageProvenance(old,installed[index]);
            RevokeActiveTab(id);
            if(!enabled)RemoveContentScriptExtension(id);
        }
        RaiseChanged();
        if(!saved)throw new IOException("The extension is off now, but this could not be saved. It may be on again after Saker restarts.");
    }
    internal ExtensionRemoval Uninstall(string id,bool userInitiated=false)
    {
        if(!IsId(id))throw new ArgumentException("Invalid extension identifier.");
        string? uninstallUrl;
        lock(gate)LoadScriptingRegistrations();
        lock(gate){var index=installed.FindIndex(entry=>entry.Id==id);if(index<0)throw new KeyNotFoundException();var value=installed[index];var priorIntent=wantedEnabled.GetValueOrDefault(id);var state=installStates[id];var priorStartup=startupExtensions.Contains(id);uninstallUrl=userInitiated && state.UninstallUrl is {Length:>0} url && UninstallUrlValid(url)?url:null;PackageMutating?.Invoke(value);installed.RemoveAt(index);wantedEnabled.Remove(id);installStates.Remove(id);startupExtensions.Remove(id);try{Save();}catch{installed.Insert(index,value);wantedEnabled[id]=priorIntent;installStates[id]=state;if(priorStartup)startupExtensions.Add(id);throw;}}
        // Registry revocation commits before deleting files. A failed deletion
        // cannot keep an uninstalled package authorized in the native bridge.
        string? cleanupWarning=null;
        lock(gate){nativeProvenance.Remove(id);ForgetIntegrity(id);commandPreferences.Remove(id);toolbarPins.Remove(id);localeCatalogs.Remove(id);localizedManifests.Remove(id);RemoveContentScriptExtension(id);RevokeActiveTab(id);optionalGrants.Remove(id);packageSizes.Remove(id);try{RemoveScriptingRegistrationExtension(id);}catch(Exception error){cleanupWarning="Registration cleanup: "+error.GetType().Name;}}
        try{ExtensionPackageProvenance.RemoveOwned(root,id);}catch(Exception error){cleanupWarning="Provenance cleanup: "+error.GetType().Name;}
        // The removal is already committed. Cleanup cannot turn it into a
        // reported failed uninstall or prevent the caller seeing its URL.
        try{RaiseChanged();}catch(Exception error){cleanupWarning="Runtime cleanup: "+error.GetType().Name;}
        foreach(var path in new[]{PackagePath(id),Path.Combine(root,id+".storage.json"),Path.Combine(root,id+".sync-storage.json"),Path.Combine(root,id+".permissions.json"),Path.Combine(root,id+".commands.json")})try{if(Directory.Exists(path))Directory.Delete(path,true);else if(File.Exists(path))File.Delete(path);}catch(Exception error){cleanupWarning="Removed; some owned files could not be deleted ("+error.GetType().Name+").";}
        return new(uninstallUrl,cleanupWarning);
    }
    // True only for a package Saker downloaded from Firefox Add-ons and checked,
    // unchanged since. An ID in a manifest proves nothing.
    internal bool FromVerifiedStore(string id)
    {
        lock(gate)return installed.SingleOrDefault(value=>value.Id==id) is {} owner && !IsTampered(id) && !IsUnavailable(id)
            && nativeProvenance.TryGetValue(id,out var authority) && ReferenceEquals(authority.Owner,owner) && AuthorityVerified(authority);
    }
    // The engine keeps a removed extension's website data open until Saker quits,
    // so it is deleted at the next start, before any extension store is opened.
    // Data is kept while its package folder still exists.
    internal void RemoveOrphanedWebsiteData(string directory)
    {
        try{
            if(!Directory.Exists(directory) || (File.GetAttributes(directory)&FileAttributes.ReparsePoint)!=0)return;
            foreach(var path in Directory.GetDirectories(directory)){
                var id=Path.GetFileName(path);if(!IsId(id))continue;
                lock(gate){
                    if(installed.Any(value=>value.Id.Equals(id,StringComparison.OrdinalIgnoreCase)) || Directory.Exists(PackagePath(id)))continue;
                    try{if((File.GetAttributes(path)&FileAttributes.ReparsePoint)==0)Directory.Delete(path,true);}
                    catch(Exception error) when(error is IOException or UnauthorizedAccessException){Log.Write("Removed extension's website data not deleted: "+error.GetType().Name);}
                }
            }
        }catch(Exception error) when(error is IOException or UnauthorizedAccessException){Log.Write("Extension website data cleanup: "+error.GetType().Name);}
    }
    internal string BuildConfiguration()=>BuildConfiguration(null,publish:true);
    // A package whose scripts are changed or unreadable is left out; its queued
    // ApplyIntegrityFailure retires it. The others still publish. The package
    // the caller is changing ("required") reports its own failure instead. A
    // build that only validates a change never retires another package: it
    // reserves the size of a package that is on but cannot be read or run now,
    // or else it refuses. Some sizes cannot be known then (changed files, rows
    // that cannot be read), so publication may still not fit. It leaves packages
    // out for the session: those that block requests are kept first, then the
    // smallest. Pages load without a left-out blocker (F5).
    //
    // The adapter refuses text at three bytes per character: above 32 MiB for
    // the plan, above 64 MiB for the snapshot that carries the plan as escaped
    // text beside the registered scripts and optional hosts, which the plan
    // counts too. Counting quotes and backslashes twice gives the escaped
    // length, so one limit covers both.
    private const int MaximumConfigurationSize=11_000_000;
    private static IOException UncheckedChange()=>new("This change could not be checked because some extension files could not be read. Try again.");
    private static int NativeSize(string json)=>json.Length+json.AsSpan().Count('"')+json.AsSpan().Count('\\');
    private static int RegisteredSize(IEnumerable<ConfiguredContentScript> values)
        {var scripts=values.ToArray();return scripts.Length==0?0:NativeSize(JsonSerializer.Serialize(scripts,configurationJson));}
    private readonly Dictionary<string,int> packageSizes=new(StringComparer.Ordinal); // Read this session, without registered scripts.
    private static readonly JsonSerializerOptions configurationJson=new(){PropertyNamingPolicy=JsonNamingPolicy.CamelCase};
    private string BuildConfiguration(string? required,bool publish)
    {
        lock(gate){
            LoadScriptingRegistrations();
            var scripts=new Dictionary<string,ConfiguredContentScript[]>(StringComparer.Ordinal);
            var remaining=installed.Where(value=>value.Enabled && value.Unsupported.Length==0 && !IsUnavailable(value.Id)).ToArray();
            for(var attempt=0;remaining.Length!=0;attempt++){
                if(attempt!=0)Thread.Sleep(50);
                var locked=new List<InstalledExtension>();
                foreach(var value in remaining)
                    try{scripts[value.Id]=ConfigurationContentScripts(value);}
                    catch(IOException error) when((publish || value.Id==required) && attempt<4 && SharingViolation(error)){locked.Add(value);}
                    catch(Exception error) when(value.Id==required && error is IOException or UnauthorizedAccessException){throw UncheckedChange();}
                    catch(Exception error) when(value.Id!=required && PackageFailure(error)){
                        if(IsTampered(value.Id))continue;
                        if(publish)MarkUnavailable(value.Id,error);
                        // The caller can be an extension: no path or ID.
                        else if(!packageSizes.ContainsKey(value.Id))throw UncheckedChange();
                    }
                remaining=locked.ToArray();
            }
            var packages=installed.Where(value=>scripts.ContainsKey(value.Id)).Select(value=>(value.Id,Json:ConfigurationPackage(value,scripts[value.Id]))).Select(value=>(value.Id,value.Json,Size:NativeSize(value.Json)+1)).ToList();
            // One that is on but lacks browser support cannot be published this
            // session: it reserves nothing and is not read again (H6).
            var reserved=publish?0L:installed.Where(value=>!scripts.ContainsKey(value.Id) && wantedEnabled.GetValueOrDefault(value.Id) && !IsLeftOut(value.Id) && (value.Unsupported.Length==0 || IsOutOfService(value.Id))).Sum(ReservedSize);
            if(packages.Sum(value=>(long)value.Size)+reserved>MaximumConfigurationSize){
                var error=new InvalidDataException("Enabled extension scripts and locale data exceed the 10 MiB host configuration limit.");if(!publish)throw error;
                var blocking=StartupBlockingRequirements.Select(value=>value.Id).ToHashSet(StringComparer.Ordinal);
                var room=MaximumConfigurationSize;var kept=new HashSet<string>(StringComparer.Ordinal);
                foreach(var value in packages.OrderBy(value=>!blocking.Contains(value.Id)).ThenBy(value=>value.Size))
                    if(value.Size<=room){room-=value.Size;kept.Add(value.Id);}else MarkUnavailable(value.Id,error,LimitReason);
                packages.RemoveAll(value=>!kept.Contains(value.Id));
            }
            return "{\"version\":2,\"extensions\":["+string.Join(',',packages.Select(value=>value.Json))+"]}";}
    }
    // A package not measured this session is read for its size alone, through
    // the same checks as at launch. If it still cannot be read it counts as zero.
    // Like any read that can refresh cached metadata and find changed files; it
    // grants nothing. A saved grant counts while the declarations are unknown.
    private long ReservedSize(InstalledExtension value)
    {
        if(!packageSizes.ContainsKey(value.Id))
            try{
                var package=ReadManifest(PackagePath(value.Id),value.Id);if(package.Unsupported.Length!=0)return 0;
                _=ConfigurationPackage(package,ConfigurationContentScripts(package));
            }catch(Exception error) when(PackageFailure(error)){return 0;}
        return packageSizes[value.Id]+RegisteredSize(contentScriptRegistrations.Values.Where(script=>script.ExtensionId==value.Id).Select(script=>script.Script).Concat(HoldPermission(value,"scripting")?scriptingRegistrations.Values.Where(script=>script.Owner==value.Id).Select(script=>script.Script):[]));
    }
    private string ConfigurationPackage(InstalledExtension value,ConfiguredContentScript[] scripts)
    {
        var json=JsonSerializer.Serialize(new {
            id=value.Id,manifest=localizedManifests[value.Id],locale=localeCatalogs[value.Id].Snapshot,
            dynamicScripts=runtimeCapabilities.Contains("tabs.executeScript"),registeredScripts=runtimeCapabilities.Contains("contentScripts.register"),activeTab=HasPermission(value,"activeTab") && runtimeCapabilities.Contains("permission:activeTab"),styleSheets=StyleSheetsEnabled,contextMenus=value.Permissions.Contains("contextMenus") && runtimeCapabilities.Contains("permission:contextMenus") || value.Permissions.Contains("menus") && runtimeCapabilities.Contains("permission:menus"),hostMatches=value.Permissions.Concat(value.HostPermissions??[]).Where(ValidPattern).Distinct(StringComparer.Ordinal).ToArray(),optionalHostMatches=GrantedOptionalHostPatterns(value),
            scripts
        },configurationJson);
        packageSizes[value.Id]=NativeSize(json)+1-RegisteredSize(RegisteredContentScripts(value));return json;
    }
    // dynamicContent is supplied only by the coordinator after matching the
    // native grant/frame/navigation identity. A host declaration or tabs
    // permission alone never manufactures a content-script endpoint.
    internal string Dispatch(string id,string url,string method,JsonElement arguments,bool trustedExtensionPage=false,bool dynamicContent=false,string? effectiveUrl=null,bool registeredContent=false,bool nativeInheritedStatic=false,int grantTabId=-1)
    {
        lock(gate) {
            var extension=installed.SingleOrDefault(value=>value.Id==id && value.Enabled);
            var dynamicAccess=dynamicContent && !trustedExtensionPage && runtimeCapabilities.Contains("tabs.executeScript") && HasHostPermission(id,effectiveUrl??url,grantTabId);
            // The coordinator alone supplies registeredContent after matching
            // native registration/document identity. Unregistering removes
            // future injection, while its already-bound documents remain live.
            var registeredAccess=registeredContent && !trustedExtensionPage && runtimeCapabilities.Contains("contentScripts.register") && HasHostPermission(id,effectiveUrl??url);
            if(extension==null || extension.Unsupported.Length!=0 || (!trustedExtensionPage && !dynamicAccess && !registeredAccess && !extension.ContentScripts.Any(script=>script.World=="ISOLATED" && (nativeInheritedStatic ? script.MatchAboutBlank && effectiveUrl!=null && ScriptMatches(script,effectiveUrl) : ScriptMatches(script,url)))))throw new UnauthorizedAccessException("Extension does not have access to this document.");
            if(method=="runtime.getManifest")return localizedManifests[id].GetRawText();
            if(method=="runtime.id")return JsonSerializer.Serialize(extension.SourceId.Length==0?id:extension.SourceId);
            if(method is "runtime.getBrowserInfo" or "runtime.getPlatformInfo") {
                // Match Firefox's member context contract: extension pages may
                // query metadata; authorized content worlds still cannot.
                if(!trustedExtensionPage)throw new UnauthorizedAccessException("This API requires an owned extension page.");
                return method=="runtime.getBrowserInfo"?browserInfoJson:platformInfoJson;
            }
            if(!method.StartsWith("storage.local.",StringComparison.Ordinal) || !HasPermission(extension,"storage"))throw new UnauthorizedAccessException("Unsupported extension API or missing permission.");
            var storageLimit=LocalStorageLimit(extension);
            var storagePath=Path.Combine(root,id+".storage.json");
            if(method is "storage.local.set" or "storage.local.remove" or "storage.local.clear") {
                MutateLocalStorage(storagePath,method,arguments,storageLimit,captureChanges:false);return "null";
            }
            var data=ReadLocalStorage(storagePath);
            switch(method) {
                case "storage.local.get": {
                    if(arguments.ValueKind==JsonValueKind.Null)return data.ToJsonString();
                    var result=new JsonObject();
                    if(arguments.ValueKind==JsonValueKind.String){var key=arguments.GetString()!;if(data.TryGetPropertyValue(key,out var value))result[key]=value?.DeepClone();}
                    else if(arguments.ValueKind==JsonValueKind.Array){foreach(var keyElement in arguments.EnumerateArray()){var key=keyElement.GetString()??throw new InvalidDataException();if(data.TryGetPropertyValue(key,out var value))result[key]=value?.DeepClone();}}
                    else if(arguments.ValueKind==JsonValueKind.Object){foreach(var pair in arguments.EnumerateObject())result[pair.Name]=data.TryGetPropertyValue(pair.Name,out var value) ? value?.DeepClone() : JsonNode.Parse(pair.Value.GetRawText());}
                    else throw new InvalidDataException("Invalid storage keys.");
                    return result.ToJsonString();
                }
                default:throw new NotSupportedException("This API is not implemented.");
            }
        }
    }
    internal string ReadInjectionSource(string id,string relative)
    {
        lock(gate){if(!runtimeCapabilities.Contains("tabs.executeScript") || !installed.Any(value=>value.Id==id && value.Enabled && value.Unsupported.Length==0))throw new UnauthorizedAccessException("Dynamic script runtime is unavailable.");
            if(relative.IndexOfAny(['?','#'])>=0)throw new InvalidDataException("Script file must name an owned package resource without URL suffixes.");
            var file=NormalizeResourcePath(relative);var bytes=WithoutPath(()=>Files(PackagePath(id),id).Read(file));if(bytes.Length>1024*1024)throw new InvalidDataException("Injected script exceeds the 1 MiB limit.");
            // ReadAllText auto-detects UTF-16 BOMs even with a UTF-8 encoding;
            // decode bytes ourselves so this interface is actually strict UTF-8.
            var source=new System.Text.UTF8Encoding(false,true).GetString(bytes);if(source.Length>0 && source[0]=='\uFEFF')source=source[1..];if(source.Contains('\0'))throw new InvalidDataException("Injected script contains a NUL character.");return source;}
    }
    private const int MaximumStyleBytes=256*1024;
    private static readonly UTF8Encoding styleUtf8=new(false,true);
    private bool StyleSheetsEnabled=>runtimeCapabilities.Contains("tabs.insertCSS") && runtimeCapabilities.Contains("tabs.removeCSS");
    internal void RequireStyleAccess(string id,bool remove)
    {
        lock(gate) {
            if(!StyleSheetsEnabled || !runtimeCapabilities.Contains(remove?"tabs.removeCSS":"tabs.insertCSS"))throw new NotSupportedException("Native extension styles are unavailable.");
            if(!installed.Any(value=>value.Id==id && value.Enabled && value.Unsupported.Length==0))throw new UnauthorizedAccessException("The extension is not enabled.");
            if(localizedManifests[id].GetProperty("manifest_version").GetInt32()!=2)throw new NotSupportedException("Legacy tabs CSS APIs are available only to Manifest V2 extensions.");
        }
    }
    // File identity is its canonical package URL path, not its current bytes.
    // A candidate snapshot is best effort for both insert and remove: native
    // active-file caches must reuse the older live sheet even if the file was
    // changed/deleted. Only a cache miss consumes the candidate or its error.
    // Code identity preserves the exact raw string, including whitespace/BOM.
    internal ExtensionStyleSource ReadStyleSource(string id,string value,bool file,bool remove)
        // Compatibility for existing synchronous manager fixtures. Production
        // UI callers must await the asynchronous API rather than block here.
        =>ReadStyleSourceAsync(id,value,file,remove).GetAwaiter().GetResult();

    internal ExtensionStyleReadPermit CaptureStyleReadPermit(string id,string value,bool file,bool remove)
    {
        ArgumentNullException.ThrowIfNull(value);
        InstalledExtension entry;string package;long generation;
        // This boundary permits memory authorization only: no stat, open, read
        // or reparse inspection may occur while the manager gate is held.
        lock(gate) {
            RequireStyleAccess(id,remove);
            entry=installed.Single(extension=>extension.Id==id);package=Path.GetFullPath(PackagePath(id));generation=styleReadGeneration;
        }
        ExtensionStyleSource candidate;
        if(!file) {
            if(value.Length>MaximumStyleBytes || value.Contains('\0'))throw new InvalidDataException("CSS source exceeds its quota or contains NUL.");
            var bytes=styleUtf8.GetBytes(value);if(bytes.Length>MaximumStyleBytes)throw new InvalidDataException("CSS source exceeds256 KiB UTF-8.");
            var identity="code:"+Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant();
            candidate=new(false,identity,value,null);
        } else {
            if(value.IndexOfAny(['?','#'])>=0)throw new InvalidDataException("A CSS file cannot contain URL query or fragment suffixes.");
            var relative=NormalizeResourcePath(value);_ = CanonicalStyleFilePath(package,relative);
            candidate=new(true,"file:"+string.Join('/',relative.Split('/').Select(Uri.EscapeDataString)),null,relative);
        }
        return new(this,entry,generation,package,remove,candidate);
    }

    internal Task<ExtensionStyleSource> ReadStyleSourceAsync(string id,string value,bool file,bool remove,CancellationToken cancellationToken=default,TimeSpan? timeout=null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ReadStyleSourceAsync(CaptureStyleReadPermit(id,value,file,remove),cancellationToken,timeout);
    }
    internal async Task<ExtensionStyleSource> ReadStyleSourceAsync(ExtensionStyleReadPermit permit,CancellationToken cancellationToken=default,TimeSpan? timeout=null)
    {
        ArgumentNullException.ThrowIfNull(permit);
        var duration=timeout??TimeSpan.FromSeconds(10);
        if(duration<=TimeSpan.Zero || duration>TimeSpan.FromSeconds(30))throw new ArgumentOutOfRangeException(nameof(timeout),"Style preparation timeout must be positive and at most30 seconds.");
        using var cancellation=CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cancellation.CancelAfter(duration);var token=cancellation.Token;token.ThrowIfCancellationRequested();
        lock(gate)ValidateStyleReadPermit(permit);
        var source=permit.Candidate;
        if(source.IsFile) {
            await styleReadSlots.WaitAsync(token).ConfigureAwait(false);
            Task<ExtensionStyleSource> preparation;
            try {
                // File metadata and even FileStream construction are synchronous
                // OS calls. Schedule only after acquiring a slot so none run on
                // WinUI and at most four worker jobs can exist for this manager.
                // A timed-out OS call keeps its slot until its worker really ends.
                preparation=Task.Factory.StartNew(async()=>{
                    try {return await PrepareStyleFileAsync(permit,token).ConfigureAwait(false);}
                    finally {styleReadSlots.Release();}
                },CancellationToken.None,TaskCreationOptions.DenyChildAttach,TaskScheduler.Default).Unwrap();
            } catch {styleReadSlots.Release();throw;}
            try {source=await preparation.WaitAsync(token).ConfigureAwait(false);}
            catch {
                // Metadata cannot always be interrupted by a cancellation token.
                // Observe a late worker failure without blocking cancellation or
                // releasing its concurrency slot before the actual job ends.
                _=preparation.ContinueWith(task=>{_ = task.Exception;},CancellationToken.None,TaskContinuationOptions.OnlyOnFaulted|TaskContinuationOptions.ExecuteSynchronously,TaskScheduler.Default);
                throw;
            }
        }
        token.ThrowIfCancellationRequested();
        // Revoke stale success AND cache-error candidates. Disable/re-enable,
        // uninstall/reinstall or capability refresh cannot publish old authority.
        lock(gate){token.ThrowIfCancellationRequested();ValidateStyleReadPermit(permit);return source;}
    }
    private void ValidateStyleReadPermit(ExtensionStyleReadPermit permit)
    {
        if(!ReferenceEquals(permit.Owner,this) || permit.Generation!=styleReadGeneration || !installed.Any(entry=>ReferenceEquals(entry,permit.Entry)) || !StringComparer.OrdinalIgnoreCase.Equals(permit.Package,Path.GetFullPath(PackagePath(permit.Entry.Id))))throw new UnauthorizedAccessException("The CSS source authority is no longer current.");
        RequireStyleAccess(permit.Entry.Id,permit.Remove);
    }
    private static bool IsStyleCandidateError(Exception error)=>error is not StylePathViolationException && error is IOException or InvalidDataException or UnauthorizedAccessException or DecoderFallbackException;
    private static async Task<ExtensionStyleSource> PrepareStyleFileAsync(ExtensionStyleReadPermit permit,CancellationToken token)
    {
        var candidate=permit.Candidate;
        ExtensionStyleSource Failed()=>candidate with {SourceLoadError="The CSS file could not be loaded."};
        ExtensionStyleSource result;
        try {
            token.ThrowIfCancellationRequested();var path=StyleFilePath(permit.Package,candidate.RelativePath!);token.ThrowIfCancellationRequested();
            await using var input=new FileStream(path,new FileStreamOptions {Mode=FileMode.Open,Access=FileAccess.Read,Share=FileShare.Read,Options=FileOptions.Asynchronous|FileOptions.SequentialScan});
            if(input.Length>MaximumStyleBytes)throw new InvalidDataException("CSS file exceeds256 KiB.");
            // Preserve the synchronous contract: strict UTF-8, one optional BOM,
            // no NUL, and only observed length plus one growth-detection byte.
            var expected=(int)input.Length;var buffer=new byte[expected+1];var used=0;
            while(used<buffer.Length){var read=await input.ReadAsync(buffer.AsMemory(used),token).ConfigureAwait(false);if(read==0)break;used+=read;}
            if(used>MaximumStyleBytes || used>expected)throw new InvalidDataException("CSS file exceeded its bounded read.");
            // Sealed packages: these exact bytes must match the install digest.
            permit.Owner.RequireVerifiedBytes(permit.Entry.Id,candidate.RelativePath!,buffer.AsSpan(0,used));
            var text=styleUtf8.GetString(buffer,0,used);if(text.Length>0 && text[0]=='\uFEFF')text=text[1..];
            if(text.Contains('\0'))throw new InvalidDataException("CSS file contains NUL.");
            result=candidate with {Source=text};
        } catch(Exception error) when(IsStyleCandidateError(error)){result=Failed();}
        token.ThrowIfCancellationRequested();
        // Inspect again off-lock/off-UI, even after a soft load failure. An
        // ownership/reparse violation must never turn into a cache candidate.
        try {_ = StyleFilePath(permit.Package,candidate.RelativePath!);}
        catch(Exception error) when(IsStyleCandidateError(error)){result=Failed();}
        token.ThrowIfCancellationRequested();return result;
    }
    internal static string ResolveStyleResourcePath(string callerUrl,string resourcePrefix,string reference,string? nativeOwnerId=null)
    {
        if(reference.Length is 0 or >8192 || reference.Any(char.IsControl) || reference.Contains('\\') || reference.IndexOfAny(['?','#'])>=0 || reference.StartsWith("//",StringComparison.Ordinal))throw new InvalidDataException("Invalid CSS file URL.");
        if(!Uri.TryCreate(resourcePrefix,UriKind.Absolute,out var root) || root.UserInfo!="" || root.Query!="" || root.Fragment!="")throw new InvalidDataException("Invalid owned extension resource prefix.");
        // The caller supplies nativeOwnerId only from its authenticated endpoint
        // and native-mode owner-bound server. A moz URL by itself grants nothing.
        var nativeRoot=nativeOwnerId!=null && nativeOwnerId.Length==32 && nativeOwnerId.All(character=>character is >= '0' and <= '9' or >= 'a' and <= 'f')
            && resourcePrefix=="moz-extension://"+nativeOwnerId+"/" && root.Host==nativeOwnerId && root.IsDefaultPort;
        var loopbackRoot=root.Scheme=="http" && root.Host=="127.0.0.1" && root.AbsolutePath.Length>1 && root.AbsolutePath.EndsWith('/');
        if(!nativeRoot && !loopbackRoot)throw new InvalidDataException("Invalid owned extension resource prefix.");
        if(!Uri.TryCreate(callerUrl,UriKind.Absolute,out var caller) || !caller.AbsoluteUri.StartsWith(root.AbsoluteUri,StringComparison.Ordinal))throw new UnauthorizedAccessException("The CSS caller is outside its owned extension origin.");
        // Native roots are genuine extension origins; the legacy HTTP prefix
        // stands in for that root. Relative paths stay in the same package.
        var address=reference.StartsWith('/')?new Uri(root,reference[1..]):new Uri(caller,reference);
        if(address.Scheme!=root.Scheme || address.UserInfo!="" || address.Query!="" || address.Fragment!="" || !address.AbsoluteUri.StartsWith(root.AbsoluteUri,StringComparison.Ordinal))throw new UnauthorizedAccessException("CSS file URL escapes the extension package.");
        var relative=Uri.UnescapeDataString(address.AbsoluteUri[root.AbsoluteUri.Length..]);
        return NormalizeResourcePath(relative);
    }
    private sealed class StylePathViolationException(string message) : UnauthorizedAccessException(message);
    private static string CanonicalStyleFilePath(string package,string relative)
    {
        if(relative.Length==0 || relative.EndsWith('/'))throw new StylePathViolationException("A CSS package file is required.");
        var parts=relative.Split('/');
        foreach(var part in parts) {
            if(part.IndexOfAny(Path.GetInvalidFileNameChars())>=0 || part.EndsWith('.') || part.EndsWith(' '))throw new StylePathViolationException("Unsafe CSS package path.");
            var device=part.Split('.')[0].ToUpperInvariant();
            if(device is "CON" or "PRN" or "AUX" or "NUL" or "CLOCK$" or "CONIN$" or "CONOUT$" || device.Length==4 && (device.StartsWith("COM",StringComparison.Ordinal) || device.StartsWith("LPT",StringComparison.Ordinal)) && device[3] is >= '1' and <= '9' or '\u00B9' or '\u00B2' or '\u00B3')throw new StylePathViolationException("CSS package paths cannot name devices.");
        }
        package=Path.GetFullPath(package);var result=Path.GetFullPath(Path.Combine(package,relative));
        if(!result.StartsWith(package+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))throw new StylePathViolationException("CSS path escapes its package.");
        return result;
    }
    private static string StyleFilePath(string package,string relative)
    {
        var result=CanonicalStyleFilePath(package,relative);package=Path.GetFullPath(package);var parts=relative.Split('/');
        // Include the container's ancestors: a reparse point above the leaf is
        // just as capable of redirecting a source read as a linked leaf itself.
        for(string? ancestor=package;ancestor!=null;ancestor=Path.GetDirectoryName(ancestor)) {
            FileAttributes attributes;
            try{attributes=File.GetAttributes(ancestor);}
            catch(Exception error) when(error is FileNotFoundException or DirectoryNotFoundException){continue;}
            if((attributes&FileAttributes.ReparsePoint)!=0)throw new StylePathViolationException("CSS package containers cannot be links.");
        }
        var current=package;
        for(var index=0;index<parts.Length;index++) {
            current=Path.Combine(current,parts[index]);FileAttributes attributes;
            try{attributes=File.GetAttributes(current);}
            catch(Exception error) when(error is FileNotFoundException or DirectoryNotFoundException){continue;}
            if((attributes&FileAttributes.ReparsePoint)!=0)throw new StylePathViolationException("CSS package resources cannot be links.");
        }
        return result;
    }
    private ConfiguredContentScript[] ConfigurationContentScripts(InstalledExtension extension)
    {
        var declared=extension.ContentScripts.Select((script,index)=>new ConfiguredContentScript("manifest:"+index.ToString(System.Globalization.CultureInfo.InvariantCulture),"",script.MatchAboutBlank,script.Matches.Where(ValidPattern).ToArray(),script.RunAt,script.AllFrames,(script.ExcludeMatches??[]).Where(ValidPattern).ToArray(),script.IncludeGlobs??[],script.ExcludeGlobs??[],
            script.JavaScript.Select(path=>Files(extension).ReadText(path)).ToArray(),script.Css.Select(path=>Files(extension).ReadText(path)).ToArray(),script.World));
        return declared.Concat(RegisteredContentScripts(extension)).ToArray();
    }
    private ConfiguredContentScript[] RegisteredContentScripts(InstalledExtension extension)
        =>contentScriptRegistrations.Values.Where(value=>value.ExtensionId==extension.Id).Select(value=>value.Script).Concat(ScriptingConfigurationContentScripts(extension)).ToArray();
    internal string RegisterContentScripts(string id,string ownerDocumentId,JsonElement options)
    {
        string token;
        lock(gate) {
            registrationRetryUntil=Environment.TickCount64+200;
            var extension=RegistrationExtension(id);
            if(ownerDocumentId.Length is <1 or >256 || ownerDocumentId.Any(char.IsControl))throw new ArgumentException("Invalid registration owner.");
            RegistrationKeys(options,"matches","excludeMatches","includeGlobs","excludeGlobs","allFrames","matchAboutBlank","runAt","js","css","cssOrigin","world","cookieStoreId","matchOriginAsFallback");
            if(options.TryGetProperty("cookieStoreId",out _) || options.TryGetProperty("matchOriginAsFallback",out _))throw new NotSupportedException("Cookie-store and origin-fallback registrations are not implemented.");
            if(options.TryGetProperty("world",out _) && RegistrationText(options,"world",32)!="ISOLATED")throw new NotSupportedException("Only isolated registered scripts are supported.");
            if(options.TryGetProperty("cssOrigin",out _) && !RegistrationText(options,"cssOrigin",32).Equals("author",StringComparison.OrdinalIgnoreCase))throw new NotSupportedException("Registered stylesheet origins require native style integration.");
            if(options.TryGetProperty("css",out var css) && (css.ValueKind!=JsonValueKind.Array || css.GetArrayLength()!=0))throw new NotSupportedException("Registered CSS requires native style integration.");
            var matches=RegistrationStrings(options,"matches",required:true);
            var exclusions=RegistrationStrings(options,"excludeMatches");var includes=RegistrationStrings(options,"includeGlobs");var excludes=RegistrationStrings(options,"excludeGlobs");
            foreach(var pattern in matches.Concat(exclusions))if(!ValidPattern(pattern))throw new ArgumentException("Invalid registered match pattern.");
            var hosts=extension.Permissions.Concat(extension.HostPermissions??[]).Where(ValidPattern).ToArray();
            foreach(var pattern in matches)if(!RegistrationPatternCovered(pattern,hosts))throw new UnauthorizedAccessException("A registration match is not covered by declared host permissions or supported path containment.");
            var runAt=options.TryGetProperty("runAt",out _)?RegistrationText(options,"runAt",32):"document_idle";
            if(runAt is not ("document_start" or "document_end" or "document_idle"))throw new ArgumentException("Invalid registration phase.");
            var allFrames=RegistrationBoolean(options,"allFrames");var about=RegistrationBoolean(options,"matchAboutBlank");
            if(!options.TryGetProperty("js",out var js) || js.ValueKind!=JsonValueKind.Array || js.GetArrayLength() is <1 or >32)throw new ArgumentException("Register one to32 JavaScript source entries.");
            var sources=new List<string>();var sourceBytes=0;
            foreach(var entry in js.EnumerateArray()) {
                RegistrationKeys(entry,"code","file");var code=entry.TryGetProperty("code",out _);var file=entry.TryGetProperty("file",out _);
                if(code==file)throw new ArgumentException("Each source needs exactly one of code and file.");
                var source=code?RegistrationText(entry,"code",1024*1024,allowEmpty:true):ReadRegistrationSource(id,RegistrationText(entry,"file",2048));
                sourceBytes=checked(sourceBytes+registrationUtf8.GetByteCount(source));if(sourceBytes>1024*1024)throw new InvalidDataException("Registered JavaScript exceeds1 MiB.");sources.Add(source);
            }
            LoadScriptingRegistrations();if(contentScriptRegistrations.Count>=256 || ContentScriptCount(id)>=64)throw new InvalidOperationException("Content-script registration quota reached.");
            token=Guid.NewGuid().ToString("N");
            var script=new ConfiguredContentScript("registered:"+token,token,about,matches,runAt,allFrames,exclusions,includes,excludes,sources.ToArray(),[]);
            var bytes=RegisteredBytes(script);
            if(OwnerRegisteredBytes(id,scriptingRegistrations.Values)+bytes>MaximumOwnerRegisteredBytes)throw new InvalidOperationException("Registered content-script data of this extension exceeds 3 MiB.");
            if(contentScriptRegistrations.Values.Sum(value=>value.Bytes)+scriptingRegistrations.Values.Sum(value=>registrationUtf8.GetByteCount(JsonSerializer.Serialize(value.Script)))+bytes>MaximumRegisteredBytes)throw new InvalidOperationException("Registered content-script data exceeds8 MiB.");
            contentScriptRegistrations.Add(token,new(token,id,ownerDocumentId,script,bytes));
            try{BuildConfiguration(id,publish:false);}catch{contentScriptRegistrations.Remove(token);throw;}
        }
        // Runtime callers execute this only after acknowledging their pending
        // token. Mutable script publication preserves the running creator epoch.
        ScriptRegistrationsChanged?.Invoke(id);return token;
    }
    internal void UnregisterContentScripts(string id,string ownerDocumentId,string registrationId)
    {
        var changed=false;
        lock(gate) {
            RegistrationExtension(id);
            if(contentScriptRegistrations.TryGetValue(registrationId,out var registration)) {
                if(registration.ExtensionId!=id || registration.OwnerDocumentId!=ownerDocumentId)throw new UnauthorizedAccessException("The registration belongs to another extension document.");
                changed=contentScriptRegistrations.Remove(registrationId);
            }
        }
        if(changed)ScriptRegistrationsChanged?.Invoke(id);
    }
    internal void RemoveContentScriptOwner(string ownerDocumentId)
    {
        string[] owners;
        lock(gate){var removed=contentScriptRegistrations.Where(pair=>pair.Value.OwnerDocumentId==ownerDocumentId).ToArray();owners=removed.Select(pair=>pair.Value.ExtensionId).Distinct(StringComparer.Ordinal).ToArray();foreach(var pair in removed)contentScriptRegistrations.Remove(pair.Key);}
        foreach(var id in owners)ScriptRegistrationsChanged?.Invoke(id);
    }
    internal bool HasContentScriptOwner(string ownerDocumentId)
    {
        lock(gate)return contentScriptRegistrations.Values.Any(value=>value.OwnerDocumentId==ownerDocumentId);
    }
    internal bool IsRegisteredContent(string id,string registrationId,string effectiveUrl)
    {
        lock(gate) {
            if(IsScriptingRegisteredContent(id,registrationId,effectiveUrl))return true;
            if(!runtimeCapabilities.Contains("contentScripts.register") || !contentScriptRegistrations.TryGetValue(registrationId,out var registration) || registration.ExtensionId!=id || !HasHostPermission(id,effectiveUrl))return false;
            var script=registration.Script;
            return ScriptMatches(new(script.Matches,[],[],script.RunAt,script.AllFrames,script.ExcludeMatches,script.IncludeGlobs,script.ExcludeGlobs),effectiveUrl);
        }
    }
    internal void ClearContentScriptRegistrations()
    {
        string[] owners;lock(gate){owners=contentScriptRegistrations.Values.Select(value=>value.ExtensionId).Distinct(StringComparer.Ordinal).ToArray();contentScriptRegistrations.Clear();}foreach(var id in owners)ScriptRegistrationsChanged?.Invoke(id);
    }
    private InstalledExtension RegistrationExtension(string id)
    {
        if(!runtimeCapabilities.Contains("contentScripts.register"))throw new NotSupportedException("Content-script registration is unavailable.");
        var extension=installed.SingleOrDefault(value=>value.Id==id && value.Enabled && value.Unsupported.Length==0)??throw new UnauthorizedAccessException("The extension is not enabled.");
        if(localizedManifests[id].GetProperty("manifest_version").GetInt32()!=2)throw new NotSupportedException("The legacy contentScripts API is available only to Manifest V2 extensions.");
        return extension;
    }
    private void PruneContentScriptRegistrations()
    {
        if(!runtimeCapabilities.Contains("contentScripts.register")){contentScriptRegistrations.Clear();return;}
        foreach(var pair in contentScriptRegistrations.Where(pair=>!installed.Any(value=>value.Id==pair.Value.ExtensionId && value.Enabled && value.Unsupported.Length==0)).ToArray())contentScriptRegistrations.Remove(pair.Key);
    }
    private void RemoveContentScriptExtension(string id)
    {
        foreach(var pair in contentScriptRegistrations.Where(pair=>pair.Value.ExtensionId==id).ToArray())contentScriptRegistrations.Remove(pair.Key);
    }
    // One wait budget per registration load or change, set by its entry point:
    // files that stay locked are refused once it is spent (OF4).
    private long registrationRetryUntil;
    private byte[] RetryRegistrationRead(Func<byte[]> read)
    {
        while(true)try{return read();}catch(IOException error) when(SharingViolation(error) && Environment.TickCount64<registrationRetryUntil){Thread.Sleep(50);}
    }
    private string ReadRegistrationSource(string id,string relative)
    {
        if(relative.IndexOfAny(['?','#'])>=0)throw new InvalidDataException("Registered file URLs cannot contain query or fragment suffixes.");
        byte[] bytes;try{bytes=RetryRegistrationRead(()=>Files(PackagePath(id),id).Read(relative));}catch(Exception error) when(error is IOException or UnauthorizedAccessException){throw UncheckedChange();}
        if(bytes.Length>1024*1024)throw new InvalidDataException("Registered source exceeds1 MiB.");
        var source=registrationUtf8.GetString(bytes);if(source.Length>0 && source[0]=='\uFEFF')source=source[1..];
        if(source.Contains('\0'))throw new InvalidDataException("Registered source contains NUL.");return source;
    }
    private static void RegistrationKeys(JsonElement value,params string[] allowed)
    {
        if(value.ValueKind!=JsonValueKind.Object)throw new ArgumentException("Expected registration properties.");
        var seen=new HashSet<string>(StringComparer.Ordinal);
        foreach(var property in value.EnumerateObject())if(!seen.Add(property.Name) || !allowed.Contains(property.Name,StringComparer.Ordinal))throw new NotSupportedException("Unknown or duplicate registration property: "+property.Name);
    }
    private static string RegistrationText(JsonElement value,string name,int maximum,bool allowEmpty=false)
    {
        if(!value.TryGetProperty(name,out var item) || item.ValueKind!=JsonValueKind.String)throw new ArgumentException("Expected registration string: "+name);
        var text=item.GetString()!;if(!allowEmpty && text.Length==0 || text.Length>maximum || text.Contains('\0') || registrationUtf8.GetByteCount(text)>maximum)throw new ArgumentException("Invalid or oversized registration string: "+name);return text;
    }
    private static string[] RegistrationStrings(JsonElement value,string name,bool required=false)
    {
        if(!value.TryGetProperty(name,out var array)){if(required)throw new ArgumentException("Registration matches are required.");return [];}
        if(array.ValueKind!=JsonValueKind.Array || array.GetArrayLength()>64 || required && array.GetArrayLength()==0)throw new ArgumentException("Invalid registration array: "+name);
        return array.EnumerateArray().Select(item=>item.ValueKind==JsonValueKind.String && item.GetString() is {Length:>0 and <=2048} text && !text.Any(char.IsControl) && registrationUtf8.GetByteCount(text)<=2048?text:throw new ArgumentException("Invalid registration filter.")).Distinct(StringComparer.Ordinal).ToArray();
    }
    private static bool RegistrationBoolean(JsonElement value,string name)
    {
        if(!value.TryGetProperty(name,out var item))return false;
        return item.ValueKind is JsonValueKind.True or JsonValueKind.False?item.GetBoolean():throw new ArgumentException("Expected registration boolean: "+name);
    }
    // Host declarations currently use full match-pattern paths in this host.
    // Prove requested HTTP/HTTPS language coverage per scheme; exact paths,
    // /*, and a literal prefix followed by * are supported. Reject a complex
    // wildcard containment proof rather than sample a URL and overgrant it.
    private static bool RegistrationPatternCovered(string requested,IEnumerable<string> permissions)
    {
        static (string Scheme,string Host,string Path) Parts(string pattern) {
            if(pattern=="<all_urls>")return ("*","*","/*");var split=pattern.IndexOf("://",StringComparison.Ordinal);var rest=pattern[(split+3)..];var slash=rest.IndexOf('/');return (pattern[..split],rest[..slash],rest[slash..]);
        }
        static bool HostCovers(string permission,string requested) {
            if(permission=="*")return true;if(requested=="*")return false;
            var requestedWildcard=requested.StartsWith("*.",StringComparison.Ordinal);var root=requestedWildcard?requested[2..]:requested;
            if(!permission.StartsWith("*.",StringComparison.Ordinal))return !requestedWildcard && root.Equals(permission,StringComparison.OrdinalIgnoreCase);
            var allowed=permission[2..];return root.Equals(allowed,StringComparison.OrdinalIgnoreCase) || root.EndsWith("."+allowed,StringComparison.OrdinalIgnoreCase);
        }
        static bool PathCovers(string permission,string requested) {
            if(permission=="/*" || permission==requested)return true;
            if(!permission.EndsWith('*'))return false;var prefix=permission[..^1];return !prefix.Contains('*') && requested.StartsWith(prefix,StringComparison.Ordinal);
        }
        var request=Parts(requested);var grants=permissions.Select(Parts).ToArray();
        var schemes=request.Scheme=="*"?new[]{"http","https"}:new[]{request.Scheme};
        return schemes.All(scheme=>grants.Any(grant=>(grant.Scheme=="*" || grant.Scheme==scheme) && HostCovers(grant.Host,request.Host) && PathCovers(grant.Path,request.Path)));
    }
    internal static bool Matches(string pattern,string address)
    {
        if(!Uri.TryCreate(address,UriKind.Absolute,out var url) || url.Scheme is not ("http" or "https"))return false;
        if(pattern=="<all_urls>")return true;
        var split=pattern.IndexOf("://",StringComparison.Ordinal);if(split<0)return false;
        var scheme=pattern[..split];if(scheme!="*" && scheme!=url.Scheme)return false;
        var rest=pattern[(split+3)..];var slash=rest.IndexOf('/');if(slash<0)return false;var host=rest[..slash];
        if(host!="*" && !(host.StartsWith("*.",StringComparison.Ordinal) ? url.IdnHost.Equals(host[2..],StringComparison.OrdinalIgnoreCase) || url.IdnHost.EndsWith("."+host[2..],StringComparison.OrdinalIgnoreCase) : url.IdnHost.Equals(host,StringComparison.OrdinalIgnoreCase)))return false;
        return Wildcard(rest[slash..],url.PathAndQuery);
    }
    internal static bool ScriptMatches(ExtensionContentScript script,string address)=>script.Matches.Any(pattern=>Matches(pattern,address)) && !(script.ExcludeMatches??[]).Any(pattern=>Matches(pattern,address)) && ((script.IncludeGlobs??[]).Length==0 || script.IncludeGlobs!.Any(pattern=>Wildcard(pattern,address,true))) && !(script.ExcludeGlobs??[]).Any(pattern=>Wildcard(pattern,address,true));
    // Time grows with the address length, never with address times pattern: a
    // website chooses the address and an extension chooses the pattern.
    private static bool Wildcard(string pattern,string value,bool question=false)
    {
        var first=pattern.IndexOf('*');if(first<0)return SegmentMatches(pattern,value,question);
        var last=pattern.LastIndexOf('*');var start=first;var end=value.Length-(pattern.Length-last-1);
        if(end<start || !SegmentMatches(pattern.AsSpan(0,first),value.AsSpan(0,first),question) || !SegmentMatches(pattern.AsSpan(last+1),value.AsSpan(end),question))return false;
        // Between the outer stars, the leftmost place of each part is always enough.
        for(var index=first+1;index<last;) {
            var next=pattern.IndexOf('*',index);
            if(next>index) {
                var found=FindSegment(pattern.AsSpan(index,next-index),value.AsSpan(start,end-start),question);
                if(found<0)return false;start+=found+next-index;
            }
            index=next+1;
        }
        return true;
    }
    private static bool SegmentMatches(ReadOnlySpan<char> segment,ReadOnlySpan<char> value,bool question)
    {
        if(segment.Length!=value.Length)return false;
        for(var index=0;index<segment.Length;index++)if(segment[index]!=value[index] && !(question && segment[index]=='?'))return false;
        return true;
    }
    private static int FindSegment(ReadOnlySpan<char> segment,ReadOnlySpan<char> value,bool question)
    {
        if(segment.Length>value.Length)return -1;
        question=question && segment.Contains('?');
        if(!question && segment.Length<=32)return value.IndexOf(segment,StringComparison.Ordinal);
        // One bit for each position of the segment that matches up to here.
        var words=(segment.Length+63)/64;var any=new ulong[words];var masks=new Dictionary<char,ulong[]>();
        for(var index=0;index<segment.Length;index++) {
            var bit=1UL<<(index&63);
            if(question && segment[index]=='?'){any[index>>6]|=bit;continue;}
            if(!masks.TryGetValue(segment[index],out var mask))masks[segment[index]]=mask=new ulong[words];
            mask[index>>6]|=bit;
        }
        var state=new ulong[words];var final=1UL<<((segment.Length-1)&63);
        for(var index=0;index<value.Length;index++) {
            var mask=masks.GetValueOrDefault(value[index]);var carry=1UL;
            for(var word=0;word<words;word++) {
                var shifted=state[word]<<1|carry;carry=state[word]>>63;
                state[word]=shifted&(any[word]|(mask==null?0UL:mask[word]));
            }
            if((state[words-1]&final)!=0)return index-segment.Length+1;
        }
        return -1;
    }
    private InstalledExtension ReadManifest(string directory,string id)
    {
        var files=Files(directory,id);
        var manifestBytes=files.Read("manifest.json");if(manifestBytes.Length>256*1024)throw new InvalidDataException("Manifest is too large.");
        using var document=JsonDocument.Parse(PackageFiles.Text(manifestBytes),new JsonDocumentOptions {MaxDepth=32});
        var raw=document.RootElement;string? defaultLocale=null;
        if(raw.TryGetProperty("default_locale",out var localeValue))defaultLocale=localeValue.ValueKind==JsonValueKind.String ? localeValue.GetString() : throw new InvalidDataException("Invalid default_locale.");
        var catalog=files.Verified?ExtensionLocaleCatalog.Load(new LocaleFiles(files),id,defaultLocale):ExtensionLocaleCatalog.Load(directory,id,defaultLocale);
        var manifest=catalog.LocalizeManifest(raw);
        string Required(string name)=>manifest.TryGetProperty(name,out var value) && value.ValueKind==JsonValueKind.String && value.GetString() is {Length:>0 and <=200} text ? text : throw new InvalidDataException("Missing/invalid manifest "+name+".");
        var name=Required("name");var version=Required("version");if(!manifest.TryGetProperty("manifest_version",out var mv) || !mv.TryGetInt32(out var manifestVersion) || manifestVersion is not (2 or 3))throw new InvalidDataException("Only Manifest V2/V3 packages can be inspected.");
        var unsupported=new List<string>();var permissions=Strings(manifest,"permissions");
        // These are shown when the user is asked to allow access: no hidden characters.
        static void Plain(IEnumerable<string> values){if(values.Any(HasHiddenCharacters))throw new InvalidDataException("A permission or website pattern contains hidden characters.");}
        Plain(permissions);
        // Inspect actual packaged rules even while DNR remains unavailable.
        // Unsupported valid subsets stay disabled; malformed files never gain
        // authority just because a future runtime recognizes the manifest key.
        try{_=ReadDeclarativeHeaderManifest(files,manifest);}
        catch(NotSupportedException error){unsupported.Add("declarative_net_request: "+error.Message);}
        if(defaultLocale!=null && !runtimeCapabilities.Contains("internationalization"))unsupported.Add("internationalization runtime unavailable");
        foreach(var permission in permissions)if(permission!="storage" && !DeclaredPattern(permission) && !runtimeCapabilities.Contains("permission:"+permission))unsupported.Add("permission: "+permission);
        var hostPermissions=Strings(manifest,"host_permissions");Plain(hostPermissions);foreach(var pattern in hostPermissions)if(!DeclaredPattern(pattern))unsupported.Add("host permission: "+pattern);
        // A key set to null is absent (FF4). An empty object or list asks for
        // nothing where the key only adds things (rules, resources, overrides),
        // not where its mere presence adds UI (actions, sidebar, devtools page).
        bool Present(string key)=>manifest.TryGetProperty(key,out var value) && value.ValueKind!=JsonValueKind.Null;
        bool Requests(string key)=>manifest.TryGetProperty(key,out var value) && value.ValueKind!=JsonValueKind.Null
            && !(value.ValueKind==JsonValueKind.Object && !value.EnumerateObject().Any() || value.ValueKind==JsonValueKind.Array && value.GetArrayLength()==0);
        // externally_connectable and oauth2 are not listed: Firefox ignores both (FF1).
        // Saker offers neither website messaging nor Chrome OAuth, so they grant
        // nothing; externally_connectable.ids still limits which extensions may
        // message this one (ValidateExternalMessaging, AllowsExternalExtension).
        foreach(var feature in new[]{"browser_action","action","devtools_page","sidebar_action"})if(Present(feature) && !runtimeCapabilities.Contains("manifest:"+feature))unsupported.Add(feature);
        foreach(var feature in new[]{"chrome_url_overrides","web_accessible_resources","commands","declarative_net_request","theme","dark_theme","theme_experiment"})if(Requests(feature) && !runtimeCapabilities.Contains("manifest:"+feature))unsupported.Add(feature);
        // Empty optional declarations carry no requested capability. Validate
        // their shape even when a runtime gate exists, but never merge them
        // into required permissions/host grants or imply a permission prompt.
        var optionalPermissions=Strings(manifest,"optional_permissions");var optionalHosts=Strings(manifest,"optional_host_permissions");Plain(optionalPermissions);Plain(optionalHosts);
        if(optionalPermissions.Any(value=>value.Any(char.IsControl)) || optionalHosts.Any(value=>!DeclaredPattern(value) || value.Any(char.IsControl)))throw new InvalidDataException("Invalid optional permission declaration.");
        if(optionalPermissions.Length!=0 && !runtimeCapabilities.Contains("manifest:optional_permissions"))unsupported.Add("optional_permissions");
        if(optionalHosts.Length!=0 && !runtimeCapabilities.Contains("manifest:optional_host_permissions"))unsupported.Add("optional_host_permissions");
        if(Present("page_action"))unsupported.Add("page_action");
        // Keys whose feature Saker lacks disable the add-on (project decision, 28 Nov: "Disable
        // it"), as page_action does. An empty object or list asks for nothing.
        // Not listed, because they request nothing Saker lacks: incognito (every
        // value; Saker has no private windows), storage (a managed-storage schema;
        // with no policy Firefox has no managed data either), sandbox (Chrome only;
        // Firefox ignores it), author and developer (metadata).
        foreach(var feature in new[]{"chrome_settings_overrides","omnibox","protocol_handlers","user_scripts","dictionaries"})
            if(Requests(feature) && !runtimeCapabilities.Contains("manifest:"+feature))unsupported.Add(feature);
        // Toolbar/option metadata is inspected even while its capability is
        // unavailable. Only the actual parent-owned UI may register the gate;
        // parsing a popup URL never grants that page an extension identity.
        ExtensionAction? action=null;ExtensionOptions? options=null;
        var hasAction=manifest.TryGetProperty("action",out var actionObject);var hasBrowserAction=manifest.TryGetProperty("browser_action",out var browserActionObject);
        if(hasAction && hasBrowserAction)throw new InvalidDataException("Declare action or browser_action, not both.");
        if(hasAction || hasBrowserAction) {
            var declared=hasAction ? actionObject : browserActionObject;if(declared.ValueKind!=JsonValueKind.Object)throw new InvalidDataException("Invalid action declaration.");
            if(hasAction && manifestVersion!=3)unsupported.Add("action requires manifest_version 3");
            if(hasBrowserAction && manifestVersion!=2)unsupported.Add("browser_action requires manifest_version 2");
            var title=name;if(declared.TryGetProperty("default_title",out var titleValue))title=titleValue.ValueKind==JsonValueKind.String && titleValue.GetString() is {Length:<=512} text ? text : throw new InvalidDataException("Invalid action title.");
            string? popup=null;if(declared.TryGetProperty("default_popup",out var popupValue)) {
                if(popupValue.ValueKind!=JsonValueKind.String)throw new InvalidDataException("Invalid action popup.");
                var relative=popupValue.GetString()!;if(relative.Length!=0)popup=ManifestResourceReference(files,relative);
            }
            var icons=new Dictionary<string,string>(StringComparer.Ordinal);
            if(declared.TryGetProperty("default_icon",out var iconValue))icons=ManifestIcons(files,iconValue);
            else if(manifest.TryGetProperty("icons",out var fallbackIcons))icons=ManifestIcons(files,fallbackIcons);
            if(declared.TryGetProperty("default_state",out _))unsupported.Add("action.default_state");
            action=new(title,popup,icons);
        }
        if(manifest.TryGetProperty("options_ui",out var optionsObject)) {
            if(optionsObject.ValueKind!=JsonValueKind.Object || !optionsObject.TryGetProperty("page",out var optionsPage) || optionsPage.ValueKind!=JsonValueKind.String)throw new InvalidDataException("Invalid options_ui page.");
            options=new(ManifestResourceReference(files,optionsPage.GetString()!),optionsObject.TryGetProperty("open_in_tab",out var open) && open.GetBoolean());
        } else if(manifest.TryGetProperty("options_page",out var legacyOptions)) {
            if(legacyOptions.ValueKind!=JsonValueKind.String)throw new InvalidDataException("Invalid legacy options_page.");
            options=new(ManifestResourceReference(files,legacyOptions.GetString()!),true);
        }
        if(options!=null && !runtimeCapabilities.Contains("options"))unsupported.Add("options runtime unavailable");
        var commands=ExtensionCommandManifest.Read(manifest,manifestVersion,action!=null,unsupported);
        ExtensionBackground? background=null;
        if(manifest.TryGetProperty("background",out var bg)) {
            if(bg.ValueKind!=JsonValueKind.Object)throw new InvalidDataException("Invalid background declaration.");
            var bgScripts=Strings(bg,"scripts").Select(NormalizeResourcePath).ToArray();var bgPage=bg.TryGetProperty("page",out var page) ? page.GetString() : null;
            if(bgPage!=null)bgPage=NormalizeResourcePath(bgPage);
            if(bgScripts.Length!=0 && bgPage!=null)throw new InvalidDataException("Background page and scripts cannot both be specified.");
            // As Firefox 121 and later: service_worker is ignored when scripts or a
            // page is declared, and unsupported when it is the only background.
            var serviceWorkerOnly=bg.TryGetProperty("service_worker",out _) && bgScripts.Length==0 && bgPage==null;
            if(serviceWorkerOnly)unsupported.Add("background.service_worker (service worker backgrounds are not supported; Firefox uses background.scripts)");
            // An ES-module background needs module loading from extension pages,
            // which is not verified in the engine: disabled, not run as a classic script.
            if(bg.TryGetProperty("type",out var bgType) && bgType.ValueKind!=JsonValueKind.Null && !(bgType.ValueKind==JsonValueKind.String && bgType.GetString()=="classic"))unsupported.Add("background.type: module backgrounds are not supported");
            foreach(var file in bgScripts)files.Require(file);if(bgPage!=null)files.Require(bgPage);
            if(bgScripts.Length==0 && bgPage==null && !serviceWorkerOnly)unsupported.Add("background has no supported page/scripts");
            var persistent=bg.TryGetProperty("persistent",out var persist) ? persist.GetBoolean() : manifestVersion==2;
            background=new(bgScripts,bgPage,persistent);
            if(!runtimeCapabilities.Contains("background"))unsupported.Add("background runtime unavailable");
        }
        var scripts=new List<ExtensionContentScript>();
        if(manifest.TryGetProperty("content_scripts",out var contentScripts)) {
            if(contentScripts.ValueKind!=JsonValueKind.Array || contentScripts.GetArrayLength()>64)throw new InvalidDataException("Invalid content script list.");
            foreach(var script in contentScripts.EnumerateArray()) {
                var matches=Strings(script,"matches");if(matches.Length==0)throw new InvalidDataException("Content script has no matches.");Plain(matches);
                foreach(var pattern in matches)if(!ValidContentDeclaration(pattern))unsupported.Add("match pattern: "+pattern);
                if(script.TryGetProperty("match_origin_as_fallback",out _))unsupported.Add("content_scripts.match_origin_as_fallback");
                var matchAboutBlank=script.TryGetProperty("match_about_blank",out var matchBlank) && matchBlank.GetBoolean();
                if(matchAboutBlank && !runtimeCapabilities.Contains("content_scripts.match_about_blank"))unsupported.Add("content_scripts.match_about_blank");
                // MAIN supplies package JavaScript to the ordinary page realm;
                // it never grants that realm the extension API or origin. Keep
                // the schema's exact enum/default rather than silently falling
                // back to an isolated world for a misspelled value.
                var world="ISOLATED";
                if(script.TryGetProperty("world",out var worldValue)) {
                    if(worldValue.ValueKind!=JsonValueKind.String || worldValue.GetString() is not ("ISOLATED" or "MAIN"))throw new InvalidDataException("content_scripts.world must be ISOLATED or MAIN.");
                    world=worldValue.GetString()!;
                }
                var allFrames=script.TryGetProperty("all_frames",out var frames) && frames.GetBoolean();
                var runAt=script.TryGetProperty("run_at",out var run) ? run.GetString()??"" : "document_idle";
                if(runAt is not ("document_start" or "document_end" or "document_idle"))unsupported.Add("run_at: "+runAt);
                var js=Strings(script,"js").Select(NormalizeResourcePath).ToArray();var css=Strings(script,"css").Select(NormalizeResourcePath).ToArray();foreach(var file in js.Concat(css))files.Require(file);
                var excludes=Strings(script,"exclude_matches");Plain(excludes);foreach(var pattern in excludes)if(!ValidContentDeclaration(pattern))unsupported.Add("exclude match pattern: "+pattern);
                scripts.Add(new(matches,js,css,runAt,allFrames,excludes,Strings(script,"include_globs"),Strings(script,"exclude_globs"),world,matchAboutBlank));
            }
        }
        if(scripts.Count==0 && background==null && action==null && options==null)unsupported.Add("no supported content scripts, background, action or options");
        if(!runtimeCapabilities.Contains("nativeExtensionCreation"))unsupported.Add("native extension creation runtime unavailable");
        var sourceId=ExtensionManifestIdentity.Read(manifest,manifestVersion);
        if(manifestVersion==3 && manifest.TryGetProperty("applications",out _))unsupported.Add("applications requires manifest_version 2; use browser_specific_settings");
        // The manifest bytes are verified, so a receipt naming another add-on
        // or release belongs to a different package: fail closed (D108).
        if(files.Verified && (files.Integrity!.Inventory!.SourceId!=sourceId || files.Integrity.Inventory.Release!=version))MarkTampered(files.Integrity);
        // The adapter rejects the whole configuration above this.
        if(permissions.Concat(hostPermissions).Where(ValidPattern).Distinct(StringComparer.Ordinal).Count()>256)unsupported.Add("more than 256 website patterns");
        if(files.Integrity is {Tampered:true})unsupported.Add(IntegrityFailureReason);
        lock(gate){localeCatalogs[id]=catalog;localizedManifests[id]=manifest.Clone();}
        // Extension pages (background, popup, options) are served with the policy
        // that ExtensionFrameManifestPolicy.FromManifest gives, the same function
        // as here (FF2a, FF5): a declared policy it refuses, or a Manifest V3
        // add-on with an extension page, is disabled at admission, not left to fail. An MV3
        // policy without any extension page applies to nothing and is not checked.
        var hasExtensionPage=background!=null && (background.Scripts.Length!=0 || background.Page!=null) || action?.DefaultPopup!=null || options!=null;
        if(manifestVersion==2 || hasExtensionPage)
            try{_=ExtensionFrameManifestPolicy.FromManifest(raw);}
            catch(NotSupportedException) when(manifestVersion!=2){unsupported.Add("Manifest V3 extension pages (background, popup or options) are not supported yet");}
            catch(Exception error) when(error is InvalidDataException or NotSupportedException){unsupported.Add("content_security_policy: "+error.Message.TrimEnd('.').ToLowerInvariant());}
        var webResources=ReadWebAccessibleResources(manifest,manifestVersion,unsupported);
        ValidateExternalMessaging(manifest,unsupported);
        return new(id,name,version,sourceId,false,unsupported.Distinct().ToArray(),permissions,scripts.ToArray(),background,hostPermissions,action,options,commands,OptionalPermissions:optionalPermissions,OptionalHostPermissions:optionalHosts,WebAccessibleResources:webResources){VersionWarning=ExtensionFirefoxVersion.Warning(manifest,manifestVersion)};
    }
    private static string ManifestResourceReference(PackageFiles files,string relative)
    {
        if(relative.Length>2048 || relative.Any(char.IsControl))throw new InvalidDataException("Invalid manifest resource URL.");
        var suffix=relative.IndexOfAny(['?','#']);var path=NormalizeResourcePath(suffix>=0 ? relative[..suffix] : relative);
        files.Require(path);return path+(suffix>=0 ? relative[suffix..] : "");
    }
    private static Dictionary<string,string> ManifestIcons(PackageFiles files,JsonElement value)
    {
        var result=new Dictionary<string,string>(StringComparer.Ordinal);
        if(value.ValueKind==JsonValueKind.String){result["default"]=ManifestResourceReference(files,value.GetString()!);return result;}
        if(value.ValueKind!=JsonValueKind.Object)throw new InvalidDataException("Invalid action icons.");
        foreach(var icon in value.EnumerateObject()) {
            if(result.Count>=64 || !int.TryParse(icon.Name,System.Globalization.NumberStyles.None,System.Globalization.CultureInfo.InvariantCulture,out var size) || size<=0 || size>4096 || icon.Value.ValueKind!=JsonValueKind.String)throw new InvalidDataException("Invalid action icon size/path.");
            var key=size.ToString(System.Globalization.CultureInfo.InvariantCulture);if(!result.TryAdd(key,ManifestResourceReference(files,icon.Value.GetString()!)))throw new InvalidDataException("Duplicate action icon size.");
        }
        return result;
    }
    // Control, format (such as text direction), line and paragraph separators.
    internal static bool HasHiddenCharacters(string value)
    {
        foreach(var rune in value.EnumerateRunes())
            if(Rune.GetUnicodeCategory(rune) is System.Globalization.UnicodeCategory.Control or System.Globalization.UnicodeCategory.Format
                or System.Globalization.UnicodeCategory.LineSeparator or System.Globalization.UnicodeCategory.ParagraphSeparator)return true;
        return false;
    }
    private static string[] Strings(JsonElement element,string property)
    {
        if(!element.TryGetProperty(property,out var value))return [];
        if(value.ValueKind!=JsonValueKind.Array || value.GetArrayLength()>256)throw new InvalidDataException("Invalid "+property+" array.");
        return value.EnumerateArray().Select(item=>item.ValueKind==JsonValueKind.String && item.GetString() is {Length:>0 and <=2048} text ? text : throw new InvalidDataException("Invalid "+property+" item.")).ToArray();
    }
    // Unbracketed IPv6 matches no address and the web process refuses it.
    private static bool ValidPattern(string pattern)
    {
        if(!DeclaredPattern(pattern))return false;
        if(pattern=="<all_urls>")return true;
        var start=pattern.IndexOf("://",StringComparison.Ordinal)+3;var host=pattern[start..pattern.IndexOf('/',start)];
        return !host.Contains(':') || host.StartsWith('[') && host.EndsWith(']');
    }
    // The form older versions accepted: an installed package or a saved script
    // that has such a pattern still loads, but the pattern gives no access.
    private static bool DeclaredPattern(string pattern)
    {
        if(pattern=="<all_urls>")return true;
        var split=pattern.IndexOf("://",StringComparison.Ordinal);if(split<0 || pattern[..split] is not ("http" or "https" or "*"))return false;
        var rest=pattern[(split+3)..];var slash=rest.IndexOf('/');if(slash<1)return false;var host=rest[..slash];
        return host=="*" || Uri.CheckHostName(host.StartsWith("*.",StringComparison.Ordinal) ? host[2..] : host)!=UriHostNameType.Unknown;
    }
    // Firefox permits declaring file matches while file access is disabled.
    // Retain those declarations for inspection; they grant no host/injection
    // authority. isAllowedFileSchemeAccess remains false until a real native
    // file-document grant and user-facing control are implemented.
    private static bool ValidContentDeclaration(string pattern)=>DeclaredPattern(pattern) || pattern is "file:///*" or "file://*/*";
    // Manifest/getURL resources use extension-root semantics: /js/a.js and
    // ./js/a.js refer to package/js/a.js. This is deliberately NOT the ZIP
    // entry validator: absolute or dot-prefixed ZIP members remain rejected.
    // URL callers split query/fragment first. Empty represents the package URL
    // root, not permission to read a directory or arbitrary local filesystem.
    internal static string NormalizeResourcePath(string relative)
    {
        if(relative==null || relative.Length>2048 || relative.Contains('\\') || relative.Contains(':') || relative.Any(char.IsControl) || relative.StartsWith("//",StringComparison.Ordinal))throw new InvalidDataException("Unsafe extension resource path.");
        if(relative.StartsWith('/'))relative=relative[1..];
        while(relative.StartsWith("./",StringComparison.Ordinal))relative=relative[2..];
        if(relative is "" or ".")return "";
        var parts=relative.Split('/');
        for(var index=0;index<parts.Length;index++)if(parts[index] is "." or ".." || parts[index]=="" && index!=parts.Length-1)throw new InvalidDataException("Unsafe extension resource path.");
        return relative;
    }
    private static string SafeFile(string root,string relative,long maximumBytes=MaximumFileBytes)
    {
        relative=NormalizeResourcePath(relative);if(relative.Length==0)throw new InvalidDataException("A package file is required.");
        var result=Path.GetFullPath(Path.Combine(root,relative));if(!result.StartsWith(Path.GetFullPath(root)+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("Package path escapes root.");
        if(!File.Exists(result) || new FileInfo(result).Length>maximumBytes)throw new InvalidDataException("Missing or oversized package resource: "+relative);
        for(var entry=result;!entry.Equals(Path.GetFullPath(root),StringComparison.OrdinalIgnoreCase);entry=Path.GetDirectoryName(entry)!)if((File.GetAttributes(entry)&FileAttributes.ReparsePoint)!=0)throw new InvalidDataException("Package resources cannot be links.");
        return result;
    }
    private static void ExtractPackage(string source,string target,CancellationToken cancellation=default)
    {
        if(!File.Exists(source) || new FileInfo(source).Length>MaximumPackageBytes)throw new InvalidDataException("Missing or oversized extension package.");
        using var archive=ZipFile.OpenRead(source);if(archive.Entries.Count>MaximumFiles)throw new InvalidDataException("Too many package files.");long total=0;var seen=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach(var entry in archive.Entries) {
            cancellation.ThrowIfCancellationRequested();
            var relative=entry.FullName;if(relative.EndsWith('/'))continue;
            if(relative.Contains('\\') || relative.Contains(':') || relative.StartsWith('/') || relative.Split('/').Any(part=>part is "" or "." or "..") || !seen.Add(relative) || ((entry.ExternalAttributes>>16)&0xF000)==0xA000)throw new InvalidDataException("Unsafe ZIP entry.");
            if(entry.Length>MaximumPackageEntryBytes || (total=checked(total+entry.Length))>MaximumExtractedPackageBytes)throw new InvalidDataException("Extracted package is too large.");
            var destination=Path.GetFullPath(Path.Combine(target,relative));if(!destination.StartsWith(target+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("ZIP path escapes package.");
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);using var input=entry.Open();using var output=new FileStream(destination,FileMode.CreateNew);
            var buffer=new byte[64*1024];int read;while((read=input.Read(buffer))>0){cancellation.ThrowIfCancellationRequested();if(output.Length+read>entry.Length || output.Length+read>MaximumPackageEntryBytes)throw new InvalidDataException("ZIP stream exceeds declared size.");output.Write(buffer,0,read);}
            if(output.Length!=entry.Length)throw new InvalidDataException("Invalid ZIP entry length.");
        }
    }
    private static void CopyDirectory(string source,string target)
    {
        if(target.StartsWith(source+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("Package source contains browser profile.");
        if((File.GetAttributes(source)&FileAttributes.ReparsePoint)!=0)throw new InvalidDataException("Package root cannot be a link.");
        long total=0;int count=0;var directories=new Stack<string>();directories.Push(source);
        while(directories.TryPop(out var directory))foreach(var entry in Directory.EnumerateFileSystemEntries(directory)) {
            if(++count>MaximumFiles)throw new InvalidDataException("Too many package entries.");
            var attributes=File.GetAttributes(entry);if((attributes&FileAttributes.ReparsePoint)!=0)throw new InvalidDataException("Package links are not permitted.");
            if((attributes&FileAttributes.Directory)!=0){directories.Push(entry);continue;}
            var file=new FileInfo(entry);if(file.Length>MaximumPackageEntryBytes || (total=checked(total+file.Length))>MaximumExtractedPackageBytes)throw new InvalidDataException("Package is too large.");
            var relative=Path.GetRelativePath(source,entry);if(relative.Contains(':'))throw new InvalidDataException("Unsafe resource name.");
            var destination=Path.Combine(target,relative);Directory.CreateDirectory(Path.GetDirectoryName(destination)!);File.Copy(entry,destination,false);
        }
    }
    private string PackagePath(string id)=>Path.Combine(packages,id);
    private static bool IsId(string id)=>id.Length==32 && id.All(Uri.IsHexDigit);
    // Growth stops short of the limit, so that later small changes, such as
    // turning an extension off, can always be saved.
    private const int MaximumRegistryBytes=1024*1024,RegistryReserveBytes=64*1024;
    private static readonly JsonSerializerOptions registryJson=new(){Encoder=System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping};
    private void Save(bool grows=false)
    {
        var contents=JsonSerializer.Serialize(installed.Select(value=>value with {Enabled=wantedEnabled.GetValueOrDefault(value.Id),InstallState=unsavedInstallStates.Contains(value.Id)?null:installStates.GetValueOrDefault(value.Id),ToolbarPinned=toolbarPins.GetValueOrDefault(value.Id,true),ReceiptRequired=RequiresReceipt(value.Id)?true:null}).ToArray(),registryJson);
        // Never publish a registry that this same host refuses at next launch.
        // Metadata adds escaped strings too; measure the complete UTF-8 view
        // before publication so the caller's in-memory rollback stays valid.
        if(Encoding.UTF8.GetByteCount(contents)>(grows?MaximumRegistryBytes-RegistryReserveBytes:MaximumRegistryBytes))throw new InvalidDataException("Extension registry exceeds its 1 MiB limit.");
        AtomicWrite(registry,contents);
    }
    private static void AtomicWrite(string path,string contents)
    {
        var temporary=path+"."+Guid.NewGuid().ToString("N")+".tmp";
        try{
            try {File.WriteAllText(temporary,contents);File.Move(temporary,path,true);}finally {if(File.Exists(temporary))File.Delete(temporary);}
        }catch(Exception error) when(error is IOException or UnauthorizedAccessException){
            // Callers can be extensions: the text names no profile path (H2b).
            Log.Write("Extension file not saved type="+error.GetType().Name+" hresult=0x"+error.HResult.ToString("X8"));
            const string text="Extension settings could not be saved. Try again.";
            throw error is UnauthorizedAccessException?new UnauthorizedAccessException(text):new IOException(text,error.HResult);
        }
    }
}
