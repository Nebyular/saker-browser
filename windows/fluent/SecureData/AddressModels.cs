using System.Security.Cryptography;
using System.Text;

namespace SakerBrowser;

internal enum AddressFieldKind { Unknown,FormattedName,StructuredName,PostalAddress,Email,Telephone,Organization,Note,Revision,Identifier,Photo }
internal enum AddressValueKind { Opaque,Text,TextList,StructuredText,Uri,Binary }

// Constructors COPY inputs. Record/property construction never transfers or
// shares disposal ownership; originals can be disposed after construction.
internal sealed class AddressParameterInput : IDisposable
{
    private readonly object gate=new();private byte[]? value;
    internal string Name {get;}
    internal AddressParameterInput(string name,ReadOnlySpan<byte> rawUtf8){Name=AddressPayload.Name(name);AddressPayload.Raw(rawUtf8);value=rawUtf8.ToArray();}
    internal byte[] Capture(){lock(gate){ObjectDisposedException.ThrowIf(value==null,this);return value!.ToArray();}}
    public void Dispose(){lock(gate){if(value!=null)CryptographicOperations.ZeroMemory(value);value=null;}}
}
internal sealed class AddressPropertyInput : IDisposable
{
    private readonly object gate=new();private byte[]? payload;
    internal AddressPropertyInput(string group,string name,IReadOnlyList<AddressParameterInput> parameters,ReadOnlySpan<byte> rawValue,AddressValueKind valueKind)
    {
        group=AddressPayload.Name(group,true);name=AddressPayload.Name(name);if(parameters.Count>32 || !Enum.IsDefined(valueKind))throw new ArgumentException("Unsupported contact property");AddressPayload.ValidateValue(rawValue,valueKind);
        using var stream=new MemoryStream();
        try{using(var writer=new BinaryWriter(stream,Encoding.UTF8,true)){
            AddressPayload.WriteName(writer,group);AddressPayload.WriteName(writer,name);writer.Write((int)valueKind);writer.Write(parameters.Count);
            foreach(var parameter in parameters){var raw=parameter.Capture();try{AddressPayload.WriteName(writer,parameter.Name);AddressPayload.WriteBytes(writer,raw);}finally{CryptographicOperations.ZeroMemory(raw);}}
            AddressPayload.WriteBytes(writer,rawValue);
        }if(stream.Length>AddressRecordCodec.MaxRecordBytes)throw new ArgumentException("Contact property exceeds its limit");payload=stream.ToArray();}
        finally{CryptographicOperations.ZeroMemory(stream.GetBuffer());}
    }
    internal byte[] Capture(){lock(gate){ObjectDisposedException.ThrowIf(payload==null,this);return payload!.ToArray();}}
    public void Dispose(){lock(gate){if(payload!=null)CryptographicOperations.ZeroMemory(payload);payload=null;}}
}
internal sealed class AddressRecordInput : IDisposable
{
    private readonly object gate=new();private byte[]? payload;
    internal AddressRecordInput(string sourceFormat,IReadOnlyList<AddressPropertyInput> properties,DateTimeOffset? sourceModifiedUtc=null)
    {
        sourceFormat=AddressPayload.Name(sourceFormat);if(properties.Count is <1 or >256)throw new ArgumentException("Contact property count exceeds its limit");
        using var stream=new MemoryStream();
        try{using(var writer=new BinaryWriter(stream,Encoding.UTF8,true)){
            writer.Write("WFWADDR1"u8);writer.Write(1);AddressPayload.WriteName(writer,sourceFormat);writer.Write(sourceModifiedUtc?.UtcTicks??-1);writer.Write(properties.Count);
            foreach(var property in properties){var raw=property.Capture();try{if(stream.Length+raw.Length>AddressRecordCodec.MaxRecordBytes)throw new ArgumentException("Contact payload exceeds its limit");writer.Write(raw);}finally{CryptographicOperations.ZeroMemory(raw);}}
        }payload=stream.ToArray();}finally{CryptographicOperations.ZeroMemory(stream.GetBuffer());}
    }
    internal byte[] Capture(){lock(gate){ObjectDisposedException.ThrowIf(payload==null,this);return payload!.ToArray();}}
    public void Dispose(){lock(gate){if(payload!=null)CryptographicOperations.ZeroMemory(payload);payload=null;}}
}

internal static class AddressPayload
{
    internal static readonly UTF8Encoding Utf8=new(false,true);
    internal static string Name(string value,bool empty=false)
    {if(value==null || (!empty && value.Length==0) || value.Length>64 || value.Any(c=>!char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_')))throw new ArgumentException("Invalid contact field identifier");return value;}
    internal static void Raw(ReadOnlySpan<byte> value){if(value.Length>128*1024)throw new ArgumentException("Invalid contact field bytes");foreach(var b in value)if(b<32 && b!='\t' || b==127)throw new ArgumentException("Invalid contact field bytes");try{Utf8.GetCharCount(value);}catch(DecoderFallbackException){throw new ArgumentException("Invalid contact UTF8");}}
    internal static void WriteName(BinaryWriter writer,string value){var bytes=Encoding.ASCII.GetBytes(value);WriteBytes(writer,bytes);}
    internal static void WriteBytes(BinaryWriter writer,ReadOnlySpan<byte> bytes){writer.Write(bytes.Length);writer.Write(bytes);}
    internal static AddressFieldKind Kind(string name)=>name.ToUpperInvariant() switch{"FN"=>AddressFieldKind.FormattedName,"N"=>AddressFieldKind.StructuredName,"ADR"=>AddressFieldKind.PostalAddress,"EMAIL"=>AddressFieldKind.Email,"TEL"=>AddressFieldKind.Telephone,"ORG"=>AddressFieldKind.Organization,"NOTE"=>AddressFieldKind.Note,"REV"=>AddressFieldKind.Revision,"UID"=>AddressFieldKind.Identifier,"PHOTO"=>AddressFieldKind.Photo,_=>AddressFieldKind.Unknown};
    internal static void ValidateValue(ReadOnlySpan<byte> raw,AddressValueKind kind)
    {
        Raw(raw);if(kind==AddressValueKind.Binary){var bytes=Binary(raw);CryptographicOperations.ZeroMemory(bytes);}
        else if(kind is AddressValueKind.Text or AddressValueKind.TextList or AddressValueKind.StructuredText){var values=Text(raw,kind);Clear(values);}
    }
    internal static byte[] Binary(ReadOnlySpan<byte> raw)
    {
        var bytes=new byte[64*1024];
        try{if(System.Buffers.Text.Base64.DecodeFromUtf8(raw,bytes,out var consumed,out var written)!=System.Buffers.OperationStatus.Done || consumed!=raw.Length)throw new ArgumentException("Invalid or oversized inline contact binary");return bytes.AsSpan(0,written).ToArray();}finally{CryptographicOperations.ZeroMemory(bytes);}
    }
    internal static byte[][][] Text(ReadOnlySpan<byte> raw,AddressValueKind kind)
    {
        var components=new List<byte[][]>();var items=new List<byte[]>();using var value=new MemoryStream();
        void Item(){if(items.Count>=256)throw new ArgumentException("Contact list exceeds its limit");items.Add(value.ToArray());value.SetLength(0);}
        void Component(){Item();if(components.Count>=256)throw new ArgumentException("Contact structure exceeds its limit");components.Add(items.ToArray());items.Clear();}
        try{
            for(var index=0;index<raw.Length;index++){
                var b=raw[index];if(b=='\\'){
                    if(++index==raw.Length)throw new ArgumentException("Invalid contact text escape");b=raw[index];
                    if(b is (byte)'n' or (byte)'N')b=(byte)'\n';else if(b is not ((byte)'\\' or (byte)',' or (byte)';'))throw new ArgumentException("Invalid contact text escape");
                    value.WriteByte(b);
                }else if(b==';' && kind==AddressValueKind.StructuredText)Component();
                else if(b==',' && kind is AddressValueKind.StructuredText or AddressValueKind.TextList)Item();else value.WriteByte(b);
            }
            Component();return components.ToArray();
        }catch{foreach(var component in components)foreach(var item in component)CryptographicOperations.ZeroMemory(item);foreach(var item in items)CryptographicOperations.ZeroMemory(item);throw;}
        finally{CryptographicOperations.ZeroMemory(value.GetBuffer());}
    }
    internal static void Clear(byte[][][] values){foreach(var component in values)foreach(var item in component)CryptographicOperations.ZeroMemory(item);}
}
