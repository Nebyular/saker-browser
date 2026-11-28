using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace SakerBrowser;

// This independent versioned channel carries one explicit value as bytes, never
// JSON/script source. The returned buffer belongs to the caller and must be wiped.
internal static class BrowserFormValueWire
{
    private static readonly UTF8Encoding Utf8=new(false,true);
    internal static byte[] Encode(string operation,FormValueFieldMetadata field,string url,string? approvedOrigin,ReadOnlySpan<byte> value,bool overwrite)
    {
        string[] texts=[operation,field.FormId,field.FieldId,field.DocumentId,field.NavigationId,url,approvedOrigin??""];
        int[] bounds=[128,128,128,128,128,32768,2048];var length=12+8*4+4;
        for(var i=0;i<texts.Length;i++){var count=Utf8.GetByteCount(texts[i]);if(count>bounds[i] || texts[i].Contains('\0') || (i<6 && count==0))throw new ArgumentException("Invalid saved-value binding.");length=checked(length+count);}
        if(value.Length>16384 || value.Contains((byte)0) || value.Contains((byte)13) || value.Contains((byte)10))throw new ArgumentException("Invalid saved form value.");
        var characters=Utf8.GetCharCount(value);
        if(field.MaxLength>=0 && characters>field.MaxLength)throw new ArgumentException("The saved value exceeds the chosen field limit.");
        length=checked(length+value.Length);if(length>65536)throw new ArgumentException("Saved-value command exceeds its limit.");
        var bytes=new byte[length];
        try{
            "WFWFORMV"u8.CopyTo(bytes);BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(8),1);var offset=12;
            foreach(var text in texts){var count=Utf8.GetByteCount(text);BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(offset),(uint)count);offset+=4;offset+=Utf8.GetBytes(text,bytes.AsSpan(offset));}
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(offset),(uint)value.Length);offset+=4;value.CopyTo(bytes.AsSpan(offset));offset+=value.Length;
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(offset),overwrite?1u:0u);return bytes;
        }catch{CryptographicOperations.ZeroMemory(bytes);throw;}
    }
}
