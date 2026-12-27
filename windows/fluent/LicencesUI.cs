using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace SakerBrowser;

public sealed partial class MainWindow
{
    private sealed record Licence(string Name,string Purpose,string Terms,string Url,string? TextUrl=null);
    private static readonly Licence[] Licences=[
        new("Saker","This browser","GNU General Public License, version 3","https://github.com/Nebyular/saker-browser","https://github.com/Nebyular/saker-browser/blob/main/LICENSE"),
        new("WebKit and JavaScriptCore","Web engine","LGPL 2.1 and BSD 2-Clause","https://webkit.org"),
        new(".NET","Application runtime","MIT","https://github.com/dotnet/runtime"),
        new("Windows App SDK and WinUI","Windows interface","Microsoft Software License Terms; source code under MIT","https://github.com/microsoft/WindowsAppSDK"),
        new("ANGLE","Graphics","BSD 3-Clause","https://chromium.googlesource.com/angle/angle"),
        new("Brotli","Compression","MIT","https://github.com/google/brotli"),
        new("curl","Network transfers","curl licence","https://curl.se"),
        new("HarfBuzz","Text shaping","Old MIT","https://harfbuzz.github.io"),
        new("Highway","Vector instructions for JPEG XL","Apache 2.0 or BSD 3-Clause","https://github.com/google/highway"),
        new("ICU","Unicode and language support","Unicode License v3","https://icu.unicode.org"),
        new("libjpeg-turbo","JPEG images","IJG and BSD 3-Clause","https://libjpeg-turbo.org"),
        new("JPEG XL (libjxl)","JPEG XL images","BSD 3-Clause","https://github.com/libjxl/libjxl"),
        new("LibreSSL","Secure connections","ISC and OpenSSL licences","https://www.libressl.org"),
        new("libpng","PNG images","PNG Reference Library License v2","http://www.libpng.org/pub/png/libpng.html"),
        new("libspng","PNG images","BSD 2-Clause","https://libspng.org"),
        new("libpsl","Public suffix list","MIT","https://github.com/rockdaboot/libpsl"),
        new("libwebp","WebP images","BSD 3-Clause","https://chromium.googlesource.com/webm/libwebp"),
        new("libxml2 and libxslt","XML and XSLT","MIT","https://gitlab.gnome.org/GNOME/libxml2"),
        new("Little CMS","Colour management","MIT","https://www.littlecms.com"),
        new("nghttp2, nghttp3, ngtcp2 and sfparse","HTTP/2 and HTTP/3","MIT","https://nghttp2.org"),
        new("simdutf","Text conversion","MIT or Apache 2.0","https://github.com/simdutf/simdutf"),
        new("Skia","Drawing","BSD 3-Clause","https://skia.org"),
        new("SQLite","Database","Public domain","https://sqlite.org"),
        new("WebView2 loader, ONNX Runtime and DirectML","Parts of the Windows App SDK","BSD 3-Clause, MIT and Microsoft Software License Terms","https://learn.microsoft.com/windows/apps/windows-app-sdk/"),
        new("WOFF2","Web fonts","MIT","https://github.com/google/woff2"),
        new("zlib","Compression","zlib licence","https://zlib.net"),
        new("CodeMirror, CSSDocumentation, Esprima and three.js","Web Inspector","MIT, MIT, BSD 2-Clause and MIT","https://codemirror.net")];

    private async void ShowLicences()
    {
        if(closing || windowCloseRequested)return;
        string? open=null;var body=new StackPanel{Spacing=16,MinWidth=320,MaxWidth=540};
        var dialog=new ContentDialog{Title="Licences",PrimaryButtonText="Back",CloseButtonText="Close",DefaultButton=ContentDialogButton.Close,
            Content=new ScrollViewer{Content=body,MaxHeight=560,Padding=new Thickness(0,0,16,0),VerticalScrollBarVisibility=ScrollBarVisibility.Auto}};
        body.Children.Add(Label("Saker for Windows includes this software."));
        HyperlinkButton Link(string text,string name,string url)
        {
            var link=new HyperlinkButton{Content=text,Padding=new Thickness(0)};AutomationProperties.SetName(link,name);ToolTipService.SetToolTip(link,url);
            link.Click+=(_,_)=>{open=url;dialog.Hide();};return link;
        }
        // The texts are in the package too, so they can be read without a connection.
        var texts=new HyperlinkButton{Content="Open all licence texts",Padding=new Thickness(0)};
        texts.Click+=async(_,_)=>{
            try{if(await Windows.System.Launcher.LaunchFileAsync(await Windows.Storage.StorageFile.GetFileFromPathAsync(System.IO.Path.Combine(AppContext.BaseDirectory,"Assets","THIRD-PARTY-NOTICES.txt"))))return;}
            catch(Exception error){Log.Write("Licence texts: "+error.GetType().Name);}
            texts.Content="The licence texts could not be opened.";
        };
        body.Children.Add(texts);
        foreach(var licence in Licences){
            var row=new StackPanel{Spacing=2};
            row.Children.Add(new TextBlock{Text=licence.Name,FontWeight=Microsoft.UI.Text.FontWeights.SemiBold,TextWrapping=TextWrapping.Wrap});
            row.Children.Add(Label(licence.Purpose));row.Children.Add(Label("Licence: "+licence.Terms));
            row.Children.Add(Link(licence.Url,licence.Name+", project page",licence.Url));
            if(licence.TextUrl is {} text)row.Children.Add(Link("Read the licence",licence.Name+", licence text",text));
            body.Children.Add(row);
        }
        var result=await ShowAppDialogAsync(dialog);
        if(open!=null)AddTab(open);else if(result==ContentDialogResult.Primary)ShowSakerAbout();
    }
}
