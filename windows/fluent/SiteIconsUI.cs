using System.Runtime.InteropServices.WindowsRuntime;
using System.Security.Cryptography;
using System.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace SakerBrowser;

// One profile's website icons as plain pixels, for sites in its history,
// bookmarks or Reading List. UI thread only, apart from Prune's file work.
internal sealed class SiteIconStore
{
    private const int Size=WebKitHost.SiteIconSide*WebKitHost.SiteIconSide*4;
    internal static readonly TimeSpan RefreshAfter=TimeSpan.FromDays(7);
    private readonly Dictionary<string,ImageSource?> images=new(StringComparer.Ordinal);
    private readonly string? directory;
    internal SiteIconStore(string? profileDirectory)
    {
        if(profileDirectory==null)return;
        directory=Path.Combine(profileDirectory,"SiteIcons");
        try{Directory.CreateDirectory(directory);}catch(Exception error){Log.Write("Site icon folder: "+error.GetType().Name);directory=null;}
    }
    // With the scheme: an http page can be anyone's, and must not set the icon of
    // the https site. For example "https://host" or "http://host:port"; null for addresses that are not websites.
    internal static string? Key(string? address)=>Uri.TryCreate(address,UriKind.Absolute,out var url) && url.Scheme is "http" or "https" && url.IdnHost.Length!=0
        ?url.Scheme+"://"+url.IdnHost.ToLowerInvariant()+(url.IsDefaultPort?"":":"+url.Port):null;
    private static string FileName(string key)=>Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))).ToLowerInvariant()+".rgba";
    private string? FileFor(string key)=>directory==null?null:Path.Combine(directory,FileName(key));

    internal ImageSource? Image(string? address)
    {
        if(Key(address) is not {} key)return null;
        if(images.TryGetValue(key,out var known))return known;
        ImageSource? image=null;
        try{if(FileFor(key) is {} file && File.Exists(file) && new FileInfo(file).Length==Size)image=Draw(File.ReadAllBytes(file));}
        catch(Exception error){Log.Write("Site icon file: "+error.GetType().Name);}
        images[key]=image;return image;
    }
    internal bool IsFresh(string address)
    {
        try{return Image(address)!=null && Key(address) is {} key && FileFor(key) is {} file && DateTime.UtcNow-File.GetLastWriteTimeUtc(file)<RefreshAfter;}
        catch(Exception){return false;}
    }
    internal void Save(string address,byte[] pixels)
    {
        if(Key(address) is not {} key || pixels.Length!=Size)return;
        images[key]=Draw(pixels);
        if(FileFor(key) is {} file)_=WriteAsync(file,pixels);
    }
    private static async Task WriteAsync(string file,byte[] pixels)
    {try{await ProfileSideFile.WriteAsync(file,pixels).ConfigureAwait(false);}catch(Exception error){Log.Write("Site icon save: "+error.GetType().Name);}}
    private static WriteableBitmap Draw(byte[] rgba)
    {
        // WinUI wants BGRA with the colour already multiplied by the opacity.
        var pixels=new byte[Size];
        for(var index=0;index<Size;index+=4){
            var alpha=rgba[index+3];
            pixels[index]=(byte)(rgba[index+2]*alpha/255);pixels[index+1]=(byte)(rgba[index+1]*alpha/255);pixels[index+2]=(byte)(rgba[index]*alpha/255);pixels[index+3]=alpha;
        }
        var bitmap=new WriteableBitmap(WebKitHost.SiteIconSide,WebKitHost.SiteIconSide);
        using(var output=bitmap.PixelBuffer.AsStream())output.Write(pixels,0,pixels.Length);
        bitmap.Invalidate();return bitmap;
    }
    // Icons don't outlive the history and bookmarks they belong to.
    internal Task PruneAsync(IEnumerable<string> addresses)
    {
        images.Clear();if(directory is not {} folder)return Task.CompletedTask;
        var kept=addresses.Select(Key).OfType<string>().Distinct(StringComparer.Ordinal).Select(FileName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return Task.Run(()=>{
            foreach(var file in Directory.EnumerateFiles(folder))if(!kept.Contains(Path.GetFileName(file)))
                try{File.Delete(file);}catch(Exception error){Log.Write("Site icon removal: "+error.GetType().Name);}
        });
    }
}

internal sealed partial class EngineTab
{
    internal long IconGeneration=-1;
    internal string IconUrl="";
}

public sealed partial class MainWindow
{
    private SiteIconStore siteIcons=new(null);
    private readonly Dictionary<TabViewItem,(ImageSource? Image,bool Pinned,bool Website)> shownTabIcons=[];

    private void InitializeSiteIcons(ProfileStore owner){siteIcons=new(owner.DirectoryPath);PruneSiteIcons(owner);}
    private async void PruneSiteIcons(ProfileStore owner)
    {
        try{
            await siteIcons.PruneAsync(owner.History.Select(value=>value.Url).Concat(owner.Bookmarks.Select(value=>value.Url)).Concat(owner.ReadingList.Select(value=>value.Url)).ToArray());
            if(!closing && ReferenceEquals(profile,owner))RefreshTabIcons();
        }catch(Exception error){Log.Write("Site icon cleanup: "+error.GetType().Name);}
    }
    // The site's icon, a pin for a pinned tab without one, or a globe.
    private void ShowTabIcon(TabViewItem item,string url,bool pinned)
    {
        var website=SiteIconStore.Key(url)!=null;var state=(siteIcons.Image(url),pinned,website);
        if(shownTabIcons.TryGetValue(item,out var shown) && shown==state)return;
        shownTabIcons[item]=state;
        item.IconSource=state.Item1 is {} image?new ImageIconSource{ImageSource=image}
            :pinned?new SymbolIconSource{Symbol=Symbol.Pin}:website?new FontIconSource{Glyph="\uE774"}:null;
    }
    private void RefreshTabIcons()
    {
        foreach(var item in shownTabIcons.Keys.Where(item=>!BrowserTabs.TabItems.Contains(item)).ToArray())shownTabIcons.Remove(item);
        foreach(var item in BrowserTabs.TabItems.OfType<TabViewItem>())
            if(item.Tag is EngineTab tab){if(!tab.IsExtensionHost)ShowTabIcon(item,tab.Committed.Length!=0?tab.Committed:tab.Pending,tab.Pinned);}
            else if(LogicalSessionTab(item) is {} session)ShowTabIcon(item,session.Url,session.Pinned);
    }
    private async void UpdateSiteIcon(EngineTab tab,TabViewItem item)
    {
        if(tab.IsExtensionHost)return;
        ShowTabIcon(item,tab.Committed.Length!=0?tab.Committed:tab.Pending,tab.Pinned);
        if(tab.Loading || tab.Error!="" || tab.Stopped || host is not {} owner || SiteIconStore.Key(tab.Committed)==null || IsPrivateExtensionResource(tab.Committed)
            || tab.IconGeneration==tab.DocumentGeneration && tab.IconUrl==tab.Committed)return;
        var url=tab.Committed;var store=siteIcons;var same=tab.IconGeneration==tab.DocumentGeneration && SiteIconStore.Key(tab.IconUrl)==SiteIconStore.Key(url);
        tab.IconGeneration=tab.DocumentGeneration;tab.IconUrl=url;
        if(same || store.IsFresh(url))return;
        try{
            var pixels=await owner.LoadSiteIconAsync(tab);
            if(pixels==null || closing || !ReferenceEquals(host,owner) || !ReferenceEquals(siteIcons,store))return;
            store.Save(url,pixels);RefreshTabIcons();
        }catch(Exception error){Log.Write("Site icon: "+error.GetType().Name);}
    }
    private Grid SiteIconRow(string url,string text)
    {
        var row=new Grid{ColumnSpacing=12};row.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(20)});row.ColumnDefinitions.Add(new ColumnDefinition());
        FrameworkElement icon=siteIcons.Image(url) is {} image?new Image{Source=image,Width=16,Height=16}:new FontIcon{Glyph="\uE774",FontSize=16};
        icon.VerticalAlignment=VerticalAlignment.Center;row.Children.Add(icon);
        var label=new TextBlock{Text=text,TextTrimming=TextTrimming.CharacterEllipsis};Grid.SetColumn(label,1);row.Children.Add(label);return row;
    }
}
