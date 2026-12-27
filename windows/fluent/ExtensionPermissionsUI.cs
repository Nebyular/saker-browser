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
        // The name and the summary stay above the scrolling list, so that neither the
        // name nor a long list can hide how much is requested.
        var origins=BroadestFirst(request.Requested.Origins);if(origins.Contains("*://*/*",StringComparer.Ordinal))origins=["*://*/*"];
        var body=Form();var name=Label(ExtensionDisplayName(request.Name)+" wants additional access in this browser profile.");name.MaxLines=3;name.TextTrimming=TextTrimming.CharacterEllipsis;
        if(request.Requested.Permissions.Length!=0){body.Children.Add(Label("Browser permissions"));foreach(var item in request.Requested.Permissions)body.Children.Add(Label("• "+StorePermissionText(item)));}
        if(origins.Length!=0){body.Children.Add(Label("Website access"));foreach(var item in origins)body.Children.Add(Label("• "+StoreHostText(item)));}
        body.Children.Add(Label("You can remove optional access later in Extensions → Manage optional access."));
        var content=Form();content.Children.Add(name);
        if(origins.Length!=0){var summary=Label(CoversAllWebsites(origins)?"It asks for access to all websites.":origins.Length==1?"It asks for access to one website address.":$"It asks for access to {origins.Length:N0} website addresses.");summary.FontWeight=Microsoft.UI.Text.FontWeights.SemiBold;content.Children.Add(summary);}
        content.Children.Add(new ScrollViewer{Content=body,MaxHeight=Math.Max(160,Math.Min(440,RootGrid.ActualHeight-320)),HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled});
        var dialog=new ContentDialog{Title="Allow additional extension access?",Content=content,PrimaryButtonText="Allow",CloseButtonText="Don't allow",DefaultButton=ContentDialogButton.Close};
        var result=await ShowAppDialogAsync(dialog,consentDelay:true);
        return result==ContentDialogResult.Primary && !closing && !windowCloseRequested && ReferenceEquals(profile,owner) && ReferenceEquals(extensions,manager)
            && manager.Installed.Any(value=>ReferenceEquals(value,package) && value.Enabled);
    }

    private static string ExtensionDisplayName(string name)=>DisplayText.Clean(name) is {Length:>0} clean?clean:"Unnamed extension";
    private static string PatternHost(string pattern)
    {
        if(pattern=="<all_urls>")return "*";
        var split=pattern.IndexOf("://",StringComparison.Ordinal);if(split<0 || pattern.StartsWith("file:",StringComparison.Ordinal))return "";
        var rest=pattern[(split+3)..];var slash=rest.IndexOf('/');return slash<0?rest:rest[..slash];
    }
    private static bool CoversAllWebsites(IEnumerable<string> patterns)=>patterns.Any(pattern=>PatternHost(pattern)=="*");
    // The extension chooses the order of its list; show the widest access first.
    private static string[] BroadestFirst(IEnumerable<string> patterns)=>patterns.Distinct(StringComparer.Ordinal)
        .OrderBy(pattern=>pattern is "<all_urls>" or "*://*/*"?0:PatternHost(pattern) switch{"*"=>1,var host when host.StartsWith("*.",StringComparison.Ordinal)=>2,_=>3})
        .ThenBy(pattern=>PatternHost(pattern).Count(value=>value=='.')).ToArray();

    private async void ShowOptionalExtensionAccess(string id)
    {
        if(closing || appDialogActive || extensions is not {} manager)return;
        var owner=profile;var package=manager.Installed.SingleOrDefault(value=>value.Id==id);if(package==null)return;
        bool Alive()=>!closing && !windowCloseRequested && ReferenceEquals(profile,owner) && ReferenceEquals(extensions,manager) && manager.Installed.Any(value=>ReferenceEquals(value,package));
        try{
            var declared=manager.DeclaredOptionalPermissions(package);var granted=manager.GrantedOptionalPermissions(package);
            var body=Form();body.Children.Add(Label(ExtensionDisplayName(package.Name)));body.Children.Add(Label("Choose the optional browser and website access this extension can use. Required manifest permissions remain part of enabling the extension."));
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
