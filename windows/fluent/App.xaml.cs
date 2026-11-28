using Microsoft.UI.Xaml;
namespace SakerBrowser;
public partial class App : Application
{
    private Window? window;
    public App() { InitializeComponent();UnhandledException += (_,e)=>Log.Write("Unhandled: "+e.Exception); }
    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        try{if(ProtectedBrowserEntry.PrepareLaunch(Environment.GetCommandLineArgs())){Exit();return;}}
        catch(Exception error){Log.Write("Protected browser entry rejected: "+error.GetType().Name);window=ProtectedBrowserEntry.FailureWindow();window.Activate();return;}
        Log.Write("WinUI 3 Fluent shell starting; x64 target");
        window=new MainWindow();window.Activate();
    }
}
