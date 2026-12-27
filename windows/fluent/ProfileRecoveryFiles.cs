using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace SakerBrowser;

internal static class ProfileRecoveryFiles
{
    private const string Prefix="profile.json.corrupt-",Suffix=".json";
    private const uint ReadAttributes=0x80,Delete=0x10000,ShareReadWrite=3,OpenExisting=3;
    private const uint OpenReparsePoint=0x00200000,BackupSemantics=0x02000000,DirectoryAttribute=0x10,ReparseAttribute=0x400;

    // Damaged profiles that were kept, and saves that were interrupted. Both can
    // hold everything the user is deleting.
    internal static void RemoveOwned(string directory){Remove(directory,Prefix,OwnedName);RemoveInterruptedSaves(directory);}
    // Only call this while holding the profile lock and with no save running.
    internal static void RemoveInterruptedSaves(string directory)
    {
        Remove(directory,"profile.json.pending-",name=>InterruptedName(name,"profile.json.pending-"));
        Remove(directory,"profile.json.bak.pending-",name=>InterruptedName(name,"profile.json.bak.pending-"));
    }
    private static bool InterruptedName(string name,string prefix)=>name.Length==prefix.Length+32 && name.StartsWith(prefix,StringComparison.OrdinalIgnoreCase) && Guid.TryParseExact(name[prefix.Length..],"N",out _);
    private static void Remove(string directory,string prefix,Func<string,bool> owned)
    {
        // Keep the real parent open without delete sharing. No recursive walk,
        // link following, JSON parsing or path-based delete follows validation.
        using var parent=Open(directory,ReadAttributes,OpenReparsePoint|BackupSemantics);
        var expected=Canonical(directory);var parentPath=FinalPath(parent);
        if((Attributes(parent)&(DirectoryAttribute|ReparseAttribute))!=DirectoryAttribute || !StringComparer.OrdinalIgnoreCase.Equals(expected,parentPath))
            throw new IOException("The browser recovery directory is not a plain owned directory.");
        foreach(var entry in System.IO.Directory.EnumerateFileSystemEntries(directory,prefix+"*",SearchOption.TopDirectoryOnly)){
            var name=Path.GetFileName(entry);if(!owned(name))continue;
            using var file=Open(entry,ReadAttributes|Delete,OpenReparsePoint|BackupSemantics);
            if((Attributes(file)&(DirectoryAttribute|ReparseAttribute))!=0)throw new IOException("A browser recovery copy is not a plain file.");
            var final=FinalPath(file);
            if(!StringComparer.OrdinalIgnoreCase.Equals(Path.GetDirectoryName(final),parentPath) || !StringComparer.OrdinalIgnoreCase.Equals(Path.GetFileName(final),name))
                throw new IOException("The browser recovery copy moved outside its owned directory.");
            var disposition=new FileDisposition{DeleteFile=true};
            if(!SetFileInformationByHandle(file,4,ref disposition,(uint)Marshal.SizeOf<FileDisposition>()))throw Failure();
        }
    }
    private static bool OwnedName(string name)
    {
        // New timestamps are invariant, but old OpenAsync used CurrentCulture.
        // Calendar years can have 2..5 digits; a Persian/Hijri date need not be
        // valid Gregorian. Keep the reserved prefix, bounded calendar/time shape
        // and exact GUID-N suffix without consulting today's culture or JSON.
        var stampLength=name.Length-Prefix.Length-1-32-Suffix.Length;
        if(stampLength is <16 or >19 || !name.StartsWith(Prefix,StringComparison.OrdinalIgnoreCase) || !name.EndsWith(Suffix,StringComparison.OrdinalIgnoreCase))return false;
        var separator=Prefix.Length+stampLength;var id=name.Substring(separator+1,32);
        return name[separator]=='-' && OwnedTimestamp(name.AsSpan(Prefix.Length,stampLength))
            && Guid.TryParseExact(id,"N",out var guid) && guid.ToString("N").Equals(id,StringComparison.OrdinalIgnoreCase);
    }
    private static bool OwnedTimestamp(ReadOnlySpan<char> stamp)
    {
        var date=stamp[..^10];var time=stamp[^9..];
        if(stamp[^10] is not ('T' or 't') || !NumberInRange(time[..2],0,23) || !NumberInRange(time.Slice(2,2),0,59)
            || !NumberInRange(time.Slice(4,2),0,59) || !NumberInRange(time[6..],0,999))return false;
        if(NumberInRange(date[..^4],1,99999) && NumberInRange(date.Slice(date.Length-4,2),1,13) && NumberInRange(date[^2..],1,31))return true;
        // HebrewCalendar emits Hebrew numerals even for yyyy/MM/dd. Multi-letter
        // numerals contain a double quote and could never be Windows filenames.
        // In its supported year range only 5400 has a single-letter year (ת').
        // Legal month/day numerals each consist of one letter and an apostrophe.
        return date.Length==6 && date[0]=='\u05EA' && date[1]=='\'' && date[3]=='\'' && date[5]=='\''
            && HebrewUnit(date[2]) && (HebrewUnit(date[4]) || date[4] is '\u05DB' or '\u05DC');
    }
    private static bool HebrewUnit(char value)=>value is >= '\u05D0' and <= '\u05D9';
    private static bool NumberInRange(ReadOnlySpan<char> value,int minimum,int maximum)
    {
        var number=0;
        foreach(var digit in value){if(digit is <'0' or >'9')return false;number=number*10+digit-'0';}
        return number>=minimum && number<=maximum;
    }
    private static SafeFileHandle Open(string path,uint access,uint flags)
    {
        // .NET enumeration accepts long profile paths; give Win32 the same
        // explicit extended form rather than falling back to MAX_PATH behavior.
        var absolute=Canonical(path);
        var extended=absolute.StartsWith("\\\\",StringComparison.Ordinal)?"\\\\?\\UNC\\"+absolute[2..]:"\\\\?\\"+absolute;
        var handle=CreateFileW(extended,access,ShareReadWrite,IntPtr.Zero,OpenExisting,flags,IntPtr.Zero);
        if(handle.IsInvalid){var error=Marshal.GetLastWin32Error();handle.Dispose();throw Failure(error);}return handle;
    }
    private static uint Attributes(SafeFileHandle file)
    {
        if(!GetFileInformationByHandleEx(file,9,out var data,(uint)Marshal.SizeOf<FileAttributeTag>()))throw Failure();return data.Attributes;
    }
    private static string Canonical(string path)
    {
        if(path.StartsWith("\\\\?\\UNC\\",StringComparison.OrdinalIgnoreCase))path="\\\\"+path[8..];
        else if(path.StartsWith("\\\\?\\",StringComparison.Ordinal))path=path[4..];
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    }
    private static string FinalPath(SafeFileHandle file)
    {
        var buffer=new StringBuilder(512);var size=GetFinalPathNameByHandleW(file,buffer,(uint)buffer.Capacity,0);
        if(size==0)throw Failure();
        if(size>=buffer.Capacity){if(size>32767)throw new IOException("The browser recovery path exceeds its supported bound.");buffer=new((int)size+1);size=GetFinalPathNameByHandleW(file,buffer,(uint)buffer.Capacity,0);if(size==0 || size>=buffer.Capacity)throw Failure();}
        return Canonical(buffer.ToString());
    }
    private static IOException Failure(int? error=null)=>new("Could not remove a browser recovery copy. Clearing data has not completed.",new Win32Exception(error??Marshal.GetLastWin32Error()));
    [StructLayout(LayoutKind.Sequential)] private struct FileAttributeTag{internal uint Attributes,ReparseTag;}
    [StructLayout(LayoutKind.Sequential)] private struct FileDisposition{[MarshalAs(UnmanagedType.U1)]internal bool DeleteFile;}
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)] private static extern SafeFileHandle CreateFileW(string path,uint access,uint share,IntPtr security,uint creation,uint flags,IntPtr template);
    [DllImport("kernel32.dll",SetLastError=true)] [return:MarshalAs(UnmanagedType.Bool)] private static extern bool GetFileInformationByHandleEx(SafeFileHandle file,int kind,out FileAttributeTag data,uint size);
    [DllImport("kernel32.dll",SetLastError=true)] [return:MarshalAs(UnmanagedType.Bool)] private static extern bool SetFileInformationByHandle(SafeFileHandle file,int kind,ref FileDisposition data,uint size);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)] private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file,StringBuilder path,uint size,uint flags);
}
