using SakerBrowser.Extensions;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace SakerBrowser;

public sealed partial class MainWindow
{
    // A tab-strip gesture owns this exact item and its tag, not SelectedTab.
    // The same snapshot remains valid after Closed while a background wakes.
    private sealed class TabContextOpening(TabViewItem item,object? tag,WebKitHost? host,ExtensionManager? manager,Control? focus)
    {
        internal readonly TabViewItem Item=item;
        internal readonly object? Tag=tag;
        internal readonly WebKitHost? Host=host;
        internal readonly ExtensionManager? Manager=manager;
        internal readonly EngineTab? Tab=tag as EngineTab;
        internal readonly IntPtr Page=(tag as EngineTab)?.Page??IntPtr.Zero;
        internal readonly long Generation=(tag as EngineTab)?.DocumentGeneration??0;
        internal readonly Control? FocusOrigin=focus;
        internal readonly string RadioGroup=Guid.NewGuid().ToString("N");
        internal IReadOnlyList<ExtensionActionMenuSession> Sessions=[];
        internal readonly Dictionary<ExtensionActionMenuSession,Action> Updates=[];
        internal readonly Dictionary<(object Owner,int Kind,string Key),Control> Controls=[];
        internal ExtensionActionMenuSession? SelectedSession;
        internal ExtensionMenuItem? Selection;
        internal IReadOnlyList<string> Modifiers=Array.Empty<string>();
        internal Action? BrowserCommand;
        internal bool Visible,Closed,Tracked;
    }

    private bool CurrentTabContextItem(TabContextOpening state)=>!closing && !windowCloseRequested
        && ReferenceEquals(host,state.Host) && BrowserTabs.TabItems.Contains(state.Item)
        && ReferenceEquals(state.Item.Tag,state.Tag);
    private bool CurrentTabExtensionContext(TabContextOpening state)=>CurrentTabContextItem(state)
        && ExtensionToolbarChromeAvailable && state.Host!=null && state.Manager!=null
        && ReferenceEquals(extensions,state.Manager) && state.Tab is {Closed:false,RendererTerminated:false,IsExtensionHost:false} tab
        && tab.Page!=IntPtr.Zero && tab.Page==state.Page && tab.DocumentGeneration==state.Generation
        && !tab.CloseNegotiationPending && !tab.ResourceDiscardPending && tab.DeferredRestoreUrl==null
        && items.TryGetValue(tab,out var item) && ReferenceEquals(item,state.Item);

    private void ConfigureTabContextMenu(TabViewItem item)
    {
        var captured=item.Tag;
        var menu=new MenuFlyout{ShouldConstrainToRootBounds=false};
        TabContextOpening? opening=null;
        // ContextFlyout supplies native pointer, touch-hold, Shift+F10 and
        // Menu-key interaction without selecting the tab in application code.
        item.ContextFlyout=menu;
        menu.Opening+=(_,_)=>{
            var state=new TabContextOpening(item,captured,host,extensions,FocusManager.GetFocusedElement(RootGrid.XamlRoot) as Control);
            if(!CurrentTabContextItem(state)){menu.Items.Clear();menu.Hide();return;}
            opening=state;
            try{
                if(CurrentTabExtensionContext(state))state.Sessions=state.Host!.OpenExtensionTabMenus(state.Tab!,()=>CurrentTabExtensionContext(state));
                foreach(var session in state.Sessions){
                    void Refresh(){
                        if(!ReferenceEquals(opening,state) || state.Closed || !state.Visible || state.Selection!=null || state.BrowserCommand!=null)return;
                        if(!CurrentTabExtensionContext(state)){menu.Hide();return;}
                        RebuildTabContextMenu(menu,state);
                    }
                    Action updated=()=>{if(DispatcherQueue.HasThreadAccess)Refresh();else DispatcherQueue.TryEnqueue(Refresh);};
                    state.Updates.Add(session,updated);session.Updated+=updated;
                }
            }catch{Log.Write("Extension tab menu admission unavailable.");}
            RebuildTabContextMenu(menu,state);
            // TabViewItem is not a Button. Use the same theme/airspace tracking
            // as its previous tab menu; its native flyout owns return focus.
            menuCommandInvoked=false;TrackChromeFlyout(menu,true);state.Tracked=true;UpdateCommandState();
        };
        menu.Opened+=(_,_)=>{
            var state=opening;
            if(state==null || state.Closed || !CurrentTabContextItem(state)){menu.Hide();return;}
            state.Visible=true;
            if(state.Sessions.Count!=0 && !CurrentTabExtensionContext(state)){menu.Hide();return;}
            foreach(var session in state.Sessions){
                try{state.Host!.MarkExtensionActionMenuShown(session);}
                catch{Log.Write("Extension tab menu shown event unavailable.");}
            }
        };
        menu.Closed+=(_,_)=>{
            var state=opening;opening=null;
            if(state==null || state.Closed)return;
            state.Closed=true;state.Visible=false;
            foreach(var pair in state.Updates)pair.Key.Updated-=pair.Value;
            if(state.Tracked)EndChromeMenu(menu);
            // Never invent a native page context. Core owns the exact owner,
            // revision, permission projection and deferred click/wake lifetime.
            var current=CurrentTabExtensionContext(state);
            foreach(var session in state.Sessions){
                try{state.Host!.CloseExtensionActionMenu(session,current && ReferenceEquals(session,state.SelectedSession)?state.Selection:null,state.Modifiers);}
                catch{Log.Write("Extension tab menu close unavailable.");}
            }
            if(state.BrowserCommand is {} command)DispatcherQueue.TryEnqueue(()=>{
                if(CurrentTabContextItem(state) && !menuIsOpen)command();
            });
            else if(!menuIsOpen && !menuCommandInvoked && CurrentTabContextItem(state) && state.FocusOrigin is {IsLoaded:true} focus)
                focus.Focus(FocusState.Programmatic);
        };
        item.Unloaded+=(_,_)=>{if(opening is {Closed:false})menu.Hide();};
    }

    private void RebuildTabContextMenu(MenuFlyout menu,TabContextOpening state)
    {
        var focused=state.Controls.FirstOrDefault(pair=>pair.Value.FocusState!=FocusState.Unfocused);
        var focusState=focused.Value?.FocusState??FocusState.Unfocused;
        state.Controls.Clear();menu.Items.Clear();
        void BrowserItem(string key,string title,Action action,bool enabled=true){
            var entry=new MenuFlyoutItem{Text=title,IsEnabled=enabled};AutomationProperties.SetName(entry,title);
            entry.Click+=(_,_)=>{
                if(!state.Closed && CurrentTabContextItem(state)){state.BrowserCommand=action;menuCommandInvoked=true;}
                menu.Hide();
            };
            state.Controls[(state,0,key)]=entry;menu.Items.Add(entry);
        }
        BrowserItem("duplicate","Duplicate",()=>{if(LogicalSessionTab(state.Item) is {} session)AddTab(session.Url,browserFileIntent:BrowserFileNavigation.IntentFor(session.Url,session.BrowserFileIntentUrl)!=null,group:GroupOf(state.Item));},LogicalSessionTab(state.Item)!=null);
        var pinned=LogicalSessionTab(state.Item)?.Pinned==true;
        BrowserItem("pin",pinned?"Unpin tab":"Pin tab",()=>SetLogicalTabPinned(state.Item,!pinned),CanChangeLogicalTabPinned(state.Item));
        foreach(var entry in TabGroupMenuItems(state.Item,action=>{
            if(!state.Closed && CurrentTabContextItem(state)){state.BrowserCommand=action;menuCommandInvoked=true;}
            menu.Hide();
        }))menu.Items.Add(entry);
        menu.Items.Add(new MenuFlyoutSeparator());
        BrowserItem("close","Close",()=>CloseTab(state.Item));
        BrowserItem("others","Close other tabs",()=>BeginBulkClose(state.Item,false));
        BrowserItem("right","Close tabs to the right",()=>BeginBulkClose(state.Item,true));

        if(CurrentTabExtensionContext(state)){
            var separated=false;var ownerIndex=0;
            foreach(var session in state.Sessions){
                var radioGroup=state.RadioGroup+":"+ownerIndex++;
                // Empty sessions still receive real shown/hidden events and
                // may add a visible group through onShown + menus.refresh.
                if(session.Items.Count==0)continue;
                if(!separated){menu.Items.Add(new MenuFlyoutSeparator());separated=true;}
                var group=new MenuFlyoutSubItem{Text=session.OwnerName};
                AutomationProperties.SetName(group,session.OwnerName);state.Controls[(session,2,"")]=group;
                void Select(ExtensionMenuItem selected){
                    if(state.Closed || !CurrentTabExtensionContext(state)){menu.Hide();return;}
                    state.SelectedSession=session;state.Selection=selected;state.Modifiers=ActionContextModifiers();menuCommandInvoked=true;menu.Hide();
                }
                MenuFlyoutItemBase Render(ExtensionMenuNode node){
                    if(node.Item.Type=="separator")return new MenuFlyoutSeparator();
                    MenuFlyoutItemBase entry;
                    if(node.IsSubmenu){
                        var child=new MenuFlyoutSubItem{Text=node.DisplayTitle,IsEnabled=node.Item.Enabled};
                        foreach(var nested in node.Children)child.Items.Add(Render(nested));entry=child;
                    }else if(node.Item.Type=="radio"){
                        // Registry owns exclusivity. Unique visual groups avoid
                        // joining real groups across a filtered-out boundary.
                        var radio=new RadioMenuFlyoutItem{Text=node.DisplayTitle,IsEnabled=node.Item.Enabled,IsChecked=node.Item.Checked,GroupName=radioGroup+":"+node.Item.Id.Key};
                        radio.Click+=(_,_)=>Select(node.Item);entry=radio;
                    }else if(node.Item.Type=="checkbox"){
                        var check=new ToggleMenuFlyoutItem{Text=node.DisplayTitle,IsEnabled=node.Item.Enabled,IsChecked=node.Item.Checked};
                        check.Click+=(_,_)=>Select(node.Item);entry=check;
                    }else{
                        var normal=new MenuFlyoutItem{Text=node.DisplayTitle,IsEnabled=node.Item.Enabled};normal.Click+=(_,_)=>Select(node.Item);entry=normal;
                    }
                    state.Controls[(session,1,node.Item.Id.Key)]=entry;AutomationProperties.SetName(entry,node.DisplayTitle);return entry;
                }
                foreach(var node in session.Items)group.Items.Add(Render(node));menu.Items.Add(group);
            }
        }
        // Refresh preserves a still-visible keyboard target across real menu
        // mutations; native controls continue to own submenu/key navigation.
        if(focused.Value!=null && focusState!=FocusState.Unfocused && state.Controls.TryGetValue(focused.Key,out var replacement))
            DispatcherQueue.TryEnqueue(()=>{if(!state.Closed && state.Visible && CurrentTabContextItem(state))replacement.Focus(focusState);});
    }
}
