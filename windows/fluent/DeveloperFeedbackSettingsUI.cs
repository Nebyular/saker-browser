using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace SakerBrowser;

public sealed partial class MainWindow
{
    private DeveloperFeedbackConfiguration ReadDeveloperFeedbackConfiguration()
    {
        if(profile==null)return DeveloperFeedbackConfiguration.Disabled;
        var path=Path.Combine(profile.DirectoryPath,DeveloperFeedbackConfiguration.FileName);
        return File.Exists(path)?DeveloperFeedbackConfiguration.Parse(ProfileMetadataLease.Read(path,4096)):DeveloperFeedbackConfiguration.Disabled;
    }
    private bool DeveloperFeedbackConfigured {get{try{return ReadDeveloperFeedbackConfiguration().Enabled;}catch{return false;}}}
    private string ServerEndpointDisplay {get{try{var config=ReadDeveloperFeedbackConfiguration();return config.Enabled?config.Endpoint.GetLeftPart(UriPartial.Authority):"Not configured — development use only";}catch{return "Not configured — development use only";}}}
    private SakerServiceClient CreateSakerFeedbackClient()
    {
        var config=ReadDeveloperFeedbackConfiguration();
        if(!config.Enabled)throw new InvalidOperationException("Configure a feedback server in Settings under Development environment use only.");
        return new SakerServiceClient(config.Endpoint,config.TlsSpkiSha256);
    }
    private void AddDeveloperFeedbackSettings(StackPanel body)
    {
        if(profile is not {} owner)return;
        var config=DeveloperFeedbackConfiguration.Disabled;string loadMessage="";
        try{config=ReadDeveloperFeedbackConfiguration();}catch{loadMessage="The saved server settings couldn't be read. Feedback is off until you save them again.";}
        body.Children.Add(new TextBlock{Text="Development environment use only",FontSize=18,FontWeight=Microsoft.UI.Text.FontWeights.SemiBold,TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,16,0,0)});
        body.Children.Add(Label("You can send bug reports and feature requests to a private development server. None is set by default. A report is sent only when you submit it. Screenshots are optional, and you can preview them first."));
        var enabled=new ToggleSwitch{Header="Development feedback server",IsOn=config.Enabled,OnContent="Enabled",OffContent="Disabled"};
        var address=new TextBox{Header="Server IP address",Text=config.Address,MaxLength=80,PlaceholderText="127.0.0.1"};
        var port=new NumberBox{Header="HTTPS port",Minimum=1,Maximum=65535,Value=config.Port,SpinButtonPlacementMode=NumberBoxSpinButtonPlacementMode.Compact};
        var pin=new TextBox{Header="Server public-key SHA-256",Text=config.TlsSpkiSha256,MaxLength=128,PlaceholderText="64 hexadecimal characters"};
        body.Children.Add(enabled);body.Children.Add(address);body.Children.Add(port);body.Children.Add(pin);
        body.Children.Add(Label("Copy the public-key value from the development server's configuration. It's used only for that server and doesn't change which certificates Windows trusts."));
        var row=new StackPanel{Orientation=Orientation.Horizontal,Spacing=8};var save=new Button{Content="Save feedback server"};var disable=new Button{Content="Disable feedback"};row.Children.Add(save);row.Children.Add(disable);body.Children.Add(row);
        var status=Label(loadMessage);body.Children.Add(status);bool saving=false;
        void Refresh(){enabled.IsEnabled=save.IsEnabled=disable.IsEnabled=!saving&&!FeedbackSending;address.IsEnabled=port.IsEnabled=pin.IsEnabled=!saving&&enabled.IsOn;}
        enabled.Toggled+=(_,_)=>Refresh();Refresh();
        async Task Persist(DeveloperFeedbackConfiguration value){
            if(saving||FeedbackSending||closing||!ReferenceEquals(profile,owner))return;
            saving=true;Refresh();
            try{
                await Task.Run(()=>ProfileMetadataLease.Replace(Path.Combine(owner.DirectoryPath,DeveloperFeedbackConfiguration.FileName),value.Bytes()));
                if(closing||!ReferenceEquals(profile,owner))return;
                sakerServices?.Dispose();sakerServices=null;config=value;
                enabled.IsOn=value.Enabled;address.Text=value.Address;port.Value=value.Port;pin.Text=value.TlsSpkiSha256;
                status.Text=value.Enabled?"Feedback server saved. A report is sent only when you submit it.":"Feedback is off, and the saved server was removed.";
            }catch(Exception error){status.Text="The feedback settings could not be saved. "+(error is ArgumentException?error.Message:"Try again.");}
            finally{saving=false;if(!closing)Refresh();}
        }
        save.Click+=async(_,_)=>{try{await Persist(DeveloperFeedbackConfiguration.Create(enabled.IsOn,address.Text,port.Value,pin.Text));}catch(ArgumentException error){status.Text=error.Message;}};
        disable.Click+=async(_,_)=>await Persist(DeveloperFeedbackConfiguration.Disabled);
    }
}
