using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace SakerBrowser;

public sealed partial class MainWindow
{
    private bool startPageVisible;
    private StackPanel? startPage;
    private ScrollViewer? startPageScrollViewer;
    private string startPageSignature="";
    private void RefreshStartPage()
    {
        var visible=SelectedTab is {Closed:false,Error:"",Loading:false,DeferredRestoreUrl:null} tab && (tab.Committed=="about:blank" || tab.Committed=="" && tab.Pending=="");
        if(startPageVisible!=visible){startPageVisible=visible;if(startPage!=null)startPage.Visibility=visible ? Visibility.Visible : Visibility.Collapsed;if(startPageScrollViewer!=null)startPageScrollViewer.Visibility=visible ? Visibility.Visible : Visibility.Collapsed;UpdateOverlaySuppression();}
        if(!visible)return;
        var bookmarks=profile?.Bookmarks.Take(8).ToArray()??[];
        var signature=string.Join('|',bookmarks.Select(item=>item.Id+item.Title+item.Url));
        if(startPage!=null && signature==startPageSignature)return;startPageSignature=signature;
        if(startPage==null){startPage=new StackPanel{Spacing=20,MaxWidth=720,HorizontalAlignment=HorizontalAlignment.Center,VerticalAlignment=VerticalAlignment.Top,Margin=new Thickness(32,40,32,20)};startPageScrollViewer=new ScrollViewer{Content=startPage,VerticalScrollBarVisibility=ScrollBarVisibility.Auto};WebViewport.Children.Add(startPageScrollViewer);}
        startPage.Children.Clear();startPage.Visibility=Visibility.Visible;
        startPage.Children.Add(SakerBrand.CreateHeader(56));
        startPage.Children.Add(new TextBlock{Text="New tab",FontSize=30,FontWeight=Microsoft.UI.Text.FontWeights.SemiBold});
        startPage.Children.Add(Label("Enter an address or search above. Choose a search provider in Settings to enable web searches."));
        var actions=new StackPanel{Orientation=Orientation.Horizontal,Spacing=8};
        foreach(var (name,action) in new (string,Action)[]{("Bookmarks",()=>ShowLibrary()),("History",()=>ShowLibrary(true)),("Downloads",ShowDownloads),("Settings",ShowSettings)}){var button=new Button{Content=name};button.Click+=(_,_)=>action();actions.Children.Add(button);}startPage.Children.Add(actions);
        startPage.Children.Add(new TextBlock{Text="Favorites",FontSize=20});
        if(bookmarks.Length==0)startPage.Children.Add(Label("Bookmark pages with Ctrl+D to keep them here."));
        foreach(var bookmark in bookmarks){var button=new Button{Content=bookmark.Title,HorizontalAlignment=HorizontalAlignment.Stretch};ToolTipService.SetToolTip(button,bookmark.Url);button.Click+=(_,_)=>{if(SelectedTab is {} current)host?.Navigate(current,bookmark.Url,browserFileIntent:true);};startPage.Children.Add(button);}
        ApplyExtensionThemeToStartPage();
    }
    private async void ShowAddressSuggestions()
    {
        if(profile==null)return;
        var query=AddressBox.Text;var list=new ListView{MaxHeight=360};
        foreach(var item in profile.QueryBookmarks(query).Take(12))list.Items.Add(new ListViewItem{Content="Bookmark · "+item.Title+"\n"+item.Url,Tag=item.Url});
        foreach(var item in profile.QueryHistory(query).DistinctBy(item=>item.Url).Take(12))list.Items.Add(new ListViewItem{Content="History · "+item.Title+"\n"+item.Url,Tag=item.Url});
        var body=Form();body.Children.Add(Label("These matches come from your bookmarks and history on this PC. What you type hasn't been sent to a search service."));body.Children.Add(list);
        if(list.Items.Count==0)body.Children.Add(Label("No saved matches."));
        if(await ShowAppDialogAsync(new ContentDialog{Title="Address suggestions",Content=body,PrimaryButtonText="Open selected",CloseButtonText="Cancel"})==ContentDialogResult.Primary && list.SelectedItem is ListViewItem selected && selected.Tag is string url && SelectedTab is {} tab)host?.Navigate(tab,url,browserFileIntent:true);
    }
}
