using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;

namespace SakerBrowser;

public sealed partial class MainWindow
{
    private bool profileManagerBusy,profileManagerCommitting;
    private bool ProfileManagerCommitting=>profileManagerCommitting;

    private async void ShowProfileManager()
    {
        if(profile is not {} owner || closing || windowCloseRequested || appDialogActive || profileManagerBusy || firstLaunchSetupBusy)return;
        profileManagerBusy=true;string? switchTo=null;
        try{
            var catalog=await BrowserProfileCatalog.OpenAsync(owner.DirectoryPath);
            if(closing || windowCloseRequested || !ReferenceEquals(profile,owner))return;
            var body=new StackPanel{Spacing=14,MinWidth=Math.Max(260,Math.Min(440,RootGrid.ActualWidth-120)),MaxWidth=620};
            body.Children.Add(Label("Keep separate spaces for work, personal browsing or a fresh start. Each profile has its own browsing data, settings and extensions."));
            var entries=new ListView{SelectionMode=ListViewSelectionMode.Single,MaxHeight=270};AutomationProperties.SetName(entries,"Browser profiles");body.Children.Add(entries);
            var name=new TextBox{Header="Current profile name",Text=catalog.CurrentEntry.Name,MaxLength=64};body.Children.Add(name);
            var rename=new Button{Content="Save profile name",HorizontalAlignment=HorizontalAlignment.Left};body.Children.Add(rename);
            var newName=new TextBox{Header="Create a profile",PlaceholderText="New profile name",MaxLength=64};body.Children.Add(newName);
            var create=new Button{Content="Create profile",HorizontalAlignment=HorizontalAlignment.Left};body.Children.Add(create);
            var status=Label("");AutomationProperties.SetLiveSetting(status,AutomationLiveSetting.Polite);body.Children.Add(status);
            body.Children.Add(Label("Switching saves this profile and restarts the browser. Open pages still get their normal unsaved-changes checks. Your current profile is kept."));
            var dialog=new ContentDialog{Title="Profiles",Content=new ScrollViewer{Content=body,MaxHeight=Math.Max(240,RootGrid.ActualHeight-230),HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled},PrimaryButtonText="Switch to selected",CloseButtonText="Close",DefaultButton=ContentDialogButton.Close};
            void Refresh(string? selected=null){
                entries.Items.Clear();foreach(var entry in catalog.Entries){
                    var item=new ListViewItem{Tag=entry.Id,Content=SetupChoiceContent(entry.Name,entry.IsCurrent?"Current profile":entry.IsDefault?"First profile":"Separate profile"),MinHeight=64,Padding=new Thickness(12,8,12,8),HorizontalContentAlignment=HorizontalAlignment.Stretch};
                    entries.Items.Add(item);if(entry.Id==(selected??catalog.CurrentEntry.Id))entries.SelectedItem=item;
                }
                dialog.IsPrimaryButtonEnabled=!profileManagerCommitting && entries.SelectedItem is ListViewItem{Tag:string id} && id!=catalog.CurrentEntry.Id;
            }
            void Enable(bool enabled){entries.IsEnabled=name.IsEnabled=rename.IsEnabled=newName.IsEnabled=create.IsEnabled=enabled;dialog.IsPrimaryButtonEnabled=enabled && entries.SelectedItem is ListViewItem{Tag:string id} && id!=catalog.CurrentEntry.Id;}
            async Task Commit(Func<Task> operation)
            {
                if(profileManagerCommitting || closing || windowCloseRequested || !ReferenceEquals(profile,owner))return;
                profileManagerCommitting=true;Enable(false);
                try{await operation();}
                catch(Exception error){Log.Write("Profile manager: "+error.GetType().Name);if(!closing)status.Text=error.Message;}
                finally{profileManagerCommitting=false;if(!closing && ReferenceEquals(profile,owner))Enable(true);}
            }
            entries.SelectionChanged+=(_,_)=>dialog.IsPrimaryButtonEnabled=!profileManagerCommitting && entries.SelectedItem is ListViewItem{Tag:string id} && id!=catalog.CurrentEntry.Id;
            rename.Click+=async(_,_)=>await Commit(async()=>{await catalog.RenameCurrentAsync(name.Text);if(!closing && ReferenceEquals(profile,owner)){name.Text=catalog.CurrentEntry.Name;Refresh();status.Text="Profile name saved.";}});
            create.Click+=async(_,_)=>await Commit(async()=>{var added=await catalog.CreateAsync(newName.Text);if(!closing && ReferenceEquals(profile,owner)){newName.Text="";Refresh(added.Id);status.Text="Profile created. Choose Switch to selected to open it.";}});
            dialog.PrimaryButtonClick+=(_,args)=>{if(profileManagerCommitting || entries.SelectedItem is not ListViewItem{Tag:string id} || id==catalog.CurrentEntry.Id){args.Cancel=true;return;}switchTo=id;};
            dialog.Closing+=(_,args)=>{if(profileManagerCommitting && !closing)args.Cancel=true;};
            Refresh();await ShowAppDialogAsync(dialog);
        }catch(Exception error){Log.Write("Profiles UI: "+error.GetType().Name);if(!closing)StatusText.Text="Profiles could not be opened. "+error.Message;}
        finally{profileManagerBusy=false;profileManagerCommitting=false;}
        await SyncProfileRenamedAsync();
        if(switchTo!=null && !closing && !windowCloseRequested && ReferenceEquals(profile,owner))RequestProfileSwitch(switchTo);
    }
}
