using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;

namespace SakerBrowser;

public sealed partial class MainWindow
{
    // Source is shown as inert selectable text in an independent native window.
    // It is never fed back to WebKit as HTML, preserving markup without execution.
    private readonly List<Window> sourceWindows=[];
    private async void ShowPageSource()
    {
        if(host==null || SelectedTab is not {} tab)return;
        var generation=tab.DocumentGeneration;
        try {
            var source=await host.GetPageSourceAsync(tab);
            if(closing || tab.Closed || generation!=tab.DocumentGeneration)return;
            // Configure multiline first; assigning source in single-line mode
            // truncates the remaining lines before the control is displayed.
            var text=new TextBox {IsReadOnly=true,AcceptsReturn=true,TextWrapping=TextWrapping.NoWrap,FontFamily=new FontFamily("Cascadia Mono"),FontSize=13,HorizontalAlignment=HorizontalAlignment.Stretch,VerticalAlignment=VerticalAlignment.Stretch,Text=source};
            ScrollViewer.SetHorizontalScrollBarVisibility(text,ScrollBarVisibility.Auto);
            ScrollViewer.SetVerticalScrollBarVisibility(text,ScrollBarVisibility.Auto);
            var grid=new Grid {Padding=new Thickness(12),RowSpacing=8};
            grid.RowDefinitions.Add(new RowDefinition {Height=GridLength.Auto});grid.RowDefinitions.Add(new RowDefinition());
            var top=new StackPanel {Orientation=Orientation.Horizontal,Spacing=12};
            var copy=new Button {Content="Copy source"};copy.Click+=(_,_)=>{var data=new DataPackage();data.SetText(source);Clipboard.SetContent(data);};
            top.Children.Add(copy);top.Children.Add(new TextBlock {Text=tab.Committed,TextTrimming=TextTrimming.CharacterEllipsis,VerticalAlignment=VerticalAlignment.Center});
            grid.Children.Add(top);Grid.SetRow(text,1);grid.Children.Add(text);
            var viewer=new Window {Title="Page source — "+tab.Title,Content=grid};
            viewer.AppWindow.Resize(new Windows.Graphics.SizeInt32(1000,760));
            sourceWindows.Add(viewer);viewer.Closed+=(_,_)=>sourceWindows.Remove(viewer);viewer.Activate();
        }catch(OperationCanceledException) { }
        catch(Exception error){Log.Write("Page source unavailable: "+error.Message);if(!closing){ErrorBar.Title="Page source unavailable";ErrorBar.Message=error.Message;ErrorBar.IsOpen=true;}}
    }
    private void ShowInspector()
    {try {if(host!=null && SelectedTab is {} tab){if(host.IsInspectorVisible(tab))host.CloseInspector(tab);else host.ShowInspector(tab);}}catch(Exception error){Log.Write("Inspector unavailable: "+error.Message);StatusText.Text="Inspector unavailable: "+error.Message;}}
    private void TogglePageMute(){if(host!=null && SelectedTab is {} tab)host.ToggleMute(tab);}
    private void ClosePageSourceWindows(){foreach(var viewer in sourceWindows.ToArray())viewer.Close();sourceWindows.Clear();}
}
