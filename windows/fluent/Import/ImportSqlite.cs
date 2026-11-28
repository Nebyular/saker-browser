using System.Runtime.InteropServices;
using System.Text;

namespace SakerBrowser;

// Windows' inbox SQLite C ABI. A private, bounded copy is queried read-only;
// source browser DB/WAL handles deny writers during capture. Never use
// immutable=1 on a live browser database or copy its DB without its WAL.
internal static class ImportSqlite
{
    // Borrow one worker-confined captured image when visits and downloads are
    // selected together. The owner performs final source verification/disposal.
    // The old pathname/WAL/private-copy route below remains unchanged.
    internal static List<ProfileImportVisit> ReadChromium(ImportPrivateSqliteMemory memory,CancellationToken cancellation,out int skipped)
    {
        foreach(var table in new[]{"urls","visits"}){
            bool found=false;memory.Query("SELECT type,sql FROM sqlite_schema WHERE name='"+table+"'",row=>{
                var type=row.Bytes(0,32);var sql=row.Bytes(1,65536);try{if(found||!type.AsSpan().SequenceEqual("table"u8)||new UTF8Encoding(false,true).GetString(sql).Contains("VIRTUAL",StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("Browser history requires ordinary data tables");found=true;}finally{System.Security.Cryptography.CryptographicOperations.ZeroMemory(type);System.Security.Cryptography.CryptographicOperations.ZeroMemory(sql);}
            },1);if(!found)throw new InvalidDataException("Browser history table is missing");
        }
        var result=new List<ProfileImportVisit>();int omitted=0;
        memory.Query("SELECT u.url,u.title,v.visit_time FROM visits AS v JOIN urls AS u ON u.id=v.url LIMIT 200001",row=>{
            cancellation.ThrowIfCancellationRequested();string Text(int column,int maximum){var bytes=row.Bytes(column,maximum*4);try{var text=new UTF8Encoding(false,true).GetString(bytes);if(text.Length>maximum||text.Contains('\0'))throw new InvalidDataException("History text exceeds its limit");return text;}finally{System.Security.Cryptography.CryptographicOperations.ZeroMemory(bytes);}}
            var url=Text(0,32768);var title=Text(1,4096);var time=row.Integer(2);
            if(!ProfileStore.IsImportUrl(url,false)||!BrowserImportService.TryChromiumTime(time,out var date)||date>DateTimeOffset.UtcNow.AddDays(1)){omitted++;return;}
            result.Add(new(url,title,date));
        },200000);
        skipped=omitted;return result;
    }
    internal static List<ProfileImportVisit> ReadChromium(string source,CancellationToken cancellation,out int skipped)
    {
        skipped=0;
        using var database=ImportFiles.Open(source,512L*1024*1024);
        using var wal=File.Exists(source+"-wal") ? ImportFiles.Open(source+"-wal",128L*1024*1024) : null;
        var temporary=Path.Combine(Path.GetTempPath(),"SakerBrowser-import-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(temporary);
        try {
            var copied=Path.Combine(temporary,"History");Copy(database,copied,cancellation);if(wal!=null)Copy(wal,copied+"-wal",cancellation);
            using var connection=new Connection(copied,cancellation);
            connection.RequireTable("urls");connection.RequireTable("visits");
            var result=new List<ProfileImportVisit>();
            connection.Query("SELECT u.url,u.title,v.visit_time FROM visits AS v JOIN urls AS u ON u.id=v.url LIMIT 200001",row=>{
                cancellation.ThrowIfCancellationRequested();if(result.Count>=200000)throw new InvalidDataException("History exceeds the 200,000 visit import limit");
                var url=row.Text(0,32768);var title=row.Text(1,4096);var time=row.Integer(2);
                if(!ProfileStore.IsImportUrl(url,false) || !BrowserImportService.TryChromiumTime(time,out var date) || date>DateTimeOffset.UtcNow.AddDays(1)){return false;}
                result.Add(new(url,title,date));return true;
            },out skipped);
            return result;
        }finally {Directory.Delete(temporary,true);}
    }
    private static void Copy(FileStream source,string destination,CancellationToken cancellation)
    {
        using var output=new FileStream(destination,FileMode.CreateNew,FileAccess.Write,FileShare.None);
        var buffer=new byte[65536];int count;while((count=source.Read(buffer))!=0){cancellation.ThrowIfCancellationRequested();output.Write(buffer,0,count);}
    }
    private sealed class Connection : IDisposable
    {
        private IntPtr db;
        private readonly Progress progress;
        internal Connection(string path,CancellationToken cancellation)
        {
            progress=_=>cancellation.IsCancellationRequested ? 1 : 0;
            var result=sqlite3_open_v2(path,out db,0x1|0x8000,IntPtr.Zero); // READONLY | NOMUTEX, worker-confined.
            if(result!=0){Dispose();throw new InvalidDataException("Browser history cannot be opened; close the source browser and try again");}
            try {
                sqlite3_busy_timeout(db,200);sqlite3_limit(db,0,1024*1024);sqlite3_limit(db,1,65536);sqlite3_limit(db,2,64);
                sqlite3_progress_handler(db,1000,progress,IntPtr.Zero);
                // Source schema is untrusted data. No loadable extensions, ATTACH,
                // supplied SQL or source writes are used. These affect this handle.
                Execute("PRAGMA trusted_schema=OFF");Execute("PRAGMA query_only=ON");Execute("PRAGMA temp_store=MEMORY");
            }catch{Dispose();throw;}
        }
        private IntPtr Prepare(string sql)
        {
            if(sqlite3_prepare_v2(db,sql,-1,out var statement,IntPtr.Zero)!=0)throw new InvalidDataException("Unsupported or damaged browser history schema");return statement;
        }
        private void Execute(string sql){var statement=Prepare(sql);try{var code=sqlite3_step(statement);if(code is not (100 or 101))throw new InvalidDataException("Cannot configure read-only browser history");}finally{sqlite3_finalize(statement);}}
        internal void RequireTable(string name)
        {
            var found=false;Query("SELECT type,sql FROM sqlite_schema WHERE name='"+name+"'",row=>{if(row.Text(0,32)!="table" || row.Text(1,65536).Contains("VIRTUAL",StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("Browser history requires ordinary data tables");found=true;return true;},out _);
            if(!found)throw new InvalidDataException("Browser history table is missing: "+name);
        }
        internal void Query(string sql,Func<Row,bool> consume,out int skipped)
        {
            skipped=0;var statement=Prepare(sql);try{
                if(sqlite3_stmt_readonly(statement)==0)throw new InvalidDataException("Import query is not read-only");
                int code;var rows=0;while((code=sqlite3_step(statement))==100){if(++rows>200000)throw new InvalidDataException("History exceeds the 200,000 visit import limit");if(!consume(new(statement)))skipped++;}
                if(code!=101)throw new InvalidDataException("Browser history read was cancelled, busy or invalid");
            }finally{sqlite3_finalize(statement);}
        }
        public void Dispose(){if(db!=IntPtr.Zero){sqlite3_progress_handler(db,0,null,IntPtr.Zero);sqlite3_close(db);db=IntPtr.Zero;}GC.KeepAlive(progress);}
    }
    private readonly record struct Row(IntPtr Statement)
    {
        internal string Text(int column,int maximum)
        {
            var type=sqlite3_column_type(Statement,column);if(type==5)return "";if(type!=3)throw new InvalidDataException("History text has an unexpected type");
            var length=sqlite3_column_bytes(Statement,column);if(length>maximum*4)throw new InvalidDataException("History text exceeds its limit");
            var bytes=new byte[length];if(length!=0)Marshal.Copy(sqlite3_column_text(Statement,column),bytes,0,length);
            var text=new UTF8Encoding(false,true).GetString(bytes);if(text.Length>maximum || text.Contains('\0'))throw new InvalidDataException("History text exceeds its limit");return text;
        }
        internal long Integer(int column){if(sqlite3_column_type(Statement,column)!=1)throw new InvalidDataException("History timestamp is not an integer");return sqlite3_column_int64(Statement,column);}
    }
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int Progress(IntPtr unused);
    private const string Dll="winsqlite3.dll";
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)][DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern int sqlite3_open_v2([MarshalAs(UnmanagedType.LPUTF8Str)]string file,out IntPtr db,int flags,IntPtr vfs);
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)][DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern int sqlite3_close(IntPtr db);
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)][DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern int sqlite3_busy_timeout(IntPtr db,int ms);
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)][DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern int sqlite3_limit(IntPtr db,int id,int value);
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)][DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern void sqlite3_progress_handler(IntPtr db,int operations,Progress? progress,IntPtr info);
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)][DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern int sqlite3_prepare_v2(IntPtr db,[MarshalAs(UnmanagedType.LPUTF8Str)]string sql,int bytes,out IntPtr statement,IntPtr tail);
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)][DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern int sqlite3_step(IntPtr statement);
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)][DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern int sqlite3_finalize(IntPtr statement);
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)][DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern int sqlite3_stmt_readonly(IntPtr statement);
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)][DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern int sqlite3_column_type(IntPtr statement,int column);
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)][DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern int sqlite3_column_bytes(IntPtr statement,int column);
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)][DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern IntPtr sqlite3_column_text(IntPtr statement,int column);
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)][DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern long sqlite3_column_int64(IntPtr statement,int column);
}
