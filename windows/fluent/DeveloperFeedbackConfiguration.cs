using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace SakerBrowser;

// A private per-profile setting, never a compiled-in development destination.
internal sealed record DeveloperFeedbackConfiguration(bool Enabled,string Address,int Port,string TlsSpkiSha256)
{
    internal const string FileName="saker-development-feedback.json";
    internal static DeveloperFeedbackConfiguration Disabled=>new(false,"",443,"");
    internal Uri Endpoint=>new UriBuilder(Uri.UriSchemeHttps,Address,Port).Uri;
    internal static DeveloperFeedbackConfiguration Create(bool enabled,string address,double port,string pin)
    {
        if(!enabled)return Disabled;
        address=address.Trim();
        if(!IPAddress.TryParse(address,out var ip))throw new ArgumentException("Enter a local network or loopback IP address.");
        if(ip.IsIPv4MappedToIPv6)ip=ip.MapToIPv4();
        bool local;
        if(ip.AddressFamily==AddressFamily.InterNetwork){
            var b=ip.GetAddressBytes();
            local=b[0]==127 || b[0]==10 || b[0]==172&&b[1] is >=16 and <=31 || b[0]==192&&b[1]==168
                || b[0]==169&&b[1]==254 || b[0]==100&&b[1] is >=64 and <=127;
        }else local=IPAddress.IsLoopback(ip) || (ip.GetAddressBytes()[0]&0xfe)==0xfc || ip.IsIPv6LinkLocal;
        if(!local)throw new ArgumentException("Use an IP address on your private development network.");
        if(!double.IsFinite(port) || port!=Math.Truncate(port) || port<1 || port>65535)throw new ArgumentException("Enter a port from 1 to 65535.");
        pin=pin.Trim().Replace(":","",StringComparison.Ordinal).Replace(" ","",StringComparison.Ordinal).ToLowerInvariant();
        if(pin.Length!=64 || !pin.All(c=>c is >= '0' and <= '9' or >= 'a' and <= 'f'))throw new ArgumentException("Enter the server public-key SHA-256 value (64 hexadecimal characters).");
        return new(true,ip.ToString(),(int)port,pin);
    }
    internal byte[] Bytes()=>JsonSerializer.SerializeToUtf8Bytes(new{schemaVersion=1,enabled=Enabled,address=Address,port=Port,tlsSpkiSha256=TlsSpkiSha256});
    internal static DeveloperFeedbackConfiguration Parse(byte[] bytes)
    {
        if(bytes.Length is 0 or >4096)throw new InvalidDataException("Feedback configuration is too large.");
        using var document=JsonDocument.Parse(bytes,new JsonDocumentOptions{MaxDepth=4});
        var root=document.RootElement;var fields=new HashSet<string>(StringComparer.Ordinal);
        foreach(var field in root.EnumerateObject())if(!fields.Add(field.Name))throw new InvalidDataException("Duplicate feedback setting.");
        if(fields.Count!=5 || !fields.SetEquals(new[]{"schemaVersion","enabled","address","port","tlsSpkiSha256"}) || root.GetProperty("schemaVersion").GetInt32()!=1)throw new InvalidDataException("Unsupported feedback settings.");
        var enabled=root.GetProperty("enabled").GetBoolean();
        var value=Create(enabled,root.GetProperty("address").GetString()??"",root.GetProperty("port").GetInt32(),root.GetProperty("tlsSpkiSha256").GetString()??"");
        if(!enabled && (root.GetProperty("address").GetString()!="" || root.GetProperty("port").GetInt32()!=443 || root.GetProperty("tlsSpkiSha256").GetString()!=""))throw new InvalidDataException("Disabled feedback settings must not retain a destination.");
        return value;
    }
}
