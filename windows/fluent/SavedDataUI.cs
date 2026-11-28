using System.Security.Cryptography;
using System.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace SakerBrowser;

public sealed partial class MainWindow
{
    private void MenuSavedData(object sender,RoutedEventArgs args)=>MenuAction(ShowSavedData);
    private void MenuFillPassword(object sender,RoutedEventArgs args)=>MenuAction(FillSavedPassword);

    private async void ShowSavedData()
    {
        if(PasswordManagerPolicy.UsesExternalManagers){ShowPasswordManagerChooser();return;}
        if(profile is not {} owner || closing)return;var paymentMode=false;var notice="";
        while(!closing && ReferenceEquals(profile,owner)){
            var before=owner.SecureDataSnapshot;var kind=new ComboBox{Header="Saved data",ItemsSource=new[]{"Passwords","Payment methods"},SelectedIndex=paymentMode?1:0,HorizontalAlignment=HorizontalAlignment.Stretch};
            var search=new TextBox{PlaceholderText="Search names and sites"};var list=new ListView{MaxHeight=300,SelectionMode=ListViewSelectionMode.Single};
            var status=Label(notice);var actions=new StackPanel{Orientation=Orientation.Horizontal,Spacing=8};
            var add=new Button{Content="Add"};var edit=new Button{Content="Edit selected",IsEnabled=false};var remove=new Button{Content="Delete selected",IsEnabled=false};var retry=new Button{Content="Retry saving",Visibility=owner.LastWriteError==null?Visibility.Collapsed:Visibility.Visible};actions.Children.Add(add);actions.Children.Add(edit);actions.Children.Add(remove);actions.Children.Add(retry);
            var body=Form();body.Children.Add(kind);body.Children.Add(search);body.Children.Add(list);body.Children.Add(actions);body.Children.Add(status);
            body.Children.Add(Label("Protected for your Windows user account. Payment numbers and password fields stay masked until you choose an entry to edit."));
            var dialog=new ContentDialog{Title="Saved passwords and payments",Content=new ScrollViewer{Content=body,MaxHeight=520},CloseButtonText="Close"};string? action=null;object? selected=null;
            void Refresh(){
                paymentMode=kind.SelectedIndex==1;list.Items.Clear();
                bool Match(string value)=>value.Contains(search.Text,StringComparison.OrdinalIgnoreCase);
                if(paymentMode)foreach(var value in before.Payments.Where(value=>Match(value.Label)||Match(value.LastFour)).Take(200))list.Items.Add(new ListViewItem{Tag=value,Content=$"{value.Label}\n•••• {value.LastFour}"});
                else foreach(var value in before.Passwords.Where(value=>Match(value.Label)||Match(value.Origin)).Take(200))list.Items.Add(new ListViewItem{Tag=value,Content=$"{value.Label}\n{value.Origin}"});
                edit.IsEnabled=remove.IsEnabled=false;var total=paymentMode?before.Payments.Count:before.Passwords.Count;
                status.Text=(notice==""?"":notice+"\n")+$"{total:N0} saved {(paymentMode?"payment methods":"passwords")}. Showing up to 200 matches.";
            }
            void Choose(string value){selected=(list.SelectedItem as ListViewItem)?.Tag;if(value is not ("add" or "retry") && selected==null)return;action=value;dialog.Hide();}
            kind.SelectionChanged+=(_,_)=>Refresh();search.TextChanged+=(_,_)=>Refresh();list.SelectionChanged+=(_,_)=>edit.IsEnabled=remove.IsEnabled=list.SelectedItem!=null;
            add.Click+=(_,_)=>Choose("add");edit.Click+=(_,_)=>Choose("edit");remove.Click+=(_,_)=>Choose("delete");retry.Click+=(_,_)=>Choose("retry");Refresh();
            await ShowAppDialogAsync(dialog);if(action==null || closing || !ReferenceEquals(profile,owner))return;notice="";
            try{
                if(!ReferenceEquals(before,owner.SecureDataSnapshot))throw new InvalidOperationException("Saved data changed. Choose the entry again.");
                if(action=="retry"){await owner.FlushAsync();notice="Saved data was written to disk.";}
                else if(action=="delete"){
                    var label=selected is VaultPasswordMetadata pw?pw.Label:((VaultPaymentMetadata)selected!).Label;
                    var confirm=new ContentDialog{Title="Delete saved entry?",Content=label+"\nThis also removes the encrypted recovery copy of saved secure data. Other entries remain in the current profile.",PrimaryButtonText="Delete",CloseButtonText="Cancel",DefaultButton=ContentDialogButton.Close};
                    if(await ShowAppDialogAsync(confirm)!=ContentDialogResult.Primary)continue;
                    if(closing || !ReferenceEquals(profile,owner))return;
                    var id=selected is VaultPasswordMetadata password?password.Id:((VaultPaymentMetadata)selected!).Id;
                    var prepared=await before.PrepareRemoveAsync(paymentMode?VaultRecordKind.Payment:VaultRecordKind.Password,id);
                    if(closing || !ReferenceEquals(profile,owner))return;await owner.CommitSecureDataAsync(before,prepared);notice="Saved entry deleted.";
                }else if(await EditSavedEntryAsync(owner,before,paymentMode,action=="edit"?selected:null))notice="Saved entry updated.";
            }catch(Exception error){notice=error is InvalidOperationException or ArgumentException or VaultDataException?error.Message:"Saving was not confirmed. Reopen the list and use Retry saving; the in-memory change may be pending.";}
        }
    }

    private async Task<bool> EditSavedEntryAsync(ProfileStore owner,WindowsDataVault before,bool payment,object? existing)
    {
        var label=new TextBox{Header="Name",MaxLength=512};var site=new TextBox{Header="Website (https://…)",MaxLength=32768};
        var username=new TextBox{Header=payment?"Cardholder":"Username",MaxLength=4096};
        var secret=new PasswordBox{Header=payment?"Card number":"Password",PasswordRevealMode=PasswordRevealMode.Hidden,MaxLength=payment?128:16384};
        var notes=new TextBox{Header="Notes",AcceptsReturn=true,MaxLength=65536,MaxHeight=120};
        var otp=new PasswordBox{Header="OTP setup URI (stored only)",PasswordRevealMode=PasswordRevealMode.Hidden,MaxLength=16384};
        var month=new NumberBox{Header="Expiry month (0 for none)",Minimum=0,Maximum=12,Value=0};var year=new NumberBox{Header="Expiry year (0 for none)",Minimum=0,Maximum=9999,Value=0};
        var body=Form();body.Children.Add(label);if(!payment)body.Children.Add(site);body.Children.Add(username);body.Children.Add(secret);
        if(payment){body.Children.Add(month);body.Children.Add(year);}else body.Children.Add(otp);body.Children.Add(notes);var status=Label("");body.Children.Add(status);
        var dialog=new ContentDialog{Title=(existing==null?"Add ":"Edit ")+(payment?"payment method":"password"),Content=new ScrollViewer{Content=body,MaxHeight=480},PrimaryButtonText="Save",CloseButtonText="Cancel",DefaultButton=ContentDialogButton.Close};
        bool saved=false,busy=false;
        try{
            if(existing is VaultPasswordMetadata pw){
                using var lease=await before.ReadPasswordAsync(pw.Id);label.Text=pw.Label;site.Text=pw.Url;username.Text=Encoding.UTF8.GetString(lease.UsernameUtf8);secret.Password=Encoding.UTF8.GetString(lease.PasswordUtf8);notes.Text=Encoding.UTF8.GetString(lease.NotesUtf8);otp.Password=Encoding.UTF8.GetString(lease.OtpAuthUtf8);
            }else if(existing is VaultPaymentMetadata card){
                using var lease=await before.ReadPaymentAsync(card.Id);label.Text=card.Label;username.Text=Encoding.UTF8.GetString(lease.CardholderUtf8);secret.Password=Encoding.UTF8.GetString(lease.NumberUtf8);notes.Text=Encoding.UTF8.GetString(lease.NotesUtf8);month.Value=lease.ExpiryMonth??0;year.Value=lease.ExpiryYear??0;
            }
            if(closing || !ReferenceEquals(profile,owner))return false;
            if(!ReferenceEquals(before,owner.SecureDataSnapshot))throw new InvalidOperationException("Saved data changed. Reopen the entry.");
            dialog.PrimaryButtonClick+=async(_,args)=>{
                args.Cancel=true;if(busy)return;var deferral=args.GetDeferral();busy=true;dialog.IsPrimaryButtonEnabled=false;foreach(var field in body.Children.OfType<Control>())field.IsEnabled=false;
                byte[]? userBytes=null,secretBytes=null,noteBytes=null,otpBytes=null;
                try{
                    if(secret.Password.Length==0)throw new ArgumentException(payment?"Enter a card number.":"Enter a password.");
                    userBytes=Encoding.UTF8.GetBytes(username.Text);secretBytes=Encoding.UTF8.GetBytes(secret.Password);noteBytes=Encoding.UTF8.GetBytes(notes.Text);otpBytes=Encoding.UTF8.GetBytes(otp.Password);
                    WindowsDataVault prepared;
                    if(payment){
                        if(!double.IsFinite(month.Value)||!double.IsFinite(year.Value)||month.Value!=Math.Truncate(month.Value)||year.Value!=Math.Truncate(year.Value))throw new ArgumentException("Enter whole-number expiry values.");
                        using var input=new VaultPaymentInput(label.Text,secretBytes,userBytes,month.Value==0?null:(int)month.Value,year.Value==0?null:(int)year.Value,noteBytes,(existing as VaultPaymentMetadata)?.LastUsedUtc);
                        prepared=await before.PreparePaymentUpsertAsync(input,(existing as VaultPaymentMetadata)?.Id);
                    }else{
                        using var input=new VaultPasswordInput(label.Text,site.Text,userBytes,secretBytes,noteBytes,otpBytes);
                        prepared=await before.PreparePasswordUpsertAsync(input,(existing as VaultPasswordMetadata)?.Id);
                    }
                    if(closing || !ReferenceEquals(profile,owner))return;
                    await owner.CommitSecureDataAsync(before,prepared);saved=true;args.Cancel=false;
                }catch(VaultDuplicateKeyException){status.Text="An entry for these details already exists. Close this editor and select that entry to edit it.";}
                catch(Exception error){status.Text=error is InvalidOperationException or ArgumentException or VaultDataException?error.Message:"Saving failed. Close and reopen this editor before retrying.";}
                finally{foreach(var bytes in new[]{userBytes,secretBytes,noteBytes,otpBytes})if(bytes!=null)CryptographicOperations.ZeroMemory(bytes);busy=false;foreach(var field in body.Children.OfType<Control>())field.IsEnabled=true;dialog.IsPrimaryButtonEnabled=true;deferral.Complete();}
            };
            dialog.Closing+=(_,args)=>{if(busy)args.Cancel=true;};
            await ShowAppDialogAsync(dialog);return saved;
        }finally{username.Text=notes.Text="";secret.Password=otp.Password="";}
    }

    private async void FillSavedPassword()
    {
        if(PasswordManagerPolicy.UsesExternalManagers){ShowPasswordManagerChooser();return;}
        if(profile is not {} owner || host is not {} engine || SelectedTab is not {} tab || closing)return;
        BrowserCredentialProbe? probe=null;
        try{
            probe=await engine.ProbeCredentialsAsync(tab);if(closing || !ReferenceEquals(profile,owner) || host!=engine || SelectedTab!=tab)return;
            var before=owner.SecureDataSnapshot;var choices=new ListView{MaxHeight=300,SelectionMode=ListViewSelectionMode.Single};
            var overwrite=new CheckBox{Content="Replace text already entered in this form",IsChecked=false};
            var intent=new CredentialFillIntent(true,null,false);var status=Label("");
            var body=Form();body.Children.Add(Label("Choose a password for this site's sign-in form. Filling does not submit the form."));body.Children.Add(overwrite);body.Children.Add(choices);body.Children.Add(status);
            var dialog=new ContentDialog{Title="Fill saved password",Content=body,PrimaryButtonText="Fill selected",CloseButtonText="Cancel",DefaultButton=ContentDialogButton.Close,IsPrimaryButtonEnabled=false};
            choices.SelectionChanged+=(_,_)=>dialog.IsPrimaryButtonEnabled=choices.SelectedItem!=null;
            void Refresh(){
                intent=new(true,null,overwrite.IsChecked==true);choices.Items.Clear();dialog.IsPrimaryButtonEnabled=false;
                foreach(var credential in before.Passwords)foreach(var form in probe.Forms)if(CredentialSelectionPolicy.Evaluate(credential,probe.Binding,form,intent).Allowed)
                    choices.Items.Add(new ListViewItem{Tag=(credential,form),Content=$"{credential.Label}\n{credential.Origin} · form {probe.Forms.ToList().IndexOf(form)+1}"});
                status.Text=choices.Items.Count==0?"No saved passwords match a supported sign-in form on this HTTPS site.":$"{choices.Items.Count:N0} matching choices. This form check expires after 30 seconds.";
            }
            overwrite.Checked+=(_,_)=>Refresh();overwrite.Unchecked+=(_,_)=>Refresh();Refresh();
            if(await ShowAppDialogAsync(dialog)!=ContentDialogResult.Primary || choices.SelectedItem is not ListViewItem selected)return;
            if(closing || !ReferenceEquals(profile,owner) || host!=engine || SelectedTab!=tab || !ReferenceEquals(before,owner.SecureDataSnapshot))throw new InvalidOperationException("The page or saved data changed. Try filling again.");
            var choice=((VaultPasswordMetadata Credential,CredentialFormMetadata Form))selected.Tag;
            using var secret=await before.ReadPasswordAsync(choice.Credential.Id);
            if(closing || !ReferenceEquals(profile,owner) || host!=engine || SelectedTab!=tab || !ReferenceEquals(before,owner.SecureDataSnapshot))throw new InvalidOperationException("The page or saved data changed. Try filling again.");
            await engine.FillCredentialAsync(probe,choice.Form,choice.Credential,secret,intent);
            if(!closing)StatusText.Text="Saved password filled. Review the form before signing in.";
        }catch(Exception error){if(!closing)StatusText.Text=error is InvalidOperationException?error.Message:"The saved password could not be filled. Try again.";}
        finally{if(probe!=null && host==engine)engine.CancelCredentialProbe(probe);}
    }
}
