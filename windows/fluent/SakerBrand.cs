using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace SakerBrowser;

// Display branding is independent of the retained executable/profile identity.
// Assets are ordinary local content, copied beside this unpackaged WinUI app.
internal static class SakerBrand
{
    internal const string Name="Saker";
    internal const string Version="0.1.1";
    internal const string DisplayVersion="0.1.1 Alpha";
    internal static string IconPath=>Path.Combine(AppContext.BaseDirectory,"Assets","Saker.ico");
    internal static string LogoPath=>Path.Combine(AppContext.BaseDirectory,"Assets","Saker.png");
    internal static string AboutLogoPath=>Path.Combine(AppContext.BaseDirectory,"Assets","SakerAbout.png");

    internal static void ConfigureWindowIcon(Window window)
    {
        try{if(File.Exists(IconPath))window.AppWindow.SetIcon(IconPath);}
        catch(Exception error){Log.Write("Saker window icon: "+error.GetType().Name);}
    }

    internal static StackPanel CreateHeader(double imageSize=48)=>CreateHeaderCore(LogoPath,imageSize);
    internal static StackPanel CreateAboutHeader()=>CreateHeaderCore(AboutLogoPath,144);

    private static StackPanel CreateHeaderCore(string artworkPath,double imageSize)
    {
        var row=new StackPanel{Orientation=Orientation.Horizontal,Spacing=12,VerticalAlignment=VerticalAlignment.Center};
        if(File.Exists(artworkPath)){
            var logo=new Image{Source=new BitmapImage(new Uri(artworkPath)),Width=imageSize,Height=imageSize,Stretch=Stretch.Uniform};
            AutomationProperties.SetName(logo,"Saker logo");row.Children.Add(logo);
        }
        var text=new StackPanel{Spacing=2,VerticalAlignment=VerticalAlignment.Center};
        text.Children.Add(new TextBlock{Text=Name,FontSize=28,FontWeight=Microsoft.UI.Text.FontWeights.SemiBold,TextWrapping=TextWrapping.Wrap});
        text.Children.Add(new TextBlock{Text=DisplayVersion,FontSize=12,Opacity=.75,TextWrapping=TextWrapping.Wrap});
        row.Children.Add(text);return row;
    }
}

public sealed partial class MainWindow
{
    private void MenuAboutSaker(object sender,RoutedEventArgs args)=>MenuAction(ShowSakerAbout);
}
