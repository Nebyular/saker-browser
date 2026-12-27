using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace SakerBrowser;

public sealed partial class MainWindow
{
    private WebsitePermissionStore? websitePermissionStore;
    private void SiteInformationClicked(object sender,RoutedEventArgs args)=>ShowSiteInformation();
    private void MenuSiteInformation(object sender,RoutedEventArgs args)=>MenuAction(ShowSiteInformation);
    private async void ShowSiteInformation()
    {
        if(closing || host==null || SelectedTab is not {Closed:false,IsExtensionHost:false} tab || tab.Page==IntPtr.Zero)return;
        var owner=host;var body=Form();
        var origin=WebsitePermissionStore.OriginFromUrl(tab.Committed);
        body.Children.Add(Label(origin??(Uri.TryCreate(tab.Committed,UriKind.Absolute,out var local)&&local.Scheme=="file"?"Local file":"This page isn't an ordinary website.")));
        try {
            var json=WK.TakeString(SiteInformationNative.WKPageCopyBrowserConnectionInfoV1(tab.Page));
            if(json.Length>1500*1024)throw new InvalidDataException();
            using var parsed=JsonDocument.Parse(json);var info=parsed.RootElement;
            if(info.GetProperty("version").GetInt32()!=1 || info.GetProperty("committedURL").GetString()!=tab.Committed)throw new InvalidDataException();
            var certificates=info.GetProperty("certificateChain");
            var hasEvidence=certificates.GetArrayLength()>0;
            var secure=Uri.TryCreate(tab.Committed,UriKind.Absolute,out var uri)&&uri.Scheme=="https";
            var mixed=info.GetProperty("hasInsecureContent").GetBoolean();var legacy=info.GetProperty("legacyTLS").GetBoolean();var verify=info.GetProperty("verificationError").GetInt32();
            var summary=!secure?"This page does not use an HTTPS connection.":!hasEvidence?"This page uses HTTPS, but Saker doesn't have its certificate's details.":verify!=0?"There is a problem with this site's certificate.":mixed?"The connection is encrypted, but some of this page's content came without encryption.":legacy?"Encrypted connection using legacy TLS.":"The connection is encrypted, and the site's certificate was checked.";
            body.Children.Add(new TextBlock{Text=summary,TextWrapping=TextWrapping.Wrap,FontWeight=Microsoft.UI.Text.FontWeights.SemiBold});
            body.Children.Add(Label("A secure connection doesn't mean you can trust the website or what it says."));
            if(tab.Error!="")body.Children.Add(Label("The last page didn't load. These details are about the page before it."));
            if(hasEvidence){
                var details=new StackPanel{Spacing=8};details.Children.Add(Label("Certificate verification result: "+verify));
                foreach(var value in certificates.EnumerateArray()){
                    var bytes=Convert.FromBase64String(value.GetString()??"");if(bytes.Length>65536)throw new InvalidDataException();
                    using var certificate=X509CertificateLoader.LoadCertificate(bytes);
                    details.Children.Add(Label("Subject: "+certificate.Subject+"\nIssuer: "+certificate.Issuer+"\nValid from: "+certificate.NotBefore.ToString("g")+"\nValid until: "+certificate.NotAfter.ToString("g")+"\nSHA-256: "+Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(certificate.RawData))));
                }
                body.Children.Add(new Expander{Header="Certificate chain",Content=details,HorizontalAlignment=HorizontalAlignment.Stretch});
            }
        }catch(Exception error)when(error is EntryPointNotFoundException or JsonException or InvalidDataException or FormatException or System.Security.Cryptography.CryptographicException or KeyNotFoundException or InvalidOperationException){body.Children.Add(Label("Verified connection details are unavailable. No certificate exception can be granted here."));Log.Write("Site information unavailable: "+error.GetType().Name);}
        if(origin!=null){
            body.Children.Add(new TextBlock{Text="Website permissions",FontWeight=Microsoft.UI.Text.FontWeights.SemiBold});
            body.Children.Add(Label("Permissions are for this exact site. Other sites embedded in its pages can't use them in this alpha."));
            var store=websitePermissionStore;
            if(store?.Available!=true)body.Children.Add(Label(store?.Error??"Website permissions aren't available, so requests are blocked."));
            foreach(var capability in Enum.GetValues<WebsiteCapability>()){
                var row=new StackPanel{Spacing=4};var current=store?.Get(origin,capability)??WebsitePermissionDecision.Block;
                var label=Label(CapabilityTitle(capability)+": "+(store?.Available==true?current.ToString():"Unavailable"));row.Children.Add(label);
                row.Children.Add(Label(capability==WebsiteCapability.Notifications?"Shown inside Saker while the site is open. Saker can't show notifications from sites that aren't open.":"Saker uses your Windows location only after you allow a site to have it. Your Windows privacy settings still apply."));
                var reset=new Button{Content="Reset to ask",IsEnabled=store?.Available==true};
                reset.Click+=async(_,_)=>{
                    // The permission belongs to the site shown here. Whatever the page
                    // does meanwhile must not stop the user from taking it back.
                    if(closing || !ReferenceEquals(host,owner))return;
                    reset.IsEnabled=false;
                    try{await store!.SetAsync(origin,capability,WebsitePermissionDecision.Ask,()=>!closing && ReferenceEquals(host,owner));if(!closing && ReferenceEquals(host,owner)){owner.ResetWebsitePermission(origin,capability);label.Text=CapabilityTitle(capability)+": Ask";if(capability==WebsiteCapability.Location)row.Children.Add(Label("The site no longer gets your location. Reload it for the change to take effect."));}}
                    catch(Exception error){row.Children.Add(Label("The permission could not be saved. Try again."));Log.Write("Website permission reset: "+error.GetType().Name);}
                    finally{reset.IsEnabled=!closing && store?.Available==true;}
                };
                row.Children.Add(reset);body.Children.Add(row);
            }
            body.Children.Add(Label("Saker can't give sites your camera, microphone or screen yet, or send you notifications in the background. These requests are refused."));
        }
        try{await ShowAppDialogAsync(new ContentDialog{Title="Site information",CloseButtonText="Close",DefaultButton=ContentDialogButton.Close,Content=new ScrollViewer{Content=body,MaxHeight=500}},allowExtensionTabCreationWait:false);}
        catch(Exception error){Log.Write("Site information dialog: "+error.GetType().Name);}
    }
    private static string CapabilityTitle(WebsiteCapability value)=>value==WebsiteCapability.Notifications?"Notifications":"Location";
}
