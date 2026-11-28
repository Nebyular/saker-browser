using SakerBrowser.Extensions;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using System.Runtime.InteropServices;
using Windows.Storage.Streams;

namespace SakerBrowser;

public sealed partial class MainWindow
{
    private string extensionToolbarSignature="";
    private readonly Dictionary<string,Button> extensionActionButtons=new(StringComparer.Ordinal);
    private long extensionToolbarRevision;
    private sealed record ActionIconEntry(InstalledExtension Owner,Task<ImageSource?> Source);
    private readonly Dictionary<string,ActionIconEntry> extensionActionIcons=new(StringComparer.Ordinal);

    private bool CurrentActionIconOwner(ExtensionManager manager,InstalledExtension owner)=>!closing && ReferenceEquals(extensions,manager)
        && manager.Installed.Any(value=>ReferenceEquals(value,owner) && value.Enabled && value.Unsupported.Length==0);
    private Grid ExtensionActionIcon(ExtensionActionView action,Func<bool> current)
    {
        var slot=new Grid{Width=20,Height=20,HorizontalAlignment=HorizontalAlignment.Center,VerticalAlignment=VerticalAlignment.Center,IsHitTestVisible=false};
        slot.Children.Add(new TextBlock{Text=action.Name.Length==0?"?":action.Name[..1].ToUpperInvariant(),FontWeight=Microsoft.UI.Text.FontWeights.SemiBold,FontSize=16,HorizontalAlignment=HorizontalAlignment.Center,VerticalAlignment=VerticalAlignment.Center});
        if(action.IconPath is not {Length:>0} path || extensions is not {} manager)return slot;
        var owner=manager.Installed.SingleOrDefault(value=>value.Id==action.Id && value.Enabled && value.Unsupported.Length==0);if(owner==null)return slot;
        var key=action.Id+"\n"+path;
        if(!extensionActionIcons.TryGetValue(key,out var entry) || !ReferenceEquals(entry.Owner,owner)){
            // Badges update frequently. Reuse an owner/path decode instead of
            // fetching the same image or opening a new stream for each count.
            if(extensionActionIcons.Count>=128)extensionActionIcons.Clear();
            extensionActionIcons[key]=entry=new(owner,DecodeExtensionActionIcon(manager,owner,path));
        }
        _=ApplyExtensionActionIcon(entry,manager,slot,current);return slot;
    }
    private async Task<ImageSource?> DecodeExtensionActionIcon(ExtensionManager manager,InstalledExtension owner,string path)
    {
        try{
            // The runtime supplies a normalized package path, not a private URL.
            // Keep detached bytes held through decoding; WinUI makes no request
            // to a loopback bearer endpoint or a package-controlled remote URL.
            var bytes=await Task.Run(()=>manager.ReadResource(owner.Id,path));
            if(!CurrentActionIconOwner(manager,owner) || bytes.Length is 0 or >2*1024*1024)return null;
            using var stream=new InMemoryRandomAccessStream();
            using(var writer=new DataWriter(stream)){writer.WriteBytes(bytes);await writer.StoreAsync();writer.DetachStream();}
            stream.Seek(0);
            ImageSource source;
            if(Path.GetExtension(path).Equals(".svg",StringComparison.OrdinalIgnoreCase)){
                var svg=new SvgImageSource{RasterizePixelWidth=64,RasterizePixelHeight=64};
                if(await svg.SetSourceAsync(stream)!=SvgImageSourceLoadStatus.Success)return null;source=svg;
            }else{
                var bitmap=new BitmapImage{DecodePixelWidth=64,DecodePixelHeight=64};await bitmap.SetSourceAsync(stream);source=bitmap;
            }
            return CurrentActionIconOwner(manager,owner)?source:null;
        }catch(Exception error){Log.Write("Extension toolbar icon: "+error.GetType().Name);return null;}
    }
    private async Task ApplyExtensionActionIcon(ActionIconEntry entry,ExtensionManager manager,Grid slot,Func<bool> current)
    {
        var source=await entry.Source;
        // A completed decode cannot paint a replacement package or a rebuilt
        // toolbar slot after an active-tab/badge/configuration update.
        if(source==null || !current() || !CurrentActionIconOwner(manager,entry.Owner))return;
        slot.Children.Clear();slot.Children.Add(new Image{Source=source,Width=20,Height=20,Stretch=Stretch.Uniform,IsHitTestVisible=false});
    }
    private Grid ExtensionActionVisual(ExtensionActionView action,Func<bool> current)
    {
        var grid=new Grid{Width=30,Height=30,IsHitTestVisible=false};grid.Children.Add(ExtensionActionIcon(action,current));
        if(action.Badge!=""){
            var color=Windows.UI.Color.FromArgb((byte)action.Color[3],(byte)action.Color[0],(byte)action.Color[1],(byte)action.Color[2]);
            var textColor=Windows.UI.Color.FromArgb((byte)action.TextColor[3],(byte)action.TextColor[0],(byte)action.TextColor[1],(byte)action.TextColor[2]);
            grid.Children.Add(new Border{Background=new SolidColorBrush(color),CornerRadius=new CornerRadius(3),Padding=new Thickness(2,0,2,0),HorizontalAlignment=HorizontalAlignment.Right,VerticalAlignment=VerticalAlignment.Bottom,Child=new TextBlock{Text=action.Badge,MaxWidth=28,TextTrimming=TextTrimming.CharacterEllipsis,FontSize=10,Foreground=new SolidColorBrush(textColor)}});
        }
        return grid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExtensionAnchorPoint {internal int X,Y;}
    [DllImport("user32.dll",ExactSpelling=true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool ClientToScreen(IntPtr window,ref ExtensionAnchorPoint point);

    // XAML transforms use DIPs, while AppWindow/monitor placement uses physical
    // screen pixels. Keep the real client origin, custom-title-bar layout and
    // current monitor scale in the conversion instead of guessing chrome height.
    private PopupPixelRect? ExtensionActionAnchor(string id)
    {
        if(closing || RootGrid.XamlRoot==null)return null;
        var button=extensionActionButtons.GetValueOrDefault(id)??ExtensionsButton;
        if(!button.IsLoaded || button.ActualWidth<=0 || button.ActualHeight<=0)return null;
        try{
            var bounds=button.TransformToVisual(RootGrid).TransformBounds(new Windows.Foundation.Rect(0,0,button.ActualWidth,button.ActualHeight));
            var scale=RootGrid.XamlRoot.RasterizationScale;
            var origin=new ExtensionAnchorPoint();
            if(!ClientToScreen(WinRT.Interop.WindowNative.GetWindowHandle(this),ref origin))return null;
            var left=checked(origin.X+(int)Math.Round(bounds.Left*scale));
            var top=checked(origin.Y+(int)Math.Round(bounds.Top*scale));
            var right=checked(origin.X+(int)Math.Round(bounds.Right*scale));
            var bottom=checked(origin.Y+(int)Math.Round(bounds.Bottom*scale));
            return new(left,top,Math.Max(1,right-left),Math.Max(1,bottom-top));
        }catch(InvalidOperationException){return null;}
    }

    private void ReturnExtensionActionFocus(string id)=>DispatcherQueue.TryEnqueue(()=>{
        if(closing || windowCloseRequested)return;
        var button=extensionActionButtons.GetValueOrDefault(id)??ExtensionsButton;
        Activate();button.Focus(FocusState.Programmatic);
    });
    private string extensionNotice="";
    // A change is announced once; the visible text stays.
    private void RefreshExtensionNotice()
    {
        var notice=extensions?.OutOfServiceNotice??"";
        if(notice.Length!=0 && host?.ExtensionCreationState is NativeCreationState.Retiring or NativeCreationState.RecreateRequired)notice+=" Then select Apply changes.";
        if(notice==extensionNotice)return;extensionNotice=notice;
        var label=notice.Length==0?"Extensions":"Extensions. "+notice;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(ExtensionsButton,label);ToolTipService.SetToolTip(ExtensionsButton,label);
        // The status bar shows the notice only when the selected tab has nothing
        // else to say, and drops it when it ends (H1). It is spoken once here.
        if(SelectedTab is {} tab)RefreshChrome(tab);
        if(notice.Length!=0 && StatusText.Text==notice)Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(StatusText,notice);
    }
    private void RefreshExtensionToolbar()
    {
        if(host==null || closing)return;
        RefreshExtensionNotice();
        try {
            var actions=host.ExtensionActions();RefreshExtensionMenuAvailability(actions);
            if(DeferExtensionToolbarForActionContextMenu())return;
            var slots=PinnedExtensionToolbarSlots();
            var signature=System.Text.Json.JsonSerializer.Serialize(new {actions,pins=actions.Select(action=>IsExtensionPinned(action.Id)).ToArray(),slots});
            if(signature==extensionToolbarSignature)return;extensionToolbarSignature=signature;
            var revision=checked(++extensionToolbarRevision);
            if(extensions is {} manager)foreach(var key in extensionActionIcons.Where(pair=>!CurrentActionIconOwner(manager,pair.Value.Owner)).Select(pair=>pair.Key).ToArray())extensionActionIcons.Remove(key);
            ExtensionToolbar.Children.Clear();extensionActionButtons.Clear();
            foreach(var action in actions.Where(action=>IsExtensionPinned(action.Id)).Take(slots)) {
                var grid=ExtensionActionVisual(action,()=>revision==extensionToolbarRevision);
                var button=new Button{Style=(Style)RootGrid.Resources["BrowserIconButtonStyle"],Content=grid};ToolTipService.SetToolTip(button,action.Title==""?action.Name:action.Title);Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button,action.Title==""?action.Name:action.Title);
                var id=action.Id;extensionActionButtons[id]=button;button.Click+=(_,_)=>InvokeCurrentExtensionAction(id);
                ConfigureExtensionActionContextMenu(button,id);ExtensionToolbar.Children.Add(button);
            }
        }catch(Exception error){Log.Write("Extension toolbar: "+error.GetType().Name);}
    }
}
