using System.Diagnostics;

namespace SakerBrowser;

internal static class GitHubUpdateProfileGuard
{
    internal static bool RedirectIfNeeded(NativeProfileSelection selection)
    {
        GitHubUpdateProtocol.Need(selection.IsProtected,"Protected profile compatibility context required.");
        CheckUpdateActivity(selection);
        var trust=GitHubUpdateProtocol.ReadTrust(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory,"Assets","SakerUpdates.json")));var held=new List<ProfileMetadataLease>();
        try{
            GitHubProfileStamp Read(string id){
                string directory=selection.DirectoryFor(id);held.Add(ProfileMetadataLease.Open(directory,false));selection.ValidateExisting(id);string path=Path.Combine(directory,GitHubProfileStamp.FileName);
                // Only the actual initially selected profile may adopt the
                // first public format. Missing routed targets never become a
                // fresh profile and never fall back to the routed source.
                if(id==selection.CurrentId&&!File.Exists(path))ProfileMetadataLease.Replace(path,GitHubProfileStamp.Current(trust,SakerBrand.Version,selection.InstallIdentity!,selection.ProfileKey!,id).Bytes());
                return GitHubProfileStamp.Read(ProfileMetadataLease.Read(path,4096));
            }
            var resolved=GitHubProfileRoute.Resolve(selection.CurrentId,selection.InstallIdentity!,selection.ProfileKey!,trust,SakerBrand.Version,Read);
            if(resolved.Id!=selection.CurrentId){
                string id=resolved.Id;
                using var files=new ProtectedEntryFiles(selection.InstallationRoot!);string relative=Path.GetRelativePath(selection.InstallationRoot!,selection.Wrapper!).Replace('\\','/');GitHubUpdateProtocol.Need(files.Hash(relative)==selection.LauncherSHA,"Protected replacement launcher differs.");
                var start=new ProcessStartInfo(selection.Wrapper!){UseShellExecute=false,CreateNoWindow=true,WorkingDirectory=selection.InstallationRoot!};start.ArgumentList.Add("--launch-current");start.ArgumentList.Add(selection.InstallIdentity!);start.ArgumentList.Add("--profile-id");start.ArgumentList.Add(id);start.ArgumentList.Add("--reuse-owned-profile");
                using var child=Process.Start(start)??throw new IOException("Compatible profile could not open.");return true;
            }
            ProfileMetadataLease.Replace(Path.Combine(selection.DirectoryFor(resolved.Id),GitHubProfileStamp.FileName),GitHubProfileStamp.Current(trust,SakerBrand.Version,selection.InstallIdentity!,selection.ProfileKey!,resolved.Id,resolved.Stamp.LineageRootId).Bytes());return false;
        }finally{for(int i=held.Count-1;i>=0;i--)held[i].Dispose();}
    }
    private static void CheckUpdateActivity(NativeProfileSelection selection)
    {
        string marker=Path.Combine(Path.GetDirectoryName(selection.DefaultDirectory)!,GitHubProfileStamp.ActivityFileName);if(!File.Exists(marker))return;
        using var document=GitHubUpdateProtocol.Document(ProfileMetadataLease.Read(marker,4096),4096);var p=document.RootElement;GitHubUpdateProtocol.Fields(p,"schemaVersion","pid","startUtcTicks","transactionId","installIdentity");
        GitHubUpdateProtocol.Need(p.GetProperty("schemaVersion").GetInt32()==1&&p.GetProperty("installIdentity").GetString()==selection.InstallIdentity,"Update activity identity differs.");string transaction=p.GetProperty("transactionId").GetString()??"";GitHubUpdateProtocol.Need(transaction.Length==32&&transaction.All(c=>c is >= '0' and <= '9' or >= 'a' and <= 'f'),"Update activity transaction differs.");
        int pid=p.GetProperty("pid").GetInt32();long ticks=p.GetProperty("startUtcTicks").GetInt64();GitHubUpdateProtocol.Need(pid>0&&ticks>0,"Update activity process differs.");
        try{
            using var process=Process.GetProcessById(pid);if(process.StartTime.ToUniversalTime().Ticks!=ticks||process.HasExited)return;
            string expected=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"Saker","Updates",transaction,"SakerUpdateHelper.exe");
            GitHubUpdateProtocol.Need(NativeProfileSelection.Same(process.MainModule?.FileName??"",expected),"Update activity executable differs.");
            throw new InvalidDataException("Saker is finishing an update. Let it finish, then open Saker again. Your profiles have been preserved.");
        }catch(ArgumentException){}catch(InvalidOperationException){} // Stale, exited helper; no live update authority.
    }
}
