using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace SakerBrowser;

public sealed partial class MainWindow
{
    private SakerServiceClient? sakerServices;
    private GitHubUpdateClient? githubUpdates;
    private CancellationTokenSource? sakerUpdateLifetime;
    private SakerRelease? sakerUpdate;
    private string sakerUpdateStatus="Updates have not been checked yet.",sakerUpdateChannel="release";
    private string? sakerUpdateDirectory,sakerUpdateArtifact,pendingSakerUpdateRequestPath;
    // Open without write or delete sharing from its check until it has started, so
    // the copied helper cannot be replaced while pages finish closing.
    private FileStream? pendingSakerUpdateHelper;
    private string? pendingSakerUpdateRequest
    {
        get=>pendingSakerUpdateRequestPath;
        set{pendingSakerUpdateRequestPath=value;if(value==null){pendingSakerUpdateHelper?.Dispose();pendingSakerUpdateHelper=null;}}
    }
    private string sakerUpdateFailure="";
    private int sakerDownloadFailures;
    private DateTimeOffset sakerDownloadRetryUtc;
    private string? sakerProfileTransitionNotice;
    private bool sakerUpdateBusy,sakerAutomaticDownloads,sakerExplicitReleaseReturn;
    private Action? sakerUpdateUiChanged;
    private GitHubUpdateClient Updates=>githubUpdates??=new GitHubUpdateClient();
    private SakerServiceClient Services=>sakerServices??=CreateSakerFeedbackClient();

    private void InitializeSakerUpdates()
    {
        if(sakerUpdateLifetime!=null||profile==null)return;sakerUpdateLifetime=new();
        try{
            string path=Path.Combine(profile.DirectoryPath,"saker-update-preferences.json");
            if(File.Exists(path)){
                using var document=GitHubUpdateProtocol.Document(ProfileMetadataLease.Read(path,4096),4096);var value=document.RootElement;int schema=value.GetProperty("schemaVersion").GetInt32();
                if(schema==1)GitHubUpdateProtocol.Fields(value,"schemaVersion","automaticDownloads");
                else{GitHubUpdateProtocol.Need(schema==2,"Unknown update preference schema.");GitHubUpdateProtocol.Fields(value,"schemaVersion","automaticDownloads","channel");sakerUpdateChannel=GitHubUpdateProtocol.Channel(value.GetProperty("channel").GetString()??"");}
                sakerAutomaticDownloads=value.GetProperty("automaticDownloads").GetBoolean();
            }
        }catch{sakerAutomaticDownloads=false;sakerUpdateChannel="release";Log.Write("Update preferences could not be loaded; using Release notifications.");}
        _=RunSakerUpdateChecksAsync(sakerUpdateLifetime.Token);
        _=ShowSakerProfileTransitionNoticeAsync(sakerUpdateLifetime.Token);
    }
    private async Task ShowSakerProfileTransitionNoticeAsync(CancellationToken cancellation)
    {
        if(profile is not {} owner)return;
        try{
            string path=Path.Combine(owner.DirectoryPath,"saker-profile-transition-notice.json");if(!File.Exists(path))return;
            using var document=GitHubUpdateProtocol.Document(ProfileMetadataLease.Read(path,4096),4096);var value=document.RootElement;GitHubUpdateProtocol.Fields(value,"schemaVersion","choice");GitHubUpdateProtocol.Need(value.GetProperty("schemaVersion").GetInt32()==1,"Profile transition notice differs.");string choice=value.GetProperty("choice").GetString()??"";
            sakerProfileTransitionNotice=choice switch{"fresh-compatible-profile"=>"This build opened a fresh profile because no retained Release snapshot matched its engine and profile format. Your previous profile and private backup remain on this device.","retained-compatible-release-snapshot"=>"This Release opened a separate copy of the last compatible Release snapshot. Your Development profile and private backup remain on this device.","separate-development-profile-copy"=>"Development opened a separate copy of your compatible profile. The Release profile and private backup remain on this device.",_=>throw new InvalidDataException("Unknown profile transition notice.")};
            string acknowledged=Path.Combine(owner.DirectoryPath,"saker-profile-transition-ack.json");if(File.Exists(acknowledged)){
                using var ack=GitHubUpdateProtocol.Document(ProfileMetadataLease.Read(acknowledged,4096),4096);GitHubUpdateProtocol.Fields(ack.RootElement,"schemaVersion","choice");if(ack.RootElement.GetProperty("schemaVersion").GetInt32()==1&&ack.RootElement.GetProperty("choice").GetString()==choice)return;
            }
            for(int attempt=0;attempt<120;attempt++){
                await Task.Delay(500,cancellation);if(closing||windowCloseRequested||!ReferenceEquals(profile,owner))return;
                if(appDialogActive||activeScriptRequest!=null||FileExchangeOverlayActive||menuIsOpen)continue;
                await ShowAppDialogAsync(new ContentDialog{Title="Your previous profile is safe",Content=Label(sakerProfileTransitionNotice+" Backups are kept on this PC in LocalAppData/Saker/UpdateProfiles."),CloseButtonText="Continue",DefaultButton=ContentDialogButton.Close});
                if(!closing&&ReferenceEquals(profile,owner))await Task.Run(()=>ProfileMetadataLease.Replace(acknowledged,JsonSerializer.SerializeToUtf8Bytes(new{schemaVersion=1,choice})));return;
            }
        }catch(OperationCanceledException) when(cancellation.IsCancellationRequested){}catch(Exception error){Log.Write("Profile transition notice: "+error.GetType().Name);}
    }
    private async Task RunSakerUpdateChecksAsync(CancellationToken cancellation)
    {
        try{
            // Yield once so launch finishes; check on this launch, then hourly.
            await Task.Yield();
            if(await Task.Run(LastSakerUpdateFailure,cancellation) is {} failure&&!closing){sakerUpdateFailure="The last update could not be installed. "+failure;UpdateStatus(sakerUpdateStatus);StatusText.Text="The last update could not be installed. Open About Saker for details.";}
            _=RemoveOldSakerUpdateFoldersAsync(cancellation);
            while(!cancellation.IsCancellationRequested){if(!closing&&!windowCloseRequested&&!sakerUpdateBusy)await CheckSakerUpdatesAsync(cancellation);await Task.Delay(TimeSpan.FromHours(1),cancellation);}
        }catch(OperationCanceledException) when(cancellation.IsCancellationRequested){}
    }
    // Update folders belong to the user, so their contents are shown only as cleaned text.
    private static string SakerUpdatesRoot=>Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"Saker","Updates");
    private static bool SakerTransaction(string name)=>name.Length==32&&name.All(char.IsAsciiHexDigitLower);
    private static (bool Success,string Message,DateTimeOffset Recorded)? SakerUpdateResult(string directory)
    {
        try{
            var file=new FileInfo(Path.Combine(directory,"result.json"));if(!file.Exists||file.Length>16384)return null;
            using var document=GitHubUpdateProtocol.Document(File.ReadAllBytes(file.FullName),16384);var value=document.RootElement;bool success=value.GetProperty("success").GetBoolean();
            return(success,success?"":DisplayText.Clean(value.GetProperty("message").GetString(),300),file.LastWriteTimeUtc);
        }catch(Exception error) when(error is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or KeyNotFoundException or InvalidOperationException){return null;}
    }
    // The update helper runs after the browser has closed. Its last failure is shown once, at the next start.
    private static string? LastSakerUpdateFailure()
    {
        try{
            if(!Directory.Exists(SakerUpdatesRoot))return null;RejectLinkedAncestors(SakerUpdatesRoot);
            var last=Directory.GetDirectories(SakerUpdatesRoot).Where(path=>SakerTransaction(Path.GetFileName(path))).Select(path=>(Path:path,Result:SakerUpdateResult(path))).Where(item=>item.Result!=null).OrderByDescending(item=>item.Result!.Value.Recorded).FirstOrDefault();
            if(last.Result is not {Success:false} result||result.Recorded<DateTimeOffset.UtcNow.AddDays(-7))return null;
            string seen=Path.Combine(last.Path,"result-shown");if(File.Exists(seen))return null;File.WriteAllBytes(seen,[]);return result.Message;
        }catch(Exception error) when(error is IOException or UnauthorizedAccessException){return null;}
    }
    // Finished updates, and anything a failure or crash left behind for a week.
    private async Task RemoveOldSakerUpdateFoldersAsync(CancellationToken cancellation)
    {
        try{
            // A helper that has just reopened the browser may still be finishing.
            await Task.Delay(TimeSpan.FromMinutes(2),cancellation);string? current=sakerUpdateDirectory;
            await Task.Run(()=>{
                if(!Directory.Exists(SakerUpdatesRoot))return;RejectLinkedAncestors(SakerUpdatesRoot);
                foreach(string path in Directory.GetDirectories(SakerUpdatesRoot)){
                    if(!SakerTransaction(Path.GetFileName(path))||path.Equals(current,StringComparison.OrdinalIgnoreCase))continue;
                    if(SakerUpdateResult(path) is {Success:true}||Directory.GetLastWriteTimeUtc(path)<DateTime.UtcNow.AddDays(-7))DeleteSakerUpdateFolder(path);
                }
            },cancellation);
        }catch(OperationCanceledException){}catch(Exception error) when(error is IOException or UnauthorizedAccessException){Log.Write("Update folder cleanup: "+error.GetType().Name);}
    }
    private static void DeleteSakerUpdateFolder(string? path)
    {
        if(path==null)return;
        try{if(Directory.Exists(path)&&(File.GetAttributes(path)&FileAttributes.ReparsePoint)==0)Directory.Delete(path,true);}catch(Exception error) when(error is IOException or UnauthorizedAccessException){Log.Write("Update folder cleanup: "+error.GetType().Name);}
    }
    // Private profile copies made when an update changed channel or format hold
    // browsing data too. Removes those that belong to this profile's history.
    private static async Task RemoveSakerProfileBackupsAsync(string profileDirectory)
    {
        await Task.Run(()=>{
            string root=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"Saker","UpdateProfiles"),stampPath=Path.Combine(profileDirectory,GitHubProfileStamp.FileName);
            if(!Directory.Exists(root)||!File.Exists(stampPath))return;RejectLinkedAncestors(root);
            var stamp=GitHubProfileStamp.Read(ProfileMetadataLease.Read(stampPath,4096));string installation=Path.Combine(root,stamp.InstallIdentity);if(!Directory.Exists(installation))return;RejectLinkedAncestors(installation);
            foreach(string path in Directory.GetDirectories(installation)){
                string snapshot=Path.Combine(path,"snapshot.json");if(!SakerTransaction(Path.GetFileName(path))||(File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0)continue;
                // A copy without its index was interrupted and is of no use to anyone.
                if(File.Exists(snapshot))try{using var input=File.OpenRead(snapshot);using var document=JsonDocument.Parse(input);if(document.RootElement.GetProperty("lineageId").GetString()!=stamp.LineageId)continue;}
                catch(Exception error) when(error is JsonException or KeyNotFoundException or InvalidOperationException){Log.Write("Profile backup cleanup: "+error.GetType().Name);continue;}
                Directory.Delete(path,true);
            }
        });
    }
    private async Task CheckSakerUpdatesAsync(CancellationToken cancellation)
    {
        if(sakerUpdateBusy||closing||windowCloseRequested)return;sakerUpdateBusy=true;UpdateStatus("Checking for updates…");
        try{
            var release=await Updates.CheckAsync(sakerUpdateChannel,cancellation);if(closing||windowCloseRequested)return;
            if(release==null){ClearSakerUpdate();UpdateStatus("No signed update has been published for the "+ChannelLabel(sakerUpdateChannel)+" channel on GitHub yet.");return;}
            if(release.Version<=Version.Parse(SakerBrand.Version)){ClearSakerUpdate();UpdateStatus(Updates.Trust.InstalledChannel=="development"&&sakerUpdateChannel=="release"?"No newer Release is available. Use Return to Release to choose a compatible older build.":"Saker is up to date on "+ChannelLabel(sakerUpdateChannel)+".");return;}
            if(sakerUpdate==null||sakerUpdate.Tag!=release.Tag||sakerUpdate.Msi.Sha256!=release.Msi.Sha256||sakerUpdate.Legacy.Sha256!=release.Legacy.Sha256)ClearSakerUpdate();
            sakerExplicitReleaseReturn=false;sakerUpdate=release;UpdateStatus("Saker "+release.Version+" ("+ChannelLabel(release.Channel)+") is available.");
        }catch(OperationCanceledException) when(cancellation.IsCancellationRequested){}
        catch(Exception error){UpdateStatus("Could not check GitHub updates. Try again later.");Log.Write("GitHub update check: "+error.GetType().Name);}
        finally{sakerUpdateBusy=false;sakerUpdateUiChanged?.Invoke();}
        if(sakerAutomaticDownloads&&sakerUpdate!=null&&sakerUpdateArtifact==null&&DateTimeOffset.UtcNow>=sakerDownloadRetryUtc&&!closing&&!windowCloseRequested)await DownloadSakerUpdateAsync(cancellation);
    }
    private static string ChannelLabel(string channel)=>channel=="development"?"Development":"Release";
    private void ClearSakerUpdate(){if(sakerUpdateDirectory is {} unused)_=Task.Run(()=>DeleteSakerUpdateFolder(unused));sakerDownloadFailures=0;sakerDownloadRetryUtc=default;sakerUpdate=null;sakerUpdateDirectory=null;sakerUpdateArtifact=null;sakerExplicitReleaseReturn=false;}
    private void UpdateStatus(string text){sakerUpdateStatus=sakerUpdateFailure==""||text.EndsWith(sakerUpdateFailure,StringComparison.Ordinal)?text:text+"\n"+sakerUpdateFailure;if(!closing){UpdateSakerUpdateIndicator();sakerUpdateUiChanged?.Invoke();}}
    private void UpdateSakerUpdateIndicator()
    {
        bool available=sakerUpdate is {} release&&(release.Version>Version.Parse(SakerBrand.Version)||sakerExplicitReleaseReturn)&&release.ExpiresUtc>DateTimeOffset.UtcNow;
        SakerUpdateBadge.Visibility=SakerUpdateMenuItem.Visibility=available?Visibility.Visible:Visibility.Collapsed;SakerUpdateMenuItem.Text=sakerUpdateArtifact!=null?"Restart to update Saker…":"Update Saker to "+sakerUpdate?.Version+"…";
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(MenuButton,available?"Browser menu, update available":"Browser menu");ToolTipService.SetToolTip(MenuButton,available?"Browser menu — update available":"Browser menu");
    }
    private NativeProfileSelection UpdateInstallation()
    {
        if(profile==null)throw new InvalidOperationException("The browser profile is not ready.");var selected=NativeProfileSelection.ForCurrentProfile(profile.DirectoryPath);if(!selected.IsProtected)throw new InvalidOperationException("Install Saker with its installer to use built-in updates.");return selected;
    }
    private static string InstallationUpdateMode(NativeProfileSelection selection)
    {
        using var receipt=JsonDocument.Parse(File.ReadAllBytes(Path.Combine(selection.InstallationRoot!,"_development","install-receipt.json")));return receipt.RootElement.GetProperty("Version").GetInt32()==4?"msi":"legacy";
    }
    private async Task DownloadSakerUpdateAsync(CancellationToken cancellation)
    {
        if(sakerUpdateBusy||closing||windowCloseRequested||sakerUpdate is not {} release)return;sakerUpdateBusy=true;UpdateStatus("Preparing download…");string? directory=null;
        try{
            _=GitHubUpdateProtocol.IsExplicitRevert(Updates.Trust,release,Version.Parse(SakerBrand.Version),sakerExplicitReleaseReturn);var selected=UpdateInstallation();string mode=InstallationUpdateMode(selected);
            if(sakerExplicitReleaseReturn&&mode!="msi")throw new InvalidOperationException("Returning to an older Release requires the Windows Installer installation.");
            string root=SakerUpdatesRoot;Directory.CreateDirectory(root);RejectLinkedAncestors(root);directory=Path.Combine(root,Guid.NewGuid().ToString("N"));Directory.CreateDirectory(directory);
            string artifact=Path.Combine(directory,mode=="msi"?"update.msi":"update.zip");var file=mode=="msi"?release.Msi:release.Legacy;
            if(new DriveInfo(Path.GetPathRoot(directory)!).AvailableFreeSpace<file.Bytes*3+512L*1024*1024)throw new IOException("There is not enough free space to prepare this update.");await File.WriteAllBytesAsync(Path.Combine(directory,"envelope.json"),release.Envelope,cancellation);
            var progress=new Progress<double>(fraction=>{if(!closing)UpdateStatus("Downloading update… "+(int)(fraction*100)+"%");});await Updates.DownloadAsync(release,file,artifact,progress,cancellation);if(closing||windowCloseRequested)return;
            sakerUpdateDirectory=directory;sakerUpdateArtifact=artifact;sakerDownloadFailures=0;UpdateStatus(sakerAutomaticDownloads&&!sakerExplicitReleaseReturn?"The update is ready. It installs when you next close or restart Saker.":"The update is ready. Restart Saker to install it.");
        }catch(OperationCanceledException) when(cancellation.IsCancellationRequested){}
        catch(Exception error){UpdateStatus("The update could not be downloaded. "+(error is IOException or InvalidOperationException?error.Message:"Try again later."));Log.Write("GitHub update download: "+error.GetType().Name);
            // Automatic downloads wait 1, 2, 4… hours, at most a day, after repeated failures.
            sakerDownloadRetryUtc=DateTimeOffset.UtcNow+TimeSpan.FromHours(Math.Min(24,1<<Math.Min(sakerDownloadFailures++,5)))-TimeSpan.FromMinutes(5);
        }finally{if(directory!=null&&sakerUpdateDirectory!=directory){string partial=directory;await Task.Run(()=>DeleteSakerUpdateFolder(partial));}sakerUpdateBusy=false;sakerUpdateUiChanged?.Invoke();}
    }
    private async Task SaveSakerUpdatePreferenceAsync(bool automatic,string channel)
    {
        if(profile is not {} owner||sakerUpdateBusy)return;GitHubUpdateProtocol.Channel(channel);
        try{
            await Task.Run(()=>ProfileMetadataLease.Replace(Path.Combine(owner.DirectoryPath,"saker-update-preferences.json"),JsonSerializer.SerializeToUtf8Bytes(new{schemaVersion=2,automaticDownloads=automatic,channel})));if(closing||!ReferenceEquals(profile,owner))return;
            if(sakerUpdateChannel!=channel){ClearSakerUpdate();sakerUpdateChannel=channel;UpdateStatus("Update channel changed to "+ChannelLabel(channel)+". Check for updates to find its latest signed build.");}sakerAutomaticDownloads=automatic;sakerUpdateUiChanged?.Invoke();
        }catch{UpdateStatus("Your update setting couldn't be saved.");}
    }
    // Used by Settings and About; native controls retain keyboard/UIA semantics.
    private Action AddSakerUpdateSettings(StackPanel body)
    {
        var mode=new ComboBox{Header="Updates",HorizontalAlignment=HorizontalAlignment.Stretch,ItemsSource=new[]{"Tell me, and download when I ask","Download automatically, and install when I close or restart Saker"},SelectedIndex=sakerAutomaticDownloads?1:0};var channel=new ComboBox{Header="Update channel",ItemsSource=new[]{"Release (main)","Development"},SelectedIndex=sakerUpdateChannel=="development"?1:0,HorizontalAlignment=HorizontalAlignment.Stretch};
        body.Children.Add(mode);body.Children.Add(channel);body.Children.Add(Label("Either way, Saker checks GitHub when it opens and every hour. Development builds may change your profile's data. If you go back to an older Release, Saker backs up this profile, then opens a saved one that works with that version, or a new one."));bool saving=false;
        async Task Save(){if(saving||closing)return;saving=true;try{await SaveSakerUpdatePreferenceAsync(mode.SelectedIndex==1,channel.SelectedIndex==1?"development":"release");}finally{mode.SelectedIndex=sakerAutomaticDownloads?1:0;channel.SelectedIndex=sakerUpdateChannel=="development"?1:0;saving=false;}}
        mode.SelectionChanged+=async(_,_)=>await Save();channel.SelectionChanged+=async(_,_)=>await Save();return ()=>{mode.IsEnabled=channel.IsEnabled=!sakerUpdateBusy;};
    }
    private async Task<string> CreateSakerUpdateRequestAsync(bool relaunch)
    {
        if(profile==null||sakerUpdate is not {} release||sakerUpdateDirectory==null||sakerUpdateArtifact==null)throw new InvalidOperationException("No verified update is ready.");if(!File.Exists(sakerUpdateArtifact)){sakerUpdateDirectory=null;sakerUpdateArtifact=null;throw new IOException("The downloaded update is no longer there. Download it again.");}release=GitHubUpdateProtocol.Verify(Updates.Trust,release.Envelope,release.Channel,release.Tag);_=GitHubUpdateProtocol.IsExplicitRevert(Updates.Trust,release,Version.Parse(SakerBrand.Version),sakerExplicitReleaseReturn);
        var selected=UpdateInstallation();string mode=InstallationUpdateMode(selected);if(sakerExplicitReleaseReturn&&mode!="msi")throw new InvalidOperationException("Older Release return requires Windows Installer.");if(new DriveInfo(Path.GetPathRoot(sakerUpdateDirectory)!).AvailableFreeSpace<2L*1024*1024*1024)throw new IOException("Free at least 2 GB before updating.");
        RejectLinkedAncestors(sakerUpdateDirectory);
        // Every close attempt has a fresh transaction. Choosing Stay preserves
        // the previous request as evidence and permits a later normal retry.
        string handoff=Path.Combine(Path.GetDirectoryName(sakerUpdateDirectory)!,Guid.NewGuid().ToString("N"));Directory.CreateDirectory(handoff);RejectLinkedAncestors(handoff);string artifact=Path.Combine(handoff,mode=="msi"?"update.msi":"update.zip");var expectedArtifact=mode=="msi"?release.Msi:release.Legacy;
        using(var input=new FileStream(sakerUpdateArtifact,FileMode.Open,FileAccess.Read,FileShare.Read)){
            if(input.Length!=expectedArtifact.Bytes||Convert.ToHexStringLower(SHA256.HashData(input))!=expectedArtifact.Sha256)throw new IOException("Prepared update bytes differ.");input.Position=0;using var output=new FileStream(artifact,FileMode.CreateNew,FileAccess.Write,FileShare.None);await input.CopyToAsync(output);output.Flush(true);
        }
        await File.WriteAllBytesAsync(Path.Combine(handoff,"envelope.json"),release.Envelope);string copied=Path.Combine(handoff,"SakerUpdateHelper.exe");
        // The protected receipt authenticates this source; the detached copy
        // repeats the check. CreateNew never replaces an earlier handoff.
        using(var input=new FileStream(Path.Combine(AppContext.BaseDirectory,"Assets","UpdateHelper","SakerUpdateHelper.exe"),FileMode.Open,FileAccess.Read,FileShare.Read)){
            string expected=Convert.ToHexStringLower(SHA256.HashData(input));input.Position=0;using(var output=new FileStream(copied,FileMode.CreateNew,FileAccess.Write,FileShare.None)){await input.CopyToAsync(output);output.Flush(true);}
            pendingSakerUpdateHelper?.Dispose();pendingSakerUpdateHelper=new FileStream(copied,FileMode.Open,FileAccess.Read,FileShare.Read);if(Convert.ToHexStringLower(SHA256.HashData(pendingSakerUpdateHelper))!=expected)throw new IOException("Update helper verification failed.");
        }
        string request=Path.Combine(handoff,"request.json");using var self=Process.GetCurrentProcess();byte[] bytes=JsonSerializer.SerializeToUtf8Bytes(new{schemaVersion=2,parentPid=Environment.ProcessId,parentStartUtcTicks=self.StartTime.ToUniversalTime().Ticks,installationRoot=selected.InstallationRoot,installIdentity=selected.InstallIdentity,profileId=selected.CurrentId==NativeProfileSelection.DefaultId?null:selected.CurrentId,mode,transactionId=Path.GetFileName(handoff),envelopePath=Path.Combine(handoff,"envelope.json"),artifactPath=artifact,channel=release.Channel,tag=release.Tag,explicitReleaseReturn=sakerExplicitReleaseReturn,relaunch});using(var output=new FileStream(request,FileMode.CreateNew,FileAccess.Write,FileShare.Read)){await output.WriteAsync(bytes);output.Flush(true);}return request;
    }
    private async Task PrepareSakerUpdateRestartAsync()
    {
        if(closing||windowCloseRequested||appDialogActive||sakerUpdateBusy||browserRestartPreparing||pendingBrowserRestart!=null||profile==null||sakerUpdateDirectory==null||sakerUpdateArtifact==null)return;browserRestartPreparing=true;
        try{sakerUpdateFailure="";pendingSakerUpdateRequest=await CreateSakerUpdateRequestAsync(true);SaveSessionSnapshot();await profile.FlushAsync();if(closing||windowCloseRequested)return;StatusText.Text="Restarting to update once your pages are ready to close…";RequestWindowClose();}
        catch(Exception error){pendingSakerUpdateRequest=null;UpdateStatus("The update could not start: "+error.Message);StatusText.Text=sakerUpdateStatus;}finally{browserRestartPreparing=false;}
    }
    // Called after page/extension close negotiation. The common close path
    // still flushes/drains/disposes before the detached helper copies data.
    private async Task PrepareAutomaticSakerCloseAsync()
    {
        await SaveSyncBeforeCloseAsync();
        if(!sakerAutomaticDownloads||sakerExplicitReleaseReturn||sakerUpdateBusy||pendingSakerUpdateRequest!=null||sakerUpdateArtifact==null||profile is not {} owner)return;if(pendingBrowserRestart!=null&&!NativeProfileSelection.Same(pendingBrowserRestart.Launch.ProfileDirectory,owner.DirectoryPath))return;
        try{pendingSakerUpdateRequest=await CreateSakerUpdateRequestAsync(pendingBrowserRestart!=null);pendingBrowserRestart=null;}catch(Exception error){pendingSakerUpdateRequest=null;Log.Write("Automatic update deferred: "+error.GetType().Name);}
    }
    private void CompletePendingSakerUpdate()
    {
        var request=pendingSakerUpdateRequest;var helper=pendingSakerUpdateHelper;pendingSakerUpdateHelper=null;pendingSakerUpdateRequest=null;if(request==null||!closing||profile!=null||host!=null){helper?.Dispose();return;}
        try{
            // Compare the held copy with the installed helper once more, right before it starts.
            using(var installed=new FileStream(Path.Combine(AppContext.BaseDirectory,"Assets","UpdateHelper","SakerUpdateHelper.exe"),FileMode.Open,FileAccess.Read,FileShare.Read)){
                if(helper==null)throw new IOException("Update helper is not held.");helper.Position=0;if(!SHA256.HashData(helper).AsSpan().SequenceEqual(SHA256.HashData(installed)))throw new IOException("Update helper changed before it started.");
            }
            // Keep this exact process alive until the detached helper has opened
            // and authenticated it. Otherwise cold helper startup can race our
            // final exit and lose the normal-exit proof. No profile/engine lives
            // during this bounded, final cleanup handshake.
            string transaction=Path.GetFileName(Path.GetDirectoryName(request)!);using var ready=new EventWaitHandle(false,EventResetMode.ManualReset,"Local\\SakerUpdateParent-"+transaction,out bool created);if(!created)throw new IOException("Update parent handshake already exists.");
            var start=new ProcessStartInfo(Path.Combine(Path.GetDirectoryName(request)!,"SakerUpdateHelper.exe")){UseShellExecute=false,CreateNoWindow=true,WorkingDirectory=Environment.SystemDirectory};start.ArgumentList.Add("--request");start.ArgumentList.Add(request);using var child=Process.Start(start)??throw new IOException("Update helper could not start.");if(!ready.WaitOne(TimeSpan.FromSeconds(10)))Log.Write("Update helper did not authenticate the parent before the cleanup deadline; update is deferred.");
        }catch(Exception error){Log.Write("Update helper launch: "+error.GetType().Name);}finally{helper?.Dispose();}
    }
    private async Task ReturnToSakerReleaseAsync()
    {
        if(closing||windowCloseRequested||appDialogActive||sakerUpdateBusy)return;sakerUpdateBusy=true;UpdateStatus("Finding the latest signed Release…");SakerRelease? target=null;
        try{if(Updates.Trust.InstalledChannel!="development")return;target=await Updates.CheckAsync("release",sakerUpdateLifetime?.Token??CancellationToken.None);}catch(Exception error){UpdateStatus("Could not find a signed Release. Try again later.");Log.Write("Release return lookup: "+error.GetType().Name);}finally{sakerUpdateBusy=false;sakerUpdateUiChanged?.Invoke();}
        if(closing||windowCloseRequested||target==null){if(target==null)UpdateStatus("No signed update has been published for the Release channel on GitHub yet.");return;}if(target.Version>Version.Parse(SakerBrand.Version)){UpdateStatus("A newer Release is available. Select Release and check for updates.");return;}
        var confirmation=new ContentDialog{Title="Return to Saker "+target.Version+" Release?",Content=Label("After your pages close, Saker backs up this profile, without its caches. The older version opens a saved copy of your Release profile only if the web engine and profile format match exactly. Otherwise it opens a new, empty profile. Your Development profile isn't changed. Backups include your browsing data and stay on this PC. Windows may ask you to approve the installer."),PrimaryButtonText="Back up and return",CloseButtonText="Cancel",DefaultButton=ContentDialogButton.Close};
        if(await ShowAppDialogAsync(confirmation)!=ContentDialogResult.Primary||closing||windowCloseRequested)return;ClearSakerUpdate();sakerExplicitReleaseReturn=true;sakerUpdate=target;await DownloadSakerUpdateAsync(sakerUpdateLifetime?.Token??CancellationToken.None);if(sakerUpdateArtifact!=null)await PrepareSakerUpdateRestartAsync();
    }
    private async Task<FeedbackSendResult> SendSakerFeedbackAsync(FeedbackSubmission submission,CancellationToken cancellation)
    {
        try{return await Services.SendAsync(submission,cancellation);}catch(OperationCanceledException) when(cancellation.IsCancellationRequested){throw;}catch(Exception error){Log.Write("Feedback send: "+error.GetType().Name);return new(false,"Feedback could not be sent. Check the optional development feedback settings. Your draft is still here.");}
    }
    private static void RejectLinkedAncestors(string path){for(var entry=new DirectoryInfo(Path.GetFullPath(path));entry!=null;entry=entry.Parent)if((entry.Attributes&FileAttributes.ReparsePoint)!=0)throw new IOException("The update folder must not use linked directories.");}
    private void DisposeSakerUpdates(){sakerUpdateUiChanged=null;sakerUpdateLifetime?.Cancel();sakerUpdateLifetime?.Dispose();sakerUpdateLifetime=null;githubUpdates?.Dispose();githubUpdates=null;sakerServices?.Dispose();sakerServices=null;}
    private void MenuSakerFeedback(object sender,RoutedEventArgs args)=>MenuAction(ShowSakerFeedback);
    private async void ShowSakerAbout()
    {
        if(closing||windowCloseRequested)return;var body=new StackPanel{Spacing=16,MinWidth=320,MaxWidth=540};body.Children.Add(SakerBrand.CreateAboutHeader());body.Children.Add(Label("A WebKit browser. Early alpha."));body.Children.Add(Label("Licensed under the GNU General Public License, version 3."));var licences=new Button{Content="Licences…"};body.Children.Add(licences);if(sakerProfileTransitionNotice!=null)body.Children.Add(Label(sakerProfileTransitionNotice));var status=Label(sakerUpdateStatus);body.Children.Add(status);Microsoft.UI.Xaml.Automation.AutomationProperties.SetLiveSetting(status,Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        var notes=Label(sakerUpdate?.Notes??"");body.Children.Add(notes);var progress=new ProgressRing{Width=24,Height=24,HorizontalAlignment=HorizontalAlignment.Left};body.Children.Add(progress);var row=new StackPanel{Orientation=Orientation.Horizontal,Spacing=8};var check=new Button{Content="Check for updates"};var download=new Button{Content="Download update"};var install=new Button{Content="Restart to update"};row.Children.Add(check);row.Children.Add(download);row.Children.Add(install);body.Children.Add(row);
        var settingsRefresh=AddSakerUpdateSettings(body);var revert=new Button{Content="Return to Release…"};body.Children.Add(revert);body.Children.Add(Label("Update source: github.com/"+GitHubUpdateProtocol.Repository));var feedback=new Button{Content="Report a bug or suggest a feature"};body.Children.Add(feedback);bool restart=false,sendFeedback=false,returnToRelease=false,showLicences=false;var dialog=new ContentDialog{Title="About Saker",Content=new ScrollViewer{Content=body,MaxHeight=640,VerticalScrollBarVisibility=ScrollBarVisibility.Auto},CloseButtonText="Close",DefaultButton=ContentDialogButton.Close};
        void Refresh(){status.Text=sakerUpdateStatus;notes.Text=sakerUpdate?.Notes??"";progress.IsActive=sakerUpdateBusy;progress.Visibility=sakerUpdateBusy?Visibility.Visible:Visibility.Collapsed;check.IsEnabled=!sakerUpdateBusy;download.Visibility=sakerUpdate!=null&&sakerUpdateArtifact==null?Visibility.Visible:Visibility.Collapsed;download.IsEnabled=!sakerUpdateBusy;install.Visibility=sakerUpdateArtifact!=null?Visibility.Visible:Visibility.Collapsed;install.IsEnabled=!sakerUpdateBusy;settingsRefresh();bool development=false;try{development=Updates.Trust.InstalledChannel=="development";}catch{}revert.Visibility=development?Visibility.Visible:Visibility.Collapsed;revert.IsEnabled=!sakerUpdateBusy;}
        sakerUpdateUiChanged=Refresh;Refresh();check.Click+=async(_,_)=>await CheckSakerUpdatesAsync(sakerUpdateLifetime?.Token??CancellationToken.None);download.Click+=async(_,_)=>await DownloadSakerUpdateAsync(sakerUpdateLifetime?.Token??CancellationToken.None);install.Click+=(_,_)=>{restart=true;dialog.Hide();};feedback.Click+=(_,_)=>{sendFeedback=true;dialog.Hide();};licences.Click+=(_,_)=>{showLicences=true;dialog.Hide();};revert.Click+=(_,_)=>{returnToRelease=true;dialog.Hide();};try{await ShowAppDialogAsync(dialog);}finally{sakerUpdateUiChanged=null;}if(restart)await PrepareSakerUpdateRestartAsync();else if(returnToRelease)await ReturnToSakerReleaseAsync();else if(sendFeedback)ShowSakerFeedback();else if(showLicences)ShowLicences();
    }
}
