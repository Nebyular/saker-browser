namespace SakerBrowser;

public sealed partial class MainWindow
{
    // Discarded placeholders have a different tab-item tag. Never query native
    // page APIs or offer page commands for a placeholder/deferred/failed page.
    private bool HasLivePageForCommands=>!closing && !windowCloseRequested && host!=null
        && SelectedTab is {Closed:false,Error:"",RendererTerminated:false,DeferredRestoreUrl:null} tab
        && tab.Page!=IntPtr.Zero && tab.View!=IntPtr.Zero;

    private void UpdatePageToolCommandState()
    {
        if(MuteTabMenuItem==null)return;
        SavedFormValuesMenuItem.IsEnabled=CanManageSavedFormValues;
        FillFormValueMenuItem.IsEnabled=CanFillSavedFormValue;
        var available=HasLivePageForCommands;
        var ordinary=available && SelectedTab is {IsExtensionHost:false} ordinaryTab && !IsPrivateExtensionResource(ordinaryTab.Committed);
        PageToolsMenuGroup.IsEnabled=available;DeveloperToolsMenuGroup.IsEnabled=ordinary;
        PageSourceMenuItem.IsEnabled=InspectorMenuItem.IsEnabled=ordinary;
        MuteTabMenuItem.IsEnabled=ordinary;
        MuteTabMenuItem.Text=available && SelectedTab!.AudioMuted ? "Unmute tab" : "Mute tab";
        DuplicateTabMenuItem.IsEnabled=ordinary;
        BookmarkPageMenuItem.IsEnabled=ordinary && profile!=null && SelectedTab is {} bookmarkTab
            && bookmarkTab.Committed!="about:blank" && NavigableUrl(bookmarkTab.Committed);
        var bookmarked=BookmarkPageMenuItem.IsEnabled && profile!.Bookmarks.Any(value=>value.Url==SelectedTab!.Committed);
        BookmarkPageMenuItem.Text=bookmarked ? "Edit bookmark" : "Bookmark this page";
        UpdateToolbarCommandState();
        // Full activity/unsaved-work eligibility remains in the real discard
        // assessment. Disable only obviously unavailable or pending cases here.
        DiscardTabMenuItem.IsEnabled=ordinary && SelectedTab is {Loading:false,CloseNegotiationPending:false,ResourceDiscardPending:false}
            && !discardAssessmentRunning;
    }
}
