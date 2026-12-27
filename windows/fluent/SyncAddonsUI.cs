using System.IO.Compression;
using System.Text.Json;
using SakerBrowser.Extensions;
using Microsoft.UI.Xaml;

namespace SakerBrowser;

// Beside sync.json: which add-ons here came from addons.mozilla.org, and what was tried.
internal sealed class SyncAddonFile
{
    private sealed record Known(string Name,string[] Permissions);
    private sealed class Content{public Guid? Profile {get;set;}public Dictionary<string,Known> Known {get;set;}=[];public Dictionary<string,SyncAddonTry> Tries {get;set;}=[];
        // Installed by sync and off until it can start without closing the user's pages. False while it is being installed.
        public Dictionary<string,bool> Waiting {get;set;}=[];}
    private readonly object gate=new();private Content content=new();private string? path;private Task writing=Task.CompletedTask;
    private readonly Dictionary<InstalledExtension,string[]> asked=new(ReferenceEqualityComparer.Instance);

    internal static async Task<SyncAddonFile> LoadAsync(string directory)
    {
        var file=new SyncAddonFile{path=Path.Combine(directory,"sync-addons.json")};
        try{if(File.Exists(file.path) && new FileInfo(file.path).Length<4*1024*1024)file.content=JsonSerializer.Deserialize<Content>(await File.ReadAllBytesAsync(file.path))??new();}
        catch(Exception error) when(error is JsonException or IOException or UnauthorizedAccessException){Log.Write("Sync add-on notes unavailable: "+error.GetType().Name);}
        return file;
    }
    private void Save()
    {
        if(path is not {} file)return;var bytes=JsonSerializer.SerializeToUtf8Bytes(content);
        writing=writing.ContinueWith(async _=>{try{await ProfileSideFile.WriteAsync(file,bytes);}catch(Exception error){Log.Write("Sync add-on notes not saved: "+error.GetType().Name);}},TaskScheduler.Default).Unwrap();
    }
    // The profile this file is about. A profile that had to be opened empty is another one.
    internal Guid? Profile {get{lock(gate)return content.Profile;}}
    internal void Remember(Guid profile){lock(gate){if(content.Profile==profile)return;content.Profile=profile;Save();}}
    internal SyncAddonTry? Tried(string id){lock(gate)return content.Tries.GetValueOrDefault(id);}
    internal void NoteTry(string id,SyncAddonTry? result){lock(gate){if(result==null)content.Tries.Remove(id);else content.Tries[id]=result;Save();}}
    internal string? Directory=>Path.GetDirectoryName(path);
    // Before it is installed, and on disk by then: until it runs it isn't part of this device's list. Being off, or removed again after a
    // failure, would look like the user's choice.
    internal Task Installing(string id){lock(gate){content.Waiting[id]=false;Save();return writing;}}
    internal void Installed(string id){lock(gate){content.Waiting[id]=true;Save();}}
    // No longer waiting: it was turned on, removed, or never installed.
    internal void NotWaiting(string id){lock(gate)if(content.Waiting.Remove(id))Save();}
    internal bool IsWaiting(string id){lock(gate)return content.Waiting.ContainsKey(id);}
    // Saker stopped while it was installing one: that one is here now, or never was.
    internal void Settle(ExtensionManager manager)
    {
        lock(gate){
            var unsure=content.Waiting.Where(entry=>!entry.Value).Select(entry=>entry.Key).ToArray();if(unsure.Length==0)return;
            foreach(var id in unsure)if(manager.Installed.Any(value=>value.SourceId==id))content.Waiting[id]=true;else content.Waiting.Remove(id);
            Save();
        }
    }
    // The ones that are waiting to start. `removed`: the user removed them before they did.
    internal IReadOnlyList<InstalledExtension> Waiting(ExtensionManager manager,out IReadOnlyList<string> removed)
    {
        lock(gate){
            var here=manager.Installed;removed=[..content.Waiting.Where(entry=>entry.Value && here.All(value=>value.SourceId!=entry.Key)).Select(entry=>entry.Key)];
            return [..here.Where(value=>!value.Enabled && content.Waiting.ContainsKey(value.SourceId))];
        }
    }

    // What a package asks for in the manifest's own text. The review on Windows doesn't show these, so nobody has approved them here.
    private static bool Reviewed(string permission)=>!(permission.StartsWith("omnibox:",StringComparison.Ordinal)||permission.StartsWith("data:",StringComparison.Ordinal)||permission is "devtools_page" or "chrome_settings_overrides" or "chrome_url_overrides");

    // Every add-on from addons.mozilla.org, also one that is off or whose files can't be checked now.
    internal IReadOnlyList<SyncExtension> Installed(ExtensionManager manager)
    {
        var result=new List<SyncExtension>();
        lock(gate){
            bool changed=false;var here=manager.Installed;
            foreach(var entry in here){
                if(!SyncText.ValidFirefoxId(entry.SourceId))continue;
                if(content.Waiting.ContainsKey(entry.SourceId)){if(!entry.Enabled)continue;content.Waiting.Remove(entry.SourceId);changed=true;}
                if(manager.FromVerifiedStore(entry.Id)){
                    if(!asked.TryGetValue(entry,out var permissions)){
                        if(SyncAddonInstaller.Manifest(System.Text.Encoding.UTF8.GetBytes(manager.ReadManifestText(entry.Id))) is not {} manifest)permissions=content.Known.GetValueOrDefault(entry.SourceId)?.Permissions;
                        else permissions=[..SyncExtensionOffer.Required(manifest).Where(Reviewed)];
                        if(permissions==null)continue;
                        asked[entry]=permissions;
                    }
                    if(!content.Known.TryGetValue(entry.SourceId,out var known) || known.Name!=entry.Name || !known.Permissions.SequenceEqual(permissions)){content.Known[entry.SourceId]=new(entry.Name,permissions);changed=true;}
                }else if(!content.Known.ContainsKey(entry.SourceId))continue;
                var noted=content.Known[entry.SourceId];result.Add(new(entry.SourceId,noted.Name,entry.Enabled,noted.Permissions));
            }
            foreach(var gone in asked.Keys.Where(entry=>!here.Contains(entry,ReferenceEqualityComparer.Instance)).ToArray())asked.Remove(gone);
            foreach(var gone in content.Known.Keys.Where(id=>here.All(entry=>entry.SourceId!=id)).ToArray()){content.Known.Remove(gone);changed=true;}
            if(changed)Save();
        }
        return result;
    }
}

// `Version`: the package that asks for too much, or (`Unsupported`) needs what this version of Saker lacks. It isn't downloaded for nothing again.
internal sealed class SyncAddonRefused(string message,string? version=null,bool unsupported=false):Exception(message){internal string? Version {get;}=version;internal bool Unsupported {get;}=unsupported;}
// The user turned installing or sync off, or the add-on isn't offered any more. Nothing went wrong.
internal sealed class SyncAddonStopped():Exception("Not installed.");

// One add-on from addons.mozilla.org, with the store page's download and checks. In place of the review, it may ask for no more than was
// approved on the other device.
internal static class SyncAddonInstaller
{
    private const string AsksMore="It now asks for more than you allowed on your other device.";

    // Installs it turned off: turning on an extension stops all others in open pages until the change is applied. `refused`: what was refused
    // before and still would be. `commit` is called on the caller's thread right before the installation, and may stop it.
    internal static async Task<InstalledExtension> InstallAsync(ExtensionManager manager,SyncExtensionOffer offer,SyncAddonTry? refused,Func<Task> commit,CancellationToken cancellation)
    {
        var (listing,version)=await ExtensionStoreService.FindAsync(offer.Id,cancellation);
        if(refused?.Version==version)throw new SyncAddonRefused(refused.Reason,version,refused.Saker!=null);
        using var package=await ExtensionStoreService.DownloadAsync(listing,cancellation);
        if(package.SourceId!=offer.Id)throw new SyncAddonRefused("The package is not the expected extension.");
        var inspected=await Task.Run(()=>{
            var found=manager.InspectPackage(package.PackagePath,cancellation);
            if(!offer.Covers(SyncExtensionOffer.Required(PackageManifest(package.PackagePath))))throw new SyncAddonRefused(AsksMore,package.Version);
            return found;
        },cancellation);
        if(inspected.SourceId!=package.SourceId || inspected.Version!=package.Version)throw new SyncAddonRefused("The package is not the expected extension.");
        if(inspected.Unsupported.Length!=0)throw new SyncAddonRefused("It needs browser features that Saker for Windows doesn't have yet.",package.Version,true);
        cancellation.ThrowIfCancellationRequested();await commit();
        return await Task.Run(()=>{
            if(manager.Installed.Any(entry=>entry.SourceId==offer.Id))throw new SyncAddonRefused("It was installed here in the meantime.");
            package.VerifyForInstall();var entry=manager.InstallFromStore(package);
            try{
                // Never keep a package that isn't the one just checked.
                if(!ExtensionManager.SameReviewedAccess(inspected,entry) || entry.Unsupported.Length!=0 || Manifest(System.Text.Encoding.UTF8.GetBytes(manager.ReadManifestText(entry.Id))) is not {} manifest || !offer.Covers(SyncExtensionOffer.Required(manifest)))
                    throw new SyncAddonRefused("The installed package did not match the one that was checked.");
                return entry;
            }catch{manager.Uninstall(entry.Id);throw;}
        });
    }
    internal static SyncJson? Manifest(ReadOnlySpan<byte> text)=>SyncJson.Parse(text.StartsWith("\uFEFF"u8)?text[3..]:text);
    private static SyncJson PackageManifest(string path)
    {
        using var archive=ZipFile.OpenRead(path);var entries=archive.Entries.Where(entry=>entry.FullName=="manifest.json").ToArray();
        if(entries.Length!=1 || entries[0].Length>1024*1024)throw new InvalidDataException("The package is not the expected extension.");
        using var input=entries[0].Open();var bytes=new byte[entries[0].Length];input.ReadExactly(bytes);
        return Manifest(bytes)??throw new InvalidDataException("The extension's manifest can't be read.");
    }
}

// Add-ons the user has on another device, installed here from addons.mozilla.org without asking again, when they ask for no more than was
// approved there. The same download, checks and installation as from the store page; only the review is replaced by that comparison.
public sealed partial class MainWindow
{
    private bool syncInstalling;
    private readonly Queue<(string SourceId,string Name)> syncInstalled=new();
    private CancellationTokenSource? syncAddonDownload;private string? syncAddonRemoved;

    private async void InstallSyncAddons()
    {
        if(syncInstalling || syncLive?.Syncing!=false || closing || windowCloseRequested || extensionStoreBusy || extensions is not {} manager || sync is not {Status:{Link:{Space:not null,InstallExtensions:true},NeedsFirstSync:false,SignedIn:true}} session)return;
        syncInstalling=true;
        try{
            if(syncAddons.Waiting(manager,out var removed).Count!=0)await StartWaitingSyncAddonsAsync(manager);
            if(removed.Count!=0){
                // Removed before it ran, so nothing else says that the user doesn't want it here.
                var known=await session.Offers(syncLifetime.Token);
                foreach(var id in removed){if(known.FirstOrDefault(offer=>offer.Id==id) is {} unwanted)session.Dismiss(unwanted);syncAddons.NotWaiting(id);}
                syncLive?.LocalChanged();
            }
            while(!closing && !windowCloseRequested && !extensionStoreBusy && session.Status.Link?.InstallExtensions==true){
                var offers=await session.Offers(syncLifetime.Token);
                var next=offers.FirstOrDefault(offer=>offer.Permissions!=null && SyncText.ValidFirefoxId(offer.Id) && manager.Installed.All(entry=>entry.SourceId!=offer.Id)
                    && SyncAddonTry.Due(syncAddons.Tried(offer.Id),offer,DateTimeOffset.UtcNow,SakerBrand.Version));
                if(next==null || closing || windowCloseRequested || extensionStoreBusy)return;
                var before=syncAddons.Tried(next.Id);
                // Noted first: an add-on that stops Saker must not be tried again at every start.
                syncAddons.NoteTry(next.Id,new(DateTimeOffset.UtcNow,null,"Saker was closed while installing it."));
                try{
                    var name=await InstallSyncAddonAsync(session,manager,next,before?.StillRefuses(next,SakerBrand.Version)==true?before:null);
                    syncAddons.NoteTry(next.Id,null);await StartWaitingSyncAddonsAsync(manager);
                    syncInstalled.Enqueue((next.Id,name));if(!SyncBar.IsOpen)ShowNextSyncAddon();
                }catch(SyncAddonStopped){syncAddons.NoteTry(next.Id,before);return;}
                catch(Exception error) when(error is not OutOfMemoryException){
                    if(closing)return;
                    Log.Write("Sync add-on not installed: "+error.GetType().Name);
                    var refused=error as SyncAddonRefused;
                    syncAddons.NoteTry(next.Id,new(DateTimeOffset.UtcNow,refused?.Version,refused!=null || error is InvalidDataException or NotSupportedException?error.Message:"It could not be downloaded from addons.mozilla.org.",
                        refused is {Version:not null,Unsupported:false}?next.Permissions:null,refused?.Unsupported==true?SakerBrand.Version:null));
                }
                syncRefresh?.Invoke();
            }
        }catch(Exception error){if(!closing)Log.Write("Sync add-ons: "+(error is SyncException known?known.LogText:error.GetType().Name));}
        finally{syncInstalling=false;}
    }

    private async Task<string> InstallSyncAddonAsync(SyncSession session,ExtensionManager manager,SyncExtensionOffer offer,SyncAddonTry? refused)
    {
        using var lifetime=CancellationTokenSource.CreateLinkedTokenSource(syncLifetime.Token);var space=session.Status.Link?.Space;bool installed=false;syncAddonDownload=lifetime;
        // What allowed this may have changed while it was downloaded.
        async Task Commit()
        {
            await syncAddons.Installing(offer.Id);var offers=await session.Offers(lifetime.Token);
            if(lifetime.IsCancellationRequested || closing || windowCloseRequested || session.Status is not {SignedIn:true,Link:{InstallExtensions:true} link} || link.Space!=space
                || !offers.Any(now=>now.Id==offer.Id && now.Permissions!=null && now.Permissions.SequenceEqual(offer.Permissions!)))throw new SyncAddonStopped();
            // From here on the window waits, as for an installation the user confirmed.
            extensionStoreCommitting=true;
        }
        extensionStoreBusy=true;extensionStoreCancellation=lifetime;extensionStoreSourceCurrent=()=>!closing && !windowCloseRequested;RefreshExtensionStoreState();
        try{
            var entry=await SyncAddonInstaller.InstallAsync(manager,offer,refused,Commit,lifetime.Token);installed=true;syncAddons.Installed(offer.Id);return ExtensionDisplayName(entry.Name);
        }catch(Exception error) when(error is not SyncAddonStopped && lifetime.IsCancellationRequested){throw new SyncAddonStopped();}
        finally{
            extensionStoreCommitting=false;syncAddonDownload=null;if(!installed)syncAddons.NotWaiting(offer.Id);
            if(ReferenceEquals(extensionStoreCancellation,lifetime)){extensionStoreCancellation=null;extensionStoreSourceCurrent=null;extensionStoreBusy=false;}
            RefreshExtensionStoreState();
        }
    }

    // Installing or sync itself was turned off.
    private void StopSyncAddons(){if(!extensionStoreCommitting)syncAddonDownload?.Cancel();}

    // At the start, before the first page. Every page created from then on has them.
    private async Task StartSyncAddonsAtStartupAsync()
    {
        if(PrivateWindowSettings.Active || profile is not {} owner || extensions is not {} manager || !SyncIsSetUp(owner))return;
        try{
            var addons=await SyncAddonFile.LoadAsync(owner.DirectoryPath);
            if(closing || windowCloseRequested || !ReferenceEquals(profile,owner))return;
            syncAddons=addons;addons.Settle(manager);
            if(host is {SupportsNativeExtensionCreation:true,ExtensionCreationState:NativeCreationState.Ready} && BrowserTabs.TabItems.Count==0)
                foreach(var entry in TurnOnSyncAddons(manager))syncInstalled.Enqueue((entry.SourceId,ExtensionDisplayName(entry.Name)));
        }catch(Exception error) when(error is not OutOfMemoryException){Log.Write("Sync add-ons at startup: "+error.GetType().Name);}
    }
    private List<InstalledExtension> TurnOnSyncAddons(ExtensionManager manager)
    {
        var started=new List<InstalledExtension>();
        foreach(var entry in syncAddons.Waiting(manager,out _)){
            // One that can't be turned on, such as one whose files were changed, stays off and doesn't hold up the others.
            try{manager.SetEnabled(entry.Id,true);syncAddons.NotWaiting(entry.SourceId);started.Add(entry);}catch(Exception error) when(error is not OutOfMemoryException){Log.Write("Sync add-on not started: "+error.GetType().Name);}
        }
        return started;
    }
    // While it runs: only when no page is loaded, since open pages have to close for it. Otherwise the bar offers it, or the next start does it.
    private async Task StartWaitingSyncAddonsAsync(ExtensionManager manager)
    {
        if(host is not {ExtensionCreationState:NativeCreationState.Ready} owner || !NoPageToLose(owner) || TurnOnSyncAddons(manager).Count==0)return;
        // Other extensions' own pages, and an empty tab, are told first.
        for(int i=0;i<100 && !closing && owner.ExtensionCreationState==NativeCreationState.Retiring;i++)await Task.Delay(50);
        if(!closing && !windowCloseRequested && owner.ExtensionCreationState==NativeCreationState.RecreateRequired && NoPageToLose(owner))ApplyExtensionChanges(automatic:true);
    }
    private void ApplySyncAddons()
    {
        if(closing || windowCloseRequested || host is not {} owner || extensions is not {} manager)return;
        // Without any page the change is applied at once; asking again would restart Saker.
        TurnOnSyncAddons(manager);if(owner.ExtensionCreationState!=NativeCreationState.Ready)ApplyExtensionChanges();
        syncLive?.LocalChanged();
    }

    private void ShowNextSyncAddon()
    {
        if(closing || SyncBar.IsOpen)return;
        // One that was running: new tabs wait until its removal is applied.
        var removed=syncAddonRemoved;syncAddonRemoved=null;
        if(removed!=null && ExtensionChangesHoldTabs){
            ShowSyncBar(removed+" was removed. You can open new tabs again once you apply the change, which reloads your open pages.","Apply changes",()=>{if(ExtensionChangesHoldTabs)ApplyExtensionChanges();});
            return;
        }
        while(syncInstalled.TryDequeue(out var added)){
            if(extensions is not {} manager)return;if(manager.Installed.All(entry=>entry.SourceId!=added.SourceId))continue;
            // Also when it was turned on and a page was opened before that could be applied.
            bool waits=syncAddons.IsWaiting(added.SourceId) && manager.Installed.Any(entry=>entry.SourceId==added.SourceId && !entry.Enabled) || host?.ExtensionCreationState is NativeCreationState.Retiring or NativeCreationState.RecreateRequired;
            ShowSyncBar(added.Name+(waits?" was added from your other device. It starts when you apply the change, which reloads your open pages, or the next time you open Saker.":" was added from your other device."),
                waits?"Apply changes":"Show extensions",waits?ApplySyncAddons:ShowExtensions,()=>{
                try{if(manager.Installed.FirstOrDefault(entry=>entry.SourceId==added.SourceId) is {} entry){manager.Uninstall(entry.Id,true);syncAddonRemoved=added.Name;if(!SyncBar.IsOpen)DispatcherQueue.TryEnqueue(ShowNextSyncAddon);}}
                catch(Exception error){Log.Write("Sync add-on removal: "+error.GetType().Name);StatusText.Text="The extension could not be removed. Try again in Extensions.";}
            });
            return;
        }
    }
}
