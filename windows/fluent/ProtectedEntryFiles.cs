using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace SakerBrowser;

// Read-only counterpart of the native installer's held-tree checks. No create,
// write, repair, delete or authority-changing operation exists in this helper.
internal sealed class ProtectedEntryFiles : IDisposable
{
    private readonly string root;
    private readonly List<SafeFileHandle> held=[];
    private readonly Dictionary<string,SafeFileHandle> directories=new(StringComparer.OrdinalIgnoreCase),files=new(StringComparer.OrdinalIgnoreCase);
    // Synchronous launch validation belongs to its creating thread. Reuse one
    // small buffer; cache a digest only while its exact read-only/no-write-
    // sharing file handle remains held by this instance.
    private readonly int ownerThread=Environment.CurrentManagedThreadId;
    private readonly byte[] hashBuffer=new byte[64*1024];
    private readonly Dictionary<string,string> digests=new(StringComparer.OrdinalIgnoreCase);
    private bool disposed;
    private bool runtimePolicy,policyConfigured;
    private void Thread(){if(ownerThread!=Environment.CurrentManagedThreadId)throw new InvalidOperationException("Protected entry validation belongs to its creating thread.");ObjectDisposedException.ThrowIf(disposed,this);}
    internal static string KnownLocalApplicationData()
    {
        var id=new Guid("f1b32785-6fba-4fcf-9d55-7b8e7f157091");
        Marshal.ThrowExceptionForHR(SHGetKnownFolderPath(ref id,0,IntPtr.Zero,out var pointer));
        try{return Path.GetFullPath(Marshal.PtrToStringUni(pointer)??throw new InvalidDataException("Local profile root is unavailable."));}
        finally{Marshal.FreeCoTaskMem(pointer);}
    }
    internal ProtectedEntryFiles(string directory)
    {
        root=Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        try{
        var volume=Path.GetPathRoot(root)!;
        Need(volume.Length==3 && char.IsAsciiLetter(volume[0]) && volume[1]==':' && volume[2]=='\\',"Local protected volume required.");
        var parent=CreateFileW(volume,0x00120080,3,IntPtr.Zero,3,0x02200000,IntPtr.Zero);
        if(parent.IsInvalid){parent.Dispose();throw new Win32Exception();}
        held.Add(parent);Check(parent,volume,true);
        string current=volume;
        foreach(var segment in root[volume.Length..].Split('\\')){
            current=Path.Combine(current,segment);parent=OpenChild(parent,segment,current,true);held.Add(parent);
        }
        VerifySecurity(parent,"",true);directories[""]=parent;
        }catch{Dispose();throw;}
    }
    internal byte[] Read(string relative,int maximum)
    {
        Thread();
        var file=File(relative);long size=RandomAccess.GetLength(file);Need(size>=0 && size<=maximum,"Protected metadata exceeds its limit.");
        var bytes=new byte[checked((int)size)];int offset=0;
        while(offset<bytes.Length){int count=RandomAccess.Read(file,bytes.AsSpan(offset),offset);Need(count>0,"Protected metadata is incomplete.");offset+=count;}
        Need(RandomAccess.GetLength(file)==size,"Protected metadata changed.");return bytes;
    }
    internal void ConfigureRuntimeAccessPolicy(JsonElement authenticatedReceipt)
    {
        Thread();
        // PrepareLaunch supplies the JsonElement parsed from this exact held,
        // read-only receipt. No other payload may have been admitted first.
        Need(!policyConfigured && files.Count==1 && files.ContainsKey("_development/install-receipt.json"),"Read the protected receipt before configuring runtime access.");
        runtimePolicy=RendererRuntimeAccess.ReadPolicy(authenticatedReceipt);policyConfigured=true;
    }
    internal string Hash(string relative,long maximum=134217728)
    {
        Thread();
        Need(maximum is >0 and <=268435456,"Protected artifact bound is invalid.");
        var file=File(relative);long size=RandomAccess.GetLength(file);Need(size>=0 && size<=maximum,"Protected artifact exceeds its limit.");
        if(digests.TryGetValue(relative,out var cached))return cached;
        using var digest=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);long offset=0;int count;
        while((count=RandomAccess.Read(file,hashBuffer,offset))>0){digest.AppendData(hashBuffer,0,count);offset+=count;}
        Need(offset==size && RandomAccess.GetLength(file)==size,"Protected artifact changed.");var result=Convert.ToHexStringLower(digest.GetHashAndReset());digests.Add(relative,result);return result;
    }
    internal long Length(string relative){Thread();return RandomAccess.GetLength(File(relative));}
    internal IReadOnlyList<string> FilePaths()
    {
        Thread();
        var result=new List<string>();var seen=new HashSet<string>(StringComparer.OrdinalIgnoreCase);int directoryCount=0;
        void Walk(string relative,int depth){
            Need(depth<=128 && ++directoryCount<=10000,"Protected directory closure exceeds its bound.");
            Directory(relative);var path=relative.Length==0?root:Path.Combine(root,relative.Replace('/','\\'));
            foreach(var entry in System.IO.Directory.EnumerateFileSystemEntries(path)){
                var name=Path.GetFileName(entry);Validate(name);Need(!name.Contains('/'),"One protected component required.");
                var child=relative.Length==0?name:relative+"/"+name;Validate(child);Need(seen.Add(child),"Duplicate protected path.");
                // A reparse leaf is opened itself and rejected by the existing
                // held no-reparse check before any descendant enumeration.
                if(System.IO.Directory.Exists(entry))Walk(child,depth+1);
                else{_=File(child);Need(result.Count<10000,"Protected file closure exceeds its bound.");result.Add(child);}
            }
        }
        Walk("",0);return result;
    }
    private SafeFileHandle Directory(string relative)
    {
        if(directories.TryGetValue(relative,out var cached))return cached;
        Validate(relative);var split=relative.LastIndexOf('/');var parent=split<0?"":relative[..split];var name=relative[(split+1)..];
        var file=OpenChild(Directory(parent),name,Path.Combine(root,relative.Replace('/','\\')),true);
        held.Add(file);VerifySecurity(file,relative,true);directories.Add(relative,file);return file;
    }
    private SafeFileHandle File(string relative)
    {
        Validate(relative);if(files.TryGetValue(relative,out var cached))return cached;
        var split=relative.LastIndexOf('/');var parent=split<0?"":relative[..split];
        var file=OpenChild(Directory(parent),relative[(split+1)..],Path.Combine(root,relative.Replace('/','\\')),false);
        held.Add(file);VerifySecurity(file,relative,false);files.Add(relative,file);return file;
    }
    private static SafeFileHandle OpenChild(SafeFileHandle parent,string name,string expected,bool directory)
    {
        Validate(name);Need(!name.Contains('/'),"One protected component required.");
        IntPtr text=Marshal.StringToHGlobalUni(name),unicodePointer=IntPtr.Zero;
        try{
            var unicode=new UnicodeString{Length=checked((ushort)(name.Length*2)),MaximumLength=checked((ushort)((name.Length+1)*2)),Buffer=text};
            unicodePointer=Marshal.AllocHGlobal(Marshal.SizeOf<UnicodeString>());Marshal.StructureToPtr(unicode,unicodePointer,false);
            var attributes=new ObjectAttributes{Length=Marshal.SizeOf<ObjectAttributes>(),RootDirectory=parent.DangerousGetHandle(),ObjectName=unicodePointer,Attributes=0x40};
            int status=NtCreateFile(out var file,0x00120081,ref attributes,out _,IntPtr.Zero,0,1,1,0x00200020u|(directory?1u:0x40u),IntPtr.Zero,0);
            if(status<0){file?.Dispose();throw new IOException("Protected component could not be opened.");}
            try{Check(file,expected,directory);return file;}catch{file.Dispose();throw;}
        }finally{if(unicodePointer!=IntPtr.Zero)Marshal.FreeHGlobal(unicodePointer);Marshal.FreeHGlobal(text);}
    }
    private static void Check(SafeFileHandle file,string expected,bool directory)
    {
        if(!GetFileInformationByHandle(file,out var info))throw new Win32Exception();
        Need((info.Attributes&0x400)==0 && ((info.Attributes&0x10)!=0)==directory,"Protected reparse/object type refused.");
        var buffer=new char[32768];uint count=GetFinalPathNameByHandleW(file,buffer,(uint)buffer.Length,0);
        Need(count>0 && count<buffer.Length,"Protected handle path unavailable.");var actual=new string(buffer,0,(int)count);
        Need(actual.StartsWith(@"\\?\",StringComparison.Ordinal) && !actual.StartsWith(@"\\?\UNC\",StringComparison.OrdinalIgnoreCase)
            && Path.TrimEndingDirectorySeparator(actual[4..]).Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(expected)),StringComparison.OrdinalIgnoreCase),"Protected handle path differs.");
    }
    private void VerifySecurity(SafeFileHandle file,string relative,bool directory)
    {
        uint status=GetSecurityInfo(file,1,7,out _,out _,out _,out _,out var pointer);if(status!=0)throw new Win32Exception((int)status);
        try{
            var bytes=new byte[GetSecurityDescriptorLength(pointer)];Marshal.Copy(pointer,bytes,0,bytes.Length);var descriptor=new RawSecurityDescriptor(bytes,0);
            RendererRuntimeAccess.ValidateDescriptor(descriptor,relative,directory,runtimePolicy);
        }finally{LocalFree(pointer);}
    }
    private static void Validate(string relative)
    {
        Need(relative.Length is >0 and <=2048 && !relative.Any(c=>c<32 || "\\:*?\"<>|".Contains(c)),"Protected relative path required.");
        foreach(var part in relative.Split('/'))Need(part is not "" and not "." and not ".." && !part.EndsWith('.') && !part.EndsWith(' ') && !RendererRuntimeAccess.IsReservedComponent(part),"Protected path alias refused.");
    }
    private static void Need(bool condition,string message){if(!condition)throw new InvalidDataException(message);}
    public void Dispose(){if(ownerThread!=Environment.CurrentManagedThreadId)throw new InvalidOperationException("Protected entry validation belongs to its creating thread.");if(disposed)return;disposed=true;digests.Clear();for(int index=held.Count-1;index>=0;--index)held[index].Dispose();held.Clear();}
    [StructLayout(LayoutKind.Sequential)] private struct UnicodeString {internal ushort Length,MaximumLength;internal IntPtr Buffer;}
    [StructLayout(LayoutKind.Sequential)] private struct ObjectAttributes {internal int Length;internal IntPtr RootDirectory,ObjectName;internal uint Attributes;internal IntPtr SecurityDescriptor,SecurityQualityOfService;}
    [StructLayout(LayoutKind.Sequential)] private struct IoStatus {internal IntPtr Status,Information;}
    [StructLayout(LayoutKind.Sequential)] private struct FileInformation {internal uint Attributes;internal System.Runtime.InteropServices.ComTypes.FILETIME Creation,Access,Write;internal uint Volume,SizeHigh,SizeLow,Links,IndexHigh,IndexLow;}
    [DllImport("ntdll.dll")] private static extern int NtCreateFile(out SafeFileHandle file,uint access,ref ObjectAttributes attributes,out IoStatus status,IntPtr allocation,uint fileAttributes,uint share,uint disposition,uint options,IntPtr ea,uint eaLength);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)] private static extern SafeFileHandle CreateFileW(string name,uint access,uint share,IntPtr security,uint disposition,uint flags,IntPtr template);
    [DllImport("kernel32.dll",SetLastError=true)] private static extern bool GetFileInformationByHandle(SafeFileHandle file,out FileInformation information);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)] private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file,char[] buffer,uint count,uint flags);
    [DllImport("advapi32.dll")] private static extern uint GetSecurityInfo(SafeFileHandle file,int type,uint information,out IntPtr owner,out IntPtr group,out IntPtr dacl,out IntPtr sacl,out IntPtr descriptor);
    [DllImport("advapi32.dll")] private static extern uint GetSecurityDescriptorLength(IntPtr descriptor);
    [DllImport("kernel32.dll")] private static extern IntPtr LocalFree(IntPtr pointer);
    [DllImport("shell32.dll")] private static extern int SHGetKnownFolderPath(ref Guid id,uint flags,IntPtr token,out IntPtr path);
}
