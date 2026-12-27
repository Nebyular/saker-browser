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
        body.Children.Add(Label(origin??(Uri.TryCreate(tab.Committed,UriKind.Absolute,out var local)&&local.Scheme=="file"?"Local file":"This page has no ordinary website origin.")));
        try {
            var json=WK.TakeString(SiteInformationNative.WKPageCopyBrowserConnectionInfoV1(tab.Page));
            if(json.Length>1500*1024)throw new InvalidDataException();
            using var parsed=JsonDocument.Parse(json);var info=parsed.RootElement;
            if(info.GetProperty("version").GetInt32()!=1 || info.GetProperty("committedURL").GetString()!=tab.Committed)throw new InvalidDataException();
            var certificates=info.GetProperty("certificateChain");
            var hasEvidence=certificates.GetArrayLength()>0;
            var secure=Uri.TryCreate(tab.Committed,UriKind.Absolute,out var uri)&&uri.Scheme=="https";
            var mixed=info.GetProperty("hasInsecureContent").GetBoolean();var legacy=info.GetProperty("legacyTLS").GetBoolean();var verify=info.GetProperty("verificationError").GetInt32();
            var summary=!secure?"This page does not use an HTTPS connection.":!hasEvidence?"HTTPS page; certificate details are unavailable from this load.":verify!=0?"A certificate verification problem was reported.":mixed?"Encrypted main connection; this page also used insecure content.":legacy?"Encrypted connection using legacy TLS.":"This page's encrypted connection was verified.";
            body.Children.Add(new TextBlock{Text=summary,TextWrapping=TextWrapping.Wrap,FontWeight=Microsoft.UI.Text.FontWeights.SemiBold});
            body.Children.Add(Label("Connection security does not establish that a website or its content is trustworthy."));
            if(tab.Error!="")body.Children.Add(Label("The latest navigation failed. These details describe the last committed page, not the failed destination."));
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
            body.Children.Add(Label("Permissions apply to this exact origin. Cross-origin frame delegation is not available in this alpha."));
            var store=websitePermissionStore;
            if(store?.Available!=true)body.Children.Add(Label(store?.Error??"Website permissions are unavailable; requests are blocked."));
            foreach(var capability in Enum.GetValues<WebsiteCapability>()){
                var row=new StackPanel{Spacing=4};var current=store?.Get(origin,capability)??WebsitePermissionDecision.Block;
                var label=Label(CapabilityTitle(capability)+": "+(store?.Available==true?current.ToString():"Unavailable"));row.Children.Add(label);
                row.Children.Add(Label(capability==WebsiteCapability.Notifications?"Shown inside this browser while the site is open. Background push is not supported.":"Uses Windows location only after a site request is allowed. Windows privacy settings still apply."));
                var reset=new Button{Content="Reset to ask",IsEnabled=store?.Available==true};
                reset.Click+=async(_,_)=>{
                    // The permission belongs to the site shown here. Whatever the page
                    // does meanwhile must not stop the user from taking it back.
                    if(closing || !ReferenceEquals(host,owner))return;
                    reset.IsEnabled=false;
                    try{await store!.SetAsync(origin,capability,WebsitePermissionDecision.Ask,()=>!closing && ReferenceEquals(host,owner));if(!closing && ReferenceEquals(host,owner)){owner.ResetWebsitePermission(origin,capability);label.Text=CapabilityTitle(capability)+": Ask";if(capability==WebsiteCapability.Location)row.Children.Add(Label("Location updates stopped. Reload this site to apply the changed permission."));}}
                    catch(Exception error){row.Children.Add(Label("The permission could not be saved. Try again."));Log.Write("Website permission reset: "+error.GetType().Name);}
                    finally{reset.IsEnabled=!closing && store?.Available==true;}
                };
                row.Children.Add(reset);body.Children.Add(row);
            }
            body.Children.Add(Label("Camera, microphone, screen sharing and background push: not available in this engine build. Their requests are not granted."));
        }
        try{await ShowAppDialogAsync(new ContentDialog{Title="Site information",CloseButtonText="Close",DefaultButton=ContentDialogButton.Close,Content=new ScrollViewer{Content=body,MaxHeight=500}},allowExtensionTabCreationWait:false);}
        catch(Exception error){Log.Write("Site information dialog: "+error.GetType().Name);}
    }
    private static string CapabilityTitle(WebsiteCapability value)=>value==WebsiteCapability.Notifications?"Notifications":"Location";
}
