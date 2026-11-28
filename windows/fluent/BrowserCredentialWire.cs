using System.Buffers.Binary;
using System.Text;

namespace SakerBrowser;

// Binary native IPC deliberately excludes JSON, script source and immutable
// managed credential strings. Its caller owns and clears the returned buffer.
internal static class BrowserCredentialWire
{
    private static readonly UTF8Encoding Utf8=new(false,true);
    internal static byte[] Encode(string operation,CredentialFormMetadata form,string url,string? approvedOrigin,ReadOnlySpan<byte> username,ReadOnlySpan<byte> password,bool overwrite)
    {
        var texts=new[]{operation,form.FormId,form.DocumentId,form.NavigationId,url,approvedOrigin??""};
        int[] bounds=[128,128,128,128,32768,2048];var length=12+8*4+4;
        for(var i=0;i<texts.Length;i++){var count=Utf8.GetByteCount(texts[i]);if(count>bounds[i]||texts[i].Contains('\0')||(i<5&&count==0))throw new ArgumentException("Invalid browser credential binding.");length=checked(length+count);}
        if(username.Length>4096||password.Length>16384||username.Contains((byte)0)||password.Contains((byte)0)||username.Length+password.Length==0)throw new ArgumentException("Invalid saved credential fields.");
        Utf8.GetCharCount(username);Utf8.GetCharCount(password);length=checked(length+username.Length+password.Length);
        if(length>65536)throw new ArgumentException("Browser credential command exceeds its limit.");
        var bytes=new byte[length];"WFWAUTOF"u8.CopyTo(bytes);BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(8),1);var offset=12;
        foreach(var text in texts){var count=Utf8.GetByteCount(text);BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(offset),(uint)count);offset+=4;offset+=Utf8.GetBytes(text,bytes.AsSpan(offset));}
        Write(bytes,ref offset,username);Write(bytes,ref offset,password);BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(offset),overwrite?1u:0u);return bytes;
    }
    private static void Write(byte[] target,ref int offset,ReadOnlySpan<byte> value){BinaryPrimitives.WriteUInt32LittleEndian(target.AsSpan(offset),(uint)value.Length);offset+=4;value.CopyTo(target.AsSpan(offset));offset+=value.Length;}
}
