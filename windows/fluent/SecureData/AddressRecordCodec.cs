using System.Security.Cryptography;
using System.Buffers.Binary;
using System.Text;

namespace SakerBrowser;

// Plaintext payload codec ONLY. The caller must seal Encode's owned byte[] and
// zero it in finally. This file performs no persistence or DPAPI operation.
internal static class AddressRecordCodec
{
    internal const int MaxRecordBytes=256*1024;
    internal static byte[] Encode(AddressRecordInput input)=>input.Capture();
    internal static AddressRecordReadLease Open(ReadOnlySpan<byte> payload)=>new(payload);
}
internal sealed class AddressRecordReadLease : IDisposable
{
    // Property views share this monitor for the entire lazy decode/publication
    // and disposal operation. A returned span is borrowed: Dispose may zero its
    // backing bytes after return; callers needing a longer lifetime must copy.
    internal object Gate {get;}=new();
    private byte[]? bytes;
    private readonly List<AddressPropertyView> properties=[];
    internal string SourceFormat {get;}
    internal DateTimeOffset? SourceModifiedUtc {get;}
    internal IReadOnlyList<AddressPropertyView> Properties {get;}
    internal AddressRecordReadLease(ReadOnlySpan<byte> input)
    {
        if(input.Length>AddressRecordCodec.MaxRecordBytes)throw new InvalidDataException("Contact payload exceeds its limit");bytes=input.ToArray();Properties=properties.AsReadOnly();
        try{
            var reader=new Reader(bytes);if(!reader.Take(8).SequenceEqual("WFWADDR1"u8) || reader.Int()!=1)throw new InvalidDataException("Unsupported contact payload");
            SourceFormat=reader.Name();var ticks=reader.Long();SourceModifiedUtc=ticks==-1?null:new DateTimeOffset(ticks,TimeSpan.Zero);var count=reader.Int();if(count is <1 or >256)throw new InvalidDataException("Invalid contact property count");
            for(var i=0;i<count;i++){
                var group=reader.Name(true);var name=reader.Name();var kind=(AddressValueKind)reader.Int();if(!Enum.IsDefined(kind))throw new InvalidDataException("Invalid contact value kind");var parameters=reader.Int();if(parameters is <0 or >32)throw new InvalidDataException("Invalid contact parameter count");
                var values=new List<AddressParameterView>();for(var n=0;n<parameters;n++){var parameter=reader.Name();var range=reader.Range();AddressPayload.Raw(Get(range));values.Add(new(this,parameter,range));}
                var raw=reader.Range();AddressPayload.ValidateValue(Get(raw),kind);properties.Add(new(this,group,name,kind,values.AsReadOnly(),raw));
            }
            if(!reader.End)throw new InvalidDataException("Contact payload has trailing bytes");
        }catch(Exception error) when(error is ArgumentException or OverflowException or InvalidDataException){Dispose();throw new InvalidDataException("Invalid contact payload");}
    }
    internal readonly record struct Slice(int Offset,int Length);
    internal ReadOnlySpan<byte> Get(Slice range){lock(Gate){ObjectDisposedException.ThrowIf(bytes==null,this);return bytes!.AsSpan(range.Offset,range.Length);}}
    public void Dispose(){lock(Gate){if(bytes==null)return;foreach(var property in properties)property.Clear();CryptographicOperations.ZeroMemory(bytes);bytes=null;}}
    private ref struct Reader
    {
        private readonly ReadOnlySpan<byte> source;private int offset;
        internal Reader(ReadOnlySpan<byte> source){this.source=source;offset=0;}
        internal bool End=>offset==source.Length;
        internal ReadOnlySpan<byte> Take(int count){if(count<0 || count>source.Length-offset)throw new InvalidDataException("Invalid contact payload length");var span=source.Slice(offset,count);offset+=count;return span;}
        internal int Int()=>BinaryPrimitives.ReadInt32LittleEndian(Take(4));internal long Long()=>BinaryPrimitives.ReadInt64LittleEndian(Take(8));
        internal Slice Range(){var length=Int();if(length<0 || length>128*1024)throw new InvalidDataException("Invalid contact field length");var result=new Slice(offset,length);Take(length);return result;}
        internal string Name(bool empty=false){var slice=Range();var value=source.Slice(slice.Offset,slice.Length);if(value.Length>64 || value.IndexOfAnyInRange((byte)128,byte.MaxValue)>=0)throw new InvalidDataException("Invalid contact field identifier");return AddressPayload.Name(Encoding.ASCII.GetString(value),empty);}
    }
}
internal sealed class AddressParameterView(AddressRecordReadLease owner,string name,AddressRecordReadLease.Slice range)
{
    internal string Name {get;}=name;
    internal ReadOnlySpan<byte> RawUtf8=>owner.Get(range);
}
internal sealed class AddressPropertyView(AddressRecordReadLease owner,string group,string name,AddressValueKind valueKind,IReadOnlyList<AddressParameterView> parameters,AddressRecordReadLease.Slice range)
{
    private byte[][][]? text;private byte[]? binary;
    internal string Group {get;}=group;internal string Name {get;}=name;internal AddressFieldKind Kind=>AddressPayload.Kind(Name);internal AddressValueKind ValueKind {get;}=valueKind;
    internal IReadOnlyList<AddressParameterView> Parameters {get;}=parameters;
    internal ReadOnlySpan<byte> RawValue=>owner.Get(range);
    private byte[][][] Text(){lock(owner.Gate){var raw=RawValue;if(ValueKind is not (AddressValueKind.Text or AddressValueKind.TextList or AddressValueKind.StructuredText))throw new InvalidOperationException("Contact value is not decoded text");return text??=AddressPayload.Text(raw,ValueKind);}}
    internal int TextComponentCount=>Text().Length;
    internal int TextItemCount(int component)=>Text()[component].Length;
    internal ReadOnlySpan<byte> TextUtf8(int component=0,int item=0)=>Text()[component][item];
    internal ReadOnlySpan<byte> BinaryValue {get{lock(owner.Gate){var raw=RawValue;if(ValueKind!=AddressValueKind.Binary)throw new InvalidOperationException("Contact value is not inline binary");return binary??=AddressPayload.Binary(raw);}}}
    internal void Clear(){lock(owner.Gate){if(text!=null)AddressPayload.Clear(text);if(binary!=null)CryptographicOperations.ZeroMemory(binary);text=null;binary=null;}}
}
