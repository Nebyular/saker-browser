using System.Text.Json;
using SakerBrowser.Extensions;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace SakerBrowser;

// Saker Sync in this window: starting and stopping it, and what the window itself reads and changes for it. Never in a private window.
public sealed partial class MainWindow : ISyncWindow
{
    private SyncSession? sync;
    private SyncLive? syncLive;
    private SyncProfile? syncData;
    private SyncConnectionEvents? syncEvents;
    private BrowserProfileCatalog? syncCatalog;
    private SyncAddonFile syncAddons=new();
    private readonly CancellationTokenSource syncLifetime=new();
    // What was open last: while the window closes, its tabs go one by one, and that is no change.
    private bool syncTabsKnown;
    private IReadOnlyList<IReadOnlyList<SyncTab>>? syncTabs;
    private readonly HashSet<Guid> syncKeptTabs=[];
    // Refreshes Settings › Sync while it is open.
    private Action? syncRefresh;
    private static readonly DateTimeOffset SyncTickStart=DateTimeOffset.UtcNow.AddMilliseconds(-Environment.TickCount64);

    private static string SyncFile(ProfileStore owner)=>Path.Combine(owner.DirectoryPath,"sync.json");
    private static bool SyncIsSetUp(ProfileStore owner)=>File.Exists(SyncFile(owner));

    private async void InitializeSync()
    {
        if(sync!=null || closing || PrivateWindowSettings.Active || profile is not {} owner)return;
        SyncLog.Writer=Log.Write;SyncClient.AppVersion=SakerBrand.Version;
        try{
            var catalog=await BrowserProfileCatalog.OpenAsync(owner.DirectoryPath);var addons=syncAddons.Directory==owner.DirectoryPath?syncAddons:await SyncAddonFile.LoadAsync(owner.DirectoryPath);
            if(closing || !ReferenceEquals(profile,owner))return;
            syncCatalog=catalog;syncAddons=addons;
            var data=new SyncProfile(owner,this,tabsOnly=>{if(tabsOnly)syncLive?.TabsChanged();else syncLive?.LocalChanged();});
            var session=new SyncSession(SyncFile(owner),new DpapiSyncSecretStore(Path.Combine(owner.DirectoryPath,"sync.keys")),data){SpacesLinkedElsewhere=()=>SpacesOfOtherProfiles(owner.DirectoryPath,catalog)};
            var live=new SyncLive(session);live.Changed+=()=>DispatcherQueue.TryEnqueue(SyncChanged);
            syncData=data;sync=session;syncLive=live;
            owner.HistoryErased+=visit=>{if(session.Status.Link==null && !SyncIsSetUp(owner))return;if(visit is {} id)session.HistoryDeleted([id]);else session.HistoryCleared(DateTimeOffset.UnixEpoch,DateTimeOffset.UtcNow);};
            SharedTabsChanged+=live.LocalChanged;SharedTabKept+=id=>syncKeptTabs.Add(id);
            if(extensions is {} manager)manager.Changed+=live.LocalChanged;
            syncEvents=new(live.Reconnect);
            if(!SyncIsSetUp(owner))return;
            // A profile that could not be read was opened empty, or from an older copy. What is missing then was not deleted by the user.
            if(owner.RecoveryNotice!=null || syncAddons.Profile is {} known && known!=owner.SecureDataSnapshot.ProfileId){
                await session.StartAgain(syncLifetime.Token);
            }
            // Loads what was saved. A tab that was deleted on another device must not come back as a shared one from an old session.
            var deleted=await session.DeletedSharedTabs(syncLifetime.Token);
            // Also when that happened in an earlier run that ended before the user had seen this.
            if(session.Status is {SignedIn:true,NeedsFirstSync:true} && (owner.RecoveryNotice!=null || syncAddons.Profile!=null)){
                ShowSyncBar("Sync is paused because this profile was restored from a copy or opened empty. To continue, check the summary in Settings › Sync.","Open Sync settings",ShowSyncSettings);
            }
            for(int i=0;i<50 && !closing && !SharedTabsReady;i++)await Task.Delay(100);
            if(closing)return;
            if(SharedTabsReady && CaptureSharedTabs() is var shared && shared.Tabs.Any(tab=>deleted.Contains(tab.Id)))ApplySharedTabs(shared with{Tabs=[..shared.Tabs.Where(tab=>!deleted.Contains(tab.Id))]},deleted);
            StartSync();if(!SyncBar.IsOpen)ShowNextSyncAddon();
        }catch(Exception error) when(error is not OutOfMemoryException){
            if(closing)return;
            Log.Write("Sync could not start: "+(error is SyncException known?known.LogText:error.GetType().Name));
            if(sync?.Status.KeysUnreadable==true)ShowSyncBar("Sync has stopped, because this PC can't read its sync keys.","Open Sync settings",ShowSyncSettings);
        }
    }
    // Also while signed out: what the user changes meanwhile is noted, and sent after signing in again.
    private void StartSync()
    {
        if(closing || syncLive is not {} live || sync?.Status is not {Link.Space:not null,NeedsFirstSync:false} || profile is not {} owner)return;
        syncAddons.Remember(owner.SecureDataSnapshot.ProfileId);live.Start();SyncChanged();
    }
    private void DisposeSync()
    {
        syncLifetime.Cancel();syncEvents?.Dispose();syncEvents=null;syncLive?.Dispose();syncData?.Dispose();sync?.Dispose();
        syncLive=null;sync=null;syncData=null;syncRefresh=null;
    }
    // Notes the last changes, so that the next start sends them. The window doesn't wait long for it.
    private async Task SaveSyncBeforeCloseAsync()
    {
        if(sync is not {Status:{Link.Space:not null,NeedsFirstSync:false}} session)return;
        using var patience=CancellationTokenSource.CreateLinkedTokenSource(syncLifetime.Token);patience.CancelAfter(TimeSpan.FromSeconds(3));
        // A sync that is under way would keep Flush waiting.
        try{if(syncLive is {} live)await live.Stop().WaitAsync(patience.Token);await session.Flush(patience.Token);}catch(Exception error){Log.Write("Sync was not saved before closing: "+error.GetType().Name);}
        ResumeSyncUnlessClosed();
    }
    // The window can still stay open: a restart that fails to save, say.
    private async void ResumeSyncUnlessClosed()
    {
        while(!closing){await Task.Delay(2000);if(!closing && !windowCloseRequested){StartSync();return;}}
    }
    private void SyncChanged(){if(closing)return;syncRefresh?.Invoke();InstallSyncAddons();}

    private static IReadOnlySet<string> SpacesOfOtherProfiles(string directory,BrowserProfileCatalog catalog)
    {
        var spaces=new HashSet<string>(StringComparer.Ordinal);var selection=NativeProfileSelection.ForCurrentProfile(directory);
        foreach(var other in catalog.Entries.Where(entry=>!entry.IsCurrent)){
            try{if(SyncJson.Parse(File.ReadAllBytes(Path.Combine(selection.DirectoryFor(other.Id),"sync.json")))?["link"]?["space"]?.Text is {} space)spaces.Add(space);}
            catch(Exception error) when(error is IOException or UnauthorizedAccessException or InvalidDataException){}
        }
        return spaces;
    }

    // MARK: What the window reads and changes

    private Task<T> OnWindow<T>(Func<Task<T>> action)
    {
        var done=new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        if(!DispatcherQueue.TryEnqueue(async()=>{
            try{if(closing)throw new InvalidOperationException("The window is closing.");done.SetResult(await action());}catch(Exception error){done.SetException(error);}
        }))done.SetException(new InvalidOperationException("The window is closing."));
        return done.Task;
    }

    async Task<SyncLocalData> ISyncWindow.Add(SyncLocalData data,CancellationToken cancellation)
    {
        var manager=extensions;var addons=manager==null?null:syncAddons.Installed(manager);
        return await OnWindow(()=>{
            if(SharedTabsReady)syncTabsKnown=true;
            var shared=syncTabsKnown?CaptureSharedTabs():null;
            foreach(var tab in shared?.Tabs??[])syncKeptTabs.Remove(tab.Id);
            if(syncTabsKnown && !windowCloseRequested)syncTabs=[OrdinarySyncTabs()];
            var defaults=new InterfacePreferences();
            return Task.FromResult(data with{
                ProfileName=syncCatalog!.CurrentEntry.Name,Extensions=addons,SharedTabs=shared,KeptTabs=syncKeptTabs.ToHashSet(),Tabs=syncTabs,
                Settings=new Dictionary<string,SyncJson>([..data.Settings,..SyncValues(interfacePreferences)]),
                DefaultSettings=new Dictionary<string,SyncJson>([..data.DefaultSettings,..SyncValues(defaults)])});
        }).WaitAsync(cancellation).ConfigureAwait(false);
    }
    private static KeyValuePair<string,SyncJson>[] SyncValues(InterfacePreferences value)=>[new("privacy.httpsOnly",SyncJson.Of(value.HttpsOnly)),new("privacy.gpc",SyncJson.Of(value.GlobalPrivacyControl)),new("privacy.blockAutoplayWithSound",SyncJson.Of(!value.AutoplaySound))];
    private List<SyncTab> OrdinarySyncTabs()
    {
        var tabs=new List<SyncTab>();
        foreach(var item in BrowserTabs.TabItems.OfType<TabViewItem>()){
            if(item.Tag is EngineTab {IsExtensionHost:true} || LogicalSessionTab(item) is not {Shared:null} tab)continue;
            // A saved tab that hasn't loaded in this run was last used before it.
            var used=item.Tag is EngineTab live?SyncTickStart.AddMilliseconds(live.LastUsedTick):SyncTickStart;
            tabs.Add(new(tab.Title,tab.Url,tab.Pinned,DateTimeOffset.FromUnixTimeSeconds(used.ToUnixTimeSeconds())));
        }
        return tabs;
    }

    Task ISyncWindow.Apply(SyncLocalData before,SyncLocalData after,CancellationToken cancellation)=>OnWindow(async()=>{
        if(profile is not {} owner)throw new InvalidOperationException("The profile is closed.");
        var now=SyncValues(interfacePreferences).ToDictionary();var wanted=interfacePreferences;
        foreach(var (name,value) in after.Settings)if(now.TryGetValue(name,out var current) && !current.Equals(value) && before.Settings.GetValueOrDefault(name)?.Equals(current)==true && value.Flag is {} on)
            wanted=name switch{"privacy.httpsOnly"=>wanted with{HttpsOnly=on},"privacy.gpc"=>wanted with{GlobalPrivacyControl=on},_=>wanted with{AutoplaySound=!on}};
        await SaveInterfacePreferencesAsync(owner,wanted);
        if(after.ProfileName!=before.ProfileName && syncCatalog is {} catalog && catalog.CurrentEntry.Name==before.ProfileName){
            // Another profile here can have that name already: this one then keeps its own.
            try{await catalog.RenameCurrentAsync(after.ProfileName);}catch(Exception error) when(error is ArgumentException or InvalidOperationException or InvalidDataException){Log.Write("Sync: the profile's new name can't be used here");}
        }
        if(before.SharedTabs!=null && after.SharedTabs!=null){
            // Not while a tab is being dragged or the session is restored.
            for(int i=0;i<100 && !SharedTabsReady;i++){await Task.Delay(100,cancellation);if(closing)throw new InvalidOperationException("The window is closing.");}
            var current=CaptureSharedTabs();var tabs=SyncMerge.Shared(before.SharedTabs,after.SharedTabs,current)!;
            if(!tabs.Tabs.SequenceEqual(current.Tabs) || !tabs.Groups.SequenceEqual(current.Groups))ApplySharedTabs(tabs,after.KeptTabs,after.RenamedTabs);
        }
        if(host!=null)UpdateCommandState();
        return true;
    });

    // MARK: Names

    // The name other devices see, and the one the server is told, which it can read: that has the profile's number in place of its name.
    private (string Device,string Server) SyncDeviceNames()
    {
        var entries=syncCatalog!.Entries;int number=entries.ToList().FindIndex(entry=>entry.IsCurrent)+1;string pc=Environment.MachineName;
        static string Short(string name)=>SyncText.Clean(name,64) is {Length:>0} clean?clean:"PC";
        return entries.Count<2?(Short(pc),Short(pc)):(Short($"{pc} ({syncCatalog.CurrentEntry.Name})"),Short($"{pc} (profile {number})"));
    }
    private async Task SyncProfileRenamedAsync()
    {
        if(syncCatalog==null || profile is not {} owner)return;
        try{syncCatalog=await BrowserProfileCatalog.OpenAsync(owner.DirectoryPath);syncLive?.LocalChanged();}catch(Exception error){Log.Write("Sync: profile names: "+error.GetType().Name);}
    }

    // MARK: The bar above the page

    private Action? syncBarAction,syncBarRemove;
    private void ShowSyncBar(string text,string action,Action run,Action? remove=null)
    {
        if(closing)return;
        SyncBar.Title="Saker Sync";SyncBar.Message=text;SyncBarAction.Content=action;syncBarAction=run;syncBarRemove=remove;SyncBarRemove.Visibility=remove==null?Visibility.Collapsed:Visibility.Visible;SyncBar.IsOpen=true;
    }
    private void SyncBarActionClicked(object sender,RoutedEventArgs args){var run=syncBarAction;SyncBar.IsOpen=false;run?.Invoke();}
    private void SyncBarRemoveClicked(object sender,RoutedEventArgs args){var run=syncBarRemove;SyncBar.IsOpen=false;run?.Invoke();}
    private void SyncBarClosed(InfoBar sender,InfoBarClosedEventArgs args){syncBarAction=syncBarRemove=null;DispatcherQueue.TryEnqueue(ShowNextSyncAddon);}

    // MARK: Tabs on other devices

    private void MenuOtherDevices(object sender,RoutedEventArgs args)=>MenuAction(ShowOtherDevices);
    private async void ShowOtherDevices()
    {
        if(closing || profile==null)return;
        IReadOnlyList<SyncRemoteDevice> devices=[];
        try{if(sync is {} session && SyncIsSetUp(profile))devices=await session.OtherDevices(syncLifetime.Token).WaitAsync(TimeSpan.FromSeconds(10));}catch(Exception error){Log.Write("Tabs on other devices: "+error.GetType().Name);}
        if(closing)return;
        var list=new ListView{MaxHeight=420,IsItemClickEnabled=true,SelectionMode=ListViewSelectionMode.None};var body=Form();
        var dialog=new ContentDialog{Title="Tabs on other devices",Content=body,CloseButtonText="Close"};string? chosen=null;
        foreach(var device in devices){
            if(device.Windows.All(window=>window.Count==0))continue;
            var heading=Label(device.Name);heading.FontWeight=Microsoft.UI.Text.FontWeights.SemiBold;var updated=Label(device.Updated is {} when?"Updated "+when.ToLocalTime().ToString("g"):"");updated.Opacity=.75;
            list.Items.Add(new ListViewItem{IsHitTestVisible=false,IsTabStop=false,Margin=new Thickness(0,8,0,0),Content=new StackPanel{Children={heading,updated}}});
            int number=0;
            foreach(var window in device.Windows){
                number++;if(device.Windows.Count>1)list.Items.Add(new ListViewItem{IsHitTestVisible=false,IsTabStop=false,Content=Label("Window "+number)});
                foreach(var tab in window){
                    var title=new TextBlock{Text=tab.Title==""?tab.Url:tab.Title,TextTrimming=TextTrimming.CharacterEllipsis};var address=new TextBlock{Text=tab.Url,FontSize=12,Opacity=.75,TextTrimming=TextTrimming.CharacterEllipsis};
                    list.Items.Add(new ListViewItem{Tag=tab.Url,Content=new StackPanel{Padding=new Thickness(0,4,0,4),Children={title,address}}});
                }
            }
        }
        // With items that are containers themselves, a click gives their content.
        list.ItemClick+=(_,args)=>{if(list.Items.OfType<ListViewItem>().FirstOrDefault(item=>ReferenceEquals(item,args.ClickedItem) || ReferenceEquals(item.Content,args.ClickedItem))?.Tag is string url){chosen=url;dialog.Hide();}};
        if(list.Items.Count==0)body.Children.Add(Label(profile!=null && SyncIsSetUp(profile)?"No tabs from your other devices yet. They appear here when those devices sync.":"To see the tabs of your other devices here, set up Saker Sync: open Settings, then Sync."));
        else body.Children.Add(list);
        await ShowAppDialogAsync(dialog);if(chosen!=null && !closing)AddTab(chosen);
    }
}
