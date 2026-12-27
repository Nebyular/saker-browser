using System.Text.Json;

namespace SakerBrowser;

// Interface and privacy choices of one profile. Kept beside profile.json, whose settings have
// a fixed set of fields that older versions refuse to see changed.
internal sealed record InterfacePreferences
{
    public bool ShowBookmarksButton {get;init;}=true;
    public bool HttpsOnly {get;init;}
    public bool GlobalPrivacyControl {get;init;}=true;
    public bool AutoplaySound {get;init;}
    // 0 is never.
    public int SleepTabsAfterMinutes {get;init;}=60;
    // These with what a dialog that showed `before` changed to `after`. The rest may have changed meanwhile, and stays.
    internal InterfacePreferences Edited(InterfacePreferences before,InterfacePreferences after)=>new(){
        ShowBookmarksButton=after.ShowBookmarksButton==before.ShowBookmarksButton?ShowBookmarksButton:after.ShowBookmarksButton,
        HttpsOnly=after.HttpsOnly==before.HttpsOnly?HttpsOnly:after.HttpsOnly,
        GlobalPrivacyControl=after.GlobalPrivacyControl==before.GlobalPrivacyControl?GlobalPrivacyControl:after.GlobalPrivacyControl,
        AutoplaySound=after.AutoplaySound==before.AutoplaySound?AutoplaySound:after.AutoplaySound,
        SleepTabsAfterMinutes=after.SleepTabsAfterMinutes==before.SleepTabsAfterMinutes?SleepTabsAfterMinutes:after.SleepTabsAfterMinutes};
    internal InterfacePreferences Checked()=>SleepTabsAfterMinutes is >=0 and <=10080?this:this with{SleepTabsAfterMinutes=60};

    private static readonly JsonSerializerOptions Options=new(){WriteIndented=true,PropertyNamingPolicy=JsonNamingPolicy.CamelCase};
    private static string FilePath(string profileDirectory)=>Path.Combine(profileDirectory,"interface.json");

    internal static async Task<InterfacePreferences> LoadAsync(string profileDirectory)
    {
        var file=FilePath(profileDirectory);
        try{
            if(!File.Exists(file) || new FileInfo(file).Length>65536)return new();
            return JsonSerializer.Deserialize<InterfacePreferences>(await File.ReadAllTextAsync(file),Options)?.Checked()??new();
        }catch(Exception error){Log.Write("Interface preferences unavailable: "+error.GetType().Name);return new();}
    }
    internal Task SaveAsync(string profileDirectory)=>ProfileSideFile.WriteAsync(FilePath(profileDirectory),JsonSerializer.SerializeToUtf8Bytes(this,Options));
}

internal static class ProfileSideFile
{
    // A complete new file replaces the old one, so a crash leaves one or the other.
    internal static async Task WriteAsync(string path,byte[] content)
    {
        var temporary=path+"."+Guid.NewGuid().ToString("N")+".tmp";
        try{
            await using(var output=new FileStream(temporary,FileMode.CreateNew,FileAccess.Write,FileShare.None,65536,FileOptions.Asynchronous)){
                await output.WriteAsync(content).ConfigureAwait(false);output.Flush(true);
            }
            File.Move(temporary,path,true);
        }catch{try{File.Delete(temporary);}catch{ }throw;}
    }
}
