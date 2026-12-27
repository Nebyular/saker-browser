using System.Diagnostics;
using System.Text.Json;

namespace SakerBrowser;

// A private window is a second Saker process without a profile: website data
// stays in memory, and history, session, icons, permissions, the downloads list
// and the log are never written. The ordinary window hands over the few settings
// it needs in the new process's environment, never on its command line.
internal sealed record PrivateWindowSettings(string? Search,string DownloadDirectory,InterfacePreferences Interface)
{
    internal const string Argument="--private-window";
    private const string Variable="SAKER_PRIVATE_WINDOW";
    // Stands for the typed words in a search address.
    private const string Words="SakerPrivateSearchWords";
    internal static bool Active {get;}=Environment.GetCommandLineArgs().Contains(Argument,StringComparer.Ordinal);
    private static PrivateWindowSettings? current;
    internal static PrivateWindowSettings Current=>current??=Read();

    private static PrivateWindowSettings Read()
    {
        try{
            if(Environment.GetEnvironmentVariable(Variable) is {Length:>0 and <65536} text && JsonSerializer.Deserialize<PrivateWindowSettings>(text) is {DownloadDirectory:not null,Interface:not null} value)
                return value with{Interface=value.Interface.Checked()};
        }catch(JsonException){}
        return new(null,"",new());
    }
    internal bool TryResolveSearch(string words,out string url,out string error)
    {
        url="";error="";
        if(Search==null || !Search.Contains(Words,StringComparison.Ordinal)){error="Choose a search provider in Settings of an ordinary window to search here.";return false;}
        url=Search.Replace(Words,Uri.EscapeDataString(words),StringComparison.Ordinal);
        return true;
    }
    internal static void Open(ProfileStore? profile,InterfacePreferences preferences,string? address)
    {
        PrivateWindowSettings settings;
        if(profile==null)settings=Current;
        else settings=new(SearchTemplate.TryResolveQuery(profile.Settings,profile.SearchEngines,Words,out var search,out _)?search:null,profile.Settings.DownloadDirectory,preferences);
        var start=new ProcessStartInfo(Environment.ProcessPath??throw new InvalidOperationException("Saker's program file is unknown.")){UseShellExecute=false,WorkingDirectory=AppContext.BaseDirectory};
        start.ArgumentList.Add(Argument);start.Environment[Variable]=JsonSerializer.Serialize(settings);
        if(address!=null)start.ArgumentList.Add(address);
        Process.Start(start)?.Dispose();
    }
}

public sealed partial class MainWindow
{
    private void MenuNewPrivateWindow(object sender,Microsoft.UI.Xaml.RoutedEventArgs args)=>MenuAction(()=>OpenPrivateWindow());
    private void OpenPrivateWindow(string? address=null)
    {
        try{PrivateWindowSettings.Open(profile,interfacePreferences,address);}
        catch(Exception error){Log.Write("Private window: "+error.GetType().Name);StatusText.Text="The private window could not be opened.";}
    }
    // Commands that read or change a profile do nothing here, so they are not shown.
    private static void HideProfileCommands(IList<Microsoft.UI.Xaml.Controls.MenuFlyoutItemBase> commands)
    {
        string[] hidden=["Bookmark this page","Bookmarks","Reading List","Tabs on other devices","Imported sessions…","Imported download history…","Add page to Reading List","History","Site information and permissions","Extensions","Password manager…","Saved addresses and contacts…",
            "Saved form values…","Fill saved form value…","Import browser data…","Profiles…","Set up browser…","Settings","Update Saker…","Report a bug or suggest a feature…","Browsing history","Cookies and website data"];
        foreach(var command in commands)
            if(command is Microsoft.UI.Xaml.Controls.MenuFlyoutSubItem group){
                HideProfileCommands(group.Items);
                if(group.Items.All(item=>item.Visibility==Microsoft.UI.Xaml.Visibility.Collapsed || item is Microsoft.UI.Xaml.Controls.MenuFlyoutSeparator))group.Visibility=Microsoft.UI.Xaml.Visibility.Collapsed;
            }
            else if(command is Microsoft.UI.Xaml.Controls.MenuFlyoutItem item && hidden.Contains(item.Text,StringComparer.Ordinal))item.Visibility=Microsoft.UI.Xaml.Visibility.Collapsed;
    }
    private void InitializePrivateWindow()
    {
        if(!PrivateWindowSettings.Active)return;
        interfacePreferences=PrivateWindowSettings.Current.Interface with{ShowBookmarksButton=false};UpdateToolbarCommandState();
        PrivateLabel.Visibility=Microsoft.UI.Xaml.Visibility.Visible;HideProfileCommands(BrowserMenu.Items);
    }
}
