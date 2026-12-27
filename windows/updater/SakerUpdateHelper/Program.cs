using System.Diagnostics;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Nodes;
using SakerBrowser;

internal static class Program
{
    internal sealed record Request(int ParentPid,long ParentStartUtcTicks,string Root,string Identity,string? Profile,string Mode,string Cache,string Envelope,string Artifact,string Channel,string Tag,bool ExplicitReleaseReturn,bool Relaunch);
    private static string? resultPath;
    private static bool updateStarted;
    static async Task<int> Main(string[] args)
    {
        if(ElevatedInstall.Handles(args))return ElevatedInstall.Execute(args);
        Paths.DirectoryLease? cacheLease=null;Request? request=null;bool parentExited=false,mayBeInstalled=false;
        try{
            Protocol.Need(OperatingSystem.IsWindows()&&System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture==System.Runtime.InteropServices.Architecture.X64,"Windows x64 helper required");
            Protocol.Need(args.Length==2&&args[0]=="--request","Use only --request <owned request.json>");
            Protocol.Need(!new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator),"Start the updater helper from the normal unelevated browser");
            request=ReadRequest(args[1]);cacheLease=new(request.Cache);resultPath=Path.Combine(request.Cache,"result.json");Protocol.Need(!File.Exists(resultPath),"Prior update result is preserved");
            // Only protected installed files select trust anchors and modes.
            var before=Receipt(request);string config=Path.Combine(request.Root,"Assets","SakerUpdates.json");
            using(var installed=Paths.Open(ElevatedInstall.InstalledHelper(request.Root),true))
            using(var own=Paths.Open(Environment.ProcessPath!))Protocol.Need(Paths.Hash(installed)==Paths.Hash(own),"Cached helper differs from installed protected helper");
            var beforeHost=ReceiptHost(request,before);
            var currentVersion=InstalledVersion(request,beforeHost);
            byte[] configBytes=Paths.Read(config,16384,true),envelopeBytes=Paths.Read(request.Envelope,131072);
            var trust=GitHubUpdateProtocol.ReadTrust(configBytes);
            var release=Protocol.Verify(configBytes,envelopeBytes,currentVersion,request.Channel,request.Tag,request.ExplicitReleaseReturn);
            Protocol.Need(!request.ExplicitReleaseReturn||request.Mode=="msi","Explicit older Release return requires Windows Installer");
            var artifact=request.Mode=="msi"?release.MSI:release.Legacy;
            using var input=Paths.Open(request.Artifact);Protocol.Need(input.Length==artifact.Bytes&&Paths.Hash(input)==artifact.SHA256,"Downloaded update artifact differs");
            await WaitForParent(request,beforeHost);parentExited=true;
            // Recheck the receipt following the wait. An independently applied
            // update must not be overwritten with this now-stale request.
            Protocol.Need(JsonNode.DeepEquals(before,Receipt(request)),"Installed receipt changed while waiting");
            _=Protocol.Verify(configBytes,envelopeBytes,currentVersion,request.Channel,request.Tag,request.ExplicitReleaseReturn);
            await WaitForInstallationIdle(request);
            string currentWrapper=CanonicalWrapper(request,before);
            using(var file=Paths.Open(currentWrapper,true))Protocol.Need(Paths.Hash(file)==Protocol.Text(before,"LauncherSHA256"),"Current native wrapper bytes differ");
            await Inspect(currentWrapper,request.Identity);
            Protocol.Need(new DriveInfo(Path.GetPathRoot(request.Cache)!).AvailableFreeSpace>=2147483648,"At least 2GiB free space is required to finish the update");
            using var transition=new ProfileTransition(request.Identity,Protocol.Text(before,"ProfileManifestSHA256"),request.Profile,Path.GetFileName(request.Cache),trust,currentVersion,release,request.ExplicitReleaseReturn);
            await WaitForInstallationIdle(request);
            // The installed helper repeats the signature, version and hash checks with
            // administrator rights, on a copy that only administrators can change.
            int code=-1;
            try{code=await ElevatedInstall.RequestAsync(request,started=>updateStarted=started);}
            finally{mayBeInstalled=updateStarted&&(code is -1 or 0 or 3010);transition.KeepBackup=mayBeInstalled;}
            Protocol.Need(code is 0 or 3010,"Installer returned a failure; current profile and update evidence were retained");
            var after=Receipt(request);Protocol.Need(Protocol.Text(after,"ReviewedStageManifestSHA256")==release.StageSHA256&&Protocol.Text(after,"LauncherSHA256")==release.ToolSHA256,"Installed update identity differs");
            string wrapper=CanonicalWrapper(request,after);
            using(var file=Paths.Open(wrapper,true))Protocol.Need(Paths.Hash(file)==release.ToolSHA256,"Installed native wrapper bytes differ");
            await Inspect(wrapper,request.Identity);
            var installedTrust=GitHubUpdateProtocol.ReadTrust(Paths.Read(config,16384,true));
            // A release may rotate keys, but the installed configuration must still trust the key that signed it.
            Protocol.Need(installedTrust.Keys.Any(k=>k.KeyId==release.KeyId)&&installedTrust.InstalledChannel==release.Channel&&installedTrust.ProfileSchema==release.ProfileSchema&&installedTrust.EngineCompatibility==release.EngineCompatibility,"Installed update channel/profile compatibility differs");
            var afterHost=ReceiptHost(request,after);
            Protocol.Need(InstalledVersion(request,afterHost)==release.Version,"Installed application version differs");
            await transition.CompleteAsync(wrapper,code);string? nextProfile=transition.NextProfileId??request.Profile;string profileChoice=transition.ProfileChoice;string? backup=transition.BackupDirectory;int leftOut=transition.WebsiteDataLeftOut;
            // Release the closed profile lock before any new browser can open.
            transition.Dispose();
            if(!request.Relaunch){Result(new(){["kind"]="Saker-update-handoff-result",["schemaVersion"]=2,["success"]=true,["installerExitCode"]=code,["rebootSuggested"]=code==3010,["updateStarted"]=true,["profilePreserved"]=true,["profileChoice"]=profileChoice,["profileBackupDirectory"]=backup,["websiteDataLeftOut"]=leftOut,["relaunchRequested"]=false,["targetVersion"]=release.Version.ToString(3),["channel"]=release.Channel,["recordedUtc"]=DateTimeOffset.UtcNow.ToString("o")});return 0;}
            StartBrowser(request,wrapper,nextProfile);
            Result(new(){["kind"]="Saker-update-handoff-result",["schemaVersion"]=2,["success"]=true,["installerExitCode"]=code,["rebootSuggested"]=code==3010,["updateStarted"]=true,["profilePreserved"]=true,["profileChoice"]=profileChoice,["profileBackupDirectory"]=backup,["websiteDataLeftOut"]=leftOut,["relaunchRequested"]=true,["targetVersion"]=release.Version.ToString(3),["channel"]=release.Channel,["recordedUtc"]=DateTimeOffset.UtcNow.ToString("o")});return 0;
        }catch(Exception error){
            // Only finite local status is persisted; no signed payload, URLs,
            // profile data, auth state or exception stack is copied to logs.
            // The user asked for a restart, so an update that did not happen still
            // reopens the unchanged browser, which then shows this result.
            bool relaunch=request is {Relaunch:true}&&parentExited&&!mayBeInstalled;
            try{Result(new(){["kind"]="Saker-update-handoff-result",["schemaVersion"]=1,["success"]=false,["updateStarted"]=updateStarted,["relaunchRequested"]=relaunch,["errorType"]=error.GetType().Name,["message"]=error is InvalidDataException?error.Message:"The update could not finish. Existing update evidence was retained.",["recordedUtc"]=DateTimeOffset.UtcNow.ToString("o")});}catch{}
            if(relaunch)try{
                var receipt=Receipt(request!);string wrapper=CanonicalWrapper(request!,receipt);using(var file=Paths.Open(wrapper,true))Protocol.Need(Paths.Hash(file)==Protocol.Text(receipt,"LauncherSHA256"),"Current native wrapper bytes differ");
                StartBrowser(request!,wrapper,request!.Profile);
            }catch{}
            Console.Error.WriteLine(error is InvalidDataException?error.Message:"Saker update handoff failed; existing evidence is retained.");return 1;
        }finally{cacheLease?.Dispose();}
    }
    static void StartBrowser(Request request,string wrapper,string? profile)
    {
        var start=new ProcessStartInfo(wrapper){UseShellExecute=false,WorkingDirectory=request.Root};start.ArgumentList.Add("--launch-current");start.ArgumentList.Add(request.Identity);
        if(profile!=null){start.ArgumentList.Add("--profile-id");start.ArgumentList.Add(profile);}
        start.ArgumentList.Add("--reuse-owned-profile");start.ArgumentList.Add("--restore-session-on-restart");
        using var process=Process.Start(start)??throw new IOException("Updated browser relaunch could not start");
    }
    internal static Version InstalledVersion(Request request,SakerBrowserHostIdentity host)
    {
        var version=Version.Parse(FileVersionInfo.GetVersionInfo(Path.Combine(request.Root,host.ExecutableFile)).FileVersion??throw new InvalidDataException("Installed version unavailable"));
        return new(version.Major,version.Minor,version.Build);
    }
    // The elevated side's request, from its command line. No parent or profile belongs to it.
    internal static Request InstallRequest(string root,string identity,string mode,string channel,string tag,bool explicitReturn,string cache)
    {
        Protocol.Digest(identity);Protocol.Transaction(Path.GetFileName(Paths.Absolute(cache)));_ =GitHubUpdateProtocol.AssetUri(tag,GitHubUpdateProtocol.ManifestAsset);
        return new(0,0,InstalledRoot(root,identity,mode),identity,null,mode,cache,Path.Combine(cache,"envelope.json"),Path.Combine(cache,mode=="msi"?"update.msi":"update.zip"),GitHubUpdateProtocol.Channel(channel),tag,explicitReturn,false);
    }
    static string InstalledRoot(string root,string identity,string mode)
    {
        Paths.Absolute(root);Protocol.Need(mode is "legacy" or "msi","Known update installer kind required");
        string programFiles=Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        bool legacyRoot=Paths.Same(root,Path.Combine(programFiles,"WebKit Browser Development x64 "+identity[..16]));
        bool sakerRoot=(mode=="legacy"||identity==Protocol.MsiIdentity)&&Paths.Same(root,Path.Combine(programFiles,"Saker"));
        Protocol.Need((legacyRoot||sakerRoot)&&root.StartsWith(@"C:\Program Files\",StringComparison.OrdinalIgnoreCase),"Fixed protected browser installation required");return root;
    }
    static Request ReadRequest(string requestPath)
    {
        Paths.Absolute(requestPath);var request=Protocol.Object(Paths.Read(requestPath,16384));
        Protocol.Keys(request,"schemaVersion","parentPid","parentStartUtcTicks","installationRoot","installIdentity","profileId","mode","transactionId","envelopePath","artifactPath","channel","tag","explicitReleaseReturn","relaunch");Protocol.Need(Protocol.Number(request,"schemaVersion")==2,"Request schema differs");
        string transaction=Protocol.Transaction(Protocol.Text(request,"transactionId"));string cache=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"Saker","Updates",transaction);
        Protocol.Need(Paths.Same(requestPath,Path.Combine(cache,"request.json"))&&Paths.Same(Environment.ProcessPath!,Path.Combine(cache,"SakerUpdateHelper.exe")),"Owned update request/helper location required");
        string identity=Protocol.Digest(Protocol.Text(request,"installIdentity")),mode=Protocol.Text(request,"mode"),root=InstalledRoot(Protocol.Text(request,"installationRoot"),identity,mode);
        string envelope=Paths.Absolute(Protocol.Text(request,"envelopePath")),artifact=Paths.Absolute(Protocol.Text(request,"artifactPath"));
        Protocol.Need(Paths.Same(envelope,Path.Combine(cache,"envelope.json"))&&Paths.Same(artifact,Path.Combine(cache,mode=="msi"?"update.msi":"update.zip")),"Fixed update artifact paths required");
        string? profile=request["profileId"]?.GetValue<string>();if(profile!=null)Protocol.Transaction(profile);
        long pid=Protocol.Number(request,"parentPid"),ticks=Protocol.Number(request,"parentStartUtcTicks");Protocol.Need(pid is >0 and <=int.MaxValue&&ticks>0,"Exact parent process identity required");
        string channel=GitHubUpdateProtocol.Channel(Protocol.Text(request,"channel")),tag=Protocol.Text(request,"tag");_ =GitHubUpdateProtocol.AssetUri(tag,GitHubUpdateProtocol.ManifestAsset);
        return new((int)pid,ticks,root,identity,profile,mode,cache,envelope,artifact,channel,tag,request["explicitReleaseReturn"]!.GetValue<bool>(),request["relaunch"]!.GetValue<bool>());
    }
    internal static JsonObject Receipt(Request request)
    {
        var receipt=Protocol.Object(Paths.Read(Path.Combine(request.Root,"_development","install-receipt.json"),4194304,true));long version=Protocol.Number(receipt,"Version");
        Protocol.Need(Protocol.Text(receipt,"Kind")=="protected-per-machine-development-install"&&Paths.Same(Protocol.Text(receipt,"TargetDirectory"),request.Root)&&Protocol.Text(receipt,"InstallDirectoryIdentity")==request.Identity,"Protected installation receipt identity differs");
        Protocol.Need(receipt["DeveloperAdmissionOnly"]!.GetValue<bool>()&&!(receipt["ProductionAdmissionCreated"]!.GetValue<bool>()||receipt["EligibleBrowserVerified"]!.GetValue<bool>()||receipt["PairingVerified"]!.GetValue<bool>()||receipt["ProviderExecuted"]!.GetValue<bool>()),"Only exact development installation receipts supported");
        if(request.Mode=="msi")Protocol.Need(version==4&&request.Identity==Protocol.MsiIdentity&&Protocol.Text(receipt,"InstallerKind")=="windows-installer"&&Protocol.Text(receipt,"MSIUpgradeCode")==Protocol.UpgradeCode&&Protocol.Text(receipt,"ProfilePolicy")=="stable-msi-user-namespace-v1"&&Protocol.Text(receipt,"ProfileManifestSHA256")==request.Identity,"MSI-owned update target differs");
        else Protocol.Need(version==3,"Legacy update requires the existing stable V3 installation");
        Protocol.Digest(Protocol.Text(receipt,"ReviewedStageManifestSHA256"));Protocol.Digest(Protocol.Text(receipt,"ProfileManifestSHA256"));Protocol.Digest(Protocol.Text(receipt,"LauncherSHA256"));return receipt;
    }
    // The fixed tuple comes from the protected receipt and its hash-bound
    // stage/admission. Verify actual host bytes before reading versions or
    // accepting the exact parent image; never probe whichever filename exists.
    internal static SakerBrowserHostIdentity ReceiptHost(Request request,JsonObject receipt)
    {
        using var row=JsonDocument.Parse(receipt.ToJsonString());
        var bound=SakerBrowserHostIdentity.FromReceipt(Paths.Read(Path.Combine(request.Root,"_evidence","manifest.json"),4194304,true),row.RootElement,Paths.Read(Path.Combine(request.Root,"_development","relocated-test-admission.json"),4194304,true),request.Root);
        bound.VerifyActualHostFiles(relative=>{using var file=Paths.Open(Path.Combine(request.Root,relative),true);return(file.Length,Paths.Hash(file));});return bound;
    }
    static string CanonicalWrapper(Request request,JsonObject receipt)
    {
        // Product entries are not path aliases/junctions: Saker.exe is an exact
        // receipt-bound copy of the protected native launcher. Older receipts
        // remain usable until their normal in-place update creates that entry.
        bool saker=receipt["CopiedFiles"]!.AsArray().Any(row=>Protocol.Text(row!.AsObject(),"Path")=="Saker.exe");
        return saker?Path.Combine(request.Root,"Saker.exe"):Path.Combine(request.Root,"_development","WebKitDevelopment.exe");
    }
    static async Task WaitForParent(Request request,SakerBrowserHostIdentity parentHost)
    {
        Process process;try{process=Process.GetProcessById(request.ParentPid);}catch(ArgumentException){throw new InvalidDataException("Exact parent process is unavailable; update deferred");}
        using(process){Protocol.Need(process.StartTime.ToUniversalTime().Ticks==request.ParentStartUtcTicks,"Parent process start identity differs");parentHost.RequireProcessImage(process.MainModule?.FileName??"",request.Root);using(var ready=EventWaitHandle.OpenExisting("Local\\SakerUpdateParent-"+Path.GetFileName(request.Cache)))ready.Set();using var timeout=new CancellationTokenSource(TimeSpan.FromMinutes(10));await process.WaitForExitAsync(timeout.Token);Protocol.Need(process.ExitCode==0,"Browser did not exit normally; update deferred");}
    }
    static async Task WaitForInstallationIdle(Request request)
    {
        // All executables in the authenticated closure are relevant, including
        // GPU/network/render helpers whose SQLite writers can outlive chrome.
        var receipt=Receipt(request);var paths=receipt["CopiedFiles"]!.AsArray().Select(row=>Protocol.Text(row!.AsObject(),"Path")).Where(path=>path.EndsWith(".exe",StringComparison.OrdinalIgnoreCase)).Select(path=>Path.Combine(request.Root,path.Replace('/',Path.DirectorySeparatorChar))).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var names=paths.Select(Path.GetFileNameWithoutExtension).ToHashSet(StringComparer.OrdinalIgnoreCase);
        using var deadline=new CancellationTokenSource(TimeSpan.FromMinutes(10));
        while(true){
            bool found=false;
            foreach(string? name in names)foreach(var process in Process.GetProcessesByName(name!))using(process){
                if(process.Id==Environment.ProcessId)continue;
                try{
                    string? image=process.MainModule?.FileName;if(image==null||!paths.Contains(Path.GetFullPath(image)))continue;found=true;
                    await process.WaitForExitAsync(deadline.Token);Protocol.Need(process.ExitCode==0,"A process from this installation did not exit normally; update deferred");
                }catch(System.ComponentModel.Win32Exception){throw new InvalidDataException("A matching process could not be inspected; update deferred");}
                catch(InvalidOperationException){} // Process exited during inspection.
            }
            if(!found)return;deadline.Token.ThrowIfCancellationRequested();
        }
    }
    static async Task Inspect(string wrapper,string identity)
    {
        var start=new ProcessStartInfo(wrapper){UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true};start.ArgumentList.Add("--inspect-install");start.ArgumentList.Add(identity);
        using var process=Process.Start(start)??throw new IOException("Installed verification did not start");Task<string> output=process.StandardOutput.ReadToEndAsync(),error=process.StandardError.ReadToEndAsync();
        using var timeout=new CancellationTokenSource(TimeSpan.FromMinutes(2));
        try{await process.WaitForExitAsync(timeout.Token);}catch(OperationCanceledException){if(!process.HasExited)process.Kill();await process.WaitForExitAsync();throw new InvalidDataException("The owned read-only installation check timed out");}
        _ =await error;
        Protocol.Need(process.ExitCode==0,"Installed protected closure verification failed");var result=Protocol.Object(System.Text.Encoding.UTF8.GetBytes(await output));Protocol.Need(result["CompleteByteAndDirectorySecurityClosureVerified"]!.GetValue<bool>(),"Installed protected closure not verified");
    }
    static void Result(JsonObject value)
    {if(resultPath==null)return;using var file=new FileStream(resultPath,FileMode.CreateNew,FileAccess.Write,FileShare.Read);using var writer=new StreamWriter(file,new System.Text.UTF8Encoding(false));writer.Write(value.ToJsonString(new(){WriteIndented=true}));}
}
