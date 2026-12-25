using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Automation;

namespace SakerBrowser;

public sealed partial class MainWindow
{
    private readonly Dictionary<FlyoutBase,Button> menuInvokers=[];
    private bool zoomFlyoutOpen;
    private readonly HashSet<FlyoutBase> chromeFlyouts=[];

    private void TrackChromeFlyout(FlyoutBase flyout,bool open)
    {
        if(open)ApplyExtensionThemeToFlyout(flyout);
        if(open)chromeFlyouts.Add(flyout);else chromeFlyouts.Remove(flyout);
        menuIsOpen=chromeFlyouts.Count!=0;UpdateOverlaySuppression();
        if(!menuIsOpen){DispatcherQueue.TryEnqueue(PumpScriptDialogs);DispatcherQueue.TryEnqueue(MaybeShowPasswordManagerOnboarding);DispatcherQueue.TryEnqueue(TryOpenPasswordManagerInstall);QueueMaintenance();}
    }
    private void DismissChromeMenus()
    {
        if(closing)return;
        // The native viewport consumes the dismissal gesture. Hide only these
        // owned flyouts; their Closed events restore input/focus after dismissal.
        foreach(var flyout in chromeFlyouts.ToArray())flyout.Hide();
    }

    // All chrome flyouts use the existing overlay/dialog arbitration. Remember
    // their actual invoker so Escape doesn't jump from Library back to Menu.
    private void BeginChromeMenu(Button invoker,FlyoutBase flyout)
    {
        menuInvokers[flyout]=invoker;menuCommandInvoked=false;
        TrackChromeFlyout(flyout,true);UpdateCommandState();
    }
    private void EndChromeMenu(FlyoutBase flyout)
    {
        TrackChromeFlyout(flyout,false);
        // Closing an older popup must not clear a newer popup's return target.
        menuInvokers.Remove(flyout,out var invoker);
        if(!menuIsOpen && !menuCommandInvoked && !closing) {
            // An outside-dismiss gesture can still own native input here.
            // The stable menu button remains focusable after the chip vanishes.
            if(invoker==ZoomButton && !ShouldShowZoomButton() || invoker is {Visibility:Visibility.Collapsed})MenuButton.Focus(FocusState.Programmatic);
            else invoker?.Focus(FocusState.Programmatic);
        }
        UpdateToolbarCommandState();
        PumpDownloadApplications();
    }
    private InterfacePreferences interfacePreferences=new();
    private async Task InitializeInterfacePreferencesAsync(ProfileStore owner)
    {
        var loaded=await InterfacePreferences.LoadAsync(owner.DirectoryPath);
        if(closing || !ReferenceEquals(profile,owner))return;
        interfacePreferences=loaded;ApplyInterfacePreferences();
    }
    private void ApplyInterfacePreferences()
    {
        if(host!=null){host.HttpsOnly=interfacePreferences.HttpsOnly;host.GlobalPrivacyControl=interfacePreferences.GlobalPrivacyControl;host.AutoplaySound=interfacePreferences.AutoplaySound;}
        UpdateSleepTimer();UpdateToolbarCommandState();
    }
    private async Task SaveInterfacePreferencesAsync(ProfileStore owner,InterfacePreferences value)
    {
        if(value==interfacePreferences)return;
        interfacePreferences=value;ApplyInterfacePreferences();await value.SaveAsync(owner.DirectoryPath);
    }
    private void LibraryMenuOpening(object sender,object args)=>BeginChromeMenu(LibraryButton,LibraryMenu);
    private void ToolbarMenuClosed(object sender,object args)=>EndChromeMenu(LibraryMenu);
    private void ZoomFlyoutOpening(object sender,object args)
    {
        zoomFlyoutOpen=true;BeginChromeMenu(ZoomButton,ZoomFlyout);
    }
    private void ZoomFlyoutClosed(object sender,object args)
    {
        zoomFlyoutOpen=false;EndChromeMenu(ZoomFlyout);
    }
    private void NavigationBarSizeChanged(object sender,SizeChangedEventArgs args)=>UpdateToolbarCommandState();
    private bool ShouldShowZoomButton()
    {
        if(!HasLivePageForCommands || Math.Abs(host!.GetZoom(SelectedTab!)-1)<0.001)return false;
        // Leave room for real extension actions and a usable address field.
        // Page -> Zoom remains available when the secondary chip is collapsed.
        return NavigationBar.ActualWidth>=ExtensionToolbar.ActualWidth+680;
    }
    private void UpdateToolbarCommandState()
    {
        // SizeChanged can run while InitializeComponent is constructing XAML.
        if(LibraryBookmarkMenuItem==null || ToolbarZoomInButton==null || host==null)return;
        LibraryBookmarkMenuItem.IsEnabled=BookmarkPageMenuItem.IsEnabled;
        LibraryBookmarkMenuItem.Text=BookmarkPageMenuItem.Text;
        LibraryAddReadingListMenuItem.IsEnabled=AddReadingListMenuItem.IsEnabled=SelectedTab is {IsExtensionHost:false} readingTab && ReadingListPage(readingTab.Committed) && !IsPrivateExtensionResource(readingTab.Committed);
        var active=host.Downloads.Count(item=>item.IsActive);
        LibraryDownloadsMenuItem.Text=active==0 ? "Downloads" : $"Downloads · {active} active";
        LibraryButton.Visibility=interfacePreferences.ShowBookmarksButton?Visibility.Visible:Visibility.Collapsed;
        var available=HasLivePageForCommands;
        var zoom=available ? host.GetZoom(SelectedTab!) : 1;
        var percent=$"{zoom:P0}";
        ZoomButton.Content=ToolbarZoomResetButton.Content=percent;
        AutomationProperties.SetName(ZoomButton,$"Page zoom, {percent}");
        ToolbarZoomOutButton.IsEnabled=available && zoom>ZoomSteps[0]+0.001;
        ToolbarZoomInButton.IsEnabled=available && zoom<ZoomSteps[^1]-0.001;
        ToolbarZoomResetButton.IsEnabled=available;
        ZoomButton.Visibility=zoomFlyoutOpen || ShouldShowZoomButton() ? Visibility.Visible : Visibility.Collapsed;
    }
    private void ToolbarZoomIn(object sender,RoutedEventArgs args)=>ChangeZoom(1);
    private void ToolbarZoomOut(object sender,RoutedEventArgs args)=>ChangeZoom(-1);
    private void ToolbarZoomReset(object sender,RoutedEventArgs args)
    {
        // Defer reset until dismissal so the disappearing anchor never takes
        // focus back from the page after the command completes.
        MenuAction(()=>{ChangeZoom(0);host?.FocusContent();});ZoomFlyout.Hide();
    }
}
