using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace SakerBrowser;

public sealed partial class MainWindow
{
    private void MenuReadingList(object sender,RoutedEventArgs args)=>MenuAction(ShowReadingList);
    private void MenuAddReadingList(object sender,RoutedEventArgs args)=>MenuAction(AddCurrentToReadingList);

    private async void AddCurrentToReadingList()
    {
        if(profile is not {} owner || SelectedTab is not {IsExtensionHost:false} tab || closing || !ReadingListPage(tab.Committed) || IsPrivateExtensionResource(tab.Committed))return;
        var url=tab.Committed;var existing=owner.ReadingList.FirstOrDefault(value=>value.Url==url);
        await EditReadingListEntryAsync(owner,existing,tab.Title,url);
    }
    private static bool ReadingListPage(string text)=>Uri.TryCreate(text,UriKind.Absolute,out var url) && url.Scheme is "http" or "https" && url.UserInfo=="";
    private async Task EditReadingListEntryAsync(ProfileStore owner,ReadingListRecord? entry,string title,string url)
    {
        var name=new TextBox{Header="Name",Text=entry?.Title??title,MaxLength=4096};
        var address=new TextBox{Header="Website address",Text=entry?.Url??url,MaxLength=32768,IsSpellCheckEnabled=false,IsTextPredictionEnabled=false};
        var status=Label("");var body=Form();body.Children.Add(name);body.Children.Add(address);body.Children.Add(status);
        var dialog=new ContentDialog{Title=entry==null?"Add to Reading List":"Edit Reading List entry",Content=body,PrimaryButtonText="Save",CloseButtonText="Cancel",DefaultButton=ContentDialogButton.Primary};bool busy=false;
        dialog.PrimaryButtonClick+=async(_,args)=>{
            args.Cancel=true;if(busy)return;var deferral=args.GetDeferral();busy=true;dialog.IsPrimaryButtonEnabled=false;
            try{
                if(closing || !ReferenceEquals(profile,owner))return;
                if(!ReadingListPage(address.Text) || IsPrivateExtensionResource(address.Text))throw new ArgumentException("Enter an HTTP or HTTPS website address without embedded credentials.");
                if(entry!=null && !owner.ReadingList.Any(value=>value.Id==entry.Id))throw new InvalidOperationException("This entry was removed. Close the editor and try again.");
                owner.UpsertReadingList(name.Text,address.Text,entry?.Id);await owner.FlushAsync();args.Cancel=false;
            }catch(Exception error){status.Text=error is ArgumentException or InvalidOperationException?error.Message:"Saker couldn't confirm that this was saved. Close this editor and choose Retry saving in Reading List.";}
            finally{busy=false;dialog.IsPrimaryButtonEnabled=true;deferral.Complete();}
        };
        dialog.Closing+=(_,args)=>{if(busy && !closing && !windowCloseRequested)args.Cancel=true;};
        await ShowAppDialogAsync(dialog);
    }

    private async void ShowReadingList()
    {
        if(profile is not {} owner || closing)return;
        while(!closing && ReferenceEquals(profile,owner)){
            var query=new TextBox{PlaceholderText="Search Reading List"};
            var filter=new ComboBox{Header="Show",ItemsSource=new[]{"All entries","Unread","Read","Status unknown"},SelectedIndex=0,HorizontalAlignment=HorizontalAlignment.Stretch};
            var list=new ListView{MaxHeight=340,SelectionMode=ListViewSelectionMode.Single};var status=Label("");
            var body=Form();body.Children.Add(query);body.Children.Add(filter);body.Children.Add(list);
            var actions=new StackPanel{Orientation=Orientation.Horizontal,Spacing=8};
            var read=new Button{Content="Mark read",IsEnabled=false};var unread=new Button{Content="Mark unread",IsEnabled=false};var edit=new Button{Content="Edit",IsEnabled=false};var remove=new Button{Content="Delete",IsEnabled=false};
            actions.Children.Add(read);actions.Children.Add(unread);actions.Children.Add(edit);actions.Children.Add(remove);body.Children.Add(actions);
            var retry=new Button{Content="Retry saving",Visibility=owner.LastWriteError==null?Visibility.Collapsed:Visibility.Visible};body.Children.Add(retry);body.Children.Add(status);
            body.Children.Add(Label("Opening an entry loads its website, because Saker doesn't keep offline copies. Imported entries show as unknown if the export didn't say whether you'd read them."));
            var dialog=new ContentDialog{Title="Reading List",Content=new ScrollViewer{Content=body,MaxHeight=550},PrimaryButtonText="Open selected",CloseButtonText="Close",IsPrimaryButtonEnabled=false};
            string? next=null;ReadingListRecord? chosen=null;bool busy=false;
            ReadingListRecord? Selected()=>(list.SelectedItem as ListViewItem)?.Tag as ReadingListRecord;
            void Selection(){var value=Selected();dialog.IsPrimaryButtonEnabled=!busy&&value!=null;read.IsEnabled=!busy&&value!=null&&value.IsRead!=true;unread.IsEnabled=!busy&&value!=null&&value.IsRead!=false;edit.IsEnabled=remove.IsEnabled=!busy&&value!=null;retry.Visibility=owner.LastWriteError==null?Visibility.Collapsed:Visibility.Visible;retry.IsEnabled=!busy;}
            void Refresh(){
                var selected=Selected()?.Id;list.Items.Clear();var values=owner.QueryReadingList(query.Text).Where(value=>filter.SelectedIndex switch{1=>value.IsRead==false,2=>value.IsRead==true,3=>value.IsRead==null,_=>true}).ToArray();
                foreach(var value in values.Take(200)){
                    var state=value.IsRead switch{true=>"Read",false=>"Unread",_=>"Status unknown"};
                    var date=value.AddedUtc is {} added?" · added "+added.ToLocalTime().ToString("d"):"";
                    var row=new ListViewItem{Tag=value,Content=new TextBlock{Text=$"{value.Title}\n{value.Url}\n{state}{date}",TextWrapping=TextWrapping.Wrap,MaxWidth=570}};list.Items.Add(row);if(value.Id==selected)list.SelectedItem=row;
                }
                status.Text=$"{values.Length:N0} matching entries; showing up to 200.";Selection();
            }
            async Task Change(Action change){
                if(busy || closing || !ReferenceEquals(profile,owner))return;busy=true;Selection();
                try{change();await owner.FlushAsync();if(!closing){Refresh();status.Text="Reading List saved.";}}
                catch(Exception error){if(!closing)status.Text=error is ArgumentException or InvalidOperationException?error.Message:"Saker couldn't confirm that this was saved. Choose Retry saving before you close.";}
                finally{busy=false;if(!closing)Selection();}
            }
            query.TextChanged+=(_,_)=>Refresh();filter.SelectionChanged+=(_,_)=>Refresh();list.SelectionChanged+=(_,_)=>Selection();
            read.Click+=async(_,_)=>{if(Selected() is {} value)await Change(()=>owner.SetReadingListRead(value.Id,true));};
            unread.Click+=async(_,_)=>{if(Selected() is {} value)await Change(()=>owner.SetReadingListRead(value.Id,false));};
            retry.Click+=async(_,_)=>await Change(()=>{});
            edit.Click+=(_,_)=>{if(!busy && Selected() is {} value){chosen=value;next="edit";dialog.Hide();}};
            remove.Click+=(_,_)=>{if(!busy && Selected() is {} value){chosen=value;next="delete";dialog.Hide();}};
            dialog.Closing+=(_,args)=>{if(busy && !closing && !windowCloseRequested)args.Cancel=true;};Refresh();
            var result=await ShowAppDialogAsync(dialog);if(closing || !ReferenceEquals(profile,owner))return;
            if(result==ContentDialogResult.Primary && Selected() is {} opened){if(owner.ReadingList.Any(value=>value.Id==opened.Id))AddTab(opened.Url);return;}
            if(chosen==null || next==null)return;
            if(next=="edit")await EditReadingListEntryAsync(owner,chosen,chosen.Title,chosen.Url);
            else{
                var confirm=new ContentDialog{Title="Delete Reading List entry?",Content=chosen.Title+"\n"+chosen.Url,PrimaryButtonText="Delete",CloseButtonText="Cancel",DefaultButton=ContentDialogButton.Close};
                if(await ShowAppDialogAsync(confirm)==ContentDialogResult.Primary && !closing && ReferenceEquals(profile,owner)){
                    try{owner.RemoveReadingList(chosen.Id);await owner.FlushAsync();}
                    catch{StatusText.Text="Saker couldn't confirm that your Reading List was saved. Open Reading List and choose Retry saving.";}
                }
            }
        }
    }
}
