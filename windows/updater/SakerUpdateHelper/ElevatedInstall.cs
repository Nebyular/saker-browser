using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json.Nodes;
using SakerBrowser;

// The only part that runs with administrator rights. The user can write to the
// download folder, and so can any other program the user runs, so nothing that
// was checked there is trusted here. The installed helper, which only
// administrators can change, is what Windows asks permission for:
//   Start  copies itself to a new folder in Program Files that only
//          administrators can write, and starts that copy. The installed file
//          is then free for the installer to replace.
//   Run    copies the update into that folder, checks the signature, version and
//          hash of that copy with the installed trust file, and installs from it.
internal static class ElevatedInstall
{
    private const string StartMode="--install-start",RunMode="--install-run",HelperFile="SakerUpdateHelper.exe",ActiveFile="active",ResultFile="result.json",LogFile="installer.log",FolderPrefix="Saker Update ";
    // Owner Administrators; SYSTEM and Administrators full access; Users read. The same rights as installed files.
    private const string Security="O:BAD:P(A;;FA;;;SY)(A;;FA;;;BA)(A;;0x1200a9;;;BU)";
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)][return:MarshalAs(UnmanagedType.Bool)]private static extern bool MoveFileExW(string existing,string? replacement,uint flags);

    internal static bool Handles(string[] args)=>args.Length==8&&args[0] is StartMode or RunMode;
    internal static string InstalledHelper(string root)=>Path.Combine(root,"Assets","UpdateHelper",HelperFile);
    private static string Folder(string transaction)=>Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),FolderPrefix+Protocol.Transaction(transaction));

    // ---- Without administrator rights: asks Windows, waits, reads the result.
    internal static async Task<int> RequestAsync(Program.Request request,Action<bool> launched)
    {
        var start=new ProcessStartInfo(InstalledHelper(request.Root)){UseShellExecute=true,Verb="runas",WorkingDirectory=Environment.SystemDirectory,WindowStyle=ProcessWindowStyle.Hidden};
        foreach(string argument in new[]{StartMode,request.Root,request.Identity,request.Mode,request.Channel,request.Tag,request.ExplicitReleaseReturn?"1":"0",request.Cache})start.ArgumentList.Add(argument);
        try{
            using var process=Process.Start(start)??throw new IOException("Installer did not start");await process.WaitForExitAsync();
            Protocol.Need(process.ExitCode==0,"The update could not be prepared for installation");
        }catch(System.ComponentModel.Win32Exception error) when(error.NativeErrorCode==1223){throw new InvalidDataException("Windows was not given permission to install the update. Saker was not changed.");}
        launched(true);string folder=Folder(Path.GetFileName(request.Cache));
        while(Active(folder))await Task.Delay(500);
        // The access check proves that an administrator process wrote this result.
        var result=Protocol.Object(Paths.Read(Path.Combine(folder,ResultFile),16384,true));
        try{File.Copy(Path.Combine(folder,LogFile),Path.Combine(request.Cache,LogFile),false);}catch(IOException){}catch(UnauthorizedAccessException){}
        if(!result["started"]!.GetValue<bool>()){launched(false);throw new InvalidDataException(Protocol.Text(result,"message"));}
        return(int)Protocol.Number(result,"code");
    }
    // The elevated copy holds this file open, unshared, for as long as it runs.
    private static bool Active(string folder)
    {
        try{using var file=new FileStream(Path.Combine(folder,ActiveFile),FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);return false;}
        catch(IOException error) when(error.HResult==unchecked((int)0x80070020)){return true;}
    }

    // ---- With administrator rights.
    internal static int Execute(string[] args)
    {
        try{
            Protocol.Need(new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator),"Administrator rights required");
            var request=Program.InstallRequest(args[1],args[2],args[3],args[4],args[5],args[6]=="1",args[7]);
            string folder=Folder(Path.GetFileName(request.Cache));
            if(args[0]==StartMode)Start(args,request,folder);else Run(request,folder);
            return 0;
        }catch{return 1;}
    }
    private static void Start(string[] args,Program.Request request,string folder)
    {
        string own=Environment.ProcessPath!;Protocol.Need(Paths.Same(own,InstalledHelper(request.Root)),"Installed update helper required");
        RemoveFinished();Protocol.Need(!Directory.Exists(folder)&&!File.Exists(folder),"Previous installation folder is preserved");
        CreateDirectory(folder);string copy=Path.Combine(folder,HelperFile);
        using(var input=Paths.Open(own,true))Copy(input,copy,input.Length);
        args=[RunMode,..args[1..]];using var process=Child(copy,args);
        // Report success only once the copy holds its file, so the waiting helper cannot look too early.
        string active=Path.Combine(folder,ActiveFile);
        try{for(int attempt=0;!File.Exists(active);attempt++)Protocol.Need(attempt<600&&!process.WaitForExit(100),"The installation copy did not start");}
        catch{if(!process.HasExited)process.Kill();throw;} // Never install after a failure was reported.
    }
    private static void Run(Program.Request request,string folder)
    {
        string own=Environment.ProcessPath!;Protocol.Need(Paths.Same(own,Path.Combine(folder,HelperFile)),"Installation copy required");
        using var self=Paths.Open(own,true);using var active=CreateFile(Path.Combine(folder,ActiveFile),FileShare.None);
        bool started=false;int code=-1;string? message=null;
        try{WaitForInstalledHelper(request,self);code=Install(request,folder,()=>started=true);}
        catch(Exception error){message=error is InvalidDataException?error.Message:"The update could not be installed.";}
        foreach(string name in new[]{"update.msi","update.zip"})try{File.Delete(Path.Combine(folder,name));}catch(IOException){}catch(UnauthorizedAccessException){}
        try{Directory.Delete(Path.Combine(folder,"extracted"),true);}catch(IOException){}catch(UnauthorizedAccessException){}
        using(var file=CreateFile(Path.Combine(folder,ResultFile),FileShare.None))file.Write(System.Text.Encoding.UTF8.GetBytes(new JsonObject{["schemaVersion"]=1,["started"]=started,["code"]=code,["message"]=message}.ToJsonString()));
        // This program cannot delete itself while it runs; Windows removes what is left at the next restart.
        foreach(string name in new[]{HelperFile,ActiveFile,ResultFile,LogFile})_=MoveFileExW(Path.Combine(folder,name),null,4);_=MoveFileExW(folder,null,4);
    }
    // The installer must find no Saker program running, so wait until Start has left the installed file.
    private static void WaitForInstalledHelper(Program.Request request,FileStream self)
    {
        string installed=InstalledHelper(request.Root);
        for(int attempt=0;;attempt++){
            try{using var file=new FileStream(installed,FileMode.Open,FileAccess.ReadWrite,FileShare.Read);break;}
            catch(Exception error) when(error is IOException or UnauthorizedAccessException&&attempt<120){Thread.Sleep(500);}
        }
        using var held=Paths.Open(installed,true);Protocol.Need(Paths.Hash(held)==Paths.Hash(self),"Installation copy differs from the installed update helper");
    }
    private static int Install(Program.Request request,string folder,Action starting)
    {
        var receipt=Program.Receipt(request);var version=Program.InstalledVersion(request,Program.ReceiptHost(request,receipt));
        byte[] config=Paths.Read(Path.Combine(request.Root,"Assets","SakerUpdates.json"),16384,true),envelope=Paths.Read(request.Envelope,131072);
        var release=Protocol.Verify(config,envelope,version,request.Channel,request.Tag,request.ExplicitReleaseReturn);
        Protocol.Need(!request.ExplicitReleaseReturn||request.Mode=="msi","Explicit older Release return requires Windows Installer");
        var artifact=request.Mode=="msi"?release.MSI:release.Legacy;string local=Path.Combine(folder,request.Mode=="msi"?"update.msi":"update.zip");
        Protocol.Need(new DriveInfo(Path.GetPathRoot(folder)!).AvailableFreeSpace>=artifact.Bytes*3+536870912,"More free space is required to install the update");
        using(var input=Paths.Open(request.Artifact)){Protocol.Need(input.Length==artifact.Bytes,"Downloaded update artifact differs");Copy(input,local,artifact.Bytes);}
        // From here on only this folder is read; the download folder no longer matters.
        using var held=Paths.Open(local,true);Protocol.Need(held.Length==artifact.Bytes&&Paths.Hash(held)==artifact.SHA256,"Downloaded update artifact differs");
        if(request.Mode=="legacy"){
            string extraction=Extract(held,folder),stage=Path.Combine(extraction,"stage"),tool=Path.Combine(extraction,"tools","WebKitDevelopment.exe");
            Protocol.Need(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Paths.Read(Path.Combine(stage,"_evidence","manifest.json"),4194304,true)))==release.StageSHA256,"Extracted stage manifest differs");
            using var toolFile=Paths.Open(tool,true);Protocol.Need(Paths.Hash(toolFile)==release.ToolSHA256,"Signed legacy native tool differs");
            return Wait(tool,["--update-in-place",stage,release.StageSHA256,"--install-identity",request.Identity],starting);
        }
        string log=Path.Combine(folder,LogFile);CreateFile(log,FileShare.None).Dispose();
        var arguments=new List<string>{"/i",local,"/passive","/norestart","MSIRESTARTMANAGERCONTROL=Disable","/L*v",log};
        if(request.ExplicitReleaseReturn)arguments.Add("SAKER_EXPLICIT_RELEASE_REVERT=1");
        return Wait(Path.Combine(Environment.SystemDirectory,"msiexec.exe"),arguments,starting);
    }
    private static int Wait(string file,IEnumerable<string> arguments,Action starting){starting();using var process=Child(file,arguments);process.WaitForExit();return process.ExitCode;}
    private static Process Child(string file,IEnumerable<string> arguments)
    {
        // PATH can hold folders the user chose; an elevated program must not look for its libraries there.
        var start=new ProcessStartInfo(file){UseShellExecute=false,WorkingDirectory=Environment.SystemDirectory};start.Environment["PATH"]=Environment.SystemDirectory+";"+Path.GetDirectoryName(Environment.SystemDirectory);
        foreach(string argument in arguments)start.ArgumentList.Add(argument);return Process.Start(start)??throw new IOException("Installer did not start");
    }
    private static string Extract(FileStream input,string folder)
    {
        string output=Path.Combine(folder,"extracted");var directories=new HashSet<string>(StringComparer.OrdinalIgnoreCase){folder};
        void Ensure(string directory){if(directories.Contains(directory))return;Ensure(Path.GetDirectoryName(directory)!);CreateDirectory(directory);directories.Add(directory);}
        input.Position=0;using var zip=new ZipArchive(input,ZipArchiveMode.Read,true);Protocol.Need(zip.Entries.Count is >0 and <=10000,"Bounded legacy ZIP entries required");
        var names=new HashSet<string>(StringComparer.OrdinalIgnoreCase);long total=0;bool tool=false;
        foreach(var entry in zip.Entries){
            string name=entry.FullName;Protocol.Need(!name.EndsWith('/'),"Legacy ZIP must contain file entries only");Paths.Relative(name);Protocol.Need(names.Add(name)&&((entry.ExternalAttributes>>16)&0xf000)!=0xa000,"Duplicate or linked ZIP entry refused");
            Protocol.Need(name=="tools/WebKitDevelopment.exe"||name.StartsWith("stage/",StringComparison.Ordinal),"Closed stage/tool ZIP topology required");
            Protocol.Need(entry.Length is >=0 and <=268435456&&(total=checked(total+entry.Length))<=1207959552,"Bounded legacy extracted payload required");
            string path=Path.Combine(output,name.Replace('/',Path.DirectorySeparatorChar));Ensure(Path.GetDirectoryName(path)!);
            using var source=entry.Open();Copy(source,path,entry.Length);tool|=name=="tools/WebKitDevelopment.exe";
        }
        Protocol.Need(tool&&names.Contains("stage/_evidence/manifest.json"),"Legacy ZIP required entries missing");return output;
    }
    private static void Copy(Stream source,string path,long length)
    {
        using var destination=CreateFile(path,FileShare.None);byte[] buffer=new byte[65536];long copied=0;int read;
        while((read=source.Read(buffer))!=0){copied=checked(copied+read);Protocol.Need(copied<=length,"Update bytes exceed their declared length");destination.Write(buffer,0,read);}
        Protocol.Need(copied==length,"Update length differs");destination.Flush(true);
    }
    // Owner and access are set as the item is created, so there is no moment when the user could change it.
    private static FileStream CreateFile(string path,FileShare share)
    {var security=new FileSecurity();security.SetSecurityDescriptorSddlForm(Security);return new FileInfo(path).Create(FileMode.CreateNew,FileSystemRights.Read|FileSystemRights.Write,share,65536,FileOptions.None,security);}
    private static void CreateDirectory(string path)
    {var security=new DirectorySecurity();security.SetSecurityDescriptorSddlForm(Security);Protocol.Need(!Directory.Exists(path)&&!File.Exists(path),"Previous installation folder is preserved");new DirectoryInfo(path).Create(security);}
    // Folders whose removal at restart did not happen. One that is still in use is left alone.
    private static void RemoveFinished()
    {
        foreach(string folder in Directory.EnumerateDirectories(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),FolderPrefix+"*").ToArray()){
            string transaction=Path.GetFileName(folder)[FolderPrefix.Length..];if(transaction.Length!=32||!transaction.All(char.IsAsciiHexDigitLower))continue;
            try{if(File.Exists(Path.Combine(folder,ActiveFile))&&Active(folder))continue;Paths.Plain(folder);Directory.Delete(folder,true);}catch(Exception error) when(error is IOException or UnauthorizedAccessException or InvalidDataException){}
        }
    }
}
