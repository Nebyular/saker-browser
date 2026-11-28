using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace SakerBrowser.Extensions;

// A synchronous, local-only lookup against the PSL already shipped with the
// admitted WebKit runtime. No resolver, HTTP request, profile or cookie access.
internal sealed class ExtensionPublicSuffixNative
{
    private const int Any=3,NoStarRule=4;
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr Builtin();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr Domain(IntPtr context,IntPtr hostname);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int IsSuffix(IntPtr context,IntPtr hostname,int flags);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)] private static extern IntPtr LoadLibraryExW(string path,IntPtr file,uint flags);
    [DllImport("kernel32.dll")] private static extern bool FreeLibrary(IntPtr module);
    private readonly IntPtr module,context;
    private readonly Domain registrable,unregistrable;
    private readonly IsSuffix isSuffix;
    private ExtensionPublicSuffixNative(IntPtr module,IntPtr context,Domain registrable,Domain unregistrable,IsSuffix isSuffix)
        {this.module=module;this.context=context;this.registrable=registrable;this.unregistrable=unregistrable;this.isSuffix=isSuffix;}

    internal static ExtensionPublicSuffixNative? TryCreate(string admittedEngineDirectory)
    {
        if(!OperatingSystem.IsWindows() || IntPtr.Size!=8)return null;
        IntPtr loaded=IntPtr.Zero;
        try{
            // Absolute sibling path + the same restricted dependency search as
            // WebKitHost. Never load psl-5.dll by a bare name/current directory.
            var directory=Path.GetFullPath(admittedEngineDirectory);
            loaded=LoadLibraryExW(Path.Combine(directory,"psl-5.dll"),IntPtr.Zero,0x100|0x1000);
            if(loaded==IntPtr.Zero)return null;
            T Export<T>(string name) where T:Delegate=>Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(loaded,name));
            var context=Export<Builtin>("psl_builtin")();
            if(context==IntPtr.Zero){FreeLibrary(loaded);return null;}
            return new(loaded,context,Export<Domain>("psl_registrable_domain"),Export<Domain>("psl_unregistrable_domain"),Export<IsSuffix>("psl_is_public_suffix2"));
        }catch(Exception error) when(error is IOException or ArgumentException or DllNotFoundException or EntryPointNotFoundException or BadImageFormatException){if(loaded!=IntPtr.Zero)FreeLibrary(loaded);return null;}
        // Successful modules live as long as the process-wide engine. Their
        // builtin context and delegates must not outlive a released DLL.
    }

    internal object? Lookup(string method,JsonElement args)
    {
        if(args.ValueKind!=JsonValueKind.Object)throw new ArgumentException("Invalid publicSuffix arguments.");
        var keys=new HashSet<string>(StringComparer.Ordinal);
        foreach(var item in args.EnumerateObject())if(!keys.Add(item.Name) || item.Name is not ("hostname" or "options"))throw new ArgumentException("Invalid publicSuffix argument.");
        if(!args.TryGetProperty("hostname",out var name) || name.ValueKind!=JsonValueKind.String)throw new ArgumentException("The hostname must be a string.");
        if(method is not ("getDomain" or "getKnownSuffix" or "isKnownSuffix"))throw new NotSupportedException("Unknown publicSuffix method.");
        bool allowIP=false,allowPlain=false,allowUnknown=false;
        if(args.TryGetProperty("options",out var options)){
            if(method!="getDomain" || options.ValueKind!=JsonValueKind.Object)throw new ArgumentException("Invalid publicSuffix options.");
            var seen=new HashSet<string>(StringComparer.Ordinal);
            foreach(var option in options.EnumerateObject()){
                if(!seen.Add(option.Name))throw new ArgumentException("Duplicate publicSuffix option.");
                if(option.Name=="encoding"){
                    if(option.Value.ValueKind!=JsonValueKind.String || option.Value.GetString() is not ("punycode" or "display"))throw new ArgumentException("Invalid domain encoding.");
                    // ACE is deliberately retained for display in this alpha:
                    // decoding without Firefox's homograph policy is unsafe.
                }else{
                    if(option.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))throw new ArgumentException("A domain option must be boolean.");
                    var enabled=option.Value.GetBoolean();
                    switch(option.Name){case "allowIPAddress":allowIP=enabled;break;case "allowPlainSuffix":allowPlain=enabled;break;case "allowUnknownSuffix":allowUnknown=enabled;break;default:throw new ArgumentException("Unknown publicSuffix option.");}
                }
            }
        }
        var hostname=name.GetString()!;
        var normalized=Normalize(hostname,out var literal,out var rooted);
        if(literal)return method=="isKnownSuffix"?false:method=="getDomain" && allowIP?hostname:null;
        // libpsl's returned strings point INSIDE the supplied UTF-8 buffer.
        // Copy both results before freeing it; string marshalling would free
        // that argument before the caller could safely copy the return pointer.
        var input=Marshal.StringToCoTaskMemUTF8(normalized);
        try{
            var suffixPointer=unregistrable(context,input);
            var suffix=suffixPointer==IntPtr.Zero?null:Marshal.PtrToStringUTF8(suffixPointer);
            var known=suffixPointer!=IntPtr.Zero && isSuffix(context,suffixPointer,Any|NoStarRule)!=0;
            var domainPointer=registrable(context,input);
            var domain=domainPointer==IntPtr.Zero?null:Marshal.PtrToStringUTF8(domainPointer);
            string? Fqdn(string? value)=>value==null?null:value+(rooted?".":"");
            if(method=="getKnownSuffix")return known?Fqdn(suffix):null;
            if(method=="isKnownSuffix")return known && normalized==suffix;
            if(domain==null)return allowPlain?Fqdn(normalized):null;
            return known || allowUnknown?Fqdn(domain):null;
        }finally{Marshal.FreeCoTaskMem(input);GC.KeepAlive(module);}
    }

    private static string Normalize(string hostname,out bool literal,out bool rooted)
    {
        literal=false;rooted=false;
        static ArgumentException Invalid()=>new("Invalid hostname.");
        if(hostname.Length is 0 or >1024 || hostname.Any(c=>char.IsControl(c) || char.IsWhiteSpace(c) || c is '*' or '/' or '\\' or '@' or '?' or '#' or '%' or '^'))throw Invalid();
        if(hostname.StartsWith('[') || hostname.EndsWith(']')){
            if(hostname.Length<4 || hostname[0]!='[' || hostname[^1]!=']' || !IPAddress.TryParse(hostname[1..^1],out var address) || address.AddressFamily!=AddressFamily.InterNetworkV6)throw Invalid();
            literal=true;return hostname;
        }
        if(hostname.Contains(':'))throw Invalid(); // Bare IPv6 is not a hostname.
        if(IPAddress.TryParse(hostname,out var ipv4) && ipv4.AddressFamily==AddressFamily.InterNetwork){literal=true;return hostname;}
        string ascii;try{ascii=new IdnMapping().GetAscii(hostname).ToLowerInvariant();}catch(ArgumentException){throw Invalid();}
        rooted=ascii.EndsWith('.');if(rooted)ascii=ascii[..^1];
        if(ascii.Length is 0 or >253)throw Invalid();
        foreach(var label in ascii.Split('.'))if(label.Length is 0 or >63 || label.Any(c=>!char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_')))throw Invalid();
        return ascii;
    }
}
