using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace SakerBrowser;

public sealed partial class MainWindow
{
    private sealed record SearchProviderChoice(string Provider,Guid? Id,string Label)
    {public override string ToString()=>Label;}

    // Separate native dialog after Settings closes: there is one XAML overlay
    // owner. Inspection never navigates/fetches a template or source citation.
    private async Task ShowSearchEnginesAsync(ProfileStore owner)
    {
        if(closing||!ReferenceEquals(profile,owner))return;
        var reviewedEngines=owner.SearchEngines;var reviewedSettings=owner.Settings;
        var body=Form();body.Children.Add(Label("These search engines came from another browser, and Saker can't check that they weren't changed there. To use one, choose it in Settings. Its address may contain personal details, such as an account token. Keywords are shown for reference and don't work in the address bar."));
        var list=new ComboBox{Header="Inspect custom engine",HorizontalAlignment=HorizontalAlignment.Stretch};
        var details=new TextBlock{TextWrapping=TextWrapping.Wrap,IsTextSelectionEnabled=true};
        var advancedText=new TextBlock{TextWrapping=TextWrapping.Wrap,IsTextSelectionEnabled=true};
        var advanced=new Expander{Header="Advanced provenance",IsExpanded=false,HorizontalAlignment=HorizontalAlignment.Stretch,Content=new ScrollViewer{Content=advancedText,MaxHeight=220,HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled}};
        var reset=new CheckBox{Content="If I remove the search engine I'm using, set the search provider to None",IsChecked=false,Visibility=Visibility.Collapsed};
        var remove=new Button{Content="Remove this engine",IsEnabled=false};var retry=new Button{Content="Retry saving",Visibility=Visibility.Collapsed};var status=Label("");
        body.Children.Add(list);body.Children.Add(new ScrollViewer{Content=details,MaxHeight=240,HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled});body.Children.Add(advanced);body.Children.Add(reset);body.Children.Add(remove);body.Children.Add(retry);body.Children.Add(status);
        var dialog=new ContentDialog{Title="Custom search engines",Content=body,CloseButtonText="Close",DefaultButton=ContentDialogButton.Close};
        bool busy=false,unsaved=false;
        bool Alive()=>!closing&&ReferenceEquals(profile,owner)&&ReferenceEquals(appDialog,dialog);
        void Buttons(){list.IsEnabled=!busy&&!unsaved;reset.IsEnabled=!busy&&!unsaved;remove.IsEnabled=!busy&&!unsaved&&list.SelectedItem is ComboBoxItem{Tag:CustomSearchEngineRecord r}&&(reviewedSettings.CustomSearchEngineId!=r.Id||reset.IsChecked==true);retry.Visibility=unsaved?Visibility.Visible:Visibility.Collapsed;retry.IsEnabled=!busy;}
        void Inspect(){
            reset.IsChecked=false;
            advanced.IsExpanded=false;
            if(list.SelectedItem is not ComboBoxItem{Tag:CustomSearchEngineRecord r}){details.Text="No custom search engines. To add some, close Chrome or Edge, then choose its Web Data file in Import browser data.";advanced.Visibility=Visibility.Collapsed;reset.Visibility=Visibility.Collapsed;Buttons();return;}
            details.Text=r.Definition.Name+"\nKeyword: "+r.Definition.Keyword+"\nAuthority: "+SearchTemplate.Authority(r.Definition.Template)+"\nHTTPS GET / UTF-8\nEndpoint: "+r.Definition.Template+"\nSource: unverified Chromium plaintext\nImported: "+r.ImportedUtc.ToString("u");
            advanced.Visibility=Visibility.Visible;
            advancedText.Text="Destination ID: "+r.Id+"\nDefinition SHA256: "+r.DefinitionSHA256+"\n\n"+string.Join("\n\n",r.Sources.Select(s=>$"{s.DeclaredBrowser}\n{s.FileName} / schema{s.SchemaVersion} / row{s.RowId}\nSource name: {s.SourceName}\nSource SHA256: {s.SHA256}\nSource bytes: {s.Bytes}; file identity: {s.FileIdentity}\nSource modified: {s.LastWriteUtc:u}\nCaptured: {s.CapturedUtc:u}\nClosed WAL-header normalization: {s.ClosedWalHeaderNormalized}\nChromium source revision: {s.ChromiumRevision}\nIntegrity: {s.Integrity}"));
            reset.Visibility=reviewedSettings.CustomSearchEngineId==r.Id?Visibility.Visible:Visibility.Collapsed;Buttons();
        }
        void Refresh(){reviewedEngines=owner.SearchEngines;reviewedSettings=owner.Settings;list.Items.Clear();foreach(var r in reviewedEngines.Records)list.Items.Add(new ComboBoxItem{Content=r.Definition.Name+" — "+SearchTemplate.Authority(r.Definition.Template),Tag=r});if(list.Items.Count>0)list.SelectedIndex=0;else Inspect();}
        list.SelectionChanged+=(_,_)=>Inspect();reset.Checked+=(_,_)=>Buttons();reset.Unchecked+=(_,_)=>Buttons();
        dialog.Closing+=(_,e)=>{if(busy&&!closing&&!windowCloseRequested)e.Cancel=true;};
        remove.Click+=async(_,_)=>{
            if(busy||unsaved||list.SelectedItem is not ComboBoxItem{Tag:CustomSearchEngineRecord r})return;
            busy=true;Buttons();bool committed=false;
            try{
                if(!Alive())return;owner.RemoveSearchEngine(r.Id,reviewedEngines,reviewedSettings,reset.IsChecked==true);committed=true;unsaved=true;status.Text="Removed from this profile; saving…";await owner.FlushAsync();
                if(Alive()){unsaved=false;Refresh();status.Text="Removed and saved. The file it was imported from isn't changed.";}
            }catch(Exception e){if(Alive())status.Text=(committed?"Removed, but this couldn't be saved. Try saving again. ":"")+e.Message;}
            finally{if(Alive()){busy=false;Buttons();}}
        };
        retry.Click+=async(_,_)=>{
            if(busy||!unsaved)return;busy=true;Buttons();
            try{await owner.FlushAsync();if(Alive()){unsaved=false;Refresh();status.Text="Removal saved.";}}
            catch(Exception e){if(Alive())status.Text="Removed, but this still couldn't be saved: "+e.Message;}
            finally{if(Alive()){busy=false;Buttons();}}
        };
        Refresh();await ShowAppDialogAsync(dialog);
    }
}
