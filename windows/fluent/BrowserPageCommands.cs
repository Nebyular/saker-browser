using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace SakerBrowser;

public sealed partial class MainWindow
{
    private void MenuMute(object sender,RoutedEventArgs args)=>MenuAction(TogglePageMute);
    private void MenuDiscard(object sender,RoutedEventArgs args)=>MenuAction(DiscardSelectedTab);
    private void MenuSource(object sender,RoutedEventArgs args)=>MenuAction(ShowPageSource);
    private void MenuInspector(object sender,RoutedEventArgs args)=>MenuAction(ShowInspector);
    private void MenuFullscreen(object sender,RoutedEventArgs args)=>MenuAction(ToggleBrowserFullscreen);
    private void ToggleBrowserFullscreen()
    {
        // A website session returns to its captured browser/F11 state first.
        // F11 cannot steal the presenter while an old DOM exit is pending.
        if(host?.RequestExitDOMFullscreen()==true)return;
        AppWindow.SetPresenter(AppWindow.Presenter.Kind==AppWindowPresenterKind.FullScreen ? AppWindowPresenterKind.Overlapped : AppWindowPresenterKind.FullScreen);
        UpdateCaptionInsets();UpdateBounds();
    }
    private void OpenContextTab(EngineTab source,string url,bool background)
    {
        if(closing || host==null || source.Closed || !items.ContainsKey(source) || windowCloseRequested || !Uri.TryCreate(url,UriKind.Absolute,out var uri) || uri.UserInfo!="" || uri.Scheme is not ("http" or "https" or "file"))return;
        if(BrowserTabs.TabItems.Count>=DeferredSessionTab.Limit){StatusText.Text="The session already has 500 tabs. Close a tab before opening another.";return;}
        if(!background){AddTab(url);return;}
        var selected=SelectedTab;
        EngineTab tab;
        try{tab=host.CreateDeferredTab();}
        catch(Exception error){Log.Write("Background tab: "+error.GetType().Name);StatusText.Text=NewTabFailureText;return;}
        try {
            var item=new TabViewItem {Header=WebKitHost.Fallback(url),IsClosable=true,Tag=tab};
            ConfigureTabItem(item,tab);items.Add(tab,item);BrowserTabs.TabItems.Add(item);
            host.Navigate(tab,url);if(selected!=null)host.Select(selected);SaveSessionSnapshot();
        }catch(Exception error){
            if(items.Remove(tab,out var item))BrowserTabs.TabItems.Remove(item);
            try{host.CloseTab(tab);}catch(Exception closeError){Log.Write("Background tab close: "+closeError.GetType().Name);}
            Log.Write("Background tab: "+error.GetType().Name);
            if(SelectedTab is {} current)RefreshChrome(current);
            StatusText.Text="A new tab could not be opened.";
        }
    }
}
