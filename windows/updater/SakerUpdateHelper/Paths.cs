using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

[assembly:DefaultDllImportSearchPaths(DllImportSearchPath.System32)]

internal static class Paths
{
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)]static extern SafeFileHandle CreateFileW(string name,uint access,uint share,IntPtr security,uint creation,uint flags,IntPtr template);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)]static extern uint GetFinalPathNameByHandleW(SafeFileHandle file,[Out]char[] path,uint length,uint flags);
    [StructLayout(LayoutKind.Sequential)]private struct FileInformation {
        internal uint Attributes;
        internal System.Runtime.InteropServices.ComTypes.FILETIME Created,Accessed,Written;
        internal uint VolumeSerial,SizeHigh,SizeLow,Links,IndexHigh,IndexLow;
    }
    [DllImport("kernel32.dll",SetLastError=true)][return:MarshalAs(UnmanagedType.Bool)]static extern bool GetFileInformationByHandle(SafeFileHandle file,out FileInformation information);
    [DllImport("advapi32.dll")]static extern uint GetSecurityInfo(SafeFileHandle handle,int type,uint information,out IntPtr owner,out IntPtr group,out IntPtr dacl,out IntPtr sacl,out IntPtr descriptor);
    [DllImport("advapi32.dll")]static extern uint GetSecurityDescriptorLength(IntPtr descriptor);
    [DllImport("kernel32.dll")]static extern IntPtr LocalFree(IntPtr value);
    internal static bool Same(string left,string right)=>Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)).Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)),StringComparison.OrdinalIgnoreCase);
    internal static string Absolute(string value)
    {
        Protocol.Need(value.Length is >3 and <=32000&&value[1]==':'&&value[2]=='\\'&&!value.Contains('/')&&!value.StartsWith(@"\\")&&value==Path.GetFullPath(value),"Canonical local absolute path required");
        foreach(string part in value[3..].Split('\\'))Relative(part);return value;
    }
    // Website data is stored under paths longer than 260 characters. The extended
    // form of an already checked absolute path opens them; .NET adds it itself.
    internal static string Long(string path)=>@"\\?\"+Absolute(path);
    internal static string Relative(string value)
    {
        Protocol.Need(value.Length is >0 and <=2048&&!Path.IsPathRooted(value)&&!value.Any(c=>c<32||"\\:*?\"<>|".Contains(c)),"Canonical relative archive path required");
        foreach(string part in value.Split('/')){
            Protocol.Need(part is not "" and not "." and not ".."&&!part.EndsWith('.')&&!part.EndsWith(' '),"Archive traversal/trailing character refused");
            string stem=part.Split('.')[0];Protocol.Need(!new[]{"CON","PRN","AUX","NUL","COM1","COM2","COM3","COM4","COM5","COM6","COM7","COM8","COM9","LPT1","LPT2","LPT3","LPT4","LPT5","LPT6","LPT7","LPT8","LPT9"}.Contains(stem,StringComparer.OrdinalIgnoreCase),"Reserved Windows archive name refused");
        }return value;
    }
    internal static void Plain(string path)
    {
        string? current=Absolute(path);while(current!=null){if(File.Exists(current)||Directory.Exists(current))Protocol.Need((File.GetAttributes(current)&FileAttributes.ReparsePoint)==0,"Linked update path refused");current=Path.GetDirectoryName(current);}
    }
    internal static FileStream Open(string path,bool protect=false)
    {
        Plain(path);var handle=CreateFileW(Long(path),0x80120000,1,IntPtr.Zero,3,0x00200000,IntPtr.Zero);
        if(handle.IsInvalid){handle.Dispose();throw new Win32Exception();}
        try{
            Check(handle,path,false);
            if(protect)Protect(handle);
            return new FileStream(handle,FileAccess.Read,65536,false);
        }catch{handle.Dispose();throw;}
    }
    private static void Check(SafeFileHandle handle,string expected,bool directory)
    {
        if(!GetFileInformationByHandle(handle,out var information))throw new Win32Exception(Marshal.GetLastWin32Error());
        Protocol.Need((information.Attributes&0x400)==0&&((information.Attributes&0x10)!=0)==directory,"Linked update object or directory type differs");
        Protocol.Need(directory||information.Links==1,"Hard-linked update or profile file refused");
        char[] chars=new char[32768];uint count=GetFinalPathNameByHandleW(handle,chars,(uint)chars.Length,0);
        Protocol.Need(count>0&&count<chars.Length,"Held update object path unavailable");
        string actual=new(chars,0,(int)count);
        Protocol.Need(actual.StartsWith(@"\\?\",StringComparison.Ordinal)&&!actual.StartsWith(@"\\?\UNC\",StringComparison.OrdinalIgnoreCase)&&Same(actual[4..],expected),"Held update object identity differs");
    }
    // RunAs and Windows Installer reopen paths, rather than inheriting our file
    // handles. Pin every cache ancestor without DELETE sharing so that verified
    // files cannot acquire a different namespace during that handoff. WRITE
    // sharing permits ordinary child extraction/log creation; no installed app
    // directory is held, so native/MSI transactional replacement remains free.
    internal sealed class DirectoryLease : IDisposable
    {
        private readonly List<SafeFileHandle> handles=[];
        private readonly HashSet<string> directories=new(StringComparer.OrdinalIgnoreCase);
        private readonly string cache;
        internal DirectoryLease(string cache)
        {
            this.cache=Absolute(cache);string volume=Path.GetPathRoot(cache)!;
            Protocol.Need(volume.Length==3&&volume[1]==':'&&volume[2]=='\\',"Local update cache volume required");
            try{
                Hold(volume);string current=volume;
                foreach(string part in cache[volume.Length..].Split('\\',StringSplitOptions.RemoveEmptyEntries)){current=Path.Combine(current,part);Hold(current);}
            }catch{Dispose();throw;}
        }
        private void Hold(string path)
        {
            var handle=CreateFileW(path.Length==3?path:Long(path),0x00120081,3,IntPtr.Zero,3,0x02200000,IntPtr.Zero);
            if(handle.IsInvalid){handle.Dispose();throw new Win32Exception(Marshal.GetLastWin32Error());}
            try{Check(handle,path,true);Protocol.Need(directories.Add(Path.TrimEndingDirectorySeparator(path)),"Duplicate held cache directory");handles.Add(handle);}
            catch{handle.Dispose();throw;}
        }
        internal void EnsureDirectory(string path)
        {
            Absolute(path);Protocol.Need(Same(path,cache)||path.StartsWith(cache+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase),"Extraction directory must stay in the held cache");
            if(directories.Contains(Path.TrimEndingDirectorySeparator(path)))return;
            string parent=Path.GetDirectoryName(path)??throw new InvalidDataException("Extraction parent missing");EnsureDirectory(parent);
            Directory.CreateDirectory(path);Hold(path);
        }
        public void Dispose(){for(int index=handles.Count-1;index>=0;--index)handles[index].Dispose();handles.Clear();directories.Clear();}
    }
    internal static byte[] Read(string path,int maximum,bool protect=false)
    {using var file=Open(path,protect);Protocol.Need(file.Length is >0&&file.Length<=maximum,"Bounded update file required");byte[] bytes=new byte[(int)file.Length];file.ReadExactly(bytes);return bytes;}
    internal static string Hash(Stream file){file.Position=0;string hash=Convert.ToHexStringLower(SHA256.HashData(file));file.Position=0;return hash;}
    internal static void Protect(SafeFileHandle handle)
    {
        uint status=GetSecurityInfo(handle,1,7,out _,out _,out _,out _,out var pointer);if(status!=0)throw new Win32Exception((int)status);
        try{
            byte[] bytes=new byte[GetSecurityDescriptorLength(pointer)];Marshal.Copy(pointer,bytes,0,bytes.Length);var sd=new RawSecurityDescriptor(bytes,0);
            Protocol.Need(sd.Owner?.Value=="S-1-5-32-544"&&(sd.ControlFlags&ControlFlags.DiscretionaryAclProtected)!=0&&sd.DiscretionaryAcl?.Count==3,"Protected update input owner/DACL required");
            var expected=new Dictionary<string,int>{{"S-1-5-18",0x1f01ff},{"S-1-5-32-544",0x1f01ff},{"S-1-5-32-545",0x1200a9}};
            foreach(GenericAce ace in sd.DiscretionaryAcl!){Protocol.Need(ace is CommonAce,"Explicit update input ACE required");var allow=(CommonAce)ace;Protocol.Need(allow.AceType==AceType.AccessAllowed&&!allow.IsCallback&&allow.OpaqueLength==0&&allow.AceFlags==AceFlags.None&&expected.Remove(allow.SecurityIdentifier.Value,out int mask)&&mask==allow.AccessMask,"Protected update input rights differ");}
        }finally{LocalFree(pointer);}
    }
}
