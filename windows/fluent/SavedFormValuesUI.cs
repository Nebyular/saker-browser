using System.Security.Cryptography;
using System.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace SakerBrowser;

// Consent belongs to the exact selected metadata and native field instances.
// Neither identical display hints nor a later record with equal values can
// inherit the user's one-use choice after an asynchronous selection change.
internal sealed class FormValueUiConsent
{
    private object? saved,field;
    private string? origin,fieldId;
    internal void Reset(){saved=field=null;origin=fieldId=null;}
    internal void Grant(object saved,object field,string origin,string fieldId)
    {this.saved=saved;this.field=field;this.origin=origin;this.fieldId=fieldId;}
    internal bool Matches(object saved,object field,string origin,string fieldId)=>ReferenceEquals(this.saved,saved) && ReferenceEquals(this.field,field) && this.origin==origin && this.fieldId==fieldId;
}

internal static class FormValueUiRules
{
    private static readonly UTF8Encoding Utf8=new(false,true);
    internal static bool CurrentRow<T>(object expected,object current,T row,IEnumerable<T> rows) where T:class
        =>ReferenceEquals(expected,current) && rows.Any(candidate=>ReferenceEquals(candidate,row));
    internal static string FieldLabel(string type,string name,string id,int number)
    {
        static string Hint(string value)=>new(value.Where(character=>!char.IsControl(character)).Take(128).ToArray());
        var hint=Hint(name);if(hint.Length==0)hint=Hint(id);if(hint.Length==0)hint="Unnamed field";
        return $"{(type=="search"?"Search":"Text")} field {number} · {hint}";
    }
    internal static string? FillValueProblem(ReadOnlySpan<byte> value,int maximum)
    {
        if(value.Length>16384 || value.Contains((byte)0))return "This value can't be filled, so nothing was changed.";
        if(value.Contains((byte)'\r') || value.Contains((byte)'\n'))return "This value has more than one line, and Saker only fills one-line fields. Nothing was changed.";
        try{var characters=Utf8.GetCharCount(value);if(maximum>=0 && characters>maximum)return "This value is too long for the field, so nothing was changed.";}
        catch(DecoderFallbackException){return "This value can't be filled, so nothing was changed.";}
        return null;
    }
    internal const string Unconfirmed="Saker couldn't confirm that the field was filled. Check the page before you try again, because the value may already be there.";
    internal static string FillOutcome(string status)=>status switch {
        "Changed"=>"Filled. Check the field before you submit the form.",
        "NoChange"=>"The field already has this value.",
        "Refused"=>"The field or the saved value has changed, so nothing was filled. Choose the field again.",
        "Expired"=>"That took longer than 30 seconds. Choose the field again.",
        _=>Unconfirmed};
}

public sealed partial class MainWindow
{
    private void MenuSavedFormValues(object sender,RoutedEventArgs args)=>MenuAction(ShowSavedFormValues);
    private void MenuFillFormValue(object sender,RoutedEventArgs args)=>MenuAction(FillSavedFormValue);
    private bool CanManageSavedFormValues=>profile!=null && !closing && !windowCloseRequested;
    private bool CanFillSavedFormValue=>CanManageSavedFormValues && HasLivePageForCommands && !appDialogActive && !FileExchangeOverlayActive && activeScriptRequest==null
        && SelectedTab is {IsExtensionHost:false,Loading:false,CloseNegotiationPending:false,ResourceDiscardPending:false} tab
        && Uri.TryCreate(tab.Committed,UriKind.Absolute,out var uri) && uri.Scheme=="https";

    private async void ShowSavedFormValues()
    {
        if(profile is not {} owner || !CanManageSavedFormValues)return;var notice="";
        while(!closing && !windowCloseRequested && ReferenceEquals(profile,owner)){
            var before=owner.SecureDataSnapshot;var search=new TextBox{PlaceholderText="Search field names and sites"};
            var list=new ListView{MaxHeight=300,SelectionMode=ListViewSelectionMode.Single};var status=Label(notice);
            var actions=new StackPanel{Orientation=Orientation.Horizontal,Spacing=8};
            var add=new Button{Content="Add"};var edit=new Button{Content="Edit selected",IsEnabled=false};var remove=new Button{Content="Delete selected",IsEnabled=false};
            var retry=new Button{Content="Retry saving",Visibility=owner.LastWriteError==null?Visibility.Collapsed:Visibility.Visible};
            actions.Children.Add(add);actions.Children.Add(edit);actions.Children.Add(remove);actions.Children.Add(retry);
            var body=Form();body.Children.Add(search);body.Children.Add(list);body.Children.Add(actions);body.Children.Add(status);
            body.Children.Add(Label("Values are encrypted for your Windows account. Saker shows a value only when you open its entry to edit it, fills one only when you ask, and never submits the form."));
            var dialog=new ContentDialog{Title="Saved form values",Content=body,CloseButtonText="Close"};string? action=null;VaultFormValueMetadata? selected=null;
            void Refresh(){
                list.Items.Clear();var matches=before.FormValues.Where(value=>value.FieldKey.Contains(search.Text,StringComparison.OrdinalIgnoreCase)||(value.Origin??"Origin unknown").Contains(search.Text,StringComparison.OrdinalIgnoreCase)).ToArray();
                foreach(var value in matches.Take(200))list.Items.Add(new ListViewItem{Tag=value,Content=value.FieldKey+"\n"+(value.Origin??"Origin unknown")});
                edit.IsEnabled=remove.IsEnabled=false;status.Text=(notice==""?"":notice+"\n")+$"{before.FormValues.Count:N0} saved entries; {matches.Length:N0} matches. Showing up to 200.";
            }
            void Choose(string choice){selected=(list.SelectedItem as ListViewItem)?.Tag as VaultFormValueMetadata;if(choice is not ("add" or "retry") && selected==null)return;action=choice;dialog.Hide();}
            search.TextChanged+=(_,_)=>Refresh();list.SelectionChanged+=(_,_)=>edit.IsEnabled=remove.IsEnabled=list.SelectedItem!=null;
            add.Click+=(_,_)=>Choose("add");edit.Click+=(_,_)=>Choose("edit");remove.Click+=(_,_)=>Choose("delete");retry.Click+=(_,_)=>Choose("retry");Refresh();
            await ShowAppDialogAsync(dialog);if(action==null || closing || windowCloseRequested || !ReferenceEquals(profile,owner))return;notice="";
            try{
                // Retry only flushes the published snapshot; it never reapplies
                // an edit after an unconfirmed disk write or a concurrent change.
                if(action=="retry"){await owner.FlushAsync();notice="Form values saved.";continue;}
                if(!ReferenceEquals(before,owner.SecureDataSnapshot))throw new InvalidOperationException("Saved data changed. Choose the entry again.");
                if(action=="delete"){
                    if(selected==null || !FormValueUiRules.CurrentRow(before,owner.SecureDataSnapshot,selected,before.FormValues))throw new InvalidOperationException("Choose an existing saved entry.");
                    if(await ShowAppDialogAsync(new ContentDialog{Title="Delete saved form value?",Content=selected.FieldKey+"\nThis also deletes the older encrypted recovery copy. Other entries stay in this profile.",PrimaryButtonText="Delete",CloseButtonText="Cancel",DefaultButton=ContentDialogButton.Close})!=ContentDialogResult.Primary)continue;
                    if(closing || !ReferenceEquals(profile,owner))return;
                    var prepared=await before.PrepareRemoveAsync(VaultRecordKind.FormValue,selected.Id);
                    if(closing || !ReferenceEquals(profile,owner))return;await owner.CommitSecureDataAsync(before,prepared);notice="Saved form value deleted.";
                }else if(await EditSavedFormValueAsync(owner,before,action=="edit"?selected:null))notice="Saved form value updated.";
            }catch(Exception error){notice=error is InvalidOperationException or ArgumentException or VaultDataException?error.Message:"Saker couldn't confirm that this was saved. Choose Retry saving.";}
        }
    }

    private async Task<bool> EditSavedFormValueAsync(ProfileStore owner,WindowsDataVault before,VaultFormValueMetadata? entry)
    {
        byte[]? original=null;var fieldKey=new TextBox{Header="Field name",MaxLength=512,Text=entry?.FieldKey??""};
        var origin=new TextBox{Header="Origin (optional)",PlaceholderText="https://example.com, with no slash at the end",MaxLength=32768,Text=entry?.Origin??"",IsSpellCheckEnabled=false,IsTextPredictionEnabled=false};
        var value=new TextBox{Header="Saved value",AcceptsReturn=true,MaxLength=16384,MaxHeight=160,IsSpellCheckEnabled=false,IsTextPredictionEnabled=false,IsEnabled=entry==null};
        // Keeping the existing bytes is explicit: a XAML newline conversion
        // must not rewrite CR/LF in a metadata-only edit of a saved value.
        var replace=new CheckBox{Content="Replace the saved value",IsChecked=entry==null,Visibility=entry==null?Visibility.Collapsed:Visibility.Visible};
        replace.Checked+=(_,_)=>value.IsEnabled=true;replace.Unchecked+=(_,_)=>value.IsEnabled=false;
        var body=Form();body.Children.Add(fieldKey);body.Children.Add(origin);body.Children.Add(Label("Leave the site empty only if you don't know where the value came from. That doesn't let Saker fill it on other sites."));body.Children.Add(replace);body.Children.Add(value);
        if(entry!=null)body.Children.Add(Label("Source created: "+(entry.SourceCreatedUtc?.ToString("u")??"Unknown")+"\nSource last used: "+(entry.SourceLastUsedUtc?.ToString("u")??"Unknown")+"\nSource use count: "+(entry.UseCount?.ToString()??"Unknown")+"\nSource: "+(entry.SourceProvenance??"Unknown")));
        body.Children.Add(Label("A value can be empty or have several lines, up to 16 KiB of text. Saker can only fill one-line fields, so it can't fill in values with several lines."));
        var status=Label("");body.Children.Add(status);bool busy=false,saved=false;
        var dialog=new ContentDialog{Title=entry==null?"Add saved form value":"Edit saved form value",Content=new ScrollViewer{Content=body,MaxHeight=540},PrimaryButtonText="Save",CloseButtonText="Cancel",DefaultButton=ContentDialogButton.Close};
        try{
            if(entry!=null){
                if(!FormValueUiRules.CurrentRow(before,owner.SecureDataSnapshot,entry,before.FormValues))throw new InvalidOperationException("Saved data changed. Reopen the entry.");
                using var lease=await before.ReadFormValueAsync(entry.Id);original=lease.ValueUtf8.ToArray();value.Text=Encoding.UTF8.GetString(original);
            }
            if(closing || !ReferenceEquals(profile,owner))return false;
            if(!ReferenceEquals(before,owner.SecureDataSnapshot))throw new InvalidOperationException("Saved data changed. Reopen the entry.");
            dialog.PrimaryButtonClick+=async(_,args)=>{
                args.Cancel=true;if(busy)return;var deferral=args.GetDeferral();busy=true;dialog.IsPrimaryButtonEnabled=false;byte[]? replacement=null;
                try{
                    if(closing || !ReferenceEquals(profile,owner))return;
                    if(!ReferenceEquals(before,owner.SecureDataSnapshot))throw new InvalidOperationException("Saved data changed. Reopen the entry.");
                    if(entry==null || replace.IsChecked==true)replacement=new UTF8Encoding(false,true).GetBytes(value.Text);
                    using var input=new VaultFormValueInput(fieldKey.Text,replacement??original??Array.Empty<byte>(),origin.Text.Length==0?null:origin.Text,entry?.SourceCreatedUtc,entry?.SourceLastUsedUtc,entry?.UseCount,entry?.SourceProvenance,entry?.CreatedUtc,entry?.ModifiedUtc);
                    var prepared=await before.PrepareFormValueUpsertAsync(input,entry?.Id);
                    if(closing || !ReferenceEquals(profile,owner))return;
                    await owner.CommitSecureDataAsync(before,prepared);saved=true;args.Cancel=false;
                }catch(VaultDuplicateKeyException){status.Text="You've already saved this value. Choose it in the list to edit it.";}
                catch(Exception error){status.Text=error is InvalidOperationException or ArgumentException or VaultDataException?error.Message:"Saker couldn't confirm that this was saved. Close this editor and choose Retry saving in Saved form values.";}
                finally{if(replacement!=null)CryptographicOperations.ZeroMemory(replacement);busy=false;dialog.IsPrimaryButtonEnabled=true;deferral.Complete();}
            };
            dialog.Closing+=(_,args)=>{if(busy)args.Cancel=true;};await ShowAppDialogAsync(dialog);return saved;
        }finally{value.Text="";fieldKey.Text=origin.Text="";if(original!=null)CryptographicOperations.ZeroMemory(original);}
    }

    private async void FillSavedFormValue()
    {
        if(profile is not {} owner || host is not {} engine || SelectedTab is not {} tab || !CanFillSavedFormValue)return;
        BrowserFormValueProbe? probe=null;var fillStarted=false;
        try{
            probe=await engine.ProbeFormValuesAsync(tab);
            if(closing || !ReferenceEquals(profile,owner) || host!=engine || SelectedTab!=tab)return;
            if(!FormValueSelectionPolicy.TryGetCurrentOrigin(probe.Binding,out var currentOrigin) || currentOrigin==null)throw new InvalidOperationException("The current page origin is unavailable.");
            var before=owner.SecureDataSnapshot;
            var search=new TextBox{PlaceholderText="Search saved field names and sites"};
            var values=new ListView{Header="Saved entry",MaxHeight=180,SelectionMode=ListViewSelectionMode.Single};
            void PopulateSaved(){values.Items.Clear();foreach(var row in before.FormValues.Where(row=>row.FieldKey.Contains(search.Text,StringComparison.OrdinalIgnoreCase)||(row.Origin??"Origin unknown").Contains(search.Text,StringComparison.OrdinalIgnoreCase)).Take(200))values.Items.Add(new ListViewItem{Tag=row,Content=row.FieldKey+"\n"+(row.Origin??"Origin unknown")});}
            var fields=new ListView{Header="Current field",MaxHeight=160,SelectionMode=ListViewSelectionMode.Single};
            foreach(var (field,index) in probe.Fields.Select((field,index)=>(field,index)))fields.Items.Add(new ListViewItem{Tag=field,Content=FormValueUiRules.FieldLabel(field.Type,field.NameHint,field.IdHint,index+1)});
            var replace=new CheckBox{Content="Replace text already entered in this field",IsChecked=false};
            var unknown=new CheckBox{Content="Saker doesn't know which site this value came from. Use it once in the selected field on "+currentOrigin,IsChecked=false,IsEnabled=false};
            var consent=new FormValueUiConsent();var status=Label("");var body=Form();body.Children.Add(Label("Destination: "+currentOrigin+"\nChoose a saved value and a text or search field on this page. The page chooses the field names, so they may be misleading. Saker doesn't submit the form for you."));body.Children.Add(search);body.Children.Add(values);body.Children.Add(fields);body.Children.Add(replace);body.Children.Add(unknown);body.Children.Add(status);
            var dialog=new ContentDialog{Title="Fill saved form value",Content=new ScrollViewer{Content=body,MaxHeight=640},PrimaryButtonText="Fill selected",CloseButtonText="Cancel",DefaultButton=ContentDialogButton.Close,IsPrimaryButtonEnabled=false};
            VaultFormValueMetadata? SelectedValue()=>(values.SelectedItem as ListViewItem)?.Tag as VaultFormValueMetadata;
            FormValueFieldMetadata? SelectedField()=>(fields.SelectedItem as ListViewItem)?.Tag as FormValueFieldMetadata;
            FormValueFillIntent Intent(VaultFormValueMetadata row,FormValueFieldMetadata field){var allowed=unknown.IsChecked==true && consent.Matches(row,field,currentOrigin,field.FieldId);return new(true,replace.IsChecked==true,allowed?currentOrigin:null,allowed?field.FieldId:null);}
            void Refresh(){
                var row=SelectedValue();var field=SelectedField();unknown.Visibility=row is {Origin:null}?Visibility.Visible:Visibility.Collapsed;unknown.IsEnabled=row is {Origin:null} && field!=null;
                dialog.IsPrimaryButtonEnabled=false;
                if(row==null || field==null){status.Text=before.FormValues.Count==0?"No saved form values yet. Add an entry in Saved form values.":probe.Fields.Count==0?"This page has no fields Saker can fill.":"Choose a saved value and a field. Showing up to 200 saved values.";return;}
                var decision=FormValueSelectionPolicy.Evaluate(new(row.Id,row.Origin),probe.Binding,field,Intent(row,field));dialog.IsPrimaryButtonEnabled=decision.Allowed;
                status.Text=decision.Reason switch {
                    FormValueFillReason.Allowed=>"Ready for the selected field on "+currentOrigin+". You have 30 seconds to fill it.",
                    FormValueFillReason.OriginMismatch=>"This value was saved for another site.",
                    FormValueFillReason.UnknownOriginRequiresConsent=>"Saker doesn't know which site this value came from. Confirm that you want to use it once in this field.",
                    FormValueFillReason.ExistingValueRequiresConsent=>"This field already has text. To fill it, first turn on Replace text already entered in this field.",
                    _=>"Saker can't fill this page or field. Close this list and choose the field again."};
            }
            void ChangedSelection(){unknown.IsChecked=false;consent.Reset();Refresh();}
            values.SelectionChanged+=(_,_)=>ChangedSelection();fields.SelectionChanged+=(_,_)=>ChangedSelection();
            search.TextChanged+=(_,_)=>{PopulateSaved();ChangedSelection();};PopulateSaved();
            unknown.Checked+=(_,_)=>{if(SelectedValue() is {} row && SelectedField() is {} field)consent.Grant(row,field,currentOrigin,field.FieldId);Refresh();};
            unknown.Unchecked+=(_,_)=>{consent.Reset();Refresh();};replace.Checked+=(_,_)=>Refresh();replace.Unchecked+=(_,_)=>Refresh();Refresh();
            if(await ShowAppDialogAsync(dialog)!=ContentDialogResult.Primary || SelectedValue() is not {} selected || SelectedField() is not {} chosen)return;
            var intent=Intent(selected,chosen);
            if(!FormValueSelectionPolicy.Evaluate(new(selected.Id,selected.Origin),probe.Binding,chosen,intent).Allowed){StatusText.Text="Saker can't fill this field with this value, so nothing was changed.";return;}
            void RequireCurrent(){if(closing || !ReferenceEquals(profile,owner) || host!=engine || SelectedTab!=tab || !FormValueUiRules.CurrentRow(before,owner.SecureDataSnapshot,selected,before.FormValues))throw new InvalidOperationException("The page or saved data changed. Choose the entry and field again.");}
            RequireCurrent();Task<FormValueFillResult> pending;
            using(var lease=await before.ReadFormValueAsync(selected.Id)){
                RequireCurrent();var problem=FormValueUiRules.FillValueProblem(lease.ValueUtf8,chosen.MaxLength);
                if(problem!=null){StatusText.Text=problem;return;}
                fillStarted=true;
                pending=engine.FillFormValueAsync(probe,chosen,new(selected.Id,selected.Origin),lease.ValueUtf8,intent);
            } // Encoding copied synchronously; clear the lease before reply await.
            var result=await pending;if(!closing)StatusText.Text=FormValueUiRules.FillOutcome(result.Status.ToString());
        }catch(Exception error){if(!closing)StatusText.Text=fillStarted?FormValueUiRules.Unconfirmed:error is InvalidOperationException?error.Message:"Saker couldn't read this saved value. Try again.";}
        finally{if(probe!=null)try{engine.CancelFormValueProbe(probe);}catch(Exception error){Log.Write("Saved-value probe cancellation: "+error.GetType().Name);}}
    }
}
