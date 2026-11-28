using System.Runtime.InteropServices;
using System.Security.Cryptography;
using SakerBrowser;

namespace Saker.Release;

// One open, write- and delete-denied handle per artifact: the bytes that are
// hashed are the bytes that are inspected, and they cannot change meanwhile.
internal sealed class HeldArtifact : IDisposable
{
    internal FileStream Stream { get; }
    internal string Path { get; }
    internal SignedArtifact Signed { get; }
    internal HeldArtifact(string path, string? reviewedSha256 = null)
    {
        Path = System.IO.Path.GetFullPath(path);
        LegacyBundle.PlainPath(Path);
        Stream = new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            GitHubUpdateProtocol.Need(Stream.Length is > 0 and <= 1073741824, "Artifact of 1 byte to 1 GiB required: " + Path);
            var sha = Convert.ToHexStringLower(SHA256.HashData(Stream));
            GitHubUpdateProtocol.Need(reviewedSha256 == null || GitHubUpdateProtocol.Digest(reviewedSha256) == sha, "Artifact differs from its reviewed SHA-256: " + Path);
            Signed = new SignedArtifact(sha, Stream.Length);
        }
        catch { Stream.Dispose(); throw; }
    }
    public void Dispose() => Stream.Dispose();
}

internal static class SakerMsi
{
    // From packaging/msi/build-saker-msi.ps1; a different product cannot be signed as Saker.
    internal const string UpgradeCode = "{9C77B11C-D5A4-46B6-8ED2-DF9AD14EF189}";

    // Reads the MSI through Windows Installer while the caller holds its hashed handle.
    internal static void CheckIdentity(HeldArtifact msi, Version version)
    {
        string productVersion = Property(msi.Path, "ProductVersion"), upgrade = Property(msi.Path, "UpgradeCode"),
            manufacturer = Property(msi.Path, "Manufacturer"), name = Property(msi.Path, "ProductName");
        GitHubUpdateProtocol.Need(upgrade == UpgradeCode && manufacturer == "Saker" && name.StartsWith("Saker " + version.ToString(3), StringComparison.Ordinal),
            "Not a Saker MSI (UpgradeCode " + upgrade + ", Manufacturer " + manufacturer + ", ProductName " + name + ").");
        // The helper installs this MSI for the signed version; a mismatch would re-offer the update forever.
        GitHubUpdateProtocol.Need(productVersion == version.ToString(3), "MSI ProductVersion " + productVersion + " differs from release version " + version.ToString(3) + ".");
    }

    internal static string Property(string msiPath, string property)
    {
        Ok(MsiOpenDatabaseW(msiPath, IntPtr.Zero, out var database)); // MSIDBOPEN_READONLY
        try
        {
            Ok(MsiDatabaseOpenViewW(database, "SELECT `Value` FROM `Property` WHERE `Property`='" + property + "'", out var view));
            try
            {
                Ok(MsiViewExecute(view, IntPtr.Zero));
                Ok(MsiViewFetch(view, out var record));
                try
                {
                    var buffer = new char[256];
                    var length = (uint)buffer.Length;
                    Ok(MsiRecordGetStringW(record, 1, buffer, ref length));
                    return new string(buffer, 0, (int)length);
                }
                finally { MsiCloseHandle(record); }
            }
            finally { MsiCloseHandle(view); }
        }
        finally { MsiCloseHandle(database); }
    }
    private static void Ok(uint result) { if (result != 0) throw new InvalidDataException("Windows Installer could not read the MSI property table (error " + result + ")."); }
    [DllImport("msi.dll", CharSet = CharSet.Unicode)] private static extern uint MsiOpenDatabaseW(string path, IntPtr persist, out IntPtr database);
    [DllImport("msi.dll", CharSet = CharSet.Unicode)] private static extern uint MsiDatabaseOpenViewW(IntPtr database, string query, out IntPtr view);
    [DllImport("msi.dll")] private static extern uint MsiViewExecute(IntPtr view, IntPtr record);
    [DllImport("msi.dll")] private static extern uint MsiViewFetch(IntPtr view, out IntPtr record);
    [DllImport("msi.dll", CharSet = CharSet.Unicode)] private static extern uint MsiRecordGetStringW(IntPtr record, uint field, [Out] char[] value, ref uint length);
    [DllImport("msi.dll")] private static extern uint MsiCloseHandle(IntPtr handle);
}
