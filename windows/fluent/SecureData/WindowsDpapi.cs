using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace SakerBrowser;

internal static class WindowsDpapi
{
    [StructLayout(LayoutKind.Sequential)]private struct Blob {internal int Length;internal IntPtr Data;}
    private static readonly byte[] Zeros=new byte[4096];
    internal static byte[] Protect(byte[] plaintext,byte[] entropy)=>Transform(plaintext,entropy,true);
    internal static byte[] Unprotect(byte[] ciphertext,byte[] entropy)=>Transform(ciphertext,entropy,false);
    private static byte[] Transform(byte[] input,byte[] entropy,bool protect)
    {
        if(!OperatingSystem.IsWindows())throw new PlatformNotSupportedException("This vault requires Windows current-user DPAPI");
        if(input.Length==0 || input.Length>WindowsDataVault.MaxEncryptedBlobBytes || entropy.Length!=32)throw new VaultDataException("DPAPI input exceeds its bounds");
        GCHandle pinnedInput=default,pinnedEntropy=default;Blob output=default;
        try {
            pinnedInput=GCHandle.Alloc(input,GCHandleType.Pinned);pinnedEntropy=GCHandle.Alloc(entropy,GCHandleType.Pinned);
            var source=new Blob{Length=input.Length,Data=pinnedInput.AddrOfPinnedObject()};var extra=new Blob{Length=entropy.Length,Data=pinnedEntropy.AddrOfPinnedObject()};
            // CurrentUser is the absence of LOCAL_MACHINE(4). No prompt struct,
            // description, audit payload or user-interface flow is requested.
            var success=protect ? CryptProtectData(ref source,IntPtr.Zero,ref extra,IntPtr.Zero,IntPtr.Zero,1,out output) : CryptUnprotectData(ref source,IntPtr.Zero,ref extra,IntPtr.Zero,IntPtr.Zero,1,out output);
            if(!success)throw new VaultDataException("Windows user-bound data protection failed; encrypted bytes were not changed",new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error()));
            if(output.Length<=0 || output.Length>WindowsDataVault.MaxEncryptedBlobBytes || output.Data==IntPtr.Zero)throw new VaultDataException("DPAPI output exceeds the vault limit");
            var result=new byte[output.Length];Marshal.Copy(output.Data,result,0,result.Length);return result;
        }finally {
            // DPAPI output is LocalAlloc-owned. Wipe native plaintext before
            // LocalFree, including when managed validation/copy throws.
            if(output.Data!=IntPtr.Zero){try{for(var offset=0;offset<output.Length;){var count=Math.Min(Zeros.Length,output.Length-offset);Marshal.Copy(Zeros,0,IntPtr.Add(output.Data,offset),count);offset+=count;}}finally{LocalFree(output.Data);}}
            if(pinnedEntropy.IsAllocated)pinnedEntropy.Free();if(pinnedInput.IsAllocated)pinnedInput.Free();
        }
    }
    [DllImport("crypt32.dll",SetLastError=true)][DefaultDllImportSearchPaths(DllImportSearchPath.System32)][return:MarshalAs(UnmanagedType.Bool)]private static extern bool CryptProtectData(ref Blob source,IntPtr description,ref Blob entropy,IntPtr reserved,IntPtr prompt,uint flags,out Blob output);
    [DllImport("crypt32.dll",SetLastError=true)][DefaultDllImportSearchPaths(DllImportSearchPath.System32)][return:MarshalAs(UnmanagedType.Bool)]private static extern bool CryptUnprotectData(ref Blob source,IntPtr description,ref Blob entropy,IntPtr reserved,IntPtr prompt,uint flags,out Blob output);
    [DllImport("kernel32.dll")][DefaultDllImportSearchPaths(DllImportSearchPath.System32)]private static extern IntPtr LocalFree(IntPtr value);
}
