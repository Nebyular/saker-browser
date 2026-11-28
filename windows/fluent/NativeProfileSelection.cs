using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace SakerBrowser;

// IDs, not names or caller paths, cross the installed native-launcher boundary.
// The default profile remains exactly where older protected receipts put it.
internal sealed record NativeProfileSelection(string CurrentId,string DefaultDirectory,string CatalogDirectory,
    string? Wrapper=null,string? InstallationRoot=null,string? InstallIdentity=null,string? ProfileKey=null,string? LauncherSHA=null,string LaunchMode="--launch-current")
{
    internal const string DefaultId="default";
    internal bool IsProtected=>Wrapper!=null;
    internal string NamespaceIdentity=>Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Canonical(DefaultDirectory).ToUpperInvariant())));
    internal static bool ValidId(string id)=>id==DefaultId||id.Length==32&&id.All(c=>c is >= '0' and <= '9' or >= 'a' and <= 'f');
    internal static string RequireId(string id){if(!ValidId(id))throw new InvalidDataException("Choose a known browser profile.");return id;}
    internal static string Canonical(string path)=>Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    internal static bool Same(string a,string b)=>StringComparer.OrdinalIgnoreCase.Equals(Canonical(a),Canonical(b));

    internal static NativeProfileSelection ForCurrentProfile(string directory)
    {
        directory=Canonical(directory);
        if(ProtectedBrowserEntry.TryGetProfileSelection(directory,out var selected))return selected!;
        if(ProtectedBrowserEntry.IsProtectedLaunch)throw new InvalidOperationException("Protected profile selection is unavailable for this launch.");
        // The unprotected developer lane is rooted only in its currently owned
        // ProfileStore directory. Named children have a fixed lexical shape and
        // marker; no metadata-supplied absolute root or admission is accepted.
        string id=DefaultId,defaultDirectory=directory;
        var leaf=new DirectoryInfo(directory);
        if(leaf.Name=="Profile"&&leaf.Parent is {} entry&&entry.Parent?.Name=="Profiles"&&entry.Parent.Parent?.Name=="ProfileManager"){
            RequireId(entry.Name);if(entry.Name==DefaultId)throw new InvalidDataException("Invalid named profile layout.");
            id=entry.Name;defaultDirectory=entry.Parent.Parent.Parent?.FullName??throw new InvalidDataException("Profile ancestry is unavailable.");
        }
        using var current=ProfileMetadataLease.Open(directory,false);
        var result=new NativeProfileSelection(id,defaultDirectory,Path.Combine(defaultDirectory,"ProfileManager"));
        if(id!=DefaultId)result.ValidateExisting(id);
        return result;
    }

    internal string DirectoryFor(string id)
    {
        RequireId(id);
        return id==DefaultId?DefaultDirectory:Path.Combine(CatalogDirectory,"Profiles",id,"Profile");
    }

    internal BrowserTaskbarRelaunch Relaunch(string id,bool restore)
    {
        RequireId(id);ValidateExisting(id);
        var args=new List<string>();string executable;
        if(IsProtected){
            executable=Wrapper!;args.Add(LaunchMode);args.Add(InstallIdentity!);
            if(id!=DefaultId){args.Add("--profile-id");args.Add(id);}
        }else{
            executable=Environment.ProcessPath??throw new InvalidOperationException("Browser executable is unavailable.");
            if(!Same(executable,Path.Combine(AppContext.BaseDirectory,SakerBrowserHostIdentity.Current.ExecutableFile)))throw new InvalidOperationException("Restart is unavailable for this launch mode.");
            args.Add("--profile-directory="+DirectoryFor(id));
        }
        if(restore)args.Add("--restore-session-on-restart");
        return new(executable,args.ToArray(),DirectoryFor(id));
    }

    internal void ValidateExisting(string id)
    {
        RequireId(id);using var lease=ProfileMetadataLease.Open(DirectoryFor(id),false);
        if(id==DefaultId)return;
        string marker=IsProtected?"development-profile-owner.json":"browser-profile-owner.json";
        using var json=JsonDocument.Parse(ProfileMetadataLease.Read(Path.Combine(DirectoryFor(id),marker),4096));
        var root=json.RootElement;
        if(IsProtected){
            MarkerFields(root,["Kind","Version","ProfileManifestSHA256","ProfileId","Profile"]);
            Need(root.GetProperty("Kind").GetString()=="owned-protected-development-named-profile"&&root.GetProperty("Version").GetInt32()==1
                &&root.GetProperty("ProfileManifestSHA256").GetString()==ProfileKey&&root.GetProperty("ProfileId").GetString()==id
                &&Same(root.GetProperty("Profile").GetString()!,DirectoryFor(id)),"Owned profile identity differs.");
        }else{
            MarkerFields(root,["Kind","Version","NamespaceSHA256","ProfileId"]);
            Need(root.GetProperty("Kind").GetString()=="owned-development-browser-profile"&&root.GetProperty("Version").GetInt32()==1
                &&root.GetProperty("NamespaceSHA256").GetString()==NamespaceIdentity&&root.GetProperty("ProfileId").GetString()==id,"Owned developer profile identity differs.");
        }
    }

    internal async Task CreateAsync(string id)
    {
        RequireId(id);if(id==DefaultId)throw new InvalidDataException("The default profile already exists.");
        if(IsProtected){
            // Authenticate and hold the exact protected wrapper through start
            // and completion. The wrapper repeats full receipt/namespace checks.
            await Task.Run(()=>{
                // ProtectedEntryFiles is deliberately thread-affine. Retain
                // start/hash/wait/dispose on this worker, not across an await.
                using var files=new ProtectedEntryFiles(InstallationRoot!);
                var relative=Path.GetRelativePath(InstallationRoot!,Wrapper!).Replace('\\','/');
                Need(relative is "Saker.exe" or "_development/WebKitDevelopment.exe","Known protected profile launcher required.");
                Need(files.Hash(relative)==LauncherSHA,"Protected profile launcher differs.");
                var start=new ProcessStartInfo(Wrapper!){UseShellExecute=false,CreateNoWindow=true,WorkingDirectory=InstallationRoot!,RedirectStandardOutput=true,RedirectStandardError=true};
                start.ArgumentList.Add("--create-profile");start.ArgumentList.Add(InstallIdentity!);start.ArgumentList.Add(id);
                using var process=Process.Start(start)??throw new IOException("Profile creation could not start.");
                var stdout=DrainBounded(process.StandardOutput);var stderr=DrainBounded(process.StandardError);
                process.WaitForExit();Task.WhenAll(stdout,stderr).GetAwaiter().GetResult();
                if(process.ExitCode!=0)throw new IOException("The protected launcher could not create the profile. Existing profiles are unchanged.");
            });
            ValidateExisting(id);return;
        }
        await Task.Run(()=>{
            using var root=ProfileMetadataLease.Open(CatalogDirectory,true);
            string profiles=Path.Combine(CatalogDirectory,"Profiles");using var container=ProfileMetadataLease.Open(profiles,true);
            string entry=Path.Combine(profiles,id);ProfileMetadataLease.CreateNewDirectory(entry);
            using var heldEntry=ProfileMetadataLease.Open(entry,false);
            string profile=Path.Combine(entry,"Profile");ProfileMetadataLease.CreateNewDirectory(profile);
            using var heldProfile=ProfileMetadataLease.Open(profile,false);
            var owner=new Dictionary<string,object>{{"Kind","owned-development-browser-profile"},{"Version",1},{"NamespaceSHA256",NamespaceIdentity},{"ProfileId",id}};
            ProfileMetadataLease.WriteNew(Path.Combine(profile,"browser-profile-owner.json"),JsonSerializer.SerializeToUtf8Bytes(owner));
            ValidateExisting(id);
        });
    }

    private static async Task DrainBounded(StreamReader reader)
    {
        var buffer=new char[512];int total=0,count;
        while((count=await reader.ReadAsync(buffer))!=0)total=Math.Min(16385,total+count);
        if(total>16384)throw new IOException("Unexpected launcher output limit.");
    }
    private static void MarkerFields(JsonElement value,string[] expected)
    {
        Need(value.ValueKind==JsonValueKind.Object,"Owned profile marker object required.");
        var names=value.EnumerateObject().Select(field=>field.Name).ToArray();
        Need(names.Length==expected.Length&&names.Distinct(StringComparer.OrdinalIgnoreCase).Count()==names.Length&&new HashSet<string>(names,StringComparer.Ordinal).SetEquals(expected),"Owned profile marker fields differ.");
    }
    private static void Need(bool value,string message){if(!value)throw new InvalidDataException(message);}
}

// Directory handles exclude delete/rename; all child I/O is NT-relative and
// final-path checked. No profile.json, cookies or website data is read.
internal sealed class ProfileMetadataLease : IDisposable
{
    private readonly List<SafeFileHandle> directories=[];
    [StructLayout(LayoutKind.Sequential)] private struct FileInfo {internal uint Attributes,CreationLow,CreationHigh,AccessLow,AccessHigh,WriteLow,WriteHigh,Volume,SizeHigh,SizeLow,Links,IndexHigh,IndexLow;}
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)] private static extern SafeFileHandle CreateFileW(string path,uint access,uint share,IntPtr security,uint creation,uint flags,IntPtr template);
    [DllImport("kernel32.dll",SetLastError=true)] private static extern bool GetFileInformationByHandle(SafeFileHandle handle,out FileInfo info);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)] private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle,char[] path,uint length,uint flags);
    [StructLayout(LayoutKind.Sequential)] private struct IoStatus {internal IntPtr Status,Information;}
    [StructLayout(LayoutKind.Sequential)] private struct UnicodeString {internal ushort Length,MaximumLength;internal IntPtr Buffer;}
    [StructLayout(LayoutKind.Sequential)] private struct ObjectAttributes {internal int Length;internal IntPtr RootDirectory,ObjectName;internal uint Attributes;internal IntPtr SecurityDescriptor,SecurityQualityOfService;}
    [DllImport("ntdll.dll")] private static extern int NtCreateFile(out SafeFileHandle file,uint access,ref ObjectAttributes attributes,out IoStatus status,IntPtr allocation,uint fileAttributes,uint share,uint disposition,uint options,IntPtr ea,uint eaLength);
    [DllImport("ntdll.dll")] private static extern int NtSetInformationFile(SafeFileHandle file,out IoStatus status,IntPtr information,uint length,int informationClass);
    internal static ProfileMetadataLease Open(string path,bool create)
    {
        path=NativeProfileSelection.Canonical(path);string root=Path.GetPathRoot(path)!;
        if(root.Length!=3||root[1]!=':'||root[2]!='\\')throw new InvalidDataException("A local owned browser profile is required.");
        var result=new ProfileMetadataLease();
        try{
            string current=root;result.Hold(current,true);
            foreach(string segment in path[root.Length..].Split(Path.DirectorySeparatorChar,StringSplitOptions.RemoveEmptyEntries)){
                current=Path.Combine(current,segment);
                if(!Directory.Exists(current)){if(!create)throw new DirectoryNotFoundException("Owned profile metadata is missing.");CreateNewDirectory(current);}
                result.Hold(current);
            }
            return result;
        }catch{result.Dispose();throw;}
    }
    private void Hold(string path,bool volumeRoot=false)
    {
        // Like the updater's held Parent, allow child writes but exclude
        // directory delete/rename. Child I/O below is handle-relative.
        var handle=CreateFileW(path,0x00120081,3,IntPtr.Zero,3,0x02200000,IntPtr.Zero);
        if(handle.IsInvalid){handle.Dispose();throw new Win32Exception(Marshal.GetLastWin32Error());}
        try{Check(handle,path,true);directories.Add(handle);}catch{handle.Dispose();throw;}
    }
    internal static void CreateNewDirectory(string path)
    {
        using var parent=Open(Path.GetDirectoryName(path)!,false);
        using var child=Child(parent,path,true,0x00120081,3,2);
    }
    private static SafeFileHandle Child(ProfileMetadataLease parent,string path,bool directory,uint access,uint share,uint disposition)
    {
        string name=Path.GetFileName(path);
        if(string.IsNullOrEmpty(name)||name is "." or ".."||name.Contains(':')||name.Contains('/')||name.Contains('\\'))throw new InvalidDataException("One metadata child component required.");
        IntPtr text=Marshal.StringToHGlobalUni(name),unicodePointer=IntPtr.Zero;
        try{
            var unicode=new UnicodeString{Length=checked((ushort)(name.Length*2)),MaximumLength=checked((ushort)((name.Length+1)*2)),Buffer=text};
            unicodePointer=Marshal.AllocHGlobal(Marshal.SizeOf<UnicodeString>());Marshal.StructureToPtr(unicode,unicodePointer,false);
            var attributes=new ObjectAttributes{Length=Marshal.SizeOf<ObjectAttributes>(),RootDirectory=parent.directories[^1].DangerousGetHandle(),ObjectName=unicodePointer,Attributes=0x40};
            int status=NtCreateFile(out var file,access,ref attributes,out _,IntPtr.Zero,0x80,share,disposition,0x00200020u|(directory?1u:0x40u),IntPtr.Zero,0);
            if(status<0){file?.Dispose();throw new IOException("Owned metadata child open/create failed: 0x"+status.ToString("x8"));}
            try{Check(file,path,directory);return file;}catch{file.Dispose();throw;}
        }finally{if(unicodePointer!=IntPtr.Zero)Marshal.FreeHGlobal(unicodePointer);Marshal.FreeHGlobal(text);}
    }
    internal static void Check(SafeFileHandle handle,string expected,bool directory)
    {
        if(!GetFileInformationByHandle(handle,out var info))throw new Win32Exception(Marshal.GetLastWin32Error());
        if((info.Attributes&0x400)!=0||((info.Attributes&0x10)!=0)!=directory||!directory&&info.Links!=1)throw new InvalidDataException("Linked or reparse profile metadata is unsupported.");
        var buffer=new char[32768];uint length=GetFinalPathNameByHandleW(handle,buffer,(uint)buffer.Length,0);
        if(length==0||length>=buffer.Length)throw new IOException("Owned metadata path could not be verified.");
        string final=new(buffer,0,(int)length);
        if(!final.StartsWith(@"\\?\",StringComparison.Ordinal)||final.StartsWith(@"\\?\UNC\",StringComparison.OrdinalIgnoreCase)||!NativeProfileSelection.Same(final[4..],expected))throw new InvalidDataException("Owned metadata path differs.");
    }
    internal static byte[] Read(string path,int maximum=65536)
    {
        using var parent=Open(Path.GetDirectoryName(path)!,false);
        using var file=new FileStream(Child(parent,path,false,0x80120000,1,1),FileAccess.Read);
        if(file.Length>maximum)throw new InvalidDataException("Profile metadata exceeds its limit.");
        var bytes=new byte[checked((int)file.Length)];file.ReadExactly(bytes);return bytes;
    }
    internal static void WriteNew(string path,byte[] bytes)
    {
        if(bytes.Length>65536)throw new InvalidDataException("Profile metadata exceeds its limit.");
        using var parent=Open(Path.GetDirectoryName(path)!,false);
        using var file=new FileStream(Child(parent,path,false,0xC0120000,0,2),FileAccess.ReadWrite);
        file.Write(bytes);file.Flush(true);
    }
    internal static void Replace(string path,byte[] bytes)
    {
        if(File.Exists(path))_ = Read(path);
        string temporary=path+".pending-"+Guid.NewGuid().ToString("N");WriteNew(temporary,bytes);
        // A failed transaction preserves its exact temporary metadata; no
        // cleanup/delete can accidentally target a profile or another writer.
        // Rename relative to the already held directory. MoveFileEx would need
        // to reopen that directory with conflicting sharing and would abandon
        // the handle-relative boundary used for this transaction.
        using var parent=Open(Path.GetDirectoryName(path)!,false);
        using var source=Child(parent,temporary,false,0xC0130000,7,1);
        byte[] name=Encoding.Unicode.GetBytes(Path.GetFileName(path));int size=checked(24+name.Length);IntPtr rename=Marshal.AllocHGlobal(size);
        try{
            for(int index=0;index<size;++index)Marshal.WriteByte(rename,index,0);
            Marshal.WriteByte(rename,0,1);Marshal.WriteIntPtr(rename,8,parent.directories[^1].DangerousGetHandle());
            Marshal.WriteInt32(rename,16,name.Length);Marshal.Copy(name,0,rename+20,name.Length);
            int status=NtSetInformationFile(source,out _,rename,(uint)size,10);
            if(status<0)throw new IOException("Profile catalog atomic publication failed: 0x"+status.ToString("x8"));
            Check(source,path,false);
        }finally{Marshal.FreeHGlobal(rename);}
    }
    internal static FileStream Lock(string path)
    {
        using var parent=Open(Path.GetDirectoryName(path)!,false);
        return new FileStream(Child(parent,path,false,0xC0120000,0,3),FileAccess.ReadWrite);
    }
    public void Dispose(){for(int i=directories.Count-1;i>=0;--i)directories[i].Dispose();}
}
