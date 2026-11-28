using System.Diagnostics;
using System.IO.Compression;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Nodes;
using SakerBrowser;

internal static class Program
{
    private sealed record Request(int ParentPid,long ParentStartUtcTicks,string Root,string Identity,string? Profile,string Mode,string Cache,string Envelope,string Artifact,string Channel,string Tag,bool ExplicitReleaseReturn,bool Relaunch);
    private static string? resultPath;
    private static bool updateStarted;
    static async Task<int> Main(string[] args)
    {
        Paths.DirectoryLease? cacheLease=null;
        try{
            Protocol.Need(OperatingSystem.IsWindows()&&System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture==System.Runtime.InteropServices.Architecture.X64,"Windows x64 helper required");
            Protocol.Need(args.Length==2&&args[0]=="--request","Use only --request <owned request.json>");
            Protocol.Need(!new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator),"Start the updater helper from the normal unelevated browser");
            var request=ReadRequest(args[1]);cacheLease=new(request.Cache);resultPath=Path.Combine(request.Cache,"result.json");Protocol.Need(!File.Exists(resultPath),"Prior update result is preserved");
            // Only protected installed files select trust anchors and modes.
            var before=Receipt(request);string config=Path.Combine(request.Root,"Assets","SakerUpdates.json");
            using(var installed=Paths.Open(Path.Combine(request.Root,"Assets","UpdateHelper","SakerUpdateHelper.exe"),true))
            using(var own=Paths.Open(Environment.ProcessPath!))Protocol.Need(Paths.Hash(installed)==Paths.Hash(own),"Cached helper differs from installed protected helper");
            var beforeHost=ReceiptHost(request,before);
            string currentText=FileVersionInfo.GetVersionInfo(Path.Combine(request.Root,beforeHost.ExecutableFile)).FileVersion??throw new InvalidDataException("Installed version unavailable");
            var current=Version.Parse(currentText);var currentVersion=new Version(current.Major,current.Minor,current.Build);
            byte[] configBytes=Paths.Read(config,16384,true),envelopeBytes=Paths.Read(request.Envelope,131072);
            var trust=GitHubUpdateProtocol.ReadTrust(configBytes);
            var release=Protocol.Verify(configBytes,envelopeBytes,currentVersion,request.Channel,request.Tag,request.ExplicitReleaseReturn);
            Protocol.Need(!request.ExplicitReleaseReturn||request.Mode=="msi","Explicit older Release return requires Windows Installer");
            var artifact=request.Mode=="msi"?release.MSI:release.Legacy;
            using var input=Paths.Open(request.Artifact);Protocol.Need(input.Length==artifact.Bytes&&Paths.Hash(input)==artifact.SHA256,"Downloaded update artifact differs");
            await WaitForParent(request,beforeHost);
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
            int code;
            if(request.Mode=="legacy"){
                string extraction=Extract(input,request.Cache,cacheLease);string stage=Path.Combine(extraction,"stage"),tool=Path.Combine(extraction,"tools","WebKitDevelopment.exe");
                Protocol.Need(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Paths.Read(Path.Combine(stage,"_evidence","manifest.json"),4194304)))==release.StageSHA256,"Extracted stage manifest differs");
                using var toolFile=Paths.Open(tool);Protocol.Need(Paths.Hash(toolFile)==release.ToolSHA256,"Signed legacy native tool differs");
                updateStarted=true;code=await Elevated(tool,["--update-in-place",stage,release.StageSHA256,"--install-identity",request.Identity],request.Cache);
            }else{
                var arguments=new List<string>{"/i",request.Artifact,"/passive","/norestart","MSIRESTARTMANAGERCONTROL=Disable","/L*v",Path.Combine(request.Cache,"installer.log")};
                if(request.ExplicitReleaseReturn)arguments.Add("SAKER_EXPLICIT_RELEASE_REVERT=1");
                updateStarted=true;code=await Elevated(Path.Combine(Environment.SystemDirectory,"msiexec.exe"),arguments.ToArray(),request.Cache);
            }
            Protocol.Need(code is 0 or 3010,"Installer returned a failure; current profile and update evidence were retained");
            var after=Receipt(request);Protocol.Need(Protocol.Text(after,"ReviewedStageManifestSHA256")==release.StageSHA256&&Protocol.Text(after,"LauncherSHA256")==release.ToolSHA256,"Installed update identity differs");
            string wrapper=CanonicalWrapper(request,after);
            using(var file=Paths.Open(wrapper,true))Protocol.Need(Paths.Hash(file)==release.ToolSHA256,"Installed native wrapper bytes differ");
            await Inspect(wrapper,request.Identity);
            var installedTrust=GitHubUpdateProtocol.ReadTrust(Paths.Read(config,16384,true));
            // A release may rotate keys, but the installed configuration must still trust the key that signed it.
            Protocol.Need(installedTrust.Keys.Any(k=>k.KeyId==release.KeyId)&&installedTrust.InstalledChannel==release.Channel&&installedTrust.ProfileSchema==release.ProfileSchema&&installedTrust.EngineCompatibility==release.EngineCompatibility,"Installed update channel/profile compatibility differs");
            var afterHost=ReceiptHost(request,after);
            var installedVersion=Version.Parse(FileVersionInfo.GetVersionInfo(Path.Combine(request.Root,afterHost.ExecutableFile)).FileVersion??"");Protocol.Need(new Version(installedVersion.Major,installedVersion.Minor,installedVersion.Build)==release.Version,"Installed application version differs");
            await transition.CompleteAsync(wrapper,code);string? nextProfile=transition.NextProfileId??request.Profile;string profileChoice=transition.ProfileChoice;string backup=transition.BackupDirectory;
            // Release the closed profile lock before any new browser can open.
            transition.Dispose();
            if(!request.Relaunch){Result(new(){["kind"]="Saker-update-handoff-result",["schemaVersion"]=2,["success"]=true,["installerExitCode"]=code,["rebootSuggested"]=code==3010,["updateStarted"]=true,["profilePreserved"]=true,["profileChoice"]=profileChoice,["profileBackupDirectory"]=backup,["relaunchRequested"]=false,["targetVersion"]=release.Version.ToString(3),["channel"]=release.Channel,["recordedUtc"]=DateTimeOffset.UtcNow.ToString("o")});return 0;}
            var start=new ProcessStartInfo(wrapper){UseShellExecute=false,WorkingDirectory=request.Root};start.ArgumentList.Add("--launch-current");start.ArgumentList.Add(request.Identity);
            if(nextProfile!=null){start.ArgumentList.Add("--profile-id");start.ArgumentList.Add(nextProfile);}
            start.ArgumentList.Add("--reuse-owned-profile");start.ArgumentList.Add("--restore-session-on-restart");
            using var process=Process.Start(start)??throw new IOException("Updated browser relaunch could not start");
            Result(new(){["kind"]="Saker-update-handoff-result",["schemaVersion"]=2,["success"]=true,["installerExitCode"]=code,["rebootSuggested"]=code==3010,["updateStarted"]=true,["profilePreserved"]=true,["profileChoice"]=profileChoice,["profileBackupDirectory"]=backup,["relaunchRequested"]=true,["targetVersion"]=release.Version.ToString(3),["channel"]=release.Channel,["recordedUtc"]=DateTimeOffset.UtcNow.ToString("o")});return 0;
        }catch(Exception error){
            // Only finite local status is persisted; no signed payload, URLs,
            // profile data, auth state or exception stack is copied to logs.
            try{Result(new(){["kind"]="Saker-update-handoff-result",["schemaVersion"]=1,["success"]=false,["updateStarted"]=updateStarted,["relaunchRequested"]=false,["errorType"]=error.GetType().Name,["message"]=error is InvalidDataException?error.Message:"The update could not finish. Existing update evidence was retained.",["recordedUtc"]=DateTimeOffset.UtcNow.ToString("o")});}catch{}
            Console.Error.WriteLine(error is InvalidDataException?error.Message:"Saker update handoff failed; existing evidence is retained.");return 1;
        }finally{cacheLease?.Dispose();}
    }
    static Request ReadRequest(string requestPath)
    {
        Paths.Absolute(requestPath);var request=Protocol.Object(Paths.Read(requestPath,16384));
        Protocol.Keys(request,"schemaVersion","parentPid","parentStartUtcTicks","installationRoot","installIdentity","profileId","mode","transactionId","envelopePath","artifactPath","channel","tag","explicitReleaseReturn","relaunch");Protocol.Need(Protocol.Number(request,"schemaVersion")==2,"Request schema differs");
        string transaction=Protocol.Transaction(Protocol.Text(request,"transactionId"));string cache=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"Saker","Updates",transaction);
        Protocol.Need(Paths.Same(requestPath,Path.Combine(cache,"request.json"))&&Paths.Same(Environment.ProcessPath!,Path.Combine(cache,"SakerUpdateHelper.exe")),"Owned update request/helper location required");
        string identity=Protocol.Digest(Protocol.Text(request,"installIdentity")),root=Paths.Absolute(Protocol.Text(request,"installationRoot"));
        string mode=Protocol.Text(request,"mode");Protocol.Need(mode is "legacy" or "msi","Known update installer kind required");
        string programFiles=Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        bool legacyRoot=Paths.Same(root,Path.Combine(programFiles,"WebKit Browser Development x64 "+identity[..16]));
        bool sakerRoot=(mode=="legacy"||identity==Protocol.MsiIdentity)&&Paths.Same(root,Path.Combine(programFiles,"Saker"));
        Protocol.Need((legacyRoot||sakerRoot)&&root.StartsWith(@"C:\Program Files\",StringComparison.OrdinalIgnoreCase),"Fixed protected browser installation required");
        string envelope=Paths.Absolute(Protocol.Text(request,"envelopePath")),artifact=Paths.Absolute(Protocol.Text(request,"artifactPath"));
        Protocol.Need(Paths.Same(envelope,Path.Combine(cache,"envelope.json"))&&Paths.Same(artifact,Path.Combine(cache,mode=="msi"?"update.msi":"update.zip")),"Fixed update artifact paths required");
        string? profile=request["profileId"]?.GetValue<string>();if(profile!=null)Protocol.Transaction(profile);
        long pid=Protocol.Number(request,"parentPid"),ticks=Protocol.Number(request,"parentStartUtcTicks");Protocol.Need(pid is >0 and <=int.MaxValue&&ticks>0,"Exact parent process identity required");
        string channel=GitHubUpdateProtocol.Channel(Protocol.Text(request,"channel")),tag=Protocol.Text(request,"tag");_ =GitHubUpdateProtocol.AssetUri(tag,GitHubUpdateProtocol.ManifestAsset);
        return new((int)pid,ticks,root,identity,profile,mode,cache,envelope,artifact,channel,tag,request["explicitReleaseReturn"]!.GetValue<bool>(),request["relaunch"]!.GetValue<bool>());
    }
    static JsonObject Receipt(Request request)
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
    static SakerBrowserHostIdentity ReceiptHost(Request request,JsonObject receipt)
    {
        var bound=SakerBrowserHostIdentity.FromReceipt(Paths.Read(Path.Combine(request.Root,"_evidence","manifest.json"),4194304,true),JsonSerializer.SerializeToElement(receipt),Paths.Read(Path.Combine(request.Root,"_development","relocated-test-admission.json"),4194304,true),request.Root);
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
    static string Extract(FileStream input,string cache,Paths.DirectoryLease lease)
    {
        string output=Path.Combine(cache,"extracted");Protocol.Need(!Directory.Exists(output)&&!File.Exists(output),"Previous extracted update is preserved");lease.EnsureDirectory(output);
        input.Position=0;using var zip=new ZipArchive(input,ZipArchiveMode.Read,true);Protocol.Need(zip.Entries.Count is >0 and <=10000,"Bounded legacy ZIP entries required");
        var names=new HashSet<string>(StringComparer.OrdinalIgnoreCase);long total=0;bool tool=false;
        foreach(var entry in zip.Entries){
            string name=entry.FullName;Protocol.Need(!name.EndsWith('/'),"Legacy ZIP must contain file entries only");Paths.Relative(name);Protocol.Need(names.Add(name)&&((entry.ExternalAttributes>>16)&0xf000)!=0xa000,"Duplicate or linked ZIP entry refused");
            Protocol.Need(name=="tools/WebKitDevelopment.exe"||name.StartsWith("stage/",StringComparison.Ordinal),"Closed stage/tool ZIP topology required");
            Protocol.Need(entry.Length is >=0 and <=268435456&&(total=checked(total+entry.Length))<=1207959552,"Bounded legacy extracted payload required");
            string path=Path.Combine(output,name.Replace('/',Path.DirectorySeparatorChar));lease.EnsureDirectory(Path.GetDirectoryName(path)!);Paths.Plain(path);
            using var source=entry.Open();using var destination=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None);
            byte[] buffer=new byte[65536];long copied=0;int read;
            while((read=source.Read(buffer))!=0){copied=checked(copied+read);Protocol.Need(copied<=entry.Length,"Extracted legacy bytes exceed the declared bounded entry");destination.Write(buffer,0,read);}
            Protocol.Need(copied==entry.Length&&destination.Length==entry.Length,"Extracted legacy length differs");tool|=name=="tools/WebKitDevelopment.exe";
        }
        Protocol.Need(tool&&names.Contains("stage/_evidence/manifest.json"),"Legacy ZIP required entries missing");return output;
    }
    static async Task<int> Elevated(string file,string[] arguments,string workingDirectory)
    {
        var start=new ProcessStartInfo(file){UseShellExecute=true,Verb="runas",WorkingDirectory=workingDirectory,WindowStyle=ProcessWindowStyle.Hidden};foreach(string argument in arguments)start.ArgumentList.Add(argument);
        using var process=Process.Start(start)??throw new IOException("Installer did not start");await process.WaitForExitAsync();return process.ExitCode;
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
