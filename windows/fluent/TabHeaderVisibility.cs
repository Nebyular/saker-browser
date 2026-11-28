using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace SakerBrowser;

public sealed partial class MainWindow
{
    private TabHeaderVisibilityRequest? tabHeaderVisibilityRequest;

    private void QueueSelectedTabHeaderVisibility()
    {
        if(closing || windowCloseRequested || restoringProfile || SessionTabBatchActive || BrowserTabs.SelectedItem is not TabViewItem item){CancelTabHeaderVisibility();return;}
        if(tabHeaderVisibilityRequest is {} existing && existing.IsCurrent)return;
        CancelTabHeaderVisibility();
        var request=new TabHeaderVisibilityRequest(this,item,selectionGeneration);tabHeaderVisibilityRequest=request;request.Start();
    }
    private void CancelStaleTabHeaderVisibility()
    {if(tabHeaderVisibilityRequest is {IsCurrent:false})CancelTabHeaderVisibility();}
    private void CancelTabHeaderVisibility()=>tabHeaderVisibilityRequest?.Cancel();

    // The tab strip can still be arranging its virtualized headers after a
    // bulk restore. Realize only the selected header through public ListView
    // APIs, then request visibility using geometry from natural layout.
    // This request owns no engine page, focus or navigation operation.
    private sealed class TabHeaderVisibilityRequest(MainWindow owner,TabViewItem item,long generation)
    {
        private bool canceled,queued,realizationRequested,layoutArmed,layoutOpportunityUsed;
        internal bool IsCurrent=>!canceled && !owner.closing && !owner.windowCloseRequested && !owner.restoringProfile && !owner.SessionTabBatchActive
            && generation==owner.selectionGeneration && ReferenceEquals(owner.BrowserTabs.SelectedItem,item) && owner.BrowserTabs.TabItems.Contains(item);

        internal void Start()
        {
            owner.BrowserTabs.Loaded+=OnLoaded;owner.BrowserTabs.SizeChanged+=OnSizeChanged;owner.BrowserTabs.Unloaded+=OnUnloaded;
            item.Loaded+=OnLoaded;item.SizeChanged+=OnSizeChanged;item.Unloaded+=OnUnloaded;Queue();
        }
        internal void Cancel()
        {
            if(canceled)return;canceled=true;
            owner.BrowserTabs.Loaded-=OnLoaded;owner.BrowserTabs.SizeChanged-=OnSizeChanged;owner.BrowserTabs.Unloaded-=OnUnloaded;
            item.Loaded-=OnLoaded;item.SizeChanged-=OnSizeChanged;item.Unloaded-=OnUnloaded;
            if(layoutArmed){owner.BrowserTabs.LayoutUpdated-=OnLayoutUpdated;layoutArmed=false;}
            if(ReferenceEquals(owner.tabHeaderVisibilityRequest,this))owner.tabHeaderVisibilityRequest=null;
        }
        private void OnLoaded(object sender,RoutedEventArgs args)=>Queue();
        private void OnSizeChanged(object sender,SizeChangedEventArgs args)=>Queue();
        private void OnUnloaded(object sender,RoutedEventArgs args)=>Cancel();
        private void OnLayoutUpdated(object? sender,object args)
        {
            owner.BrowserTabs.LayoutUpdated-=OnLayoutUpdated;layoutArmed=false;layoutOpportunityUsed=true;Queue();
        }
        private void AwaitOneNaturalLayout()
        {
            // A bounded one-shot opportunity, never a permanent layout poll.
            if(layoutArmed || layoutOpportunityUsed)return;
            owner.BrowserTabs.LayoutUpdated+=OnLayoutUpdated;layoutArmed=true;
        }
        private void Queue()
        {
            if(!IsCurrent){Cancel();return;}if(queued)return;queued=true;
            if(!owner.DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low,Run))Cancel();
        }
        private void Run()
        {
            queued=false;if(!IsCurrent){Cancel();return;}
            if(!owner.BrowserTabs.IsLoaded || owner.BrowserTabs.ActualWidth<=0)return;
            try{
                if(!realizationRequested){
                    var list=FindTabStrip();
                    if(list==null){AwaitOneNaturalLayout();return;}
                    realizationRequested=true;AwaitOneNaturalLayout();
                    list.ScrollIntoView(item,ScrollIntoViewAlignment.Default);
                }
                if(!IsCurrent){Cancel();return;}
                if(!item.IsLoaded || item.ActualWidth<=0 || item.ActualHeight<=0){AwaitOneNaturalLayout();return;}
                var options=new BringIntoViewOptions {AnimationDesired=false,TargetRect=new Rect(0,0,item.ActualWidth+2,item.ActualHeight)};
                Cancel(); // Detach before the asynchronous framework request.
                item.StartBringIntoView(options);
            }catch(Exception error){Cancel();Log.Write("Selected tab header visibility unavailable: "+error.GetType().Name);}
        }
        private TabViewListView? FindTabStrip()
        {
            // TabViewListView is a public WinUI type in the pinned template.
            // Avoid private part names/reflection and never walk header content.
            var pending=new Queue<DependencyObject>();pending.Enqueue(owner.BrowserTabs);var remaining=64;
            while(pending.TryDequeue(out var element) && remaining-->0){
                if(element is TabViewListView list && list.Items.Contains(item))return list;
                if(element is TabViewItem || element is TabView && !ReferenceEquals(element,owner.BrowserTabs))continue;
                var count=VisualTreeHelper.GetChildrenCount(element);
                for(int index=0;index<count && pending.Count<64;index++)pending.Enqueue(VisualTreeHelper.GetChild(element,index));
            }
            return null;
        }
    }
}
