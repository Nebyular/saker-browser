using SakerBrowser.Extensions;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace SakerBrowser;

internal sealed partial class WebKitHost
{
    internal void AttachExtensionPermissions(Func<ExtensionPermissionReview,Task<bool>> review)=>extensionRuntime?.AttachPermissions(review);
}

public sealed partial class MainWindow
{
    private async Task<bool> ReviewExtensionPermissionsAsync(ExtensionPermissionReview request)
    {
        if(closing || windowCloseRequested || appDialogActive || activeScriptRequest!=null || extensions is not {} manager)return false;
        var owner=profile;var package=manager.Installed.SingleOrDefault(value=>value.Id==request.ExtensionId && value.Enabled && value.SourceId==request.SourceId);
        if(package==null)return false;
        var body=Form();body.Children.Add(Label(request.Name+" wants additional access in this browser profile."));
        if(request.Requested.Permissions.Length!=0){body.Children.Add(Label("Browser permissions"));foreach(var item in request.Requested.Permissions)body.Children.Add(Label("• "+StorePermissionText(item)));}
        if(request.Requested.Origins.Length!=0){body.Children.Add(Label("Website access"));foreach(var item in request.Requested.Origins)body.Children.Add(Label("• "+StoreHostText(item)));}
        body.Children.Add(Label("You can remove optional access later in Extensions → Manage optional access."));
        var dialog=new ContentDialog{Title="Allow additional extension access?",Content=new ScrollViewer{Content=body,MaxHeight=Math.Max(220,Math.Min(520,RootGrid.ActualHeight-220))},PrimaryButtonText="Allow",CloseButtonText="Don't allow",DefaultButton=ContentDialogButton.Close};
        var result=await ShowAppDialogAsync(dialog);
        return result==ContentDialogResult.Primary && !closing && !windowCloseRequested && ReferenceEquals(profile,owner) && ReferenceEquals(extensions,manager)
            && manager.Installed.Any(value=>ReferenceEquals(value,package) && value.Enabled);
    }

    private async void ShowOptionalExtensionAccess(string id)
    {
        if(closing || appDialogActive || extensions is not {} manager)return;
        var owner=profile;var package=manager.Installed.SingleOrDefault(value=>value.Id==id);if(package==null)return;
        bool Alive()=>!closing && !windowCloseRequested && ReferenceEquals(profile,owner) && ReferenceEquals(extensions,manager) && manager.Installed.Any(value=>ReferenceEquals(value,package));
        try{
            var declared=manager.DeclaredOptionalPermissions(package);var granted=manager.GrantedOptionalPermissions(package);
            var body=Form();body.Children.Add(Label(package.Name));body.Children.Add(Label("Choose the optional browser and website access this extension can use. Required manifest permissions remain part of enabling the extension."));
            var permissions=new List<(string Value,CheckBox Box)>();var origins=new List<(string Value,CheckBox Box)>();
            if(declared.Permissions.Length!=0){
                body.Children.Add(Label("Optional browser permissions"));
                foreach(var permission in declared.Permissions){var supported=manager.CanRequestOptionalPermission(permission);var box=new CheckBox{Content=StorePermissionText(permission)+(supported?"":" — not available yet"),IsChecked=granted.Permissions.Contains(permission,StringComparer.Ordinal),IsEnabled=supported};permissions.Add((permission,box));body.Children.Add(box);}
            }
            if(declared.Origins.Length!=0){
                body.Children.Add(Label("Optional website access"));
                foreach(var origin in declared.Origins.Concat(granted.Origins).Distinct(StringComparer.Ordinal)){var box=new CheckBox{Content=StoreHostText(origin),IsChecked=granted.Origins.Contains(origin,StringComparer.Ordinal)};origins.Add((origin,box));body.Children.Add(box);}
            }
            if(declared.Empty)body.Children.Add(Label("This extension declares no optional access."));
            body.Children.Add(Label("Removing access stops new API operations. Reload affected pages to remove scripts or page changes the extension already made."));
            var notice=Label("");body.Children.Add(notice);
            var dialog=new ContentDialog{Title="Optional extension access",Content=new ScrollViewer{Content=body,MaxHeight=Math.Max(240,Math.Min(580,RootGrid.ActualHeight-210)),HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled},PrimaryButtonText="Save access",CloseButtonText="Cancel",DefaultButton=ContentDialogButton.Close};
            dialog.PrimaryButtonClick+=(_,args)=>{
                if(!Alive()){args.Cancel=true;notice.Text="The extension or browser profile changed.";return;}
                try{manager.ReplaceOptionalPermissions(package,new(permissions.Where(item=>item.Box.IsChecked==true).Select(item=>item.Value).ToArray(),origins.Where(item=>item.Box.IsChecked==true).Select(item=>item.Value).ToArray()));}
                catch(Exception error){args.Cancel=true;notice.Text=error.Message;}
            };
            await ShowAppDialogAsync(dialog);
        }catch(Exception error){if(Alive())await ShowAppDialogAsync(new ContentDialog{Title="Extension access unavailable",Content=error.Message,CloseButtonText="Close"});}
    }
}
