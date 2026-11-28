using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace SakerBrowser.Extensions;

// Admission is a hash-bound product receipt produced after runtime validation.
// Export presence alone is not proof of initial scheduling or a retirement barrier.
internal sealed class ExtensionCreationNative
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] [return:MarshalAs(UnmanagedType.I1)]
    private delegate bool SetBinding(IntPtr configuration,byte role,ulong tabId,ulong windowId,ulong ownerGeneration,ulong generation,IntPtr owner,IntPtr plan);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void RetireV1(IntPtr page);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void Completed(IntPtr borrowedResult,IntPtr info);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] [return:MarshalAs(UnmanagedType.I1)]
    private delegate bool RetireV2(IntPtr page,IntPtr owner,ulong ownerGeneration,ulong generation,Completed callback,IntPtr info);
    private sealed record Pending(Action<NativeCreationBarrierResult?> Callback);
    private static readonly ConcurrentDictionary<long,Pending> pending=new();
    private static readonly Completed completed=Complete;
    private static long nextToken;
    private readonly SetBinding set;
    private readonly RetireV1 revoke;
    private readonly RetireV2 retire;
    internal bool TestOnly {get;}
    internal static bool TestAdmissionRequested=>!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WEBKIT_NATIVE_CREATOR_TEST_ADMISSION")) || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WEBKIT_NATIVE_CREATOR_TEST_OPT_IN"));
    internal string AdmissionReceiptJson {get;}
    internal string Diagnostic=>TestOnly?"TEST-ONLY UNPROVEN native creator V2":"Runtime-accepted native creator V2";
    private ExtensionCreationNative(SetBinding set,RetireV1 revoke,RetireV2 retire,bool testOnly,string receipt){this.set=set;this.revoke=revoke;this.retire=retire;TestOnly=testOnly;AdmissionReceiptJson=receipt;}
    private static readonly string[] exports=["WKPageConfigurationSetExtensionCreationBindingV1","WKPageRetireExtensionCreationBindingV1","WKBundleSetExtensionPagePreparationCallbackV1","WKExtensionPagePreparationSetLoaderClientV1","WKExtensionPagePreparationAddUserScriptV1","WKBundlePageRetireExtensionCreationBindingV1","WKBundleFrameCopyExtensionDocumentProvenanceV1","WKBundlePageCopyExtensionCreationBindingV1","WKPageRetireExtensionCreationBindingWithBarrierV2","WKBundleFrameCopyExtensionCurrentDocumentIdentityV2"];
    internal static ExtensionCreationNative? TryCreate(string runtime,IntPtr loadedWebKit)
    {
        using var admissionWork=StartupWorkDiagnostics.Begin(StartupWorkDiagnostics.Stage.NativeAdmission);
        try {
            if(loadedWebKit==IntPtr.Zero || RuntimeInformation.ProcessArchitecture!=Architecture.X64 || exports.Any(name=>!NativeLibrary.TryGetExport(loadedWebKit,name,out _)))return null;
            T Get<T>(string name) where T:Delegate=>Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(loadedWebKit,name));
            var testPath=Environment.GetEnvironmentVariable("WEBKIT_NATIVE_CREATOR_TEST_ADMISSION");
            var testOptIn=Environment.GetEnvironmentVariable("WEBKIT_NATIVE_CREATOR_TEST_OPT_IN");
            if(!string.IsNullOrEmpty(testPath) || !string.IsNullOrEmpty(testOptIn)) {
                // Deliberate test activation never falls through to product mode.
                var testReceipt=ValidateTestAdmission(testPath??"",testOptIn??"",runtime);
                return new(Get<SetBinding>(exports[0]),Get<RetireV1>(exports[1]),Get<RetireV2>(exports[8]),true,testReceipt);
            }
            var receipt=Path.Combine(runtime,"native-extension-creation-admission.json");if(!File.Exists(receipt) || new FileInfo(receipt).Length>1024*1024)return null;
            using var parsed=JsonDocument.Parse(File.ReadAllText(receipt),new JsonDocumentOptions{MaxDepth=8});var root=parsed.RootElement;
            if(root.GetProperty("nativeExtensionCreationABI").GetInt32()!=2 || root.GetProperty("architecture").GetString()!="x64" || new[]{"runtimeTested","initialStaticPreparation","nativeGenerationDispatch","retirementBarrier"}.Any(key=>root.GetProperty(key).ValueKind!=JsonValueKind.True))return null;
            var hashes=root.GetProperty("moduleHashes");var seen=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach(var file in hashes.EnumerateObject()) {
                if(!seen.Add(file.Name) || file.Name!=Path.GetFileName(file.Name) || file.Name.Contains(':') || file.Value.ValueKind!=JsonValueKind.String)return null;
                var path=Path.Combine(runtime,file.Name);var expected=file.Value.GetString();
                if(expected?.Length!=64 || !expected.All(Uri.IsHexDigit) || !File.Exists(path))return null;
                using var stream=File.OpenRead(path);if(!Convert.ToHexStringLower(SHA256.HashData(stream)).Equals(expected,StringComparison.OrdinalIgnoreCase))return null;
            }
            if(!new[]{"WebKit2.dll","WebCore.dll","JavaScriptCore.dll","WebKitWebProcess.exe"}.All(seen.Contains))return null;
            var accepted=JsonSerializer.Serialize(new{admission="product",manifestPath=receipt,manifestSHA256=HashFile(receipt),nativeExtensionCreationABI=2,runtimeTested=true,initialStaticPreparation=true,nativeGenerationDispatch=true,retirementBarrier=true});
            return new(Get<SetBinding>(exports[0]),Get<RetireV1>(exports[1]),Get<RetireV2>(exports[8]),false,accepted);
        }catch{return null;}
    }
    private static string HashFile(string path){using var stream=File.OpenRead(path);return Convert.ToHexStringLower(SHA256.HashData(stream));}
    private static string Full(string path)=>Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar,Path.AltDirectorySeparatorChar);
    private static string Absolute(JsonElement root,string key)
    {var path=root.GetProperty(key).GetString();if(path==null || !Path.IsPathFullyQualified(path))throw new InvalidDataException("Test paths must be absolute.");return Full(path);}
    private static Dictionary<string,string> VerifyHashes(JsonElement map,string directory)
    {
        var result=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);var root=Full(directory)+Path.DirectorySeparatorChar;
        foreach(var row in map.EnumerateObject()) {
            if(result.Count>=4096 || row.Name.Contains('\\') || row.Name.Contains(':') || Path.IsPathRooted(row.Name) || row.Name.Split('/').Any(part=>part is "" or "." or ".."))throw new InvalidDataException("Noncanonical test input path.");
            var path=Path.GetFullPath(Path.Combine(directory,row.Name));var expected=row.Value.GetString();
            if(!path.StartsWith(root,StringComparison.OrdinalIgnoreCase) || expected?.Length!=64 || !expected.All(Uri.IsHexDigit) || !result.TryAdd(row.Name,HashFile(path)) || !result[row.Name].Equals(expected,StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("Test input hash differs.");
        }
        return result;
    }
    private static string ValidateTestAdmission(string manifestPath,string optIn,string runtime)
    {
        if(!Path.IsPathFullyQualified(manifestPath) || !File.Exists(manifestPath) || new FileInfo(manifestPath).Length>4*1024*1024)throw new InvalidDataException("Absolute test fixture admission path required.");
        var bytes=File.ReadAllBytes(manifestPath);using var parsed=JsonDocument.Parse(bytes,new JsonDocumentOptions{MaxDepth=12});var root=parsed.RootElement;
        NativeCreationTestHeader.Validate(root,optIn);
        if(!StringComparer.OrdinalIgnoreCase.Equals(Absolute(root,"runtimeDirectory"),Full(runtime)))throw new InvalidDataException("Test runtime directory differs.");
        Dictionary<string,string> modules;
        using(StartupWorkDiagnostics.Begin(StartupWorkDiagnostics.Stage.NativeModuleValidation)){
        modules=VerifyHashes(root.GetProperty("moduleHashes"),runtime);
        var actualModules=Directory.EnumerateFiles(runtime,"*",SearchOption.AllDirectories).Where(path=>Path.GetExtension(path).ToLowerInvariant() is ".dll" or ".exe").Select(path=>Path.GetRelativePath(runtime,path).Replace('\\','/')).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if(!actualModules.SetEquals(modules.Keys) || !new[]{"WebKit2.dll","WebCore.dll","JavaScriptCore.dll","WebKitWebProcess.exe"}.All(modules.ContainsKey))throw new InvalidDataException("Bind the full candidate native module set.");
        }
        var hostPath=Full(typeof(WK).Assembly.Location);var adapterPath=Full(Path.Combine(AppContext.BaseDirectory,"FluentExtensionAdapter.dll"));
        using(StartupWorkDiagnostics.Begin(StartupWorkDiagnostics.Stage.NativeHostValidation)){
        if(!StringComparer.OrdinalIgnoreCase.Equals(Absolute(root,"hostBinaryPath"),hostPath) || !HashFile(hostPath).Equals(root.GetProperty("hostBinarySHA256").GetString(),StringComparison.OrdinalIgnoreCase) || !StringComparer.OrdinalIgnoreCase.Equals(Absolute(root,"adapterBinaryPath"),adapterPath) || !HashFile(adapterPath).Equals(root.GetProperty("adapterBinarySHA256").GetString(),StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("Test host/adapter binary differs.");
        }
        var sourceRoot=Absolute(root,"hostSourceRoot");Dictionary<string,string> sources;
        using(StartupWorkDiagnostics.Begin(StartupWorkDiagnostics.Stage.NativeSourceValidation)){
        sources=VerifyHashes(root.GetProperty("hostSourceHashes"),sourceRoot);
        var fluent=Path.Combine(sourceRoot,"fluent");
        var actualSources=Directory.EnumerateFiles(fluent,"*",SearchOption.AllDirectories).Where(path=>!Path.GetRelativePath(fluent,path).Split(Path.DirectorySeparatorChar,Path.AltDirectorySeparatorChar).Any(part=>part is "bin" or "obj")).Select(path=>Path.GetRelativePath(sourceRoot,path).Replace('\\','/')).ToArray();
        var nativeSources=Directory.EnumerateFiles(Path.Combine(sourceRoot,"native/extensions"),"*",SearchOption.TopDirectoryOnly).Where(path=>Path.GetExtension(path).ToLowerInvariant() is ".cpp" or ".h").Select(path=>Path.GetRelativePath(sourceRoot,path).Replace('\\','/'));
        if(actualSources.Length==0 || actualSources.Any(path=>!sources.ContainsKey(path)) || nativeSources.Any(path=>!sources.ContainsKey(path)) || !sources.ContainsKey("native/extensions/ExtensionAdapter.cpp") || !sources.ContainsKey("scripts/build-extension-adapter.ps1") || File.Exists(Path.Combine(sourceRoot,".tooling/native-build.props")) && !sources.ContainsKey(".tooling/native-build.props"))throw new InvalidDataException("Bind the full frozen Fluent/native host source closure.");
        }
        // This diagnostic receipt records verified bytes and deliberately false
        // runtime evidence. It is not a product capability receipt or app proof.
        return JsonSerializer.Serialize(new{admission="test-only",diagnostic="TEST-ONLY UNPROVEN native creator V2",manifestPath=Full(manifestPath),manifestSHA256=Convert.ToHexStringLower(SHA256.HashData(bytes)),nativeExtensionCreationABI=2,architecture="x64",runtimeEvidence=new{runtimeTested=false,initialStaticPreparation=false,nativeGenerationDispatch=false,retirementBarrier=false},runtimeDirectory=Full(runtime),moduleHashes=modules,hostBinaryPath=hostPath,hostBinarySHA256=HashFile(hostPath),adapterBinaryPath=adapterPath,adapterBinarySHA256=HashFile(adapterPath),hostSourceRoot=sourceRoot,hostSourceHashes=sources});
    }
    internal bool Bind(IntPtr configuration,byte role,int tabId,int windowId,NativeCreationPlan plan)
    {
        var owner=ExtensionHostBridge.String(plan.Owner);var body=ExtensionHostBridge.String(plan.Json);
        try{return set(configuration,role,(ulong)Math.Max(0,tabId),(ulong)Math.Max(0,windowId),plan.OwnerGeneration,plan.ConfigurationGeneration,owner,body);}
        finally{WK.WKRelease(owner);WK.WKRelease(body);}
    }
    internal bool BeginRetirement(IntPtr page,NativeCreationPlan plan,Action<NativeCreationBarrierResult?> callback)
    {
        var token=Interlocked.Increment(ref nextToken);if(token<=0)throw new InvalidOperationException("Retirement callback token exhausted.");
        if(!pending.TryAdd(token,new(callback)))throw new InvalidOperationException();
        var owner=ExtensionHostBridge.String(plan.Owner);
        try {
            if(retire(page,owner,plan.OwnerGeneration,plan.ConfigurationGeneration,completed,new IntPtr(token)))return true;
            pending.TryRemove(token,out _);revoke(page);return false;
        }catch {pending.TryRemove(token,out _);revoke(page);return false;}
        finally{WK.WKRelease(owner);}
    }
    private static void Complete(IntPtr result,IntPtr info)
    {
        // The token is never dereferenced or recycled. A duplicate native callback
        // cannot access a freed GCHandle or invoke a completed managed operation.
        if(!pending.TryRemove(info.ToInt64(),out var operation))return;
        NativeCreationBarrierResult? value=null;
        try{if(result!=IntPtr.Zero){using var parsed=JsonDocument.Parse(WK.BorrowedString(result),new JsonDocumentOptions{MaxDepth=16});value=NativeCreationBarrierResult.Parse(parsed.RootElement);}}catch{}
        try{operation.Callback(value);}catch{/* Never unwind across the native callback. */}
    }
}
