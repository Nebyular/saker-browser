using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;

namespace SakerBrowser;

// A tab group, and the tag of the strip row with its name. That row is not a
// tab: it has no page, is never selected and never counts as one.
internal sealed class TabGroupHeader(Guid id)
{
    internal const int Limit=100;
    // Changes only when the first sync finds the same group in the account.
    internal Guid Id {get;set;}=id;
    internal string Name="",Colour=TabColours.Default;
    internal bool Collapsed;
    internal TabViewItem? Item;
    internal Button? Chip;
    internal TextBlock? Label;
    // Changed in place, so that the button's states follow.
    internal readonly SolidColorBrush Back=new(),Ink=new();
    internal TabGroupInfo Info=>new(Id,Name,Colour,Collapsed);
}

internal sealed partial class EngineTab
{
    // Another device closed this shared tab: close it once it sleeps.
    internal bool CloseWhenAsleep;
}

public sealed partial class MainWindow
{
    // Kept per strip row, because a row stays while its tab loads, sleeps and wakes.
    private sealed class TabShare
    {
        internal Guid? Id,Group;
        internal string? Colour,Url,ShownLine;
        internal string Title="";
        internal readonly SolidColorBrush LineBrush=new();
        internal Border? Line;
        internal bool WaitingForTemplate;
        // The page as last seen here. Url differs from it while another device's
        // newer address waits for this page to be left.
        internal string? SeenUrl;
        internal string SeenTitle="";
        // Sync has been told about this tab, so its absence there means closed.
        internal bool Reported;
        internal bool Held=>SeenUrl!=null && Url!=SeenUrl;
    }
    private readonly Dictionary<TabViewItem,TabShare> tabShares=[];
    private readonly Dictionary<Guid,TabGroupHeader> tabGroups=[];
    private bool settlingTabs,tabSettleQueued,tabSettleOwed,tabDragActive,leavingTabGroupHeader;
    private TabViewItem? lastSelectedTabRow,draggedTabRow;

    private void InitializeTabGroups()
    {
        // A drag takes the tab out of the strip and puts it back. Wait for its end,
        // and note the row that moved: the event at the end can name another one.
        BrowserTabs.TabDragStarting+=(_,_)=>{tabDragActive=true;draggedTabRow=null;};
        BrowserTabs.TabItemsChanged+=(_,args)=>{
            if(tabDragActive && !settlingTabs && args.CollectionChange==Windows.Foundation.Collections.CollectionChange.ItemInserted)draggedTabRow=BrowserTabs.TabItems[(int)args.Index] as TabViewItem;
        };
        BrowserTabs.TabDragCompleted+=(_,_)=>{
            if(!DispatcherQueue.TryEnqueue(EndDrag))tabDragActive=false;
            void EndDrag()
            {
                tabDragActive=false;if(closing)return;
                if(draggedTabRow is {} item)SettleMovedTab(item);else SettleTabs();
                draggedTabRow=null;SaveSessionSnapshot();PublishExtensionTabState();
            }
        };
        BrowserTabs.SizeChanged+=(_,_)=>LayoutTabWidths();
    }
    // Rows that are tabs, in strip order.
    private IEnumerable<TabViewItem> TabRows()=>BrowserTabs.TabItems.OfType<TabViewItem>().Where(item=>item.Tag is not TabGroupHeader);
    private int TabCount=>TabRows().Count();
    private int TabIndexOf(TabViewItem item){var index=0;foreach(var row in TabRows()){if(ReferenceEquals(row,item))return index;index++;}return -1;}
    // The place in the strip of the tab with this number.
    // Before a group's first tab that is before its header, so outside the group.
    private int StripIndex(int tab)
    {
        var strip=BrowserTabs.TabItems;if(TabRows().ElementAtOrDefault(tab) is not {} row)return strip.Count;
        var index=strip.IndexOf(row);return index>0 && strip[index-1] is TabViewItem {Tag:TabGroupHeader}?index-1:index;
    }
    private TabShare ShareOf(TabViewItem item)
    {if(!tabShares.TryGetValue(item,out var share))tabShares.Add(item,share=new());return share;}
    private Guid? GroupOf(TabViewItem item)=>tabShares.TryGetValue(item,out var share)?share.Group:null;
    private bool HiddenInGroup(TabViewItem item)=>GroupOf(item) is {} id && tabGroups.TryGetValue(id,out var group) && group.Collapsed;
    private TabViewItem[] TabsInGroup(Guid group)=>TabRows().Where(item=>GroupOf(item)==group).ToArray();
    private static bool RowPinned(TabViewItem item)=>item.Tag switch {
        EngineTab tab=>tab.Pinned,DeferredSessionTab deferred=>deferred.Session.Pinned,ResourceDiscardedTab discarded=>discarded.Session.Pinned,_=>false};
    private static void SetRowPinned(TabViewItem item,bool pinned)
    {
        if(RowPinned(item)==pinned)return;
        if(item.Tag is EngineTab tab)tab.Pinned=pinned;
        else if(item.Tag is DeferredSessionTab deferred)deferred.Session=deferred.Session with {Pinned=pinned};
        else if(item.Tag is ResourceDiscardedTab discarded)discarded.Session=discarded.Session with {Pinned=pinned};
        item.IsClosable=!pinned;
    }
    private bool CanGroupTab(TabViewItem item)=>CanChangeLogicalTabPinned(item) || item.Tag is ResourceDiscardedTab && !closing && !windowCloseRequested && BrowserTabs.TabItems.Contains(item);

    // Brings the strip in order after any change: each group's tabs together
    // behind its header and after the pinned tabs, no empty groups, colours,
    // hidden tabs and widths. Never changes the selected tab.
    private void SettleTabs(IReadOnlyList<TabViewItem>? wanted=null,bool applying=false)
    {
        if(settlingTabs || tabDragActive || closing || !applying && SessionTabBatchActive)return;
        if(windowCloseRequested){tabSettleOwed=true;return;}
        tabSettleOwed=false;settlingTabs=true;var previous=selecting;selecting=true;var kept=new List<Guid>();
        try{
            var rows=(wanted??TabRows()).ToArray();var open=rows.ToHashSet();
            foreach(var gone in tabShares.Keys.Where(item=>!open.Contains(item)).ToArray())tabShares.Remove(gone);
            foreach(var item in rows){
                var pinned=RowPinned(item);
                if(!pinned && !tabShares.ContainsKey(item))continue;
                var share=ShareOf(item);
                if(pinned || share.Group is {} id && !tabGroups.ContainsKey(id))share.Group=null;
                if(!pinned)share.Colour=null;
                if(pinned || share.Group!=null)share.Id??=Guid.NewGuid();
                else if(share.Id is {} old){if(!applying)kept.Add(old);share.Id=null;share.Url=share.SeenUrl=null;share.Reported=false;}
            }
            foreach(var id in tabGroups.Keys.Where(id=>!rows.Any(item=>GroupOf(item)==id)).ToArray())tabGroups.Remove(id);
            if(BrowserTabs.SelectedItem is TabViewItem current && GroupOf(current) is {} selected)tabGroups[selected].Collapsed=false;
            PlaceTabRows(rows);
            foreach(var item in rows)ShowTabGrouping(item);
            foreach(var group in tabGroups.Values)ShowTabGroupHeader(group);
        }finally{settlingTabs=false;selecting=previous;}
        LayoutTabWidths();
        foreach(var id in kept)SharedTabKept?.Invoke(id);
    }
    private void QueueTabSettle()
    {
        if(tabSettleQueued || closing)return;
        tabSettleQueued=DispatcherQueue.TryEnqueue(()=>{tabSettleQueued=false;if(closing || tabDragActive)return;SettleTabs();SaveSessionSnapshot();PublishExtensionTabState();});
    }
    private void PlaceTabRows(TabViewItem[] rows)
    {
        var order=new List<object>(rows.Length+tabGroups.Count);var placed=new HashSet<Guid>();
        var firstGrouped=Array.FindIndex(rows,item=>GroupOf(item)!=null);
        for(var index=0;index<rows.Length;index++){
            var item=rows[index];
            if(GroupOf(item) is not {} id){if(firstGrouped<0 || index<firstGrouped || !RowPinned(item))order.Add(item);continue;}
            if(index==firstGrouped)order.AddRange(rows.Skip(index).Where(RowPinned));
            if(placed.Add(id)){order.Add(HeaderItem(tabGroups[id]));order.AddRange(rows.Where(row=>GroupOf(row)==id));}
        }
        var strip=BrowserTabs.TabItems;var selected=BrowserTabs.SelectedItem;
        if(strip.SequenceEqual(order))return;
        var target=new Dictionary<object,int>(ReferenceEqualityComparer.Instance);foreach(var row in order)target.Add(row,target.Count);
        for(var index=strip.Count-1;index>=0;index--)if(!target.ContainsKey(strip[index]))strip.RemoveAt(index);
        // Move the other rows around the selected one, so that it keeps its
        // selection, focus and page.
        var positions=strip.Select(row=>target[row]).ToArray();
        var staying=TabOrder.Staying(positions,BrowserTabs.SelectedItem is {} anchor?strip.IndexOf(anchor):-1);
        for(var index=strip.Count-1;index>=0;index--)if(!staying[index])strip.RemoveAt(index);
        for(var index=0;index<order.Count;index++)if(index>=strip.Count || !ReferenceEquals(strip[index],order[index]))strip.Insert(index,order[index]);
        // TabView can choose another tab meanwhile when this one is scrolled out of view.
        if(selected!=null && !ReferenceEquals(BrowserTabs.SelectedItem,selected) && strip.Contains(selected))BrowserTabs.SelectedItem=selected;
    }
    private void ShowTabGrouping(TabViewItem item)
    {
        var group=GroupOf(item) is {} id?tabGroups[id]:null;
        var visibility=group is {Collapsed:true}?Visibility.Collapsed:Visibility.Visible;
        if(item.Visibility!=visibility)item.Visibility=visibility;
        if(!tabShares.TryGetValue(item,out var share))return;
        var colour=group?.Colour??share.Colour;if(colour==share.ShownLine)return;
        if(share.Line==null){
            // Its own element, because the tab's border belongs to the selected state.
            // A tab that isn't in the window yet has no template to put it in.
            item.ApplyTemplate();
            if(VisualTreeHelper.GetChildrenCount(item)==0 || VisualTreeHelper.GetChild(item,0) is not Grid root){
                if(share.WaitingForTemplate)return;share.WaitingForTemplate=true;
                item.Loaded+=Show;return;
                void Show(object sender,RoutedEventArgs args){item.Loaded-=Show;share.WaitingForTemplate=false;if(!closing && tabShares.ContainsKey(item))ShowTabGrouping(item);}
            }
            share.Line=new Border{Height=3,VerticalAlignment=VerticalAlignment.Bottom,IsHitTestVisible=false,Background=share.LineBrush};
            Grid.SetColumn(share.Line,1);root.Children.Add(share.Line);
        }
        share.ShownLine=colour;share.Line.Visibility=colour==null?Visibility.Collapsed:Visibility.Visible;
        if(colour!=null)share.LineBrush.Color=TabColour(colour);
    }
    // The tab got a new template, without the line that was in the old one.
    private void RefreshTabGrouping(TabViewItem item)
    {if(!tabShares.TryGetValue(item,out var share))return;share.Line=null;share.ShownLine=null;ShowTabGrouping(item);}
    private static Windows.UI.Color TabColour(string colour){var (r,g,b)=TabColours.Parts(colour);return Windows.UI.Color.FromArgb(255,r,g,b);}
    // TabView divides its width by all rows, hidden tabs and headers included.
    // While there are groups, share it among the tabs that are shown.
    private void LayoutTabWidths()
    {
        const double narrowest=100,widest=240;
        if(tabGroups.Count==0){
            if(BrowserTabs.TabWidthMode==TabViewWidthMode.Equal)return;
            foreach(var item in TabRows()){item.ClearValue(FrameworkElement.MinWidthProperty);item.ClearValue(FrameworkElement.MaxWidthProperty);}
            BrowserTabs.TabWidthMode=TabViewWidthMode.Equal;return;
        }
        BrowserTabs.TabWidthMode=TabViewWidthMode.SizeToContent;
        double free=BrowserTabs.ActualWidth-136;
        foreach(var group in tabGroups.Values)if(group.Item is {} header)free-=header.ActualWidth;
        var shown=TabRows().Where(item=>item.Visibility==Visibility.Visible).ToArray();if(shown.Length==0 || BrowserTabs.ActualWidth<=0)return;
        var width=Math.Floor(Math.Clamp(free/shown.Length,narrowest,widest));
        foreach(var item in shown)if(item.MinWidth!=width || item.MaxWidth!=width){
            if(width<item.MinWidth){item.MinWidth=width;item.MaxWidth=width;}else{item.MaxWidth=width;item.MinWidth=width;}
        }
    }

    private TabViewItem HeaderItem(TabGroupHeader group)
    {
        if(group.Item is {} existing)return existing;
        var label=new TextBlock{FontSize=12,FontWeight=Microsoft.UI.Text.FontWeights.SemiBold,TextTrimming=TextTrimming.CharacterEllipsis,MaxWidth=160};
        // The button takes the click, so that the row is neither selected nor dragged.
        var chip=new Button{Content=label,Padding=new Thickness(8,2,8,3),MinWidth=0,MinHeight=0,CornerRadius=new CornerRadius(6),BorderThickness=new Thickness(0),VerticalAlignment=VerticalAlignment.Center,IsTabStop=false,AllowFocusOnInteraction=false};
        var item=new TabViewItem{Tag=group,Header=chip,IsClosable=false,MinWidth=0,CanDrag=false};
        var none=new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        foreach(var key in new[]{"TabViewItemHeaderBackground","TabViewItemHeaderBackgroundPointerOver","TabViewItemHeaderBackgroundPressed","TabViewItemHeaderBackgroundSelected"})item.Resources[key]=none;
        foreach(var state in new[]{"","PointerOver","Pressed"}){chip.Resources["ButtonBackground"+state]=group.Back;chip.Resources["ButtonForeground"+state]=group.Ink;}
        chip.Background=group.Back;chip.Foreground=label.Foreground=group.Ink;
        chip.Click+=(_,_)=>ToggleTabGroup(group);
        item.SizeChanged+=(_,_)=>LayoutTabWidths();
        item.PreviewKeyDown+=(_,args)=>{if(args.Key is VirtualKey.Enter or VirtualKey.Space){args.Handled=true;ToggleTabGroup(group);}};
        group.Item=item;group.Chip=chip;group.Label=label;AttachTabGroupEditor(group,item);
        return item;
    }
    private static void ShowTabGroupHeader(TabGroupHeader group,int tabs)
    {
        if(group.Item is not {} item || group.Chip is not {} chip || group.Label is not {} label)return;
        label.Text=group.Name.Length==0?"●":group.Name;
        group.Back.Color=TabColour(group.Colour);group.Ink.Color=TabColours.NeedsBlackText(group.Colour)?Microsoft.UI.Colors.Black:Microsoft.UI.Colors.White;
        var name=TabGroupLabel(group);var count=tabs==1?"1 tab":tabs+" tabs";
        AutomationProperties.SetName(item,"Tab group "+name+(group.Collapsed?", collapsed, "+(tabs==1?"1 hidden tab":tabs+" hidden tabs"):", expanded, "+count));
        AutomationProperties.SetName(chip,(group.Collapsed?"Expand":"Collapse")+" tab group "+name+(group.Collapsed?", "+(tabs==1?"1 hidden tab":tabs+" hidden tabs"):""));
        ToolTipService.SetToolTip(item,name+" ("+count+")");
    }
    private void ShowTabGroupHeader(TabGroupHeader group)=>ShowTabGroupHeader(group,TabsInGroup(group.Id).Length);
    private static string TabGroupLabel(TabGroupHeader group)=>group.Name.Length!=0?group.Name:"Unnamed ("+TabColours.Name(group.Colour)+")";

    // Clears a selection that landed on a group header (from a screen reader, or
    // from TabView when it replaces a tab that was closed or is being dragged).
    private bool LeaveTabGroupHeader()
    {
        if(BrowserTabs.SelectedItem is not TabViewItem {Tag:TabGroupHeader} header){if(BrowserTabs.SelectedItem is TabViewItem row)lastSelectedTabRow=row;return false;}
        if(leavingTabGroupHeader || closing)return true;
        leavingTabGroupHeader=DispatcherQueue.TryEnqueue(()=>{
            leavingTabGroupHeader=false;
            if(closing || host==null || !ReferenceEquals(BrowserTabs.SelectedItem,header))return;
            var previous=selecting;selecting=true;
            try{
                if(lastSelectedTabRow is {} last && BrowserTabs.TabItems.Contains(last) && !HiddenInGroup(last))BrowserTabs.SelectedItem=last;
                else SelectNearTab(BrowserTabs.TabItems.IndexOf(header));
            }finally{selecting=previous;}
            if(SelectedTab is not {} tab || host.Selected!=tab)ApplySelectedLogicalTab();
        });
        return true;
    }
    // After the row at this index has gone: the next tab that is shown, else the
    // one before. A tab in a collapsed group only when nothing else is left.
    private void SelectNearTab(int index)
    {
        var rows=BrowserTabs.TabItems.OfType<TabViewItem>().ToArray();var near=rows.Skip(index).Concat(rows.Take(index).Reverse()).Where(item=>item.Tag is not TabGroupHeader).ToArray();
        if((near.FirstOrDefault(item=>!HiddenInGroup(item))??near.FirstOrDefault()) is {} item)BrowserTabs.SelectedItem=item;
    }
    private void SelectNextTab(bool backward)
    {
        var shown=TabRows().Where(item=>!HiddenInGroup(item)).ToArray();if(shown.Length==0)return;
        var index=Array.IndexOf(shown,BrowserTabs.SelectedItem as TabViewItem);
        BrowserTabs.SelectedItem=shown[index<0?0:(index+(backward?-1:1)+shown.Length)%shown.Length];
    }
    // A selected tab is never hidden: its group opens.
    private void RevealSelectedTab()
    {
        if(BrowserTabs.SelectedItem is TabViewItem item && HiddenInGroup(item)){tabGroups[GroupOf(item)!.Value].Collapsed=false;SettleTabs();}
    }
    private void AddTabRow(TabViewItem item,Guid? group)
    {
        if(group is not {} id || !tabGroups.ContainsKey(id) || TabsInGroup(id).LastOrDefault() is not {} last){BrowserTabs.TabItems.Add(item);return;}
        ShareOf(item).Group=id;BrowserTabs.TabItems.Insert(BrowserTabs.TabItems.IndexOf(last)+1,item);
    }
    private void JoinOpenersGroup(TabViewItem item,TabViewItem opener){if(GroupOf(opener) is {} group)ShareOf(item).Group=group;}

    // A tab was dragged, or moved by an extension: between two tabs of a group it
    // joins that group, and away from its own group it leaves it.
    private void SettleMovedTab(TabViewItem item)
    {
        var strip=BrowserTabs.TabItems;var index=strip.IndexOf(item);
        if(index<0 || item.Tag is TabGroupHeader || item.Tag is EngineTab {IsExtensionHost:true} || RowPinned(item)){SettleTabs();return;}
        Guid? At(int place)=>place<0 || place>=strip.Count || strip[place] is not TabViewItem row?null:row.Tag is TabGroupHeader header?header.Id:GroupOf(row);
        var own=GroupOf(item);var before=At(index-1);IReadOnlyList<TabViewItem>? order=null;
        if(before!=null && before==At(index+1)){
            // Hidden tabs are no visible place to drop between: go behind them.
            if(before!=own && tabGroups[before.Value].Collapsed){if(own!=null)ShareOf(item).Group=null;order=BehindGroup(item,before.Value);}
            else ShareOf(item).Group=before;
        }else if(own!=null && before!=own)ShareOf(item).Group=null;
        SettleTabs(order);
    }
    private List<TabViewItem> BehindGroup(TabViewItem item,Guid group)
    {
        var rows=TabRows().Where(row=>!ReferenceEquals(row,item)).ToList();var last=rows.FindLastIndex(row=>GroupOf(row)==group);
        rows.Insert(last<0?Math.Max(0,Math.Min(TabIndexOf(item),rows.Count)):last+1,item);return rows;
    }

    private void TabGroupsChanged(IReadOnlyList<TabViewItem>? order=null){SettleTabs(order);RefreshTabIcons();SaveSessionSnapshot();PublishExtensionTabState();UpdateCommandState();}
    private void AddTabToNewGroup(TabViewItem item)
    {
        if(!CanGroupTab(item) || tabGroups.Count>=TabGroupHeader.Limit)return;
        var colour=TabColours.Presets.Select(preset=>preset.Value).FirstOrDefault(value=>tabGroups.Values.All(other=>other.Colour!=value))??TabColours.Presets[tabGroups.Count%TabColours.Presets.Count].Value;
        var order=GroupOf(item) is {} own?BehindGroup(item,own):null;
        var group=new TabGroupHeader(Guid.NewGuid()){Colour=colour};tabGroups.Add(group.Id,group);
        SetRowPinned(item,false);ShareOf(item).Group=group.Id;TabGroupsChanged(order);
        // Its header needs a layout pass before the editor can open at it.
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,()=>{if(!closing && !menuIsOpen && !appDialogActive && group.Item is {IsLoaded:true} header)header.ContextFlyout.ShowAt(header);});
    }
    private void AddTabToGroup(TabViewItem item,TabGroupHeader group)
    {
        if(!CanGroupTab(item) || !tabGroups.ContainsKey(group.Id))return;
        var order=BehindGroup(item,group.Id);SetRowPinned(item,false);ShareOf(item).Group=group.Id;TabGroupsChanged(order);
    }
    private void RemoveTabFromGroup(TabViewItem item)
    {if(GroupOf(item) is not {} group)return;var order=BehindGroup(item,group);ShareOf(item).Group=null;TabGroupsChanged(order);}
    private void ToggleTabGroup(TabGroupHeader group)
    {
        if(closing || windowCloseRequested || host==null || SessionTabBatchActive || !tabGroups.ContainsKey(group.Id))return;
        if(!group.Collapsed && !SelectOutsideGroup(group))return;
        group.Collapsed=!group.Collapsed;TabGroupsChanged();
    }
    // The nearest tab in view that isn't in this group, or a new one. False when
    // no new tab can open now.
    private bool SelectOutsideGroup(TabGroupHeader group)
    {
        if(BrowserTabs.SelectedItem is not TabViewItem selected || GroupOf(selected)!=group.Id)return true;
        var rows=TabRows().ToArray();var place=Array.IndexOf(rows,selected);
        var near=rows.Select((item,index)=>(item,distance:Math.Abs(index-place))).Where(entry=>GroupOf(entry.item)!=group.Id && !HiddenInGroup(entry.item)).OrderBy(entry=>entry.distance).Select(entry=>entry.item).FirstOrDefault();
        if(near!=null)BrowserTabs.SelectedItem=near;else AddTab();
        return BrowserTabs.SelectedItem is TabViewItem now && GroupOf(now)!=group.Id;
    }
    private void SetTabGroupColour(TabGroupHeader group,string colour){if(!tabGroups.ContainsKey(group.Id) || group.Colour==colour)return;group.Colour=colour;TabGroupsChanged();}
    private void SetPinnedTabColour(TabViewItem item,string? colour){if(!RowPinned(item) || !BrowserTabs.TabItems.Contains(item))return;ShareOf(item).Colour=colour;TabGroupsChanged();}
    private void Ungroup(TabGroupHeader group){foreach(var item in TabsInGroup(group.Id))ShareOf(item).Group=null;TabGroupsChanged();}
    private void CloseTabGroup(TabGroupHeader group)
    {
        if(closing || windowCloseRequested || pendingCloses.Count!=0 || !tabGroups.ContainsKey(group.Id) || !SelectOutsideGroup(group))return;
        bulkCloseQueue.Clear();bulkCloseReturnTab=BrowserTabs.SelectedItem as TabViewItem;
        foreach(var item in TabsInGroup(group.Id))bulkCloseQueue.Enqueue(item);
        ContinueBulkClose();
    }
    private async void ChooseCustomColour(string title,string current,Action<string> chosen)
    {
        try{
            var picker=new ColorPicker{Color=TabColour(current),IsAlphaEnabled=false,IsHexInputVisible=true,Width=320};AutomationProperties.SetName(picker,"Colour");
            if(await ShowAppDialogAsync(new ContentDialog{Title=title,Content=new ScrollViewer{Content=picker,MaxHeight=560},PrimaryButtonText="Use colour",CloseButtonText="Cancel",DefaultButton=ContentDialogButton.Primary})!=ContentDialogResult.Primary || closing || windowCloseRequested)return;
            chosen($"#{picker.Color.R:x2}{picker.Color.G:x2}{picker.Color.B:x2}");
        }catch(Exception error){Log.Write("Colour picker: "+error.GetType().Name);}
    }

    // The tab menu's entries. `choose` runs the command once the menu has closed.
    private IReadOnlyList<MenuFlyoutItemBase> TabGroupMenuItems(TabViewItem item,Action<Action> choose)
    {
        var entries=new List<MenuFlyoutItemBase>();if(item.Tag is EngineTab {IsExtensionHost:true})return entries;
        T Entry<T>(T entry,string title,Action command) where T:MenuFlyoutItem
        {entry.Text=title;AutomationProperties.SetName(entry,title);entry.Click+=(_,_)=>choose(command);return entry;}
        FontIcon Dot(string colour)=>new(){Glyph="\uEA3B",Foreground=new SolidColorBrush(TabColour(colour))};
        var enabled=CanGroupTab(item);var own=GroupOf(item);
        if(RowPinned(item)){
            var colours=new MenuFlyoutSubItem{Text="Pinned tab colour",IsEnabled=enabled};var current=tabShares.TryGetValue(item,out var share)?share.Colour:null;
            var none=Entry(new ToggleMenuFlyoutItem(),"None",()=>SetPinnedTabColour(item,null));none.IsChecked=current==null;colours.Items.Add(none);
            foreach(var (name,value) in TabColours.Presets){
                var preset=Entry(new ToggleMenuFlyoutItem{Icon=Dot(value)},name,()=>SetPinnedTabColour(item,value));preset.IsChecked=current==value;colours.Items.Add(preset);
            }
            var custom=Entry(new ToggleMenuFlyoutItem(),"Custom…",()=>ChooseCustomColour("Pinned tab colour",current??TabColours.Default,value=>SetPinnedTabColour(item,value)));
            custom.IsChecked=current!=null && TabColours.Presets.All(preset=>preset.Value!=current);if(custom.IsChecked)custom.Icon=Dot(current!);
            colours.Items.Add(custom);entries.Add(colours);
        }
        var create=Entry(new MenuFlyoutItem(),"Add tab to new group",()=>AddTabToNewGroup(item));create.IsEnabled=enabled && tabGroups.Count<TabGroupHeader.Limit;entries.Add(create);
        var others=BrowserTabs.TabItems.OfType<TabViewItem>().Select(row=>row.Tag).OfType<TabGroupHeader>().Where(group=>group.Id!=own).ToArray();
        if(others.Length!=0){
            var add=new MenuFlyoutSubItem{Text="Add to group",IsEnabled=enabled};entries.Add(add);
            foreach(var group in others)add.Items.Add(Entry(new MenuFlyoutItem{Icon=Dot(group.Colour)},TabGroupLabel(group),()=>AddTabToGroup(item,group)));
        }
        if(own!=null){var remove=Entry(new MenuFlyoutItem(),"Remove from group",()=>RemoveTabFromGroup(item));remove.IsEnabled=enabled;entries.Add(remove);}
        return entries;
    }

    private void AttachTabGroupEditor(TabGroupHeader group,TabViewItem item)
    {
        // Outside the window's own tree, because web pages cover everything in it.
        var flyout=new Flyout{ShouldConstrainToRootBounds=false,Placement=FlyoutPlacementMode.BottomEdgeAlignedLeft};
        TextBox? name=null;Action? next=null;var before="";
        void Then(Action command){next=command;menuCommandInvoked=true;flyout.Hide();}
        flyout.Opening+=(_,_)=>{
            next=null;before=group.Name;menuCommandInvoked=false;var body=new StackPanel{Width=276,Spacing=8};
            name=new TextBox{Text=group.Name,PlaceholderText="Group name",MaxLength=64,IsSpellCheckEnabled=false};AutomationProperties.SetName(name,"Group name");
            name.KeyDown+=(_,args)=>{if(args.Key==VirtualKey.Enter){args.Handled=true;flyout.Hide();}};body.Children.Add(name);
            var colours=new StackPanel{Orientation=Orientation.Horizontal,Spacing=4};var buttons=new List<(ToggleButton Button,string Value)>();
            void Mark(){foreach(var (button,value) in buttons)button.IsChecked=value==group.Colour;}
            foreach(var (title,value) in TabColours.Presets){
                var button=new ToggleButton{Width=31,Height=32,MinWidth=0,Padding=new Thickness(0),Content=new Microsoft.UI.Xaml.Shapes.Ellipse{Width=18,Height=18,Fill=new SolidColorBrush(TabColour(value)),Stroke=new SolidColorBrush(Microsoft.UI.Colors.White),StrokeThickness=1}};
                AutomationProperties.SetName(button,title);ToolTipService.SetToolTip(button,title);
                button.Click+=(_,_)=>{SetTabGroupColour(group,value);Mark();};buttons.Add((button,value));colours.Children.Add(button);
            }
            Mark();body.Children.Add(colours);
            void Command(string title,Action command){
                var button=new Button{Content=title,HorizontalAlignment=HorizontalAlignment.Stretch,HorizontalContentAlignment=HorizontalAlignment.Left};
                button.Click+=(_,_)=>Then(command);body.Children.Add(button);
            }
            Command("Custom…",()=>ChooseCustomColour("Group colour",group.Colour,value=>SetTabGroupColour(group,value)));
            Command("New tab in group",()=>AddTab(group:group.Id));
            Command("Ungroup",()=>Ungroup(group));
            Command("Close group",()=>CloseTabGroup(group));
            flyout.Content=body;TrackChromeFlyout(flyout,true);UpdateCommandState();
        };
        flyout.Opened+=(_,_)=>{name?.Focus(FocusState.Programmatic);name?.SelectAll();};
        flyout.Closed+=(_,_)=>{
            var command=next;next=null;
            if(name is {} box && tabGroups.ContainsKey(group.Id) && !closing){
                // Untouched text must not undo a name that came from another device meanwhile.
                var text=DisplayText.Clean(box.Text,64);if(text!=before && text!=group.Name){group.Name=text;TabGroupsChanged();}
            }
            EndChromeMenu(flyout);
            if(command!=null)DispatcherQueue.TryEnqueue(()=>{if(!closing && !windowCloseRequested && !menuIsOpen && tabGroups.ContainsKey(group.Id))command();});
        };
        item.Unloaded+=(_,_)=>flyout.Hide();
        item.ContextFlyout=flyout;
    }

    // Session. Empty for a window without groups, which saves nothing about them.
    private IReadOnlyList<TabGroupInfo>? TabGroupInfos()
    {var groups=BrowserTabs.TabItems.OfType<TabViewItem>().Select(row=>row.Tag).OfType<TabGroupHeader>().Select(group=>group.Info).ToArray();return groups.Length==0?null:groups;}
    private SavedTabShare? SavedShare(TabViewItem item,string url)
    {
        if(!tabShares.TryGetValue(item,out var share) || share.Id is not {} id)return null;
        return new(id,share.Group,share.Colour,share.Url,share.Url==null?null:share.Title,share.Held && share.SeenUrl==url);
    }
    private void RestoreTabGroups(IReadOnlyList<TabGroupInfo>? groups)
    {
        foreach(var saved in (groups??[]).Where(value=>value!=null && value.Id!=Guid.Empty).DistinctBy(value=>value.Id).Take(TabGroupHeader.Limit))
            tabGroups[saved.Id]=new(saved.Id){Name=DisplayText.Clean(saved.Name,64),Colour=TabColours.Valid(saved.Colour)??TabColours.Default,Collapsed=saved.Collapsed};
    }
    private void RestoreTabShare(TabViewItem item,DeferredSessionTab record)
    {
        if(record.Session.Shared is not {} saved)return;
        var session=record.Session;record.Session=session with {Shared=null};
        var pinned=session.Pinned;var group=pinned?null:saved.Group;if(!pinned && group==null)return;
        if(group is {} id && !tabGroups.ContainsKey(id)){if(tabGroups.Count>=TabGroupHeader.Limit)return;tabGroups.Add(id,new(id));}
        var share=ShareOf(item);share.Group=group;share.Colour=pinned?TabColours.Valid(saved.Colour):null;
        share.Id=saved.Id==Guid.Empty || tabShares.Values.Any(other=>other.Id==saved.Id)?Guid.NewGuid():saved.Id;
        if(!ShareableAddress(saved.Url))return;
        share.Url=saved.Url;share.Title=SharedTitle(saved.Title);
        // The page that was in the way of another device's address is gone now.
        if(saved.Held)record.Session=record.Session with {Url=saved.Url!,Title=DisplayText.Clean(saved.Title,300),BrowserFileIntentUrl=null};
    }

    // Saker Sync. UI thread only; see TabGroups.cs for the records.
    // SharedTabsChanged comes once per batch of changes, after them.
    internal event Action? SharedTabsChanged;
    internal event Action<Guid>? SharedTabKept;
    // Before this is true, and during a drag, ApplySharedTabs throws: try again later.
    internal bool SharedTabsReady=>!PrivateWindowSettings.Active && host!=null && !closing && !windowCloseRequested && !restoringProfile && !SessionTabBatchActive && !tabDragActive && !settlingTabs && !switchingTab && !extensionRecyclePending && !sharedTabsClosedWithWindow;
    private SharedTabsSnapshot sharedTabs=new([],[]);
    private bool sharedTabsNoticeQueued,applyingSharedTabs,sharedTabsClosedWithWindow,sharedTabsReturnQueued;
    // Closing a window closes its tabs one by one, and a page can still stop it.
    private bool windowCloseRequested
    {
        get;
        set{if(field && !value){sharedTabsClosedWithWindow=true;QueueSharedTabsReturn();}field=value;}
    }
    private void QueueSharedTabsReturn()
    {
        if(sharedTabsReturnQueued || closing)return;
        sharedTabsReturnQueued=DispatcherQueue.TryEnqueue(()=>{sharedTabsReturnQueued=false;ReturnSharedTabs();});
    }
    // The window stays after all: the shared tabs that already closed come back
    // unloaded, so that they aren't taken for tabs the user closed.
    private void ReturnSharedTabs()
    {
        if(!sharedTabsClosedWithWindow || closing || windowCloseRequested || host==null || restoringProfile || SessionTabBatchActive || tabDragActive || settlingTabs || switchingTab || extensionRecyclePending)return;
        var here=tabShares.Where(entry=>BrowserTabs.TabItems.Contains(entry.Key)).Select(entry=>entry.Value.Id).ToHashSet();
        if(sharedTabs.Tabs.Any(tab=>!here.Contains(tab.Id)))ShowSharedTabs(sharedTabs,new HashSet<Guid>(),null);
        sharedTabsClosedWithWindow=false;
        if(BrowserTabs.SelectedItem==null && TabCount>0)SelectNearTab(0);
        SaveSessionSnapshot();PublishExtensionTabState();
    }
    private bool ShareableAddress(string? url)=>url is {Length:>0 and <=32768} && Uri.TryCreate(url,UriKind.Absolute,out var uri) && uri.Scheme is "http" or "https" && uri.UserInfo.Length==0 && !IsPrivateExtensionResource(url);
    private static string SharedTitle(string? title)=>title==null?"":title.Length>4096?title[..4096]:title;

    internal SharedTabsSnapshot CaptureSharedTabs()
    {
        if(!DispatcherQueue.HasThreadAccess)throw new InvalidOperationException("Browser tabs belong to the UI dispatcher.");
        NoteSharedTabs();
        foreach(var share in tabShares.Values)if(share.Id!=null && share.Url!=null)share.Reported=true;
        return sharedTabs;
    }
    // Closing the window closes its tabs one by one. That is no change to what is
    // shared, so the last list from before stays.
    private void NoteSharedTabs()
    {
        if(sharedTabsClosedWithWindow)QueueSharedTabsReturn();
        if(applyingSharedTabs || !SharedTabsReady)return;
        RetryWaitingAddress();
        var now=ReadSharedTabs();if(SameSharedTabs(now,sharedTabs))return;
        sharedTabs=now;if(sharedTabsNoticeQueued)return;
        sharedTabsNoticeQueued=DispatcherQueue.TryEnqueue(()=>{sharedTabsNoticeQueued=false;if(!closing)SharedTabsChanged?.Invoke();});
    }
    private static bool SameSharedTabs(SharedTabsSnapshot left,SharedTabsSnapshot right)=>left.Groups.SequenceEqual(right.Groups) && left.Tabs.SequenceEqual(right.Tabs);
    private SharedTabsSnapshot ReadSharedTabs()
    {
        if(tabShares.Count==0)return new([],[]);
        var tabs=new List<SharedTabInfo>();
        foreach(var item in TabRows()){
            if(!tabShares.TryGetValue(item,out var share) || share.Id is not {} id)continue;
            ReadSharedAddress(item,share);
            if(share.Url!=null)tabs.Add(new(id,share.Title,share.Url,RowPinned(item),share.Group,share.Colour));
        }
        return new(TabGroupInfos()??[],tabs);
    }
    private void ReadSharedAddress(TabViewItem item,TabShare share)
    {
        if(item.Tag is not EngineTab tab){
            // An unloaded tab changes only through this file.
            if(share.Url==null && UnsharedSessionTab(item) is {} session && ShareableAddress(session.Url)){share.Url=session.Url;share.Title=SharedTitle(session.Title is "" or "New tab"?WebKitHost.Fallback(session.Url):session.Title);}
            return;
        }
        if(tab.DeferredRestoreUrl!=null || tab.Loading || tab.Stopped || tab.Error!="" || !ShareableAddress(tab.Committed))return;
        var title=SharedTitle(tab.Title);
        // The host stands in until the page's own title arrives. Keep the one we have.
        if(share.Url==tab.Committed && share.Title!="" && title==new Uri(tab.Committed).Host)title=share.Title;
        // Only what the page itself changed counts, not what another device sent.
        if(share.SeenUrl!=tab.Committed){share.Url=share.SeenUrl=tab.Committed;share.Title=share.SeenTitle=title;}
        else if(share.SeenTitle!=title){share.SeenTitle=title;if(!share.Held)share.Title=title;}
    }
    // Makes the strip match. Tabs that aren't wanted any more close, except those
    // in `kept` and those that can't sleep without losing something: they stay as
    // ordinary tabs. A tab the caller never got from CaptureSharedTabs stays shared.
    // `renamed` has the new ids of tabs and groups here that `wanted` knows by another.
    internal void ApplySharedTabs(SharedTabsSnapshot wanted,IReadOnlySet<Guid> kept,IReadOnlyDictionary<Guid,Guid>? renamed=null)
    {
        if(!DispatcherQueue.HasThreadAccess)throw new InvalidOperationException("Browser tabs belong to the UI dispatcher.");
        if(!SharedTabsReady)throw new InvalidOperationException("The browser is not ready to change shared tabs.");
        NoteSharedTabs();
        if(wanted.Tabs.SequenceEqual(sharedTabs.Tabs) && wanted.Groups.Select(group=>group with {Collapsed=false}).SequenceEqual(sharedTabs.Groups.Select(group=>group with {Collapsed=false})))return;
        var sleep=ShowSharedTabs(wanted,kept,renamed);
        RefreshTabIcons();sharedTabs=ReadSharedTabs();RetryWaitingAddress();
        if(sleep.Count!=0)SleepSharedTabs(sleep);
    }
    // Returns the tabs that are still loaded and have to sleep first.
    private List<(TabViewItem Item,EngineTab Tab)> ShowSharedTabs(SharedTabsSnapshot wanted,IReadOnlySet<Guid> kept,IReadOnlyDictionary<Guid,Guid>? renamed)
    {
        var groups=wanted.Groups.Where(group=>group.Id!=Guid.Empty).DistinctBy(group=>group.Id).Take(TabGroupHeader.Limit).ToArray();
        var known=wanted.Tabs.Select(tab=>tab.Id).ToHashSet();var sleep=new List<(TabViewItem Item,EngineTab Tab)>();
        applyingSharedTabs=true;
        try{
            using var batch=BeginSessionTabBatch();
            if(renamed!=null)RenameShared(renamed);
            foreach(var group in groups){
                if(!tabGroups.TryGetValue(group.Id,out var own))tabGroups.Add(group.Id,own=new(group.Id){Collapsed=group.Collapsed});
                own.Name=DisplayText.Clean(group.Name,64);own.Colour=TabColours.Valid(group.Colour)??TabColours.Default;
            }
            var rows=TabRows().Where(item=>tabShares.TryGetValue(item,out var share) && share.Id!=null).ToDictionary(item=>tabShares[item].Id!.Value);
            foreach(var (id,item) in rows.Where(entry=>!known.Contains(entry.Key) && tabShares[entry.Value].Reported).ToArray()){
                var share=tabShares[item];SetRowPinned(item,false);share.Id=share.Group=null;share.Url=share.SeenUrl=null;share.Reported=false;
                if(kept.Contains(id) || ReferenceEquals(BrowserTabs.SelectedItem,item))continue;
                if(item.Tag is EngineTab tab)sleep.Add((item,tab));else if(!TryCloseDeferredSessionTab(item))TryCloseDiscardedTab(item,remember:true);
            }
            var placed=new HashSet<TabViewItem>();var shown=new List<(TabViewItem Item,SharedTabInfo Tab)>();
            foreach(var tab in wanted.Tabs.Where(tab=>tab.Id!=Guid.Empty && ShareableAddress(tab.Url) && (tab.Pinned || tab.Group is {} group && tabGroups.ContainsKey(group))).DistinctBy(tab=>tab.Id).Take(DeferredSessionTab.Limit)){
                if(!rows.TryGetValue(tab.Id,out var item)){
                    if(TabCount>=DeferredSessionTab.Limit)continue;
                    item=AppendDeferredSessionTab(new(tab.Url,1,DisplayText.Clean(tab.Title,300),tab.Pinned));
                    var added=ShareOf(item);added.Id=tab.Id;added.Url=tab.Url;added.Title=SharedTitle(tab.Title);
                }else if(RowPinned(item)==tab.Pinned && GroupOf(item)==(tab.Pinned?null:tab.Group))placed.Add(item);
                var share=ShareOf(item);share.Reported=true;SetRowPinned(item,tab.Pinned);
                share.Group=tab.Pinned?null:tab.Group;share.Colour=tab.Pinned?TabColours.Valid(tab.Colour):null;
                if(share.Url!=tab.Url || share.Title!=SharedTitle(tab.Title)){SetSharedAddress(item,share,tab);if(share.Held && item.Tag is EngineTab live)sleep.Add((item,live));}
                shown.Add((item,tab));
            }
            SettleTabs(SharedOrder(groups,shown,placed),applying:true);
        }finally{applyingSharedTabs=false;}
        return sleep;
    }
    private void RenameShared(IReadOnlyDictionary<Guid,Guid> renamed)
    {
        foreach(var (old,id) in renamed){
            if(id==Guid.Empty)continue;
            if(tabGroups.TryGetValue(old,out var group) && !tabGroups.ContainsKey(id)){
                foreach(var item in TabsInGroup(old))ShareOf(item).Group=id;
                tabGroups.Remove(old);group.Id=id;tabGroups.Add(id,group);
            }else if(tabShares.Values.FirstOrDefault(share=>share.Id==old) is {} tab && tabShares.Values.All(share=>share.Id!=id))tab.Id=id;
        }
    }
    private List<TabViewItem> SharedOrder(TabGroupInfo[] groups,List<(TabViewItem Item,SharedTabInfo Tab)> shown,HashSet<TabViewItem> placed)
    {
        // Groups and pinned tabs change places only among themselves; the other
        // tabs stay where they are.
        var members=shown.Where(entry=>!entry.Tab.Pinned).ToLookup(entry=>entry.Tab.Group!.Value,entry=>entry.Item);var wanted=shown.Select(entry=>entry.Item).ToHashSet();
        var places=new List<object>();
        foreach(var item in TabRows()){
            if(wanted.Contains(item) && !placed.Contains(item))continue;
            object place=GroupOf(item) is {} id?tabGroups[id]:item;if(!places.Contains(place))places.Add(place);
        }
        places=TabOrder.Refill(places,shown.Where(entry=>entry.Tab.Pinned).Select(entry=>(object)entry.Item).ToArray(),atStart:true);
        places=TabOrder.Refill(places,groups.Where(group=>members.Contains(group.Id) || places.Contains(tabGroups[group.Id])).Select(group=>(object)tabGroups[group.Id]).ToArray(),atStart:false);
        foreach(var id in members.Select(group=>group.Key))if(!places.Contains(tabGroups[id]))places.Add(tabGroups[id]);
        return places.SelectMany(place=>place is TabGroupHeader group?members[group.Id].Concat(TabsInGroup(group.Id).Where(item=>!wanted.Contains(item))):[(TabViewItem)place]).ToList();
    }
    private void SetSharedAddress(TabViewItem item,TabShare share,SharedTabInfo tab)
    {
        var before=share.Url;var sameUrl=before==tab.Url;share.Url=tab.Url;share.Title=SharedTitle(tab.Title);
        if(item.Tag is EngineTab live){
            // Remember the page that stays, so that it isn't taken for a change made
            // here. A page that is still loading is one, once it has finished.
            if(!sameUrl)share.SeenUrl=live.Loading || live.DeferredRestoreUrl!=null || !ShareableAddress(live.Committed)?share.SeenUrl??before:live.Committed;
            if(share.SeenUrl!=null)share.SeenTitle=SharedTitle(live.Title);
            return;
        }
        // A selected tab that couldn't load still shows, and may yet load, the old address.
        if(ReferenceEquals(BrowserTabs.SelectedItem,item)){if(!sameUrl)share.SeenUrl??=before;return;}
        AdoptSharedAddress(item,share,titleOnly:sameUrl && !share.Held);
    }
    // The tab isn't loaded: it opens at the shared address when it is selected.
    private void AdoptSharedAddress(TabViewItem item,TabShare share,bool titleOnly=false)
    {
        var title=DisplayText.Clean(share.Title,300);
        if(item.Tag is DeferredSessionTab deferred){
            deferred.Session=deferred.Session with {Url=share.Url!,Title=title,BrowserFileIntentUrl=titleOnly?deferred.Session.BrowserFileIntentUrl:null};LabelDeferredSessionItem(item,deferred);
        }else if(item.Tag is ResourceDiscardedTab asleep && !titleOnly && host is {} owner){
            var id=asleep.Snapshot.ExtensionTabId;owner.RetainReservedExtensionTabId(id);
            var record=new DeferredSessionTab(asleep.Session with {Url=share.Url!,Title=title,BrowserFileIntentUrl=null,Shared=null},id){AudioMuted=asleep.Snapshot.AudioMuted};
            item.Tag=record;discardedResourceTabs.Remove(asleep);asleep.Dispose();ConfigureDeferredSessionItem(item,record);
        }else return; // Its page and history stay, and so does what was seen of them.
        share.SeenUrl=null;share.SeenTitle="";
    }
    // Like Discard tab, stricter than automatic sleep: a page with embedded frames
    // stays too, because what was typed in them can't be seen. So does one that has
    // something to lose or that wants to ask before it closes.
    private async void SleepSharedTabs(IReadOnlyList<(TabViewItem Item,EngineTab Tab)> tabs)
    {
        foreach(var (item,tab) in tabs){
            try{
                bool Retired()=>!tabShares.TryGetValue(item,out var share) || share.Id==null;
                bool Ready()=>!closing && !windowCloseRequested && !SessionTabBatchActive && !tab.Closed && !ReferenceEquals(BrowserTabs.SelectedItem,item) && ReferenceEquals(item.Tag,tab)
                    && !tab.ResourceDiscardPending && !tab.CloseNegotiationPending && (Retired() || tabShares[item].Held);
                if(host is not {} owner || !Ready())continue;
                var assessment=await owner.CheckManualDiscardAsync(tab);
                if(!assessment.Allowed || !Ready() || !ReferenceEquals(host,owner))continue;
                tab.CloseWhenAsleep=Retired();tab.AutomaticSleepPending=true;
                if(owner.TryBeginResourceDiscard(tab,out var reason))CommitResourceDiscard(tab);
                else if(reason!="")tab.AutomaticSleepPending=tab.CloseWhenAsleep=false;
            }catch(Exception error){tab.AutomaticSleepPending=tab.CloseWhenAsleep=false;Log.Write("Shared tab sleep: "+error.GetType().Name);}
        }
    }
    // A tab that waited with another device's address only because it was selected:
    // try again when the user has left it, once each time.
    private TabViewItem? waitingAddressRow;
    private void RetryWaitingAddress()
    {
        var selected=BrowserTabs.SelectedItem as TabViewItem;var left=waitingAddressRow;
        waitingAddressRow=selected!=null && tabShares.TryGetValue(selected,out var share) && share.Held?selected:null;
        if(left==null || ReferenceEquals(left,selected))return;
        DispatcherQueue.TryEnqueue(()=>{
            if(!SharedTabsReady || ReferenceEquals(BrowserTabs.SelectedItem,left) || !BrowserTabs.TabItems.Contains(left) || !tabShares.TryGetValue(left,out var waiting) || !waiting.Held)return;
            if(left.Tag is EngineTab tab)SleepSharedTabs([(left,tab)]);
            else{AdoptSharedAddress(left,waiting);SaveSessionSnapshot();PublishExtensionTabState();}
        });
    }
    private void SharedTabSlept(EngineTab tab,TabViewItem item)
    {
        if(closing || windowCloseRequested || ReferenceEquals(BrowserTabs.SelectedItem,item))return;
        var share=tabShares.GetValueOrDefault(item);
        if(tab.CloseWhenAsleep && share?.Id==null)TryCloseDiscardedTab(item,remember:true);
        else if(share is {Id:not null,Url:not null,Held:true}){AdoptSharedAddress(item,share);SaveSessionSnapshot();PublishExtensionTabState();}
    }
}
