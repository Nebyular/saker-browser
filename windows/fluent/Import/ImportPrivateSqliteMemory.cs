using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Buffers.Binary;
using Microsoft.Win32.SafeHandles;

namespace SakerBrowser;

internal sealed record ImportSqliteEmptyRollbackJournal(string FileName,string FileIdentity,long Bytes,string SHA256,
    DateTimeOffset CreatedUtc,DateTimeOffset LastWriteUtc);
internal sealed record ImportSqliteSourceProvenance(string SourceFileName,string SHA256,long Bytes,
    DateTimeOffset LastWriteUtc,DateTimeOffset CapturedUtc,string FileIdentity,bool ClosedWalHeaderNormalized,
    ImportSqliteEmptyRollbackJournal? ClosedEmptyRollbackJournal=null)
{
    internal bool ClosedEmptyRollbackJournalCaptured=>ClosedEmptyRollbackJournal!=null;
}

// Worker-confined closed-file capture. SQLite NEVER opens the source pathname:
// a deny-write/delete handle remains held through final source verification.
// The only SQLite database is a caller-owned, padded READONLY memory image.
internal sealed class ImportPrivateSqliteMemory : IDisposable
{
    internal const int MaxDatabaseBytes=64*1024*1024;
    internal const int MaxHistoryDatabaseBytes=512*1024*1024;
    private static readonly SemaphoreSlim historyPermit=new(1,1);
    private FileStream? source,rollbackJournal;private IntPtr db,memory;private long size;private byte[]? digest;
    private FileIdentity? rollbackJournalIdentity;private bool sidecarsAdmitted;
    private int historyPermitHeld,disposed,queryDepth;
    private readonly string path;private readonly int thread=Environment.CurrentManagedThreadId;
    private readonly CancellationTokenSource deadline;private readonly Progress progress;private readonly FileIdentity identity;
    internal bool ClosedWalHeaderNormalized {get;}
    internal ImportSqliteSourceProvenance SourceProvenance {get;}
    private ImportPrivateSqliteMemory(string path,CancellationToken cancellation,bool allowClosedCheckpointedWal,bool history=false,bool allowClosedEmptyRollbackJournal=false)
    {
        this.path=path;deadline=CancellationTokenSource.CreateLinkedTokenSource(cancellation);deadline.CancelAfter(TimeSpan.FromSeconds(history?30:15));progress=_=>deadline.IsCancellationRequested?1:0;
        byte[]? bytes=null;
        try{
            deadline.Token.ThrowIfCancellationRequested();
            // A large image may coexist with its managed input while SQLite is
            // initialized. One process-wide History owner bounds that peak;
            // waiting is cancellable and consumes the same 30-second budget.
            if(history){historyPermit.Wait(deadline.Token);historyPermitHeld=1;}
            deadline.Token.ThrowIfCancellationRequested();
            int limit=history?MaxHistoryDatabaseBytes:MaxDatabaseBytes;
            RejectWalAndShm();source=ImportFiles.Open(path,limit);identity=Identity(source);
            AdmitRollbackJournal(allowClosedEmptyRollbackJournal);Sidecars();
            if(source.Length<512 || source.Length>limit)throw Invalid();size=source.Length;bytes=new byte[(int)size];var cursor=0;
            while(cursor<bytes.Length){Check();var count=source.Read(bytes,cursor,Math.Min(65536,bytes.Length-cursor));if(count==0)throw Invalid();cursor+=count;}
            if(source.ReadByte()!=-1)throw Invalid();Header(bytes);
            // Zero size is not proof of configured TRUNCATE mode or integrity.
            // This opt-in covers only rollback-format headers, never a hybrid
            // WAL-header source with an otherwise unrelated empty companion.
            if(rollbackJournal!=null && bytes[18]!=1)throw new InvalidDataException("An empty rollback-journal companion requires a stable rollback-header source");
            digest=SHA256.HashData(bytes);VerifySourceUnchanged();
            if(bytes[18]==2){if(!allowClosedCheckpointedWal)throw new InvalidDataException("This closed WAL-header database requires the separately validated memory capture route");bytes[18]=bytes[19]=1;ClosedWalHeaderNormalized=true;}
            memory=sqlite3_malloc64((ulong)size+32);if(memory==IntPtr.Zero)throw new OutOfMemoryException();Marshal.Copy(bytes,0,memory,bytes.Length);Marshal.Copy(new byte[32],0,memory+(int)size,32);
            if(sqlite3_open_v2(":memory:",out db,2|4|0x8000,IntPtr.Zero)!=0 || sqlite3_deserialize(db,"main",memory,size,size+32,4)!=0)throw Invalid();
            sqlite3_limit(db,0,1024*1024);sqlite3_limit(db,1,65536);sqlite3_limit(db,2,64);sqlite3_busy_timeout(db,100);sqlite3_progress_handler(db,1000,progress,IntPtr.Zero);
            Execute("PRAGMA trusted_schema=OFF");Execute("PRAGMA query_only=ON");Execute("PRAGMA temp_store=MEMORY");
            var valid=false;Query("PRAGMA quick_check(1)",row=>{var value=row.Bytes(0,16);try{valid=value.AsSpan().SequenceEqual("ok"u8);}finally{CryptographicOperations.ZeroMemory(value);}},1);if(!valid)throw Invalid();
            VerifySourceUnchanged();
            SourceProvenance=new(Path.GetFileName(path),Convert.ToHexStringLower(digest!),size,
                DateTimeOffset.FromFileTime(identity.Written).ToUniversalTime(),DateTimeOffset.UtcNow,
                IdentityText(identity),ClosedWalHeaderNormalized,rollbackJournalIdentity is {} journalIdentity
                    ? new(Path.GetFileName(path)+"-journal",IdentityText(journalIdentity),0,Convert.ToHexStringLower(SHA256.HashData(ReadOnlySpan<byte>.Empty)),
                        DateTimeOffset.FromFileTime(journalIdentity.Created).ToUniversalTime(),DateTimeOffset.FromFileTime(journalIdentity.Written).ToUniversalTime()) : null);
        }catch{Dispose();throw;}finally{if(bytes!=null)CryptographicOperations.ZeroMemory(bytes);}
    }
    // Empty rollback companions are an explicit adapter policy. Existing readers
    // retain strict companion refusal unless they deliberately opt in; the main
    // header and both held file identities still have to satisfy capture rules.
    internal static ImportPrivateSqliteMemory Capture(string path,CancellationToken cancellation=default,bool allowClosedCheckpointedWal=false,bool allowClosedEmptyRollbackJournal=false)=>new(ImportFiles.Validate(path),cancellation,allowClosedCheckpointedWal,allowClosedEmptyRollbackJournal:allowClosedEmptyRollbackJournal);
    // Explicit, fixed History policy. Call from one synchronous worker and lend
    // this same connection to visits/downloads readers sequentially; do not hold
    // it across awaits or dispose it from a cancellation callback/other thread.
    internal static ImportPrivateSqliteMemory CaptureHistory(string path,CancellationToken cancellation=default,bool allowClosedCheckpointedWal=false)=>new(ImportFiles.Validate(path),cancellation,allowClosedCheckpointedWal,history:true);
    private void Check(){ObjectDisposedException.ThrowIf(source==null,this);if(Environment.CurrentManagedThreadId!=thread)throw new InvalidOperationException("Private import connection is worker-confined");deadline.Token.ThrowIfCancellationRequested();}
    private static FileAttributes? AttributesOrAbsent(string name)
    {
        try{return File.GetAttributes(name);}
        catch(FileNotFoundException){return null;}
        catch(DirectoryNotFoundException){return null;}
        catch(Exception error) when(error is IOException or UnauthorizedAccessException or System.Security.SecurityException){throw new InvalidDataException("Source companion state could not be established; close the browser and choose a readable source");}
    }
    private void RejectWalAndShm()
    {
        foreach(var suffix in new[]{"-wal","-shm"})if(AttributesOrAbsent(path+suffix)!=null)
            throw new InvalidDataException("Close the source browser; WAL/SHM companions are not accepted by this capture route");
    }
    private void AdmitRollbackJournal(bool allowEmpty)
    {
        var name=path+"-journal";var attributes=AttributesOrAbsent(name);
        if(attributes!=null){
            if(!allowEmpty || (attributes.Value&(FileAttributes.Directory|FileAttributes.ReparsePoint))!=0)
                throw new InvalidDataException("Close the source browser; this journal companion is not accepted by the selected capture policy");
            // Both handles deny write/delete until final verification/disposal.
            // Open never creates/truncates; VerifyOpenPath checks its final native
            // path after opening so an ancestor swap cannot redirect provenance.
            rollbackJournal=ImportFiles.Open(name,0);rollbackJournalIdentity=Identity(rollbackJournal);
            if(rollbackJournalIdentity.Value.Length!=0 || rollbackJournal.Length!=0)throw Invalid();
        }
        sidecarsAdmitted=true;
    }
    private void Sidecars()
    {
        RejectWalAndShm();if(!sidecarsAdmitted)throw Invalid();
        var name=path+"-journal";var attributes=AttributesOrAbsent(name);
        if(rollbackJournal==null){
            // Initial absence is a pinned state, not permission to admit a later
            // empty journal halfway through reading or encrypted preparation.
            if(attributes!=null)throw new InvalidDataException("A source journal appeared during closed capture");
            return;
        }
        if(attributes==null || (attributes.Value&(FileAttributes.Directory|FileAttributes.ReparsePoint))!=0 || rollbackJournalIdentity is not {} expected)throw Invalid();
        ImportFiles.VerifyOpenPath(rollbackJournal,name);
        if(rollbackJournal.Length!=0 || Identity(rollbackJournal)!=expected)throw Invalid();
    }
    internal void VerifySourceUnchanged()
    {
        Check();Sidecars();ImportFiles.VerifyOpenPath(source!,path);if(Identity(source!)!=identity || source!.Length!=size)throw Invalid();
        var buffer=new byte[65536];using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        try{source.Position=0;int count;long total=0;while((count=source.Read(buffer))!=0){Check();total+=count;if(total>size)throw Invalid();hash.AppendData(buffer,0,count);}if(total!=size || digest==null || !CryptographicOperations.FixedTimeEquals(hash.GetHashAndReset(),digest) || Identity(source)!=identity)throw Invalid();Sidecars();ImportFiles.VerifyOpenPath(source,path);}
        finally{CryptographicOperations.ZeroMemory(buffer);}
    }
    private static void Header(ReadOnlySpan<byte> bytes)
    {
        if(!bytes[..16].SequenceEqual("SQLite format 3\0"u8) || bytes[18]!=bytes[19] || bytes[18] is not (1 or 2))throw Invalid();
        var raw=BinaryPrimitives.ReadUInt16BigEndian(bytes[16..]);var page=raw==1?65536:raw;
        if(page<512 || page>65536 || (page&(page-1))!=0 || bytes.Length%page!=0 || BinaryPrimitives.ReadUInt32BigEndian(bytes[28..])!=bytes.Length/page || BinaryPrimitives.ReadUInt32BigEndian(bytes[24..])!=BinaryPrimitives.ReadUInt32BigEndian(bytes[92..]))throw Invalid();
    }
    private static InvalidDataException Invalid()=>new("Unsupported, changed or damaged private browser database");
    private void Execute(string sql){var statement=Prepare(sql);try{if(sqlite3_step(statement)!=101)throw Invalid();}finally{sqlite3_finalize(statement);}}
    private IntPtr Prepare(string sql){Check();if(sqlite3_prepare_v2(db,sql,-1,out var statement,IntPtr.Zero)!=0)throw Invalid();return statement;}
    // SQL comes only from fixed adapter constants/whitelisted schema checks.
    internal void Query(string sql,Action<Row> consume,int maximum=20000)
    {
        Check();if(queryDepth!=0)throw new InvalidOperationException("Private import readers must run sequentially");queryDepth=1;IntPtr statement=IntPtr.Zero;
        try{statement=Prepare(sql);if(sqlite3_stmt_readonly(statement)==0)throw Invalid();int code,count=0;while((code=sqlite3_step(statement))==100){Check();if(++count>maximum)throw new InvalidDataException("Private browser record limit exceeded");consume(new(statement));}if(code!=101){Check();throw Invalid();}}finally{if(statement!=IntPtr.Zero)sqlite3_finalize(statement);queryDepth=0;}
    }
    internal readonly record struct Row(IntPtr Statement)
    {
        internal bool IsNull(int column)=>sqlite3_column_type(Statement,column)==5;
        internal long Integer(int column){if(sqlite3_column_type(Statement,column)!=1)throw Invalid();return sqlite3_column_int64(Statement,column);}
        internal byte[] Bytes(int column,int maximum,int type=3){var actual=sqlite3_column_type(Statement,column);if(actual==5)return [];if(actual!=type)throw Invalid();var length=sqlite3_column_bytes(Statement,column);if(length<0||length>maximum)throw new InvalidDataException("Private browser field limit exceeded");var result=new byte[length];if(length!=0)Marshal.Copy(type==4?sqlite3_column_blob(Statement,column):sqlite3_column_text(Statement,column),result,0,length);return result;}
    }
    public void Dispose()
    {
        if(Volatile.Read(ref disposed)!=0)return;
        if(Environment.CurrentManagedThreadId!=thread)throw new InvalidOperationException("Private import connection is worker-confined");
        if(queryDepth!=0)throw new InvalidOperationException("A borrowed import row must return before disposing its connection");
        if(Interlocked.Exchange(ref disposed,1)!=0)return;
        try{
            if(db!=IntPtr.Zero){sqlite3_progress_handler(db,0,null,IntPtr.Zero);sqlite3_close(db);db=IntPtr.Zero;}
            if(memory!=IntPtr.Zero){var zero=new byte[65536];for(long offset=0;offset<size+32;offset+=zero.Length)Marshal.Copy(zero,0,memory+checked((int)offset),(int)Math.Min(zero.Length,size+32-offset));sqlite3_free(memory);memory=IntPtr.Zero;}
            if(digest!=null)CryptographicOperations.ZeroMemory(digest);digest=null;
        }finally{
            try{rollbackJournal?.Dispose();rollbackJournal=null;}
            finally{try{source?.Dispose();source=null;}finally{deadline.Dispose();if(Interlocked.Exchange(ref historyPermitHeld,0)!=0)historyPermit.Release();GC.KeepAlive(progress);}}
        }
    }
    private readonly record struct FileIdentity(uint Volume,uint High,uint Low,long Created,long Written,long Length);
    private static string IdentityText(FileIdentity value)=>$"{value.Volume:x8}:{(((ulong)value.High<<32)|value.Low):x16}";
    private static FileIdentity Identity(FileStream stream){if(!GetFileInformationByHandle(stream.SafeFileHandle,out var info))throw Invalid();return new(info.VolumeSerialNumber,info.FileIndexHigh,info.FileIndexLow,((long)info.CreationHigh<<32)|info.CreationLow,((long)info.WriteHigh<<32)|info.WriteLow,((long)info.SizeHigh<<32)|info.SizeLow);}
    [StructLayout(LayoutKind.Sequential)]private struct Information {internal uint Attributes,CreationLow,CreationHigh,AccessLow,AccessHigh,WriteLow,WriteHigh,VolumeSerialNumber,SizeHigh,SizeLow,Links,FileIndexHigh,FileIndexLow;}
    [DllImport("kernel32.dll",SetLastError=true)][DefaultDllImportSearchPaths(DllImportSearchPath.System32)]private static extern bool GetFileInformationByHandle(SafeFileHandle handle,out Information information);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]private delegate int Progress(IntPtr info);
    private const string Dll="winsqlite3.dll";
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)][DefaultDllImportSearchPaths(DllImportSearchPath.System32)]private static extern int sqlite3_open_v2([MarshalAs(UnmanagedType.LPUTF8Str)]string path,out IntPtr db,int flags,IntPtr vfs);
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)][DefaultDllImportSearchPaths(DllImportSearchPath.System32)]private static extern int sqlite3_close(IntPtr db);
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)][DefaultDllImportSearchPaths(DllImportSearchPath.System32)]private static extern IntPtr sqlite3_malloc64(ulong size);
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)][DefaultDllImportSearchPaths(DllImportSearchPath.System32)]private static extern void sqlite3_free(IntPtr pointer);
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)][DefaultDllImportSearchPaths(DllImportSearchPath.System32)]private static extern int sqlite3_deserialize(IntPtr db,[MarshalAs(UnmanagedType.LPUTF8Str)]string schema,IntPtr data,long size,long capacity,uint flags);
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)][DefaultDllImportSearchPaths(DllImportSearchPath.System32)]private static extern int sqlite3_busy_timeout(IntPtr db,int ms);
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)][DefaultDllImportSearchPaths(DllImportSearchPath.System32)]private static extern int sqlite3_limit(IntPtr db,int id,int value);
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)][DefaultDllImportSearchPaths(DllImportSearchPath.System32)]private static extern void sqlite3_progress_handler(IntPtr db,int count,Progress? progress,IntPtr info);
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)][DefaultDllImportSearchPaths(DllImportSearchPath.System32)]private static extern int sqlite3_prepare_v2(IntPtr db,[MarshalAs(UnmanagedType.LPUTF8Str)]string sql,int length,out IntPtr statement,IntPtr tail);
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)][DefaultDllImportSearchPaths(DllImportSearchPath.System32)]private static extern int sqlite3_stmt_readonly(IntPtr statement);
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)][DefaultDllImportSearchPaths(DllImportSearchPath.System32)]private static extern int sqlite3_step(IntPtr statement);
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)][DefaultDllImportSearchPaths(DllImportSearchPath.System32)]private static extern int sqlite3_finalize(IntPtr statement);
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)][DefaultDllImportSearchPaths(DllImportSearchPath.System32)]private static extern int sqlite3_column_type(IntPtr statement,int column);
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)][DefaultDllImportSearchPaths(DllImportSearchPath.System32)]private static extern int sqlite3_column_bytes(IntPtr statement,int column);
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)][DefaultDllImportSearchPaths(DllImportSearchPath.System32)]private static extern IntPtr sqlite3_column_text(IntPtr statement,int column);
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)][DefaultDllImportSearchPaths(DllImportSearchPath.System32)]private static extern IntPtr sqlite3_column_blob(IntPtr statement,int column);
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)][DefaultDllImportSearchPaths(DllImportSearchPath.System32)]private static extern long sqlite3_column_int64(IntPtr statement,int column);
}
