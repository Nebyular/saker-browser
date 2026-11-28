using SakerBrowser.Extensions;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;

namespace SakerBrowser;

public sealed partial class MainWindow
{
    private sealed record ExtensionMenuRow(string Name,Button Action,ToggleButton Pin);
    private readonly Dictionary<string,ExtensionMenuRow> extensionMenuRows=new(StringComparer.Ordinal);
    private bool extensionMenuOpen,extensionMenuManageRequested;
    private long extensionMenuRevision,extensionMenuSelectionGeneration;
    private string? extensionMenuActionId;
    private object? extensionMenuSelection;
    private WebKitHost? extensionMenuHost;

    private bool ExtensionToolbarChromeAvailable=>!closing && !windowCloseRequested && !appDialogActive
        && activeScriptRequest==null && !FileExchangeOverlayActive && !SessionTabBatchActive;
    private bool ExtensionToolbarUiAvailable=>ExtensionToolbarChromeAvailable && host!=null;

    private int PinnedExtensionToolbarSlots()
    {
        if(NavigationBar.ActualWidth<=0)return 6;
        // Reserve a useful address field and every permanent chrome button.
        // Omitted pins remain available in the same stable Extensions menu.
        var reserve=492.0;
        if(ExtensionStoreInstallButton.Visibility==Visibility.Visible)reserve+=Math.Max(112,ExtensionStoreInstallButton.ActualWidth);
        if(ZoomButton.Visibility==Visibility.Visible)reserve+=Math.Max(64,ZoomButton.ActualWidth);
        return Math.Clamp((int)Math.Floor((NavigationBar.ActualWidth-reserve)/40),0,6);
    }
    private void ExtensionsNavigationBarSizeChanged(object sender,SizeChangedEventArgs args)
    {
        NavigationBarSizeChanged(sender,args);
        // Layout can run during InitializeComponent before named fields exist.
        if(ExtensionToolbar!=null && ExtensionsButton!=null)RefreshExtensionToolbar();
    }
    private void InvokeCurrentExtensionAction(string id)
    {
        if(!ExtensionToolbarUiAvailable || menuIsOpen)return;
        try{if(host!.ExtensionActions().Any(action=>action.Id==id))host.InvokeExtensionAction(id);}
        catch(Exception error){Log.Write("Extension toolbar action: "+error.GetType().Name);}
    }
    private void ExtensionsFlyoutOpening(object sender,object args)
    {
        extensionMenuOpen=true;var revision=checked(++extensionMenuRevision);
        extensionMenuActionId=null;extensionMenuManageRequested=false;extensionMenuHost=host;
        BeginChromeMenu(ExtensionsButton,ExtensionsFlyout);
        extensionMenuRows.Clear();ExtensionMenuRows.Children.Clear();
        try{
            var actions=host?.ExtensionActions()??[];
            foreach(var action in actions){
                var content=new Grid{ColumnSpacing=8};content.ColumnDefinitions.Add(new(){Width=GridLength.Auto});content.ColumnDefinitions.Add(new());
                content.Children.Add(ExtensionActionVisual(action,()=>extensionMenuOpen && revision==extensionMenuRevision));
                var title=new TextBlock{Text=action.Name,TextTrimming=TextTrimming.CharacterEllipsis,VerticalAlignment=VerticalAlignment.Center};Grid.SetColumn(title,1);content.Children.Add(title);
                var invoke=new Button{Content=content,MinHeight=44,HorizontalAlignment=HorizontalAlignment.Stretch,HorizontalContentAlignment=HorizontalAlignment.Stretch,Padding=new Thickness(6,2,8,2)};
                var label=action.Title.Length==0 || action.Title==action.Name?action.Name:action.Name+", "+action.Title;
                AutomationProperties.SetName(invoke,action.Badge.Length==0?label:label+", badge "+action.Badge);
                ToolTipService.SetToolTip(invoke,action.Title.Length==0?action.Name:action.Title);
                var pin=new ToggleButton{Width=36,Height=36,Padding=new Thickness(0),Content=new SymbolIcon(Symbol.Pin),VerticalAlignment=VerticalAlignment.Center};
                var row=new Grid{ColumnSpacing=4};row.ColumnDefinitions.Add(new());row.ColumnDefinitions.Add(new(){Width=GridLength.Auto});row.Children.Add(invoke);Grid.SetColumn(pin,1);row.Children.Add(pin);
                var id=action.Id;var entry=new ExtensionMenuRow(action.Name,invoke,pin);extensionMenuRows.Add(id,entry);UpdateExtensionPinControl(id,entry);
                ConfigureExtensionActionContextMenu(invoke,id,overflow:true);
                invoke.Click+=(_,_)=>{
                    if(!ExtensionToolbarUiAvailable || !extensionMenuOpen)return;
                    extensionMenuActionId=id;extensionMenuSelection=BrowserTabs.SelectedItem;extensionMenuSelectionGeneration=selectionGeneration;
                    menuCommandInvoked=true;ExtensionsFlyout.Hide();
                };
                pin.Click+=(_,_)=>{
                    if(!ExtensionToolbarUiAvailable || !extensionMenuOpen)return;
                    try{
                        if(host!.ExtensionActions().Any(current=>current.Id==id))SetExtensionPinned(id,pin.IsChecked==true);
                        UpdateExtensionPinControl(id,entry);RefreshExtensionToolbar();
                    }catch(Exception error){UpdateExtensionPinControl(id,entry);Log.Write("Extension toolbar pin: "+error.GetType().Name);}
                };
                ExtensionMenuRows.Children.Add(row);
            }
            if(actions.Count==0)ExtensionMenuRows.Children.Add(new TextBlock{Text="No enabled extension actions.",TextWrapping=TextWrapping.Wrap,Margin=new Thickness(4,4,4,8)});
            RefreshExtensionMenuAvailability(actions);
        }catch(Exception error){Log.Write("Extension menu: "+error.GetType().Name);ExtensionMenuRows.Children.Add(new TextBlock{Text="Extensions are unavailable.",TextWrapping=TextWrapping.Wrap});}
    }
    private void UpdateExtensionPinControl(string id,ExtensionMenuRow row)
    {
        var pinned=IsExtensionPinned(id);row.Pin.IsChecked=pinned;
        var label=(pinned?"Unpin ":"Pin ")+row.Name+(pinned?" from toolbar":" to toolbar");
        ToolTipService.SetToolTip(row.Pin,label);AutomationProperties.SetName(row.Pin,label);
    }
    private void RefreshExtensionMenuAvailability(IReadOnlyList<ExtensionActionView> actions)
    {
        if(!extensionMenuOpen)return;
        var enabled=actions.Select(action=>action.Id).ToHashSet(StringComparer.Ordinal);
        foreach(var pair in extensionMenuRows){
            pair.Value.Action.IsEnabled=pair.Value.Pin.IsEnabled=ExtensionToolbarUiAvailable && enabled.Contains(pair.Key);
            UpdateExtensionPinControl(pair.Key,pair.Value);
        }
        // Keep the open row/control instances stable during clicks, focus,
        // badge updates and asynchronous icon decoding. Reopen takes a fresh
        // action snapshot; toolbar revisions never retire a menu icon decode.
    }
    private void ManageExtensionsFromToolbar(object sender,RoutedEventArgs args)
    {
        if(!ExtensionToolbarChromeAvailable)return;
        extensionMenuManageRequested=true;menuCommandInvoked=true;ExtensionsFlyout.Hide();
    }
    private void ExtensionsFlyoutClosed(object sender,object args)
    {
        extensionMenuOpen=false;checked{extensionMenuRevision++;}
        var action=extensionMenuActionId;var manage=extensionMenuManageRequested;var selected=extensionMenuSelection;var generation=extensionMenuSelectionGeneration;var owner=extensionMenuHost;
        extensionMenuActionId=null;extensionMenuManageRequested=false;extensionMenuSelection=null;extensionMenuHost=null;
        var actionContextRequested=OpenPendingOverflowActionContextMenu();
        EndChromeMenu(ExtensionsFlyout);
        if(actionContextRequested)return;
        if(action==null && !manage)return;
        // Closed first restores the native page's chrome/input state. Invoke
        // only afterward, preserving the explicit action and active-tab path.
        DispatcherQueue.TryEnqueue(()=>{
            if(!ExtensionToolbarChromeAvailable || menuIsOpen || !ReferenceEquals(host,owner))return;
            if(manage){ShowExtensions();return;}
            if(!ExtensionToolbarUiAvailable)return;
            if(generation!=selectionGeneration || !ReferenceEquals(BrowserTabs.SelectedItem,selected)){ExtensionsButton.Focus(FocusState.Programmatic);return;}
            InvokeCurrentExtensionAction(action!);
        });
    }
}
