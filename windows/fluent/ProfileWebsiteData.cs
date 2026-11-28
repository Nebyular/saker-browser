using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;

namespace SakerBrowser;

[Flags]
internal enum WebsiteDataCategory
{
    None=0,Cookies=1,LocalStorage=2,IndexedDB=4,CacheStorage=8,
    NetworkCache=16,MemoryCache=32,ServiceWorkers=64,All=127
}

// Pinned Windows C APIs, not Safari Objective-C APIs. Directory configuration
// establishes intended ownership; persistence needs a two-process website test.
internal static class ProfileWebsiteData
{
    private const string Library="WebKit2.dll";
    private static readonly string[] Directories=["Cookies","NetworkCache","IndexedDB","LocalStorage","WebSQL","CacheStorage","GeneralStorage","MediaKeys","ResourceLoadStatistics","ServiceWorkers","IsolatedSites"];
    private static readonly ConcurrentDictionary<long,Pending> pending=new();
    private static readonly Completion completed=Completed;
    private static long nextRequest;
    private static int ownerThread;

    internal static Task PrepareAsync(string profileDirectory)=>Task.Run(()=>Prepare(profileDirectory));
    internal static void Prepare(string profileDirectory){
        var root=Path.Combine(Path.GetFullPath(profileDirectory),"WebsiteData");
        foreach(var name in Directories)Directory.CreateDirectory(Path.Combine(root,name));
    }

    // Only the native filesystem representation changes. The logical profile,
    // owner/store layout, returned paths and URLs retain their original identity.
    // Canonical components prevent the extended namespace from reinterpreting
    // relative paths, device aliases, ADS or legacy trailing-dot/space names.
    private static string NativeStoragePath(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        static ArgumentException Invalid()=>new("Native website storage requires a canonical absolute Windows filesystem path.");
        static bool DriveRooted(string value)=>value.Length>=3 && char.IsAsciiLetter(value[0]) && value[1]==':' && value[2]=='\\';
        if(path.Any(char.IsControl) || path.Contains('/'))throw Invalid();
        var logical=path;
        if(path.StartsWith(@"\\?\UNC\",StringComparison.OrdinalIgnoreCase))logical=@"\\"+path[8..];
        else if(path.StartsWith(@"\\?\",StringComparison.Ordinal)){
            logical=path[4..];if(!DriveRooted(logical))throw Invalid();
        }else if(path.StartsWith(@"\\.\",StringComparison.Ordinal) || path.StartsWith(@"\??\",StringComparison.Ordinal))throw Invalid();
        var drive=DriveRooted(logical);
        var unc=!drive && logical.StartsWith(@"\\",StringComparison.Ordinal);
        if(!drive && !unc || !Path.IsPathFullyQualified(logical))throw Invalid();
        if(!StringComparer.Ordinal.Equals(Path.GetFullPath(logical),logical))throw Invalid();
        var components=(drive?logical[3..]:logical[2..]).Split('\\');
        if(unc && components.Length<2)throw Invalid();
        for(var index=0;index<components.Length;index++){
            var component=components[index];
            if(drive && components.Length==1 && component.Length==0)continue;
            if(component.Length==0 || component.EndsWith('.') || component.EndsWith(' ')
                || component.IndexOfAny(['<','>',':','"','|','?','*'])>=0)throw Invalid();
            // UNC endpoint names are not DOS file aliases.
            if(unc && index<2)continue;
            var dot=component.IndexOf('.');
            var stem=(dot<0?component:component[..dot]).TrimEnd(' ');
            if(stem.Equals("CON",StringComparison.OrdinalIgnoreCase) || stem.Equals("PRN",StringComparison.OrdinalIgnoreCase)
                || stem.Equals("AUX",StringComparison.OrdinalIgnoreCase) || stem.Equals("NUL",StringComparison.OrdinalIgnoreCase)
                || stem.Equals("CONIN$",StringComparison.OrdinalIgnoreCase) || stem.Equals("CONOUT$",StringComparison.OrdinalIgnoreCase)
                || stem.Length==4 && (stem.StartsWith("COM",StringComparison.OrdinalIgnoreCase) || stem.StartsWith("LPT",StringComparison.OrdinalIgnoreCase))
                    && (stem[3] is >= '1' and <= '9' or '\u00b9' or '\u00b2' or '\u00b3'))throw Invalid();
        }
        // The pinned SQLite default VFS still has a 1040-UTF8-byte pathname
        // bound. This fixes Win32 MAX_PATH, not arbitrary 32K-path support.
        return drive?@"\\?\"+logical:@"\\?\UNC\"+logical[2..];
    }

    // Call on the native UI thread after configuration creation and before
    // WKWebsiteDataStoreCreateWithConfiguration. The configuration copies each
    // temporary WKString; this helper releases only its own string references.
    internal static IReadOnlyDictionary<string,string> Configure(IntPtr configuration,string profileDirectory)
    {
        if(configuration==IntPtr.Zero)throw new ArgumentException("A live data-store configuration is required");
        AssertOwnerThread();
        var root=Path.Combine(Path.GetFullPath(profileDirectory),"WebsiteData");
        var applied=new Dictionary<string,string>();
        void Set(string name,Action<IntPtr,IntPtr> setter,string? file=null){
            var path=file==null ? Path.Combine(root,name) : Path.Combine(root,name,file);
            var nativePath=NativeStoragePath(path);
            var value=WK.WKStringCreateWithUTF8CString(Encoding.UTF8.GetBytes(nativePath+"\0"));
            try {setter(configuration,value);applied[name]=path;Log.Write("Website data configured "+name+"="+path);}
            catch(EntryPointNotFoundException){Log.Write("Website data path unsupported by loaded engine: "+name);}
            finally {WK.WKRelease(value);}
        }
        Set("Cookies",WKWebsiteDataStoreConfigurationSetCookieStorageFile,"cookies.dat");
        Set("NetworkCache",WKWebsiteDataStoreConfigurationSetNetworkCacheDirectory);
        Set("IndexedDB",WKWebsiteDataStoreConfigurationSetIndexedDBDatabaseDirectory);
        Set("LocalStorage",WKWebsiteDataStoreConfigurationSetLocalStorageDirectory);
        Set("WebSQL",WKWebsiteDataStoreConfigurationSetWebSQLDatabaseDirectory);
        Set("CacheStorage",WKWebsiteDataStoreConfigurationSetCacheStorageDirectory);
        Set("GeneralStorage",WKWebsiteDataStoreConfigurationSetGeneralStorageDirectory);
        Set("MediaKeys",WKWebsiteDataStoreConfigurationSetMediaKeysStorageDirectory);
        Set("ResourceLoadStatistics",WKWebsiteDataStoreConfigurationSetResourceLoadStatisticsDirectory);
        Set("ServiceWorkers",WKWebsiteDataStoreConfigurationSetServiceWorkerRegistrationDirectory);
        Set("IsolatedSites",WKWebsiteDataStoreConfigurationSetIsolatedSitesDirectory);
        // ResourceMonitor's exported setter can compile to a no-op when content
        // extensions are disabled. It is deliberately not reported configured.
        return applied;
    }

    // All-origin, all-time categories only. A completion callback reports the
    // engine operation's completion, not independently verified erasure. Pages
    // left running can immediately recreate data; the shell must explain scope.
    internal static Task ClearAsync(IntPtr store,WebsiteDataCategory categories)
    {
        AssertOwnerThread();if(store==IntPtr.Zero)throw new ArgumentException("A live website data store is required");
        if((categories & ~WebsiteDataCategory.All)!=0)throw new ArgumentException("Unknown website-data category");
        var tasks=new List<Task>();
        if(categories.HasFlag(WebsiteDataCategory.Cookies))tasks.Add(Begin(store,"cookies",(context,callback)=>WKHTTPCookieStoreDeleteAllCookies(WKWebsiteDataStoreGetHTTPCookieStore(store),context,callback)));
        if(categories.HasFlag(WebsiteDataCategory.LocalStorage))tasks.Add(Begin(store,"local storage",(context,callback)=>WKWebsiteDataStoreRemoveLocalStorage(store,context,callback)));
        if(categories.HasFlag(WebsiteDataCategory.IndexedDB))tasks.Add(Begin(store,"IndexedDB",(context,callback)=>WKWebsiteDataStoreRemoveAllIndexedDatabases(store,context,callback)));
        if(categories.HasFlag(WebsiteDataCategory.CacheStorage))tasks.Add(Begin(store,"cache storage",(context,callback)=>WKWebsiteDataStoreRemoveAllFetchCaches(store,context,callback)));
        if(categories.HasFlag(WebsiteDataCategory.NetworkCache))tasks.Add(Begin(store,"network cache",(context,callback)=>WKWebsiteDataStoreRemoveNetworkCache(store,context,callback)));
        if(categories.HasFlag(WebsiteDataCategory.MemoryCache))tasks.Add(Begin(store,"memory cache",(context,callback)=>WKWebsiteDataStoreRemoveMemoryCaches(store,context,callback)));
        if(categories.HasFlag(WebsiteDataCategory.ServiceWorkers))tasks.Add(Begin(store,"service workers",(context,callback)=>WKWebsiteDataStoreRemoveAllServiceWorkerRegistrations(store,context,callback)));
        return Task.WhenAll(tasks);
    }
    internal static Task SyncLocalStorageAsync(IntPtr store)
    {AssertOwnerThread();if(store==IntPtr.Zero)throw new ArgumentException("A live website data store is required");return Begin(store,"local storage sync",(context,callback)=>WKWebsiteDataStoreSyncLocalStorage(store,context,callback));}

    private static void AssertOwnerThread()
    {
        var current=Environment.CurrentManagedThreadId;
        Interlocked.CompareExchange(ref ownerThread,current,0);
        if(ownerThread!=current)throw new InvalidOperationException("Website data APIs must run on the owning native UI thread");
    }
    private static Task Begin(IntPtr store,string operation,Action<IntPtr,Completion> invoke)
    {
        var id=Interlocked.Increment(ref nextRequest);
        var request=new Pending(WK.WKRetain(store),operation);pending[id]=request;
        try {invoke(new IntPtr(id),completed);}
        catch(Exception error){if(pending.TryRemove(id,out _)){WK.WKRelease(request.Store);request.Result.TrySetException(error);}}
        // A timed-out caller must not free native callback state: retain until a
        // late native completion. IDs are never reused, delegates remain rooted,
        // and the callback releases its retained store on the native UI thread.
        return request.Result.Task.WaitAsync(TimeSpan.FromSeconds(30));
    }
    private static void Completed(IntPtr context)
    {
        try {
            if(!pending.TryRemove(context.ToInt64(),out var request))return;
            try {Log.Write("Website data operation completed: "+request.Operation);request.Result.TrySetResult();}
            finally {WK.WKRelease(request.Store);}
        }catch(Exception error){Log.Write("Website data completion failed: "+error.Message);}
    }
    private sealed class Pending(IntPtr store,string operation)
    {
        internal IntPtr Store {get;}=store;
        internal string Operation {get;}=operation;
        internal TaskCompletionSource Result {get;}=new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void Completion(IntPtr context);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] private static extern void WKWebsiteDataStoreConfigurationSetCookieStorageFile(IntPtr configuration,IntPtr value);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] private static extern void WKWebsiteDataStoreConfigurationSetNetworkCacheDirectory(IntPtr configuration,IntPtr value);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] private static extern void WKWebsiteDataStoreConfigurationSetIndexedDBDatabaseDirectory(IntPtr configuration,IntPtr value);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] private static extern void WKWebsiteDataStoreConfigurationSetLocalStorageDirectory(IntPtr configuration,IntPtr value);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] private static extern void WKWebsiteDataStoreConfigurationSetWebSQLDatabaseDirectory(IntPtr configuration,IntPtr value);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] private static extern void WKWebsiteDataStoreConfigurationSetCacheStorageDirectory(IntPtr configuration,IntPtr value);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] private static extern void WKWebsiteDataStoreConfigurationSetGeneralStorageDirectory(IntPtr configuration,IntPtr value);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] private static extern void WKWebsiteDataStoreConfigurationSetMediaKeysStorageDirectory(IntPtr configuration,IntPtr value);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] private static extern void WKWebsiteDataStoreConfigurationSetResourceLoadStatisticsDirectory(IntPtr configuration,IntPtr value);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] private static extern void WKWebsiteDataStoreConfigurationSetServiceWorkerRegistrationDirectory(IntPtr configuration,IntPtr value);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] private static extern void WKWebsiteDataStoreConfigurationSetIsolatedSitesDirectory(IntPtr configuration,IntPtr value);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] private static extern IntPtr WKWebsiteDataStoreGetHTTPCookieStore(IntPtr store);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] private static extern void WKHTTPCookieStoreDeleteAllCookies(IntPtr cookies,IntPtr context,Completion completion);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] private static extern void WKWebsiteDataStoreRemoveLocalStorage(IntPtr store,IntPtr context,Completion completion);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] private static extern void WKWebsiteDataStoreRemoveAllIndexedDatabases(IntPtr store,IntPtr context,Completion completion);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] private static extern void WKWebsiteDataStoreRemoveAllFetchCaches(IntPtr store,IntPtr context,Completion completion);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] private static extern void WKWebsiteDataStoreRemoveNetworkCache(IntPtr store,IntPtr context,Completion completion);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] private static extern void WKWebsiteDataStoreRemoveMemoryCaches(IntPtr store,IntPtr context,Completion completion);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] private static extern void WKWebsiteDataStoreRemoveAllServiceWorkerRegistrations(IntPtr store,IntPtr context,Completion completion);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] private static extern void WKWebsiteDataStoreSyncLocalStorage(IntPtr store,IntPtr context,Completion completion);
}
