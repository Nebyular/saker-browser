using SakerBrowser.Extensions;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace SakerBrowser;

public sealed partial class MainWindow
{
    // Every opening has its own immutable shell ownership snapshot. In
    // particular, reopening the same button cannot retarget an older click
    // while the runtime awaits an event-page wake.
    private sealed class ActionContextOpening(WebKitHost host,ExtensionManager manager,InstalledExtension owner,object? selected,EngineTab? tab,long generation)
    {
        internal readonly WebKitHost Host=host;
        internal readonly ExtensionManager Manager=manager;
        internal readonly InstalledExtension Owner=owner;
        internal readonly object? Selected=selected;
        internal readonly EngineTab? Tab=tab;
        internal readonly long Generation=generation;
        internal readonly string RadioGroup=Guid.NewGuid().ToString("N");
        internal ExtensionActionMenuSession? Session;
        internal Action? Updated;
        internal ExtensionMenuItem? Selection;
        internal IReadOnlyList<string> Modifiers=Array.Empty<string>();
        internal Action? BrowserCommand;
        internal bool Visible,Tracked,Closed,Failed;
        internal readonly Dictionary<string,Control> Controls=new(StringComparer.Ordinal);
    }
    private sealed record OverflowActionContextRequest(MenuFlyout Flyout,ActionContextOpening State,Action Show);
    private OverflowActionContextRequest? overflowActionContextRequest;
    private readonly Dictionary<MenuFlyout,ActionContextOpening> pinnedActionContextMenus=[];

    private bool CurrentActionContextShell(ActionContextOpening state)=>ExtensionToolbarChromeAvailable
        && ReferenceEquals(host,state.Host) && ReferenceEquals(extensions,state.Manager)
        && state.Generation==selectionGeneration && ReferenceEquals(BrowserTabs.SelectedItem,state.Selected);
    private bool CurrentActionContext(ActionContextOpening state)=>CurrentActionContextShell(state) && CurrentActionIconOwner(state.Manager,state.Owner);

    private bool DeferExtensionToolbarForActionContextMenu()
    {
        var defer=false;
        foreach(var pair in pinnedActionContextMenus.ToArray()){
            if(pair.Value.Closed){pinnedActionContextMenus.Remove(pair.Key);continue;}
            if(CurrentActionContext(pair.Value))defer=true;else pair.Key.Hide();
        }
        // Preserve the invoker through normal badge/title updates. A disabled
        // or replaced owner closes its menu and never delays toolbar revocation.
        return defer;
    }

    private static IReadOnlyList<string> ActionContextModifiers()
    {
        var values=new List<string>(3);
        if((NativeWindow.GetKeyState(0x10)&0x8000)!=0)values.Add("Shift");
        if((NativeWindow.GetKeyState(0x12)&0x8000)!=0)values.Add("Alt");
        if((NativeWindow.GetKeyState(0x11)&0x8000)!=0)values.Add("Ctrl");
        return values.AsReadOnly();
    }

    // A row's popup is dismissed before opening the action context menu at the
    // stable Extensions button. This avoids anchoring a menu to an unloaded row.
    // The original gesture's owner and selected tab remain immutable meanwhile.
    private bool OpenPendingOverflowActionContextMenu()
    {
        var request=overflowActionContextRequest;overflowActionContextRequest=null;
        if(request==null)return false;
        if(!CurrentActionContext(request.State) || !ExtensionsButton.IsLoaded)return true;
        BeginChromeMenu(ExtensionsButton,request.Flyout);request.State.Tracked=true;
        try{request.Show();}
        catch{request.State.Closed=true;EndChromeMenu(request.Flyout);Log.Write("Extension action context menu unavailable.");}
        return true;
    }

    private void ConfigureExtensionActionContextMenu(Button invoker,string id,bool overflow=false)
    {
        var flyout=new MenuFlyout{ShouldConstrainToRootBounds=false};
        AutomationProperties.SetHelpText(invoker,"Right-click or press Shift+F10 for extension options.");
        ActionContextOpening? opening=null,requested=null;
        ActionContextOpening? Capture(){
            if(!ExtensionToolbarUiAvailable || host is not {} ownerHost || extensions is not {} manager)return null;
            var owner=manager.Installed.SingleOrDefault(value=>value.Id==id && value.Enabled && value.Unsupported.Length==0 && value.Action!=null);
            return owner==null?null:new(ownerHost,manager,owner,BrowserTabs.SelectedItem,SelectedTab,selectionGeneration);
        }
        // ContextFlyout supplies right-click, touch hold and the standard
        // keyboard context-menu gesture. No pointer gesture invokes the action.
        if(!overflow)invoker.ContextFlyout=flyout;
        else{
            invoker.ContextRequested+=(_,args)=>{
                if(!invoker.IsLoaded || !extensionMenuOpen || extensionMenuActionId!=null || extensionMenuManageRequested || Capture() is not {} state)return;
                args.Handled=true;
                overflowActionContextRequest=new(flyout,state,()=>{requested=state;flyout.ShowAt(ExtensionsButton);});
                ExtensionsFlyout.Hide();
            };
            invoker.ContextCanceled+=(_,_)=>{
                if(overflowActionContextRequest?.Flyout==flyout)overflowActionContextRequest=null;
                requested=null;flyout.Hide();
            };
        }
        flyout.Opening+=(_,_)=>{
            var state=overflow?requested:Capture();requested=null;
            if(state==null || !CurrentActionContext(state) || (!overflow && !invoker.IsLoaded)){
                if(state?.Tracked==true){state.Closed=true;EndChromeMenu(flyout);}flyout.Items.Clear();flyout.Hide();return;
            }
            opening=state;
            try{
                state.Session=state.Host.OpenExtensionActionMenu(id,state.Tab,()=>CurrentActionContext(state));
                state.Updated=()=>{
                    void Refresh(){
                        if(!ReferenceEquals(opening,state) || state.Closed || !state.Visible || state.Selection!=null || state.BrowserCommand!=null)return;
                        if(!CurrentActionContext(state)){flyout.Hide();return;}
                        RebuildActionContextMenu(flyout,state);
                    }
                    if(DispatcherQueue.HasThreadAccess)Refresh();else DispatcherQueue.TryEnqueue(Refresh);
                };
                if(state.Session!=null)state.Session.Updated+=state.Updated;
                RebuildActionContextMenu(flyout,state);
                if(!overflow)pinnedActionContextMenus[flyout]=state;
                if(!state.Tracked){BeginChromeMenu(invoker,flyout);state.Tracked=true;}
            }catch{
                // No extension-supplied title, menu ID or exception text enters
                // persistent diagnostics. Closed performs the owned teardown.
                state.Failed=true;Log.Write("Extension action context menu could not open.");flyout.Hide();
            }
        };
        flyout.Opened+=(_,_)=>{
            var state=opening;if(state==null || state.Closed){flyout.Hide();return;}
            state.Visible=true;
            if(state.Failed || !CurrentActionContext(state)){flyout.Hide();return;}
            try{if(state.Session!=null)state.Host.MarkExtensionActionMenuShown(state.Session);}
            catch{Log.Write("Extension action context menu shown event unavailable.");flyout.Hide();}
        };
        flyout.Closed+=(_,_)=>{
            var state=opening;opening=null;
            if(state==null || state.Closed)return;
            state.Closed=true;state.Visible=false;
            pinnedActionContextMenus.Remove(flyout);
            if(state.Session!=null && state.Updated!=null)state.Session.Updated-=state.Updated;
            if(state.Tracked)EndChromeMenu(flyout);
            var current=CurrentActionContext(state);
            try{
                // This surface is a shell context, not an invented hit-test
                // frame. Core closes the exact session and owns any async wake,
                // check/radio mutation, native grants and extension callbacks.
                if(state.Session!=null)state.Host.CloseExtensionActionMenu(state.Session,current?state.Selection:null,state.Modifiers);
            }catch{Log.Write("Extension action context menu close unavailable.");}
            if(current && state.BrowserCommand is {} command)DispatcherQueue.TryEnqueue(()=>{
                if(CurrentActionContext(state) && !menuIsOpen){command();UpdateCommandState();}
            });
            if(!menuIsOpen && !menuCommandInvoked && !closing && !invoker.IsLoaded)ExtensionsButton.Focus(FocusState.Programmatic);
            if(!overflow){
                var restoreFocus=!menuIsOpen && !menuCommandInvoked && CurrentActionContextShell(state);
                DispatcherQueue.TryEnqueue(()=>{
                    if(closing)return;RefreshExtensionToolbar();
                    if(restoreFocus && !menuIsOpen && !menuCommandInvoked && CurrentActionContextShell(state))
                        (extensionActionButtons.GetValueOrDefault(id)??ExtensionsButton).Focus(FocusState.Programmatic);
                });
            }
        };
        if(!overflow)invoker.Unloaded+=(_,_)=>{if(opening is {Closed:false})flyout.Hide();};
    }

    private void RebuildActionContextMenu(MenuFlyout flyout,ActionContextOpening state)
    {
        // A refresh keeps keyboard focus on an unchanged visible item when
        // possible. Submenu expansion is still controlled by the native menu.
        var focused=state.Controls.FirstOrDefault(pair=>pair.Value.FocusState!=FocusState.Unfocused);
        var focusState=focused.Value?.FocusState??FocusState.Unfocused;
        state.Controls.Clear();flyout.Items.Clear();
        void Select(ExtensionMenuItem item){
            if(state.Closed || !CurrentActionContext(state)){flyout.Hide();return;}
            state.Selection=item;state.Modifiers=ActionContextModifiers();menuCommandInvoked=true;flyout.Hide();
        }
        MenuFlyoutItemBase Render(ExtensionMenuNode node){
            if(node.Item.Type=="separator")return new MenuFlyoutSeparator();
            MenuFlyoutItemBase entry;
            if(node.IsSubmenu){
                var submenu=new MenuFlyoutSubItem{Text=node.DisplayTitle,IsEnabled=node.Item.Enabled};
                AddNodes(submenu.Items,node.Children);entry=submenu;
            }else if(node.Item.Type=="radio"){
                // The registry owns radio exclusivity. Filtering can remove a
                // non-radio boundary, so the visual layer must not merge groups.
                var radio=new RadioMenuFlyoutItem{Text=node.DisplayTitle,IsEnabled=node.Item.Enabled,IsChecked=node.Item.Checked,GroupName=state.RadioGroup+":"+node.Item.Id.Key};
                radio.Click+=(_,_)=>Select(node.Item);entry=radio;
            }else if(node.Item.Type=="checkbox"){
                var check=new ToggleMenuFlyoutItem{Text=node.DisplayTitle,IsEnabled=node.Item.Enabled,IsChecked=node.Item.Checked};
                check.Click+=(_,_)=>Select(node.Item);entry=check;
            }else{
                var normal=new MenuFlyoutItem{Text=node.DisplayTitle,IsEnabled=node.Item.Enabled};
                normal.Click+=(_,_)=>Select(node.Item);entry=normal;
            }
            state.Controls[node.Item.Id.Key]=entry;
            AutomationProperties.SetName(entry,node.DisplayTitle);return entry;
        }
        void AddNodes(IList<MenuFlyoutItemBase> target,IReadOnlyList<ExtensionMenuNode> nodes){foreach(var node in nodes)target.Add(Render(node));}
        if(state.Session!=null)AddNodes(flyout.Items,state.Session.Items);
        if(flyout.Items.Count!=0)flyout.Items.Add(new MenuFlyoutSeparator());
        void BrowserItem(string title,Action action){
            var entry=new MenuFlyoutItem{Text=title};AutomationProperties.SetName(entry,title);
            entry.Click+=(_,_)=>{
                if(!state.Closed && CurrentActionContext(state)){state.BrowserCommand=action;menuCommandInvoked=true;}
                flyout.Hide();
            };
            flyout.Items.Add(entry);
        }
        var pinned=IsExtensionPinned(state.Owner.Id);
        BrowserItem(pinned?"Unpin from toolbar":"Pin to toolbar",()=>{SetExtensionPinned(state.Owner.Id,!pinned);RefreshExtensionToolbar();});
        BrowserItem("Manage extensions",ShowExtensions);
        if(focused.Key!=null && focusState!=FocusState.Unfocused && state.Controls.TryGetValue(focused.Key,out var replacement)){
            DispatcherQueue.TryEnqueue(()=>{if(!state.Closed && state.Visible && CurrentActionContext(state))replacement.Focus(focusState);});
        }
    }
}
