using SakerBrowser.Extensions;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage.Streams;

namespace SakerBrowser;

// Local browser chrome presentation, deliberately not Windows Action Center.
// Text is native TextBlock content; no HTML, navigation or webpage popup is used.
public sealed partial class MainWindow : IExtensionNotificationHost
{
    private sealed record NotificationVisual(ExtensionNotificationView View,FrameworkElement Row,Action<string,int> Interaction,long Order);
    private readonly Dictionary<string,NotificationVisual> extensionNotificationRows=new(StringComparer.Ordinal);
    private StackPanel? extensionNotificationPanel,extensionNotificationList;
    private bool extensionNotificationsUiDisposed;
    private long extensionNotificationOrder;
    bool IExtensionNotificationHost.Available=>!closing && !extensionNotificationsUiDisposed;
    private void EnsureExtensionNotificationCenter()
    {
        if(extensionNotificationPanel!=null)return;
        // XAML overlays cannot cover the native WebKit child HWND reliably.
        // Reserve a real Auto chrome row instead; the existing viewport layout
        // callback updates HWND bounds without covering page content.
        foreach(var child in RootGrid.Children.OfType<FrameworkElement>().ToArray()){var row=Grid.GetRow(child);if(row>=2)Grid.SetRow(child,row+1);}
        RootGrid.RowDefinitions.Insert(2,new RowDefinition{Height=GridLength.Auto});
        extensionNotificationList=new StackPanel{Spacing=6};
        var scroll=new ScrollViewer{Content=extensionNotificationList,MaxHeight=240,HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled,VerticalScrollBarVisibility=ScrollBarVisibility.Auto};
        var title=new TextBlock{Text="Extension notifications — in this browser",FontWeight=Microsoft.UI.Text.FontWeights.SemiBold,VerticalAlignment=VerticalAlignment.Center,TextWrapping=TextWrapping.Wrap};
        var clear=new Button{Content="Clear all",HorizontalAlignment=HorizontalAlignment.Right};AutomationProperties.SetName(clear,"Clear extension notifications");
        clear.Click+=(_,_)=>{foreach(var entry in extensionNotificationRows.Values.ToArray())entry.Interaction("close",-1);};
        var header=new Grid{ColumnSpacing=8};header.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(1,GridUnitType.Star)});header.ColumnDefinitions.Add(new ColumnDefinition{Width=GridLength.Auto});header.Children.Add(title);Grid.SetColumn(clear,1);header.Children.Add(clear);
        extensionNotificationPanel=new StackPanel{Spacing=6,Margin=new Thickness(12,0,12,8),Visibility=Visibility.Collapsed};
        extensionNotificationPanel.Children.Add(header);extensionNotificationPanel.Children.Add(scroll);Grid.SetRow(extensionNotificationPanel,2);RootGrid.Children.Add(extensionNotificationPanel);
        AutomationProperties.SetLiveSetting(extensionNotificationPanel,Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
    }
    void IExtensionNotificationHost.Show(ExtensionNotificationView value,Action<string,int> interaction)
    {
        if(!DispatcherQueue.HasThreadAccess)throw new InvalidOperationException("Notification presentation requires the UI dispatcher.");
        if(closing || extensionNotificationsUiDisposed)throw new InvalidOperationException("The notification center is closed.");
        EnsureExtensionNotificationCenter();
        var row=new Grid{ColumnSpacing=6};row.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(1,GridUnitType.Star)});row.ColumnDefinitions.Add(new ColumnDefinition{Width=GridLength.Auto});
        var body=new StackPanel{Spacing=3};
        body.Children.Add(new TextBlock{Text=value.ExtensionName,FontSize=12,TextWrapping=TextWrapping.Wrap});
        body.Children.Add(new TextBlock{Text=value.Options.Title,FontWeight=Microsoft.UI.Text.FontWeights.SemiBold,TextWrapping=TextWrapping.Wrap});
        body.Children.Add(new TextBlock{Text=value.Options.Message,TextWrapping=TextWrapping.Wrap});
        if(value.Options.ContextMessage.Length!=0)body.Children.Add(new TextBlock{Text=value.Options.ContextMessage,FontSize=12,TextWrapping=TextWrapping.Wrap});
        var bodyGrid=new Grid{ColumnSpacing=10};bodyGrid.ColumnDefinitions.Add(new ColumnDefinition{Width=GridLength.Auto});bodyGrid.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(1,GridUnitType.Star)});
        var icon=new Image{Width=32,Height=32,Stretch=Stretch.Uniform,VerticalAlignment=VerticalAlignment.Top,Visibility=value.Icon==null?Visibility.Collapsed:Visibility.Visible};bodyGrid.Children.Add(icon);Grid.SetColumn(body,1);bodyGrid.Children.Add(body);
        var open=new Button{Content=bodyGrid,HorizontalAlignment=HorizontalAlignment.Stretch,HorizontalContentAlignment=HorizontalAlignment.Stretch,IsEnabled=value.Options.Clickable};AutomationProperties.SetName(open,"Notification from "+value.ExtensionName+": "+value.Options.Title);
        open.Click+=(_,_)=>interaction("click",-1);
        var contents=new StackPanel{Spacing=4};contents.Children.Add(open);
        if(value.Options.Buttons.Length!=0){
            var actions=new StackPanel{Orientation=Orientation.Horizontal,Spacing=6};
            for(var index=0;index<value.Options.Buttons.Length;index++){
                var captured=index;var button=new Button{Content=new TextBlock{Text=value.Options.Buttons[index],TextWrapping=TextWrapping.Wrap,MaxWidth=180}};button.Click+=(_,_)=>interaction("button",captured);actions.Children.Add(button);
            }
            contents.Children.Add(actions);
        }
        row.Children.Add(contents);
        var dismiss=new Button{Style=(Style)RootGrid.Resources["BrowserIconButtonStyle"],Content=new FontIcon{Glyph="\uE711",FontSize=14},VerticalAlignment=VerticalAlignment.Top};AutomationProperties.SetName(dismiss,"Dismiss notification from "+value.ExtensionName);dismiss.Click+=(_,_)=>interaction("close",-1);Grid.SetColumn(dismiss,1);row.Children.Add(dismiss);
        extensionNotificationRows[value.Key]=new(value,row,interaction,++extensionNotificationOrder);RefreshExtensionNotificationRows();
        if(value.Icon!=null)_=DecodeNotificationIcon(value,icon);
    }
    private void RefreshExtensionNotificationRows()
    {
        if(extensionNotificationList==null || extensionNotificationPanel==null)return;
        extensionNotificationList.Children.Clear();foreach(var entry in extensionNotificationRows.Values.OrderByDescending(value=>value.View.Options.Priority).ThenByDescending(value=>value.Order))extensionNotificationList.Children.Add(entry.Row);
        extensionNotificationPanel.Visibility=extensionNotificationRows.Count==0?Visibility.Collapsed:Visibility.Visible;
    }
    private async Task DecodeNotificationIcon(ExtensionNotificationView value,Image target)
    {
        try{
            // Only exact manager-validated package bytes reach WinUI. The
            // decoder receives no filesystem path or network/private URL.
            using var stream=new InMemoryRandomAccessStream();
            using(var writer=new DataWriter(stream)){writer.WriteBytes(value.Icon!);await writer.StoreAsync();writer.DetachStream();}stream.Seek(0);
            var image=new BitmapImage{DecodePixelWidth=64,DecodePixelHeight=64};await image.SetSourceAsync(stream);
            void Apply(){if(!closing && !extensionNotificationsUiDisposed && extensionNotificationRows.TryGetValue(value.Key,out var current) && current.View.Token==value.Token)target.Source=image;}
            if(DispatcherQueue.HasThreadAccess)Apply();else DispatcherQueue.TryEnqueue(Apply);
        }catch(Exception error){Log.Write("Extension notification icon decode: "+error.GetType().Name);}
    }
    void IExtensionNotificationHost.Remove(string key)
    {
        if(!DispatcherQueue.HasThreadAccess)throw new InvalidOperationException("Notification presentation requires the UI dispatcher.");
        if(extensionNotificationRows.Remove(key))RefreshExtensionNotificationRows();
    }
    private void DisposeExtensionNotificationsUI()
    {
        extensionNotificationsUiDisposed=true;extensionNotificationRows.Clear();extensionNotificationList?.Children.Clear();if(extensionNotificationPanel!=null)extensionNotificationPanel.Visibility=Visibility.Collapsed;
    }
}
