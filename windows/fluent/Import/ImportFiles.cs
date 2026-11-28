using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using System.Text;

namespace SakerBrowser;

// All source IO is called on the import worker. Hold deny-write/delete handles
// while parsing/copying, and validate the handle's final path after opening:
// an ancestor junction swapped between validation and open cannot redirect us.
internal static class ImportFiles
{
    internal const int TextLimit=20*1024*1024;
    internal static string Validate(string path,bool directory=false)
    {
        if(!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\",StringComparison.Ordinal) || path.Contains('\0'))throw new InvalidDataException("Choose a local absolute file or browser profile path");
        var full=Path.GetFullPath(path);
        if(full.Length>1024 || full[2..].Contains(':'))throw new InvalidDataException("Unsupported import path");
        for(var current=full;!string.IsNullOrEmpty(current);current=Path.GetDirectoryName(current)){
            if(File.Exists(current) || Directory.Exists(current))if((File.GetAttributes(current)&FileAttributes.ReparsePoint)!=0)throw new InvalidDataException("Import paths must not contain links or reparse points");
        }
        if(directory ? !Directory.Exists(full) : !File.Exists(full))throw new FileNotFoundException("The selected browser data is unavailable",full);
        return full;
    }
    internal static FileStream Open(string path,long limit)
    {
        var full=Validate(path);
        var stream=new FileStream(full,FileMode.Open,FileAccess.Read,FileShare.Read,65536,FileOptions.SequentialScan);
        try {
            if(stream.Length>limit)throw new InvalidDataException("Browser data exceeds the import size limit");
            VerifyOpenPath(stream,full);
            return stream;
        }catch{stream.Dispose();throw;}
    }
    // Re-authenticate the held handle after parsing as well as at open. A path
    // spelling/ancestor change must not silently retarget source provenance.
    internal static void VerifyOpenPath(FileStream stream,string path)
    {
        var full=Validate(path);var name=new StringBuilder(2048);var length=GetFinalPathNameByHandle(stream.SafeFileHandle,name,(uint)name.Capacity,0);
        if(length==0 || length>=name.Capacity || !string.Equals(name.ToString().Replace(@"\\?\", ""),full,StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("Browser data path changed while held");
    }
    internal static byte[] Read(FileStream stream,int limit,CancellationToken cancellation)
    {
        using var output=new MemoryStream();var buffer=new byte[65536];int count;
        while((count=stream.Read(buffer))!=0){cancellation.ThrowIfCancellationRequested();if(output.Length+count>limit)throw new InvalidDataException("Browser data grew beyond the import limit");output.Write(buffer,0,count);}
        return output.ToArray();
    }
    internal static byte[] ReadSensitive(FileStream stream,int limit,CancellationToken cancellation)
    {
        if(stream.Length>limit)throw new InvalidDataException("Portable export exceeds its size limit");
        var bytes=new byte[checked((int)stream.Length)];
        try{var cursor=0;while(cursor<bytes.Length){cancellation.ThrowIfCancellationRequested();var count=stream.Read(bytes,cursor,bytes.Length-cursor);if(count==0)throw new InvalidDataException("Portable export changed while reading");cursor+=count;}if(stream.ReadByte()!=-1)throw new InvalidDataException("Portable export grew beyond its size limit");return bytes;}
        catch{System.Security.Cryptography.CryptographicOperations.ZeroMemory(bytes);throw;}
    }
    internal static string Text(byte[] bytes)
    {
        var start=bytes.AsSpan().StartsWith(new byte[]{0xef,0xbb,0xbf})?3:0;
        var value=new UTF8Encoding(false,true).GetString(bytes,start,bytes.Length-start);
        if(value.Contains('\0'))throw new InvalidDataException("Browser text contains NUL characters");return value;
    }
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle file,StringBuilder path,uint length,uint flags);
}
