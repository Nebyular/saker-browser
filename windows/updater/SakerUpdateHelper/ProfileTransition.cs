using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json.Nodes;
using SakerBrowser;

// Runs only after the exact parent has exited normally and all processes from
// this installation have gone. No database/vault format is opened or decrypted.
// Existing profiles are never replaced: incompatible transitions create a new
// native-owned named profile; the previous tree remains a separate backup.
// An ordinary update keeps using the same profile and makes no copy: nothing here
// changes that profile, and a copy would keep data the user later clears.
internal sealed class ProfileTransition : IDisposable
{
    private readonly string identity,key,source,backupRoot,sourceProfileId,lineageRootId,lineageId;
    private readonly GitHubUpdateTrust current;
    private readonly UpdateRelease target;
    private readonly Paths.DirectoryLease sourceLease;
    private readonly FileStream ownership;
    private readonly string? nextId;
    private readonly string? retained;
    private readonly bool automaticDownloads;
    private readonly FileStream? updateLease;
    private readonly string? activityPath;
    private readonly GitHubProfileStamp sourceStamp;
    private readonly byte[]? sourceStampBytes;
    private readonly string? backup;
    private bool disposed;
    internal string? BackupDirectory=>backup;
    // Set once the installer may have changed the installed version. Until then
    // the copy made here has no use and Dispose removes it.
    internal bool KeepBackup {get;set;}
    internal int WebsiteDataLeftOut {get;}
    internal string? NextProfileId=>nextId;
    internal string ProfileChoice {get;}
    private const int MaximumFiles=50000;
    private const long MaximumBytes=16L*1024*1024*1024;
    // Websites decide how much of this data there is and what it is called, so it
    // has its own share, and what does not fit is left out instead of stopping the update.
    private const int MaximumWebsiteFiles=40000;
    private const long MaximumWebsiteBytes=12L*1024*1024*1024;
    private const int MaximumIndex=64*1024*1024,MaximumWebsiteIndex=40*1024*1024;
    private static readonly HashSet<string> Caches=new(StringComparer.OrdinalIgnoreCase){"NetworkCache","CacheStorage"};
    private static readonly string UserSid=WindowsIdentity.GetCurrent().User?.Value??throw new InvalidDataException("Current user SID unavailable");
    internal ProfileTransition(string installIdentity,string profileKey,string? profileId,string transaction,GitHubUpdateTrust current,Version currentVersion,UpdateRelease target,bool explicitReturn)
    {
        identity=Protocol.Digest(installIdentity);key=Protocol.Digest(profileKey);if(profileId!=null)Protocol.Transaction(profileId);sourceProfileId=GitHubProfileStamp.ProfileIdentity(profileId??"default");Protocol.Transaction(transaction);this.current=current;this.target=target;
        source=ProfileDirectory(profileId);sourceLease=new(source);
        try{
            ValidateOwner(source,profileId);
            string updateLock=Path.Combine(NamespaceRoot(),"saker-update.lock");Paths.Plain(updateLock);updateLease=new FileStream(updateLock,FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);Protocol.Need(updateLease.Length==0,"Unexpected update ownership payload");
            activityPath=Path.Combine(NamespaceRoot(),GitHubProfileStamp.ActivityFileName);using(var self=Process.GetCurrentProcess())ReplaceMarker(activityPath,Json(new(){["schemaVersion"]=1,["pid"]=Environment.ProcessId,["startUtcTicks"]=self.StartTime.ToUniversalTime().Ticks,["transactionId"]=transaction,["installIdentity"]=identity}));
            string marker=Path.Combine(source,GitHubProfileStamp.FileName);
            sourceStampBytes=File.Exists(marker)?Paths.Read(marker,4096):null;sourceStamp=sourceStampBytes!=null?GitHubProfileStamp.Read(sourceStampBytes):GitHubProfileStamp.Current(current,currentVersion.ToString(3),identity,key,sourceProfileId);sourceStamp.ValidateContext(identity,key,sourceProfileId);Protocol.Need(sourceStamp.CanOpen(current,currentVersion.ToString(3))&&sourceStamp.ReplacementId==null,"Source profile compatibility or route differs");lineageRootId=sourceStamp.LineageRootId;lineageId=sourceStamp.LineageId;
            // Retain the exact usable old stamp. A canceled/failed installer
            // must not leave a permanent link to a target that does not exist.
            // The live transaction marker blocks launches until final commit.
            string preferences=Path.Combine(source,"saker-update-preferences.json");if(File.Exists(preferences)){
                using var document=GitHubUpdateProtocol.Document(Paths.Read(preferences,4096),4096);var value=document.RootElement;int schema=value.GetProperty("schemaVersion").GetInt32();if(schema==1)GitHubUpdateProtocol.Fields(value,"schemaVersion","automaticDownloads");else{Protocol.Need(schema==2,"Profile update preference schema differs");GitHubUpdateProtocol.Fields(value,"schemaVersion","automaticDownloads","channel");GitHubUpdateProtocol.Channel(value.GetProperty("channel").GetString()??"");}automaticDownloads=value.GetProperty("automaticDownloads").GetBoolean();
            }
            string lockPath=Path.Combine(source,"profile.lock");Paths.Plain(lockPath);ownership=new FileStream(lockPath,FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);Protocol.Need(ownership.Length==0,"Unexpected profile ownership payload");
            try{
                backupRoot=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"Saker","UpdateProfiles",identity);
                bool incompatible=target.ProfileSchema!=current.ProfileSchema||target.EngineCompatibility!=current.EngineCompatibility;
                bool developmentClone=current.InstalledChannel=="release"&&target.Channel=="development";
                if(explicitReturn||incompatible||developmentClone){
                    string parent=Path.GetDirectoryName(Path.GetDirectoryName(backupRoot)!)!;Directory.CreateDirectory(parent);using var parentLease=new Paths.DirectoryLease(parent);
                    PrivateDirectory(Path.GetDirectoryName(backupRoot)!);PrivateDirectory(backupRoot);RemoveBackups(true);
                    string path=Path.Combine(backupRoot,transaction);Protocol.Need(!Directory.Exists(path)&&!File.Exists(path),"Existing profile backup preserved");backup=path;PrivateDirectory(backup);
                    using(var backupLease=new Paths.DirectoryLease(backup)){
                        string tree=Path.Combine(backup,"Profile");PrivateDirectory(tree);WebsiteDataLeftOut=CopyTree(source,tree,backupLease,new(StringComparer.OrdinalIgnoreCase){"SiteIcons"},true);
                        if(sourceStampBytes==null)WriteNew(Path.Combine(tree,GitHubProfileStamp.FileName),StampBytes(sourceStamp));
                        var index=Index(tree);index["kind"]="Saker-private-profile-snapshot";index["schemaVersion"]=2;index["installIdentity"]=identity;index["profileKey"]=key;index["sourceProfileId"]=sourceProfileId;index["lineageRootId"]=lineageRootId;index["lineageId"]=lineageId;index["channel"]=sourceStamp.Channel;index["version"]=sourceStamp.Version;index["profileSchema"]=sourceStamp.ProfileSchema;index["engineCompatibility"]=sourceStamp.EngineCompatibility;index["createdUtc"]=DateTimeOffset.UtcNow.ToString("o");
                        WriteNew(Path.Combine(backup,"snapshot.json"),Json(index),MaximumIndex);
                    }
                    nextId=Guid.NewGuid().ToString("N");
                    retained=explicitReturn?FindCompatibleRelease():!incompatible?backup:null;
                    ProfileChoice=retained==null?"fresh-compatible-profile":explicitReturn?"retained-compatible-release-snapshot":"separate-development-profile-copy";
                    // Reserve only an ID here. The permanent source edge is
                    // published after the complete compatible target validates.
                }else ProfileChoice="existing-compatible-profile";
            }catch{RemoveDirectory(backup);ownership.Dispose();throw;}
        }catch{if(activityPath!=null)try{File.Delete(activityPath);}catch{}updateLease?.Dispose();sourceLease.Dispose();throw;}
    }
    private string ProfileDirectory(string? id)=>id==null?Path.Combine(NamespaceRoot(),"Profile"):Path.Combine(NamespaceRoot(),"Profiles",id,"Profile");
    private string NamespaceRoot()=>Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"WebKitForWindows","Development",key[..16]);
    private void ValidateOwner(string directory,string? id)=>ValidateOwner(directory,id,key);
    private static void ValidateOwner(string directory,string? id,string profileKey)
    {
        var owner=Protocol.Object(Paths.Read(Path.Combine(directory,"development-profile-owner.json"),4096));
        if(id==null){Protocol.Keys(owner,"Kind","ReviewedStageManifestSHA256","Profile");Protocol.Need(Protocol.Text(owner,"Kind")=="owned-protected-development-profile"&&Protocol.Text(owner,"ReviewedStageManifestSHA256")==profileKey&&Paths.Same(Protocol.Text(owner,"Profile"),directory),"Default profile ownership differs");}
        else{Protocol.Keys(owner,"Kind","Version","ProfileManifestSHA256","ProfileId","Profile");Protocol.Need(Protocol.Text(owner,"Kind")=="owned-protected-development-named-profile"&&Protocol.Number(owner,"Version")==1&&Protocol.Text(owner,"ProfileManifestSHA256")==profileKey&&Protocol.Text(owner,"ProfileId")==id&&Paths.Same(Protocol.Text(owner,"Profile"),directory),"Named profile ownership differs");}
    }
    private string? FindCompatibleRelease()
    {
        using var rootLease=new Paths.DirectoryLease(backupRoot);var directories=Directory.EnumerateDirectories(backupRoot).Take(129).ToArray();Protocol.Need(directories.Length<=128,"Profile snapshot count exceeds its bound");
        var candidates=new List<(string Path,Version Version,DateTimeOffset Created)>();
        foreach(string directory in directories){
            if(Path.GetFileName(directory).Length!=32)continue;
            try{
                Protocol.Transaction(Path.GetFileName(directory));PrivateCheck(directory,true);using var lease=new Paths.DirectoryLease(directory);string path=Path.Combine(directory,"snapshot.json");PrivateCheck(path,false);var index=Protocol.Object(Paths.Read(path,MaximumIndex),MaximumIndex);
                ValidateSnapshotMetadata(index);
                if(Protocol.Text(index,"installIdentity")!=identity||Protocol.Text(index,"profileKey")!=key||Protocol.Text(index,"lineageId")!=lineageId||Protocol.Text(index,"lineageRootId")!=lineageRootId||Protocol.Text(index,"channel")!="release"||Protocol.Number(index,"profileSchema")!=target.ProfileSchema||Protocol.Text(index,"engineCompatibility")!=target.EngineCompatibility)continue;
                var version=Protocol.Version3(Protocol.Text(index,"version"));if(version>target.Version)continue;
                candidates.Add((directory,version,DateTimeOffset.Parse(Protocol.Text(index,"createdUtc"),System.Globalization.CultureInfo.InvariantCulture)));
            }catch(InvalidDataException){}catch(IOException){}
        }
        foreach(var candidate in candidates.OrderByDescending(c=>c.Version).ThenByDescending(c=>c.Created)){
            try{VerifySnapshot(candidate.Path);return candidate.Path;}catch(InvalidDataException){}catch(IOException){}
        }
        return null;
    }
    private static JsonObject Index(string root)
    {
        var files=new JsonArray();var directories=new JsonArray();long total=0;
        void Visit(string directory,int depth){
            Protocol.Need(depth<=32,"Profile directory nesting exceeds its bound");PrivateCheck(directory,true);
            foreach(string child in Directory.EnumerateFileSystemEntries(directory).Order(StringComparer.Ordinal)){
                string relative=Path.GetRelativePath(root,child).Replace('\\','/');Paths.Relative(relative);Protocol.Need(files.Count+directories.Count<MaximumFiles+MaximumWebsiteFiles,"Profile snapshot entries exceed their bound");Paths.Plain(child);
                if(Directory.Exists(child)){directories.Add((JsonNode?)JsonValue.Create(relative));Visit(child,depth+1);}
                else{PrivateCheck(child,false);using var input=Paths.Open(child);total=checked(total+input.Length);Protocol.Need(total<=MaximumBytes+MaximumWebsiteBytes,"Profile snapshot exceeds its byte bound");files.Add((JsonNode)new JsonObject{{"path",relative},{"bytes",input.Length},{"sha256",Paths.Hash(input)}});}
            }
        }
        Visit(root,0);return new(){{"files",files},{"directories",directories},{"totalBytes",total}};
    }
    private static void VerifySnapshot(string directory)
    {
        PrivateCheck(directory,true);using var lease=new Paths.DirectoryLease(directory);string metadata=Path.Combine(directory,"snapshot.json");PrivateCheck(metadata,false);var index=Protocol.Object(Paths.Read(metadata,MaximumIndex),MaximumIndex);
        ValidateSnapshotMetadata(index);
        var actual=Index(Path.Combine(directory,"Profile"));Protocol.Need(JsonNode.DeepEquals(index["files"],actual["files"])&&JsonNode.DeepEquals(index["directories"],actual["directories"])&&Protocol.Number(index,"totalBytes")==Protocol.Number(actual,"totalBytes"),"Retained profile snapshot bytes differ");
        string stampPath=Path.Combine(directory,"Profile",GitHubProfileStamp.FileName);PrivateCheck(stampPath,false);var stamp=GitHubProfileStamp.Read(Paths.Read(stampPath,4096));stamp.ValidateContext(Protocol.Text(index,"installIdentity"),Protocol.Text(index,"profileKey"),Protocol.Text(index,"sourceProfileId"));Protocol.Need(stamp.LineageId==Protocol.Text(index,"lineageId")&&stamp.LineageRootId==Protocol.Text(index,"lineageRootId")&&stamp.Channel==Protocol.Text(index,"channel")&&stamp.Version==Protocol.Text(index,"version")&&stamp.ProfileSchema==Protocol.Number(index,"profileSchema")&&stamp.EngineCompatibility==Protocol.Text(index,"engineCompatibility")&&stamp.ReplacementId==null,"Retained profile lineage or compatibility differs from its copied stamp");
    }
    private static void ValidateSnapshotMetadata(JsonObject index)
    {
        Protocol.Keys(index,"kind","schemaVersion","installIdentity","profileKey","sourceProfileId","lineageRootId","lineageId","channel","version","profileSchema","engineCompatibility","createdUtc","files","directories","totalBytes");
        Protocol.Need(Protocol.Text(index,"kind")=="Saker-private-profile-snapshot"&&Protocol.Number(index,"schemaVersion")==2,"Profile snapshot schema differs");string install=Protocol.Digest(Protocol.Text(index,"installIdentity")),profileKey=Protocol.Digest(Protocol.Text(index,"profileKey")),rootId=GitHubProfileStamp.ProfileIdentity(Protocol.Text(index,"lineageRootId"));GitHubProfileStamp.ProfileIdentity(Protocol.Text(index,"sourceProfileId"));Protocol.Need(Protocol.Digest(Protocol.Text(index,"lineageId"))==GitHubProfileStamp.LineageFor(install,profileKey,rootId),"Snapshot lineage differs from its receipt namespace");GitHubUpdateProtocol.Channel(Protocol.Text(index,"channel"));Protocol.Version3(Protocol.Text(index,"version"));Protocol.Need(Protocol.Number(index,"profileSchema") is >0 and <=10000,"Snapshot profile schema differs");GitHubUpdateProtocol.Compatibility(Protocol.Text(index,"engineCompatibility"));
    }
    // Returns how many pieces of website data were left out of a copy of the current profile.
    private static int CopyTree(string source,string destination,Paths.DirectoryLease destinationLease,HashSet<string>? exclude,bool copyingCurrent=false)
    {
        using var sourceLease=new Paths.DirectoryLease(source);int entries=0;long total=0;var websiteRoots=new List<(string Path,string Output)>();
        int maximumFiles=copyingCurrent?MaximumFiles:MaximumFiles+MaximumWebsiteFiles;long maximumBytes=copyingCurrent?MaximumBytes:MaximumBytes+MaximumWebsiteBytes;
        string Relative(string path)=>Path.GetRelativePath(source,path).Replace('\\','/');
        void Directories(string from,string to){sourceLease.EnsureDirectory(from);PrivateDirectory(to);destinationLease.EnsureDirectory(to);}
        void CopyFile(string from,string to)
        {
            using var input=Paths.Open(from);total=checked(total+input.Length);Protocol.Need(total<=MaximumBytes+MaximumWebsiteBytes,"Profile backup exceeds its byte bound");Protocol.Need(new DriveInfo(Path.GetPathRoot(to)!).AvailableFreeSpace>input.Length+536870912,"Insufficient space for the complete profile backup");
            using var file=new FileStream(to,FileMode.CreateNew,FileAccess.Write,FileShare.None);PrivateFile(to);input.CopyTo(file);file.Flush(true);
        }
        void Visit(string from,string to,int depth){
            Protocol.Need(depth<=32,"Profile nesting exceeds its bound");
            foreach(string child in Directory.EnumerateFileSystemEntries(from).Order(StringComparer.Ordinal)){
                Protocol.Need(++entries<=maximumFiles,"Profile files exceed their bound");string name=Path.GetFileName(child);Paths.Relative(name);Paths.Plain(child);string relative=Relative(child);if(exclude?.Contains(relative)==true)continue;
                string output=Path.Combine(to,name);
                if(Directory.Exists(child)){if(copyingCurrent&&WebsiteRoot(relative)){websiteRoots.Add((child,output));continue;}Directories(child,output);Visit(child,output,depth+1);}
                else if(copyingCurrent&&relative=="profile.lock")WriteNew(output,[]);
                else{CopyFile(child,output);Protocol.Need(total<=maximumBytes,"Profile backup exceeds its byte bound");}
            }
        }
        Visit(source,destination,0);
        // One piece is one item inside a store, for example everything one website
        // keeps in GeneralStorage. A piece is copied whole or not at all.
        int leftOut=0;var pieces=new List<WebsitePiece>();
        foreach(var (root,rootOutput) in websiteRoots){
            Directories(root,rootOutput);
            foreach(string store in Directory.EnumerateFileSystemEntries(root).Order(StringComparer.Ordinal).ToArray()){
                string name=Path.GetFileName(store);if(Caches.Contains(name))continue;string storeOutput=Path.Combine(rootOutput,name);
                if(!Directory.Exists(store)){Consider(store,storeOutput);continue;}
                Paths.Relative(name);Paths.Plain(store);Directories(store,storeOutput);
                foreach(string item in Directory.EnumerateFileSystemEntries(store).Take(200000).ToArray())Consider(item,Path.Combine(storeOutput,Path.GetFileName(item)));
            }
        }
        void Consider(string path,string output){if(Measure(source,path,output) is {} piece)pieces.Add(piece);else leftOut++;}
        // The new profile may need a second copy, and the installer needs room as well.
        long room=Math.Min(MaximumWebsiteBytes,Math.Max(0,(new DriveInfo(Path.GetPathRoot(destination)!).AvailableFreeSpace-3221225472)/2)),bytes=0,index=0;int files=0;
        // Smallest share first, so one website with very much data cannot push out the others.
        foreach(var piece in pieces.OrderBy(piece=>Math.Max((double)piece.Entries/MaximumWebsiteFiles,(double)piece.Bytes/MaximumWebsiteBytes))){
            if(files+piece.Entries>MaximumWebsiteFiles||bytes+piece.Bytes>room||index+piece.Index>MaximumWebsiteIndex){leftOut++;continue;}
            files+=piece.Entries;bytes+=piece.Bytes;index+=piece.Index;CopyPiece(piece.Path,piece.Output);
        }
        void CopyPiece(string from,string to)
        {
            if(!Directory.Exists(from)){CopyFile(from,to);return;}
            Directories(from,to);foreach(string child in Directory.EnumerateFileSystemEntries(from))CopyPiece(child,Path.Combine(to,Path.GetFileName(child)));
        }
        return leftOut;
    }
    private sealed record WebsitePiece(string Path,string Output,int Entries,long Bytes,long Index);
    private static bool WebsiteRoot(string relative)
    {
        string[] parts=relative.Split('/');
        return parts.Length==1&&parts[0].Equals("WebsiteData",StringComparison.OrdinalIgnoreCase)||parts.Length==3&&parts[0].Equals("ExtensionWebsiteData",StringComparison.OrdinalIgnoreCase)&&parts[2].Equals("WebsiteData",StringComparison.OrdinalIgnoreCase);
    }
    // Applies the snapshot's rules for names, depth, links and size before anything is copied.
    private static WebsitePiece? Measure(string source,string path,string output)
    {
        int entries=0;long bytes=0,index=0;
        void Visit(string item){
            Paths.Relative(Path.GetFileName(item));Protocol.Need(++entries<=MaximumWebsiteFiles,"Website data entries exceed their bound");
            string relative=Path.GetRelativePath(source,item).Replace('\\','/');Paths.Relative(relative);Protocol.Need(relative.Count(c=>c=='/')<32,"Website data nesting exceeds its bound");index+=200+6L*relative.Length;
            Paths.Plain(item);
            if(Directory.Exists(item))foreach(string child in Directory.EnumerateFileSystemEntries(item))Visit(child);
            else{using var input=Paths.Open(item);bytes=checked(bytes+input.Length);}
        }
        try{Visit(path);return new(path,output,entries,bytes,index);}
        catch(Exception error) when(error is InvalidDataException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception){return null;}
    }
    private static void RemoveDirectory(string? path)
    {
        if(path==null||!Directory.Exists(path))return;
        try{Paths.Plain(path);Directory.Delete(path,true);}catch(Exception error) when(error is InvalidDataException or IOException or UnauthorizedAccessException){}
    }
    // Removes copies left by an interrupted update and, after an ordinary update,
    // copies of this same profile that earlier versions made before each update.
    // Copies of other profiles, and Release copies that Return to Release can use, stay.
    private void RemoveBackups(bool interruptedOnly)
    {
        if(!Directory.Exists(backupRoot))return;
        try{
            PrivateCheck(backupRoot,true);
            foreach(string directory in Directory.EnumerateDirectories(backupRoot).ToArray()){
                string name=Path.GetFileName(directory),metadata=Path.Combine(directory,"snapshot.json");if(name.Length!=32||!name.All(char.IsAsciiHexDigitLower))continue;
                try{
                    if(File.Exists(metadata)){
                        if(interruptedOnly)continue;
                        var index=Protocol.Object(Paths.Read(metadata,MaximumIndex),MaximumIndex);ValidateSnapshotMetadata(index);
                        if(Protocol.Text(index,"installIdentity")!=identity||Protocol.Text(index,"profileKey")!=key||Protocol.Text(index,"sourceProfileId")!=sourceProfileId||target.Channel=="development"&&Protocol.Text(index,"channel")=="release")continue;
                    }
                    RemoveDirectory(directory);
                }catch(Exception error) when(error is InvalidDataException or IOException or System.ComponentModel.Win32Exception){}
            }
        }catch(Exception error) when(error is InvalidDataException or IOException or UnauthorizedAccessException){}
    }
    internal async Task CompleteAsync(string wrapper,int installerExitCode)
    {
        Protocol.Need(installerExitCode is 0 or 3010,"A canceled or failed installer cannot commit a profile transition");
        var targetTrust=current with{InstalledChannel=target.Channel,ProfileSchema=target.ProfileSchema,EngineCompatibility=target.EngineCompatibility};
        if(nextId==null){ReplaceMarker(Path.Combine(source,GitHubProfileStamp.FileName),StampBytes(GitHubProfileStamp.Current(targetTrust,target.Version.ToString(3),identity,key,sourceProfileId,lineageRootId)));RemoveBackups(false);return;}
        var start=new ProcessStartInfo(wrapper){UseShellExecute=false,CreateNoWindow=true,WorkingDirectory=Path.GetDirectoryName(wrapper)!,RedirectStandardOutput=true,RedirectStandardError=true};start.ArgumentList.Add("--create-profile");start.ArgumentList.Add(identity);start.ArgumentList.Add(nextId);
        using var process=Process.Start(start)??throw new IOException("Fresh compatible profile creation failed");var output=Drain(process.StandardOutput);var error=Drain(process.StandardError);using var timeout=new CancellationTokenSource(TimeSpan.FromMinutes(2));await process.WaitForExitAsync(timeout.Token);await Task.WhenAll(output,error);Protocol.Need(process.ExitCode==0,"Native compatible profile creation failed");
        string destination=ProfileDirectory(nextId);using var lease=new Paths.DirectoryLease(destination);ValidateOwner(destination,nextId);
        if(retained!=null){VerifySnapshot(retained);CopyTree(Path.Combine(retained,"Profile"),destination,lease,new(StringComparer.OrdinalIgnoreCase){"development-profile-owner.json","profile.lock",GitHubProfileStamp.FileName,"saker-profile-transition-ack.json","saker-profile-transition-notice.json"});}
        var stamp=GitHubProfileStamp.Current(targetTrust,target.Version.ToString(3),identity,key,nextId,lineageRootId);ReplaceMarker(Path.Combine(destination,GitHubProfileStamp.FileName),StampBytes(stamp));
        ReplaceMarker(Path.Combine(destination,"saker-update-preferences.json"),Json(new(){["schemaVersion"]=2,["automaticDownloads"]=automaticDownloads,["channel"]=target.Channel}));
        // A local notice is presented after startup, without copying any page,
        // filename or snapshot content into ordinary browser logs.
        ReplaceMarker(Path.Combine(destination,"saker-profile-transition-notice.json"),Json(new(){["schemaVersion"]=1,["choice"]=ProfileChoice}));
        PublishPreparedReplacement(source,destination,identity,key,sourceProfileId,nextId,sourceStamp,sourceStampBytes,targetTrust,target.Version.ToString(3),installerExitCode);
    }
    // Both directories are fixed native-derived profile roots at the caller.
    // No replacement edge is visible until all target copying/metadata and the
    // successful install's receipt/config checks have completed. A crash before
    // this atomic publication leaves the old stamp, whose normal CanOpen policy
    // refuses any newly installed incompatible channel/schema/engine/version.
    internal static void PublishPreparedReplacement(string sourceDirectory,string targetDirectory,string installIdentity,string profileKey,string sourceId,string targetId,GitHubProfileStamp before,byte[]? beforeBytes,GitHubUpdateTrust targetTrust,string targetVersion,int installerExitCode)
    {
        Protocol.Need(installerExitCode is 0 or 3010,"A canceled or failed installer cannot publish a replacement profile");GitHubProfileStamp.ProfileIdentity(sourceId);Protocol.Transaction(targetId);Protocol.Need(sourceId!=targetId&&!Paths.Same(sourceDirectory,targetDirectory),"A profile cannot replace itself");
        using var sourceHeld=new Paths.DirectoryLease(sourceDirectory);using var targetHeld=new Paths.DirectoryLease(targetDirectory);ValidateOwner(sourceDirectory,sourceId=="default"?null:sourceId,profileKey);ValidateOwner(targetDirectory,targetId,profileKey);before.ValidateContext(installIdentity,profileKey,sourceId);Protocol.Need(before.ReplacementId==null,"Source profile already has a replacement");
        string sourcePath=Path.Combine(sourceDirectory,GitHubProfileStamp.FileName);
        if(beforeBytes==null)Protocol.Need(!File.Exists(sourcePath),"Source profile stamp appeared during installation");
        else Protocol.Need(GitHubProfileStamp.Read(beforeBytes)==before&&Paths.Read(sourcePath,4096).AsSpan().SequenceEqual(beforeBytes),"Source profile stamp changed during installation");
        var ready=GitHubProfileStamp.Read(Paths.Read(Path.Combine(targetDirectory,GitHubProfileStamp.FileName),4096));ready.ValidateContext(installIdentity,profileKey,targetId);Protocol.Need(ready.LineageId==before.LineageId&&ready.LineageRootId==before.LineageRootId&&ready.ReplacementId==null&&ready.CanOpen(targetTrust,targetVersion),"Prepared target profile is not a terminal compatible member of this lineage");
        ReplaceMarker(sourcePath,StampBytes(before with{ReplacementId=targetId}));
    }
    private static async Task Drain(StreamReader reader){char[] buffer=new char[1024];long total=0;int count;while((count=await reader.ReadAsync(buffer))!=0)total=Math.Min(65537,total+count);Protocol.Need(total<=65536,"Native profile result exceeds its bound");}
    private static void ReplaceMarker(string path,byte[] bytes)
    {
        Paths.Plain(path);using var parent=new Paths.DirectoryLease(Path.GetDirectoryName(path)!);if(File.Exists(path)){using var prior=Paths.Open(path);Protocol.Need(prior.Length<=4096,"Existing profile marker exceeds its bound");}
        string temporary=path+".pending-"+Guid.NewGuid().ToString("N");WriteNew(temporary,bytes);File.Move(temporary,path,true);
    }
    // Written field by field: the native build has no reflection-based serializer.
    private static byte[] Json(JsonObject value)=>System.Text.Encoding.UTF8.GetBytes(value.ToJsonString());
    private static byte[] StampBytes(GitHubProfileStamp stamp)=>Json(new(){["schemaVersion"]=2,["installIdentity"]=stamp.InstallIdentity,["profileKey"]=stamp.ProfileKey,["profileId"]=stamp.ProfileId,["lineageRootId"]=stamp.LineageRootId,["lineageId"]=stamp.LineageId,["channel"]=stamp.Channel,["version"]=stamp.Version,["profileSchema"]=stamp.ProfileSchema,["engineCompatibility"]=stamp.EngineCompatibility,["replacementId"]=stamp.ReplacementId});
    private static void WriteNew(string path,byte[] bytes,int maximum=4194304){Protocol.Need(bytes.Length<=maximum,"Profile snapshot metadata exceeds its bound");Paths.Plain(path);using var file=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None);PrivateFile(path);file.Write(bytes);file.Flush(true);}
    private static SecurityIdentifier Sid(string value)=>new(value);
    private static void PrivateDirectory(string path)
    {
        Paths.Plain(path);if(!Directory.Exists(path)){
            var security=new DirectorySecurity();security.SetOwner(Sid(UserSid));security.SetAccessRuleProtection(true,false);foreach(string sid in new[]{UserSid,"S-1-5-18","S-1-5-32-544"})security.AddAccessRule(new FileSystemAccessRule(Sid(sid),FileSystemRights.FullControl,AccessControlType.Allow));new DirectoryInfo(path).Create(security);
        }PrivateCheck(path,true);
    }
    private static void PrivateFile(string path)
    {var security=new FileSecurity();security.SetOwner(Sid(UserSid));security.SetAccessRuleProtection(true,false);foreach(string sid in new[]{UserSid,"S-1-5-18","S-1-5-32-544"})security.AddAccessRule(new FileSystemAccessRule(Sid(sid),FileSystemRights.FullControl,AccessControlType.Allow));new FileInfo(Paths.Long(path)).SetAccessControl(security);}
    private static void PrivateCheck(string path,bool directory)
    {
        Paths.Plain(path);FileSystemSecurity security=directory?new DirectoryInfo(Paths.Long(path)).GetAccessControl():new FileInfo(Paths.Long(path)).GetAccessControl();Protocol.Need(security.AreAccessRulesProtected&&security.GetOwner(typeof(SecurityIdentifier))?.Value==UserSid,"Private profile backup owner/DACL differs");
        var expected=new HashSet<string>(new[]{UserSid,"S-1-5-18","S-1-5-32-544"},StringComparer.Ordinal);var rules=security.GetAccessRules(true,true,typeof(SecurityIdentifier));Protocol.Need(rules.Count==3,"Private profile backup ACE count differs");foreach(FileSystemAccessRule rule in rules)Protocol.Need(!rule.IsInherited&&rule.AccessControlType==AccessControlType.Allow&&rule.InheritanceFlags==InheritanceFlags.None&&rule.PropagationFlags==PropagationFlags.None&&rule.FileSystemRights==FileSystemRights.FullControl&&expected.Remove(rule.IdentityReference.Value),"Private profile backup rights differ");
    }
    public void Dispose(){if(disposed)return;disposed=true;if(!KeepBackup)RemoveDirectory(backup);ownership.Dispose();if(activityPath!=null){Paths.Plain(activityPath);File.Delete(activityPath);}updateLease?.Dispose();sourceLease.Dispose();}
}
