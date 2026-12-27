using Microsoft.Win32;
using System.Runtime.InteropServices;
using System.Text;
using Windows.Storage;
using Windows.System;

namespace SakerBrowser;

internal sealed record RegisteredApplication(string Association,string ProgId,string Name,bool Protocol);

// Windows resolves its current default. Registry command lines are never read,
// parsed, interpolated or executed. A caller must present browser consent and
// recheck its actual request/session after every await before invoking launch.
internal static class ExternalApplicationBroker
{
    private static readonly HashSet<string> internalSchemes=new(StringComparer.OrdinalIgnoreCase){"http","https","file","blob","data","javascript","vbscript","about","res","resource","chrome","chrome-extension","moz-extension","fluent-extension","ms-appx","ms-appx-web","ms-appdata","shell","search","search-ms","ms-msdt","ms-appinstaller","powershell","cmd","wscript","cscript"};
    private static readonly HashSet<string> executableTypes=new(StringComparer.OrdinalIgnoreCase){".exe",".com",".scr",".dll",".cpl",".msi",".msp",".msix",".appx",".appxbundle",".msixbundle",".bat",".cmd",".ps1",".psm1",".vbs",".vbe",".js",".jse",".wsf",".wsh",".hta",".lnk",".url",".scf",".reg",".inf",".application",".gadget",".jar",".chm",
        ".pif",".py",".pyw",".pyc",".pyo",".pyz",".pyzw",".rb",".rbw",".pl",".ahk",".au3",".jnlp",".msc",".mst",".msu",".appref-ms",".appinstaller",".diagcab",".diagpkg",".ppkg",".rdp",".xll",".wll",".theme",".themepack",".deskthemepack",
        ".library-ms",".searchconnector-ms",".search-ms",".settingcontent-ms",".website",".ws",".wsc",".sct",".shb",".shs",".ps1xml",".ps2",".ps2xml",".psc1",".psc2",".psd1",".cdxml",".msh",".msh1",".msh2",".mshxml",".vb",".vbp",".hlp",".cer",".crt",".job",".sys",".drv",".ocx",".iso",".img",".vhd",".vhdx"};
    // Types that Saker may offer to open without being asked.
    private static readonly HashSet<string> passiveTypes=new(StringComparer.OrdinalIgnoreCase){".pdf",".txt",".csv",".rtf",".epub",".docx",".xlsx",".pptx",".odt",".ods",".odp",".ics",
        ".png",".jpg",".jpeg",".gif",".webp",".avif",".heic",".bmp",".tif",".tiff",".mp3",".m4a",".aac",".flac",".wav",".ogg",".opus",".mp4",".m4v",".mov",".mkv",".webm",".avi",".zip",".7z",".rar",".tar",".gz"};
    private static readonly HashSet<string> shellFallbackProgIds=new(StringComparer.OrdinalIgnoreCase){"Unknown","OpenWith","OpenWith.exe","Applications\\OpenWith.exe","*","AllFilesystemObjects"};
    [DllImport("shlwapi.dll",CharSet=CharSet.Unicode,ExactSpelling=true)]
    private static extern int AssocQueryStringW(uint flags,uint value,string association,string? verb,StringBuilder? result,ref uint characters);
    // Windows' own list of types that can harm.
    [DllImport("shlwapi.dll",CharSet=CharSet.Unicode,ExactSpelling=true)]
    [return:MarshalAs(UnmanagedType.Bool)] private static extern bool AssocIsDangerous(string association);
    internal static bool IsPassiveFile(string path)=>passiveTypes.Contains(Path.GetExtension(path));
    // Many apps receive the address inside a command line. Characters that could
    // end or split an argument there are percent-encoded, and so is non-ASCII text.
    private static bool SafeInCommandLine(char value)=>value is >' ' and <'\u007F' and not ('"' or '\\' or '`' or '<' or '>' or '^' or '{' or '|' or '}');
    internal static Uri Canonical(Uri target)
    {
        var source=target.OriginalString.Trim();if(source.All(SafeInCommandLine))return target.OriginalString==source?target:new Uri(source,UriKind.Absolute);
        var result=new StringBuilder(source.Length+32);Span<byte> bytes=stackalloc byte[4];
        foreach(var rune in source.EnumerateRunes()){
            if(rune.IsAscii && SafeInCommandLine((char)rune.Value)){result.Append((char)rune.Value);continue;}
            var count=rune.EncodeToUtf8(bytes);for(var index=0;index<count;index++)result.Append('%').Append(bytes[index].ToString("X2"));
        }
        return Uri.TryCreate(result.ToString(),UriKind.Absolute,out var safe)?safe:target;
    }
    internal static bool IsKnownSearchOperatorQuery(string text)
    {
        var colon=text.IndexOf(':');if(colon<1)return false;
        // Exact familiar query operators, not an extensible URI allowlist.
        // An explicit // authority still belongs to protocol handling.
        if(text.AsSpan(colon+1).StartsWith("//",StringComparison.Ordinal))return false;
        return text[..colon].ToLowerInvariant() is "site" or "filetype" or "intitle" or "inurl" or "before" or "after";
    }
    internal static bool IsBareHostPortAddress(string text)
    {
        if(text.Any(char.IsWhiteSpace))return false;
        int portStart;string host;
        if(text.StartsWith('[')){
            var end=text.IndexOf(']');if(end<2 || end+1>=text.Length || text[end+1]!=':')return false;
            host=text[1..end];portStart=end+2;if(!System.Net.IPAddress.TryParse(host,out _))return false;
        }else{
            var colon=text.IndexOf(':');if(colon<1)return false;host=text[..colon];portStart=colon+1;
            if(!host.Equals("localhost",StringComparison.OrdinalIgnoreCase) && (!host.Contains('.') || Uri.CheckHostName(host)==UriHostNameType.Unknown))return false;
        }
        var suffix=text.AsSpan(portStart);var endPort=suffix.IndexOfAny('/','?','#');var port=endPort<0?suffix:suffix[..endPort];
        return ushort.TryParse(port,System.Globalization.NumberStyles.None,System.Globalization.CultureInfo.InvariantCulture,out _);
    }
    // System.Uri exposes mailto:user@example as UserInfo even though it is the
    // opaque address payload. Apply credential rejection to actual // authority,
    // not mailto or other opaque app URI syntax.
    private static bool HasCredentialAuthority(Uri uri)=>uri.AbsoluteUri.AsSpan(uri.Scheme.Length+1).StartsWith("//",StringComparison.Ordinal) && uri.UserInfo.Length!=0;
    internal static bool IsExternalProtocolCandidate(Uri uri)=>uri.IsAbsoluteUri && uri.AbsoluteUri.Length<=8192 && !HasCredentialAuthority(uri)
        && uri.Scheme.Length is >0 and <=64 && !internalSchemes.Contains(uri.Scheme) && uri.Scheme.All(character=>char.IsAsciiLetterOrDigit(character) || character is '+' or '-' or '.');
    private static string? Query(string association,bool protocol,uint kind)
    {
        uint count=0;var flags=protocol?0x1000u:0x400u; // IS_PROTOCOL / INIT_IGNOREUNKNOWN, not a global Unknown fallback.
        var result=AssocQueryStringW(flags,kind,association,"open",null,ref count);
        if(result!=1 || count is <2 or >4096)return null;
        var value=new StringBuilder((int)count);
        if(AssocQueryStringW(flags,kind,association,"open",value,ref count)!=0)return null;
        var text=value.ToString();return text.Length is >0 and <=1024 && !text.Any(char.IsControl)?text:null;
    }
    private static RegisteredApplication? Association(string value,bool protocol)
    {
        if(protocol){using var key=Registry.ClassesRoot.OpenSubKey(value,false);if(key==null || !key.GetValueNames().Contains("URL Protocol",StringComparer.OrdinalIgnoreCase))return null;}
        var progId=Query(value,protocol,20);var name=Query(value,protocol,4);
        if(progId==null || name==null)return null;
        return new(value,progId,name.Length<=256?name:name[..256],protocol);
    }
    internal static async Task<RegisteredApplication?> ProtocolApplicationAsync(Uri target)
    {
        if(!IsExternalProtocolCandidate(target))return null;
        var app=await Task.Run(()=>Association(target.Scheme,true));
        if(app==null || await Launcher.QueryUriSupportAsync(target,LaunchQuerySupportType.Uri)!=LaunchQuerySupportStatus.Available)return null;
        return app;
    }
    internal static async Task<bool> LaunchProtocolAsync(Uri target,RegisteredApplication expected,Func<bool> current)
    {
        if(!current() || !expected.Protocol || !target.OriginalString.All(SafeInCommandLine))return false;
        var actual=await ProtocolApplicationAsync(target);
        if(!current() || actual!=expected)return false;
        return await Launcher.LaunchUriAsync(target,new LauncherOptions{DisplayApplicationPicker=false});
    }
    // Pure metadata gate; safe to use from the nonthrowing completion observer.
    // Actual existence/MOTW/default association checks remain deferred below.
    internal static bool IsSafeFileCandidate(string path)
    {
        if(!Path.IsPathFullyQualified(path) || !string.Equals(path,Path.GetFullPath(path),StringComparison.OrdinalIgnoreCase))return false;
        var extension=Path.GetExtension(path);return extension.Length is >1 and <=32 && !executableTypes.Contains(extension);
    }
    private static bool InternetAttachment(string path)
    {
        using var metadata=new FileStream(path+":Zone.Identifier",FileMode.Open,FileAccess.Read,FileShare.Read);
        if(metadata.Length is <=0 or >4096)return false;
        using var reader=new StreamReader(metadata,Encoding.UTF8,true,1024,false);
        var zone=reader.ReadToEnd().Split('\n').Select(line=>line.Trim());
        return zone.Any(line=>line.Equals("[ZoneTransfer]",StringComparison.OrdinalIgnoreCase))
            && zone.Any(line=>line.Equals("ZoneId=3",StringComparison.OrdinalIgnoreCase) || line.Equals("ZoneId=4",StringComparison.OrdinalIgnoreCase));
    }
    internal static async Task<RegisteredApplication?> FileApplicationAsync(string path)
    {
        if(!IsSafeFileCandidate(path))return null;
        var application=await Task.Run(()=>{
            try{return !AssocIsDangerous(Path.GetExtension(path)) && File.Exists(path) && InternetAttachment(path)?Association(Path.GetExtension(path),false):null;}
            catch{return null;}
        });
        if(application==null || shellFallbackProgIds.Contains(application.ProgId))return null;
        try{
            // A friendly shell fallback such as localized "Pick an app" does
            // not prove a registered handler. Ask Windows about the real file
            // before presenting automatic or explicit default-app consent.
            var file=await StorageFile.GetFileFromPathAsync(path);
            return await Launcher.QueryFileSupportAsync(file)==LaunchQuerySupportStatus.Available?application:null;
        }catch{return null;}
    }
    internal static async Task<bool> LaunchFileAsync(string path,long bytes,RegisteredApplication expected,Func<bool> current)
    {
        if(!current() || expected.Protocol || !IsSafeFileCandidate(path))return false;
        try{
            var actual=await FileApplicationAsync(path);
            if(!current() || actual!=expected)return false;
            // A completed known transfer only; keep writes/deletion excluded
            // through Windows accepting the actual file. Never strip MOTW.
            using var held=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
            if(held.Length!=bytes || !InternetAttachment(path))return false;
            var file=await StorageFile.GetFileFromPathAsync(path);
            if(!current() || await Launcher.QueryFileSupportAsync(file)!=LaunchQuerySupportStatus.Available || !current())return false;
            // TreatAsUntrusted's OS prompt is UWP-only; WinUI supplies its own
            // preceding consent. Windows still applies its normal file policy.
            return await Launcher.LaunchFileAsync(file,new LauncherOptions{DisplayApplicationPicker=false});
        }catch{return false;}
    }
}
