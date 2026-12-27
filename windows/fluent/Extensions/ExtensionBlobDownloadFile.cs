using System.ComponentModel;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace SakerBrowser.Extensions;

// One browser-created file/handle. All file IO leaves the UI dispatcher. A
// cancelled partial is deleted through THIS open handle, never a later pathname.
internal sealed class ExtensionBlobDownloadFile
{
    internal const int ChunkBytes=64*1024;
    internal const long MaximumBytes=64L*1024*1024;
    private static readonly ConcurrentDictionary<string,byte> livePaths=new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim gate=new(1,1);
    private FileStream? stream;
    private bool completed;
    internal bool Completed=>Volatile.Read(ref completed);
    internal string Path {get;}
    internal long Written {get;private set;}
    private ExtensionBlobDownloadFile(string path,FileStream value){Path=path;stream=value;}
    // Returns the name without invisible characters, which can make a program
    // look like a document. Always use the returned name.
    internal static string ValidateFilename(string name)
    {
        CheckFilename(name);var clean=DisplayText.Clean(name,150);CheckFilename(clean);
        if(DownloadFileName.ActsByItself(clean)){clean+=".download";CheckFilename(clean);}
        return clean;
    }
    private static void CheckFilename(string name)
    {
        if(name.Length is <1 or >150 || name!=name.Trim() || name.EndsWith('.') || name.EndsWith(' ')
            || name.Any(value=>char.IsControl(value) || "<>:\"/\\|?*".Contains(value)) || name is "." or "..")throw new ArgumentException("The download filename must be a valid Windows leaf name.");
        var stem=name.Split('.')[0].TrimEnd(' ','.');if(stem.Equals("CON",StringComparison.OrdinalIgnoreCase) || stem.Equals("PRN",StringComparison.OrdinalIgnoreCase)
            || stem.Equals("AUX",StringComparison.OrdinalIgnoreCase) || stem.Equals("NUL",StringComparison.OrdinalIgnoreCase)
            || stem.Equals("CONIN$",StringComparison.OrdinalIgnoreCase) || stem.Equals("CONOUT$",StringComparison.OrdinalIgnoreCase)
            || stem.Length==4 && (stem.StartsWith("COM",StringComparison.OrdinalIgnoreCase) || stem.StartsWith("LPT",StringComparison.OrdinalIgnoreCase)) && (stem[3] is >= '0' and <= '9' or '¹' or '²' or '³'))throw new ArgumentException("A reserved Windows filename is not allowed.");
    }
    internal static Task<ExtensionBlobDownloadFile> CreateAsync(string directory,string filename,CancellationToken token)=>Task.Run(()=>
    {
        token.ThrowIfCancellationRequested();filename=ValidateFilename(filename);
        var folder=System.IO.Path.GetFullPath(directory);Directory.CreateDirectory(folder);
        for(var suffix=0;suffix<1000;suffix++){
            token.ThrowIfCancellationRequested();var leaf=suffix==0?filename:System.IO.Path.GetFileNameWithoutExtension(filename)+" ("+suffix+")"+System.IO.Path.GetExtension(filename);
            var path=System.IO.Path.Combine(folder,leaf);
            // Delete-pending files are intentionally not reopenable, and their
            // attributes may be hidden. Reserve our own live paths explicitly
            // before native creation, including simultaneous initial opens.
            if(!livePaths.TryAdd(path,0))continue;
            // DELETE access permits cancellation via FileDispositionInfo.
            // No share-delete/read/write: another process cannot replace this
            // exact file while our data/Zone.Identifier writes own its handle.
            var handle=CreateFileW(path,0x40000000|0x10000,0,IntPtr.Zero,1,0x40000000|0x08000000,IntPtr.Zero);
            if(handle.IsInvalid){var error=Marshal.GetLastWin32Error();handle.Dispose();livePaths.TryRemove(path,out _);if(error is 80 or 183)continue;throw new Win32Exception(error);}
            FileStream? output=null;
            try{
                // A partial remains delete-pending from its creation. Even
                // process shutdown before an async cleanup callback closes the
                // handle removes it. Clear only after all bytes are flushed.
                if(!MarkDelete(handle))throw new Win32Exception(Marshal.GetLastWin32Error());
                output=new FileStream(handle,FileAccess.Write,1,isAsync:true);var result=new ExtensionBlobDownloadFile(path,output);if(token.IsCancellationRequested){result.AbortAsync().GetAwaiter().GetResult();token.ThrowIfCancellationRequested();}return result;
            }
            catch{if(output==null){MarkDelete(handle);handle.Dispose();}livePaths.TryRemove(path,out _);throw;}
        }
        throw new IOException("A unique download destination could not be created.");
    },token);
    internal async Task AppendAsync(byte[] bytes,long offset,CancellationToken token)
    {
        if(bytes.Length is <1 or >ChunkBytes)throw new ArgumentException("Invalid download chunk size.");
        await gate.WaitAsync(token).ConfigureAwait(false);
        try{
            token.ThrowIfCancellationRequested();var output=stream??throw new IOException("The download file is closed.");
            if(completed || offset!=Written || bytes.Length>MaximumBytes-Written)throw new IOException("The download offset or size limit differs.");
            await output.WriteAsync(bytes,token).ConfigureAwait(false);Written+=bytes.Length;
        }finally{gate.Release();}
    }
    internal async Task<bool> FinishAsync(long expected,CancellationToken token)
    {
        await gate.WaitAsync(token).ConfigureAwait(false);
        try{
            token.ThrowIfCancellationRequested();var output=stream??throw new IOException("The download file is closed.");
            if(completed || expected!=Written)throw new IOException("The download final length differs.");
            await output.FlushAsync(token).ConfigureAwait(false);output.Flush(flushToDisk:true);token.ThrowIfCancellationRequested();
            if(!MarkDelete(output.SafeFileHandle,delete:false))throw new Win32Exception(Marshal.GetLastWin32Error());
            var trusted=true;try{
            try{
                // The ADS handle shares DELETE with our main handle, but the
                // main handle still denies rename/delete by everyone else.
                // File.WriteAllText's default sharing would conflict here.
                using var zoneHandle=CreateFileW(ExtendedPath(Path)+":Zone.Identifier",0x40000000,7,IntPtr.Zero,2,0x40000000,IntPtr.Zero);
                if(zoneHandle.IsInvalid)throw new Win32Exception(Marshal.GetLastWin32Error());
                using var zone=new FileStream(zoneHandle,FileAccess.Write,1,isAsync:true);
                await zone.WriteAsync("[ZoneTransfer]\r\nZoneId=3\r\n"u8.ToArray(),token).ConfigureAwait(false);await zone.FlushAsync(token).ConfigureAwait(false);zone.Flush(flushToDisk:true);
            }catch(OperationCanceledException){throw;}
            // Windows warns about files from the web only with this mark. Where
            // the disk can hold it, a download without it fails.
            catch(Exception error){if(SupportsNamedStreams(output.SafeFileHandle))throw new IOException("The download could not be marked as coming from the web.",error);trusted=false;}
            token.ThrowIfCancellationRequested();
            }catch{MarkDelete(output.SafeFileHandle);throw;}
            // The path is still protected against rename/replacement while
            // writing its trust stream. Completion follows actual file closure.
            output.Dispose();stream=null;livePaths.TryRemove(Path,out _);Volatile.Write(ref completed,true);return trusted;
        }finally{gate.Release();}
    }
    internal async Task<bool> AbortAsync()
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try{
            if(stream is not {} output)return true;
            var removed=MarkDelete(output.SafeFileHandle);output.Dispose();stream=null;livePaths.TryRemove(Path,out _);return removed;
        }finally{gate.Release();}
    }
    // The mark's name makes a path longer than the file's own: without this
    // form a long file name could be saved but not marked.
    private static string ExtendedPath(string path)=>path.StartsWith(@"\\?\",StringComparison.Ordinal)?path:path.StartsWith(@"\\",StringComparison.Ordinal)?@"\\?\UNC\"+path[2..]:@"\\?\"+path;
    private static bool SupportsNamedStreams(SafeFileHandle handle)=>GetVolumeInformationByHandleW(handle,IntPtr.Zero,0,out _,out _,out var flags,IntPtr.Zero,0) && (flags&0x00040000)!=0;
    private static bool MarkDelete(SafeFileHandle handle,bool delete=true){var disposition=new FileDisposition{Delete=delete?(byte)1:(byte)0};return SetFileInformationByHandle(handle,4,ref disposition,(uint)Marshal.SizeOf<FileDisposition>());}
    [StructLayout(LayoutKind.Sequential)] private struct FileDisposition{internal byte Delete;}
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)] private static extern SafeFileHandle CreateFileW(string path,uint access,uint sharing,IntPtr security,uint creation,uint flags,IntPtr template);
    [DllImport("kernel32.dll",SetLastError=true)] [return:MarshalAs(UnmanagedType.Bool)] private static extern bool GetVolumeInformationByHandleW(SafeFileHandle handle,IntPtr name,uint nameLength,out uint serial,out uint maximumComponent,out uint flags,IntPtr fileSystem,uint fileSystemLength);
    [DllImport("kernel32.dll",SetLastError=true)] [return:MarshalAs(UnmanagedType.Bool)] private static extern bool SetFileInformationByHandle(SafeFileHandle handle,int kind,ref FileDisposition data,uint bytes);
}
