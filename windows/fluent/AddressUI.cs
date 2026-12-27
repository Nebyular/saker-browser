using System.Security.Cryptography;
using System.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace SakerBrowser;

public sealed partial class MainWindow
{
    private void MenuSavedAddresses(object sender,RoutedEventArgs args)=>MenuAction(ShowSavedAddresses);
    private async void ShowSavedAddresses()
    {
        if(profile is not {} owner || closing)return;var notice="";
        while(!closing && ReferenceEquals(profile,owner)){
            var before=owner.SecureDataSnapshot;var search=new TextBox{PlaceholderText="Search saved names and source formats"};var list=new ListView{MaxHeight=300};var body=Form();body.Children.Add(search);body.Children.Add(list);
            var actions=new StackPanel{Orientation=Orientation.Horizontal,Spacing=8};var add=new Button{Content="Add"};var edit=new Button{Content="View or edit",IsEnabled=false};var remove=new Button{Content="Delete",IsEnabled=false};var retry=new Button{Content="Retry saving",Visibility=owner.LastWriteError==null?Visibility.Collapsed:Visibility.Visible};
            actions.Children.Add(add);actions.Children.Add(edit);actions.Children.Add(remove);actions.Children.Add(retry);body.Children.Add(actions);var status=Label(notice);body.Children.Add(status);body.Children.Add(Label("Contact details are encrypted for your Windows account. Choose an entry to view or edit it. Saker can't fill in addresses for you yet."));
            var dialog=new ContentDialog{Title="Saved addresses and contacts",Content=new ScrollViewer{Content=body,MaxHeight=520},CloseButtonText="Close"};string? action=null;VaultAddressMetadata? selected=null;
            void Refresh(){list.Items.Clear();foreach(var value in before.Addresses.Where(value=>value.Label.Contains(search.Text,StringComparison.OrdinalIgnoreCase)||value.SourceFormat.Contains(search.Text,StringComparison.OrdinalIgnoreCase)).Take(200))list.Items.Add(new ListViewItem{Tag=value,Content=$"{value.Label}\n{value.SourceFormat} · saved {value.ModifiedUtc.ToLocalTime():g}"});edit.IsEnabled=remove.IsEnabled=false;status.Text=(notice==""?"":notice+"\n")+$"{before.Addresses.Count:N0} saved contacts; showing up to 200 matches.";}
            void Choose(string value){selected=(list.SelectedItem as ListViewItem)?.Tag as VaultAddressMetadata;if(value is not ("add" or "retry")&&selected==null)return;action=value;dialog.Hide();}
            search.TextChanged+=(_,_)=>Refresh();list.SelectionChanged+=(_,_)=>edit.IsEnabled=remove.IsEnabled=list.SelectedItem!=null;add.Click+=(_,_)=>Choose("add");edit.Click+=(_,_)=>Choose("edit");remove.Click+=(_,_)=>Choose("delete");retry.Click+=(_,_)=>Choose("retry");Refresh();
            await ShowAppDialogAsync(dialog);if(action==null||closing||!ReferenceEquals(profile,owner))return;notice="";
            try{
                if(action=="retry"){await owner.FlushAsync();notice="Contacts saved.";continue;}
                if(!ReferenceEquals(before,owner.SecureDataSnapshot))throw new InvalidOperationException("Saved data changed. Choose the entry again.");
                if(action=="delete"){
                    var confirm=new ContentDialog{Title="Delete saved contact?",Content=selected!.Label+"\nOther saved entries stay in this profile. Older encrypted recovery copies are deleted.",PrimaryButtonText="Delete",CloseButtonText="Cancel",DefaultButton=ContentDialogButton.Close};
                    if(await ShowAppDialogAsync(confirm)!=ContentDialogResult.Primary)continue;
                    if(closing||!ReferenceEquals(profile,owner))return;var prepared=await before.PrepareRemoveAsync(VaultRecordKind.Address,selected.Id);if(closing||!ReferenceEquals(profile,owner))return;await owner.CommitSecureDataAsync(before,prepared);notice="Contact deleted.";
                }else if(await EditSavedAddressAsync(owner,before,selected))notice="Contact saved.";
            }catch(Exception error){notice=error is InvalidOperationException or ArgumentException or VaultDataException?error.Message:"Saker couldn't confirm that this was saved. Open this list again and choose Retry saving.";}
        }
    }

    private sealed record AddressTextEditor(AddressPropertyView Property,int Component,int Item,TextBox Box,string Original,ChromiumAddressField? Chromium=null,CheckBox? EmptyChoice=null);
    private async Task<bool> EditSavedAddressAsync(ProfileStore owner,WindowsDataVault before,VaultAddressMetadata? entry)
    {
        AddressRecordReadLease? lease=null;var fields=new List<AddressTextEditor>();var label=new TextBox{Header="Name in saved contacts",Text=entry?.Label??"New contact",MaxLength=512};bool busy=false,saved=false;
        try{
            lease=entry==null?NewAddressTemplate():await before.ReadAddressAsync(entry.Id);
            if(closing||!ReferenceEquals(profile,owner))return false;if(!ReferenceEquals(before,owner.SecureDataSnapshot))throw new InvalidOperationException("Saved data changed. Reopen the contact.");
            var body=Form();body.Children.Add(label);int retained=0,number=0;
            foreach(var property in lease.Properties){
                number++;
                if(AddressChromiumSemantics.TryDescribe(lease.SourceFormat,property,out var chromium)){
                    if(fields.Count>=64){retained++;continue;}
                    AddField(property,-2,0,chromium!.Label+" · "+number,Encoding.UTF8.GetString(AddressChromiumSemantics.CanonicalUtf8(lease.SourceFormat,property)),chromium);continue;
                }
                if(property.Kind is AddressFieldKind.Unknown or AddressFieldKind.Photo or AddressFieldKind.Revision or AddressFieldKind.Identifier || fields.Count>=64){retained++;continue;}
                var title=AddressFieldTitle(property.Kind);if(title==null){retained++;continue;}
                if(property.ValueKind==AddressValueKind.Uri){AddField(property,-1,0,title+" · "+number,Encoding.UTF8.GetString(property.RawValue));continue;}
                if(property.ValueKind is not (AddressValueKind.Text or AddressValueKind.TextList or AddressValueKind.StructuredText)){retained++;continue;}
                for(var component=0;component<property.TextComponentCount;component++)for(var item=0;item<property.TextItemCount(component);item++){
                    if(fields.Count>=64){retained++;continue;}
                    var part=AddressComponentTitle(property.Kind,component,property.TextComponentCount);
                    AddField(property,component,item,title+" · "+number+(part==""?"":" · "+part)+(property.TextItemCount(component)>1?" · "+(item+1):""),Encoding.UTF8.GetString(property.TextUtf8(component,item)));
                }
            }
            void AddField(AddressPropertyView property,int component,int item,string header,string text,ChromiumAddressField? chromium=null){
                // Multiline mode must precede Text: a single-line assignment
                // discards later source lines before the editor is displayed.
                var box=new TextBox{Header=header,MaxLength=chromium==null?131072:32768,AcceptsReturn=true,TextWrapping=TextWrapping.Wrap,MaxHeight=100,IsSpellCheckEnabled=false,IsTextPredictionEnabled=false,Text=text};body.Children.Add(box);CheckBox? empty=null;
                if(chromium?.IsNull==true){empty=new CheckBox{Content="Save an empty value for this field",IsChecked=false};box.PlaceholderText="No value in the source";body.Children.Add(empty);var choice=empty;box.TextChanged+=(_,_)=>choice.Visibility=box.Text.Length==0?Visibility.Visible:Visibility.Collapsed;}
                fields.Add(new(property,component,item,box,text,chromium,empty));
            }
            if(fields.Any(value=>value.Chromium!=null))body.Children.Add(Label("Editing one field doesn't change the others. Saker keeps a record of where the contact was imported from, but doesn't check that its details are right."));
            body.Children.Add(Label(retained==0?"The contact's original fields and groups are kept when you edit it.":$"{retained:N0} other fields or values are kept as they are, including attachments and ones Saker doesn't support. Attachments aren't opened or downloaded."));var status=Label("");body.Children.Add(status);
            var dialog=new ContentDialog{Title=entry==null?"Add contact":"View or edit contact",Content=new ScrollViewer{Content=body,MaxHeight=480},PrimaryButtonText="Save",CloseButtonText="Cancel",DefaultButton=ContentDialogButton.Close};
            dialog.PrimaryButtonClick+=async(_,args)=>{
                args.Cancel=true;if(busy)return;var deferral=args.GetDeferral();busy=true;dialog.IsPrimaryButtonEnabled=false;label.IsEnabled=false;foreach(var field in fields){field.Box.IsEnabled=false;if(field.EmptyChoice!=null)field.EmptyChoice.IsEnabled=false;}
                try{
                    if(string.IsNullOrWhiteSpace(label.Text))throw new ArgumentException("Give this contact a name in saved contacts.");
                    if(entry==null&&!fields.Any(value=>!string.IsNullOrWhiteSpace(value.Box.Text)))throw new ArgumentException("Enter at least one contact detail.");
                    using var record=AddressEditorRecord(lease,fields);using var input=new VaultAddressInput(label.Text,record);
                    var prepared=await before.PrepareAddressUpsertAsync(input,entry?.Id);
                    if(closing||!ReferenceEquals(profile,owner))return;await owner.CommitSecureDataAsync(before,prepared);saved=true;args.Cancel=false;
                }catch(VaultDuplicateKeyException){status.Text="This contact already exists. Close this editor and choose it in the list to edit it.";}
                catch(Exception error){status.Text=error is InvalidOperationException or ArgumentException or VaultDataException?error.Message:"Saker couldn't confirm that this was saved. Close this editor and choose Retry saving in Saved addresses and contacts.";}
                finally{busy=false;dialog.IsPrimaryButtonEnabled=true;label.IsEnabled=true;foreach(var field in fields){field.Box.IsEnabled=true;if(field.EmptyChoice!=null)field.EmptyChoice.IsEnabled=true;}deferral.Complete();}
            };
            dialog.Closing+=(_,args)=>{if(busy&&!closing&&!windowCloseRequested)args.Cancel=true;};await ShowAppDialogAsync(dialog);return saved;
        }finally{foreach(var field in fields){field.Box.Text="";if(field.EmptyChoice!=null)field.EmptyChoice.IsChecked=false;}label.Text="";lease?.Dispose();}
    }
    private static string? AddressFieldTitle(AddressFieldKind kind)=>kind switch{AddressFieldKind.FormattedName=>"Full name",AddressFieldKind.StructuredName=>"Name",AddressFieldKind.PostalAddress=>"Postal address",AddressFieldKind.Email=>"Email",AddressFieldKind.Telephone=>"Phone",AddressFieldKind.Organization=>"Organization",AddressFieldKind.Note=>"Notes",_=>null};
    private static string AddressComponentTitle(AddressFieldKind kind,int index,int count)
    {
        string[] names=kind switch{AddressFieldKind.StructuredName=>["Family name","Given name","Additional names","Prefix","Suffix"],AddressFieldKind.PostalAddress=>["PO box","Extended address","Street","City","Region","Postal code","Country"],AddressFieldKind.Organization=>["Company","Department"],_=>[]};
        return index<names.Length?names[index]:count==1?"":"Additional detail "+(index+1);
    }
    private static AddressRecordReadLease NewAddressTemplate()
    {
        var properties=new List<AddressPropertyInput>();byte[]? bytes=null;
        try{
            foreach(var (name,kind,raw) in new[]{("FN",AddressValueKind.Text,""),("ADR",AddressValueKind.StructuredText,";;;;;;"),("EMAIL",AddressValueKind.Text,""),("TEL",AddressValueKind.Text,""),("ORG",AddressValueKind.StructuredText,""),("NOTE",AddressValueKind.Text,"")}){
                var value=Encoding.UTF8.GetBytes(raw);try{properties.Add(new("",name,Array.Empty<AddressParameterInput>(),value,kind));}finally{CryptographicOperations.ZeroMemory(value);}
            }
            using var record=new AddressRecordInput("This-browser",properties);bytes=AddressRecordCodec.Encode(record);return AddressRecordCodec.Open(bytes);
        }finally{foreach(var property in properties)property.Dispose();if(bytes!=null)CryptographicOperations.ZeroMemory(bytes);}
    }
    // Copy source properties/parameters. A changed vCard property is re-escaped
    // with its component/list boundaries; untouched whole properties stay exact.
    // Chromium edits replace its single canonical token, never a text shadow.
    private static AddressRecordInput AddressEditorRecord(AddressRecordReadLease source,IReadOnlyList<AddressTextEditor> fields)
    {
        var properties=new List<AddressPropertyInput>();
        try{
            foreach(var property in source.Properties){
                var parameters=new List<AddressParameterInput>();byte[]? raw=null;
                try{
                    var edits=fields.Where(value=>ReferenceEquals(value.Property,property)&&(!AddressDisplayTextEquals(value.Box.Text,value.Original)||value.EmptyChoice?.IsChecked==true)).ToArray();
                    if(edits.Length>0&&edits[0].Chromium!=null){
                        if(edits.Length!=1)throw new InvalidOperationException("Choose the contact again before editing it.");
                        raw=AddressPayload.Utf8.GetBytes(edits[0].Box.Text);properties.Add(AddressChromiumSemantics.CreateEditedProperty(source.SourceFormat,property,raw));continue;
                    }
                    foreach(var parameter in property.Parameters)parameters.Add(new(parameter.Name,parameter.RawUtf8));
                    raw=edits.Length==0?property.RawValue.ToArray():AddressEditedValue(property,edits);
                    properties.Add(new(property.Group,property.Name,parameters,raw,property.ValueKind));
                }finally{foreach(var parameter in parameters)parameter.Dispose();if(raw!=null)CryptographicOperations.ZeroMemory(raw);}
            }
            return new(source.SourceFormat,properties,source.SourceModifiedUtc);
        }finally{foreach(var property in properties)property.Dispose();}
    }
    private static byte[] AddressEditedValue(AddressPropertyView property,AddressTextEditor[] edits)
    {
        if(property.ValueKind==AddressValueKind.Uri)return AddressPayload.Utf8.GetBytes(edits.Single().Box.Text);
        using var stream=new MemoryStream();
        try{
            for(var component=0;component<property.TextComponentCount;component++){
                if(component!=0)stream.WriteByte((byte)';');
                for(var item=0;item<property.TextItemCount(component);item++){
                    if(item!=0)stream.WriteByte((byte)',');var edit=edits.SingleOrDefault(value=>value.Component==component&&value.Item==item);byte[]? temporary=null;
                    try{ReadOnlySpan<byte> value=edit==null?property.TextUtf8(component,item):(temporary=AddressPayload.Utf8.GetBytes(edit.Box.Text));
                        for(var i=0;i<value.Length;i++){var b=value[i];if(b is (byte)'\\' or (byte)';' or (byte)','){stream.WriteByte((byte)'\\');stream.WriteByte(b);}else if(b is 10 or 13){if(b==13&&i+1<value.Length&&value[i+1]==10)i++;stream.WriteByte((byte)'\\');stream.WriteByte((byte)'n');}else stream.WriteByte(b);}
                        if(stream.Length>128*1024)throw new ArgumentException("A contact field exceeds its size limit.");
                    }finally{if(temporary!=null)CryptographicOperations.ZeroMemory(temporary);}
                }
            }
            return stream.ToArray();
        }finally{CryptographicOperations.ZeroMemory(stream.GetBuffer());}
    }
    // Compare visible text with equivalent CR/LF/CRLF line endings without allocating more
    // plaintext strings, so opening/saving cannot rewrite an untouched field.
    private static bool AddressDisplayTextEquals(string first,string second)
    {
        if(first==second)return true;int a=0,b=0;
        while(a<first.Length&&b<second.Length){
            var left=first[a++];if(left=='\r'){if(a<first.Length&&first[a]=='\n')a++;left='\n';}
            var right=second[b++];if(right=='\r'){if(b<second.Length&&second[b]=='\n')b++;right='\n';}
            if(left!=right)return false;
        }
        return a==first.Length&&b==second.Length;
    }
}
