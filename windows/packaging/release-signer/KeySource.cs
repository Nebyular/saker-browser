using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Saker.Release;

// Loads the private signing key only for the moment of signing. It is never
// written, printed or logged; no message here contains key material.
internal static class KeySource
{
    internal const string EnvironmentName = "SAKER_UPDATE_SIGNING_KEY";

    internal static RSA Load(string source, string? dpapiStore)
    {
        var rsa = RSA.Create();
        try
        {
            if (source == "env")
            {
                var pem = Environment.GetEnvironmentVariable(EnvironmentName);
                if (string.IsNullOrWhiteSpace(pem)) throw new InvalidDataException("Environment variable " + EnvironmentName + " is not set.");
                Environment.SetEnvironmentVariable(EnvironmentName, null); // not inherited by anything this process starts
                var fields = PemEncoding.Find(pem);
                if (pem[fields.Label] is not "PRIVATE KEY") throw new InvalidDataException(EnvironmentName + " must hold one unencrypted PKCS#8 PEM (BEGIN PRIVATE KEY).");
                rsa.ImportFromPem(pem);
            }
            else if (source == "dpapi")
            {
                // The DPAPI CurrentUser store of the local Saker services tool.
                var root = Path.GetFullPath(dpapiStore ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SakerServer"));
                var file = Path.Combine(root, "signing-key.dpapi");
                LegacyBundle.PlainPath(file);
                var clear = Unprotect(File.ReadAllBytes(file));
                try { rsa.ImportPkcs8PrivateKey(clear, out var read); if (read != clear.Length) throw new CryptographicException("Signing key mismatch."); }
                finally { CryptographicOperations.ZeroMemory(clear); }
            }
            else throw new InvalidDataException("--key must be dpapi or env.");
            if (rsa.KeySize != 3072) throw new CryptographicException("RSA-3072 signing key required.");
            return rsa;
        }
        catch { rsa.Dispose(); throw; }
    }

    [StructLayout(LayoutKind.Sequential)] private struct Blob { internal int Length; internal IntPtr Data; }
    [DllImport("crypt32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(ref Blob input, IntPtr description, IntPtr entropy, IntPtr reserved, IntPtr prompt, uint flags, out Blob output);
    [DllImport("kernel32.dll")] private static extern IntPtr LocalFree(IntPtr memory);
    private static byte[] Unprotect(byte[] bytes)
    {
        var input = new Blob { Length = bytes.Length, Data = Marshal.AllocHGlobal(bytes.Length) };
        Blob output = default;
        try
        {
            Marshal.Copy(bytes, 0, input.Data, bytes.Length);
            if (!CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 1, out output))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Windows user-bound key protection failed.");
            var result = new byte[output.Length];
            Marshal.Copy(output.Data, result, 0, result.Length);
            return result;
        }
        finally
        {
            Marshal.FreeHGlobal(input.Data);
            if (output.Data != IntPtr.Zero)
            {
                for (var i = 0; i < output.Length; i++) Marshal.WriteByte(output.Data, i, 0);
                LocalFree(output.Data);
            }
        }
    }
}
