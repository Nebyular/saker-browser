using System.Text;
using System.Text.Json;

namespace SakerBrowser.Extensions;

internal sealed record ExtensionNotificationOptions(string Title,string Message,string ContextMessage,string IconUrl,string[] Buttons,bool Clickable=true,int Priority=0)
{
    internal object Wire=>new{type="basic",title=Title,message=Message,contextMessage=ContextMessage,iconUrl=IconUrl,buttons=Buttons.Select(title=>new{title}).ToArray(),isClickable=Clickable,priority=Priority};
    internal int TextBytes=>Encoding.UTF8.GetByteCount(Title+Message+ContextMessage+IconUrl+string.Concat(Buttons));
    internal static ExtensionNotificationOptions Parse(JsonElement value,ExtensionNotificationOptions? previous=null)
    {
        if(value.ValueKind!=JsonValueKind.Object)throw new ArgumentException("Expected notification options.");
        var seen=new HashSet<string>(StringComparer.Ordinal);
        foreach(var field in value.EnumerateObject())if(!seen.Add(field.Name) || field.Name is not ("type" or "title" or "message" or "iconUrl" or "contextMessage" or "buttons" or "isClickable" or "priority" or "requireInteraction" or "silent"))throw new NotSupportedException("This notification option is not supported.");
        string Read(string key,int max,string fallback){
            if(!value.TryGetProperty(key,out var field))return fallback;
            if(field.ValueKind!=JsonValueKind.String || field.GetString() is not {} text || text.Length>max || text.Contains('\0'))throw new ArgumentException("Invalid notification "+key+".");return text;
        }
        if(previous==null && (!seen.Contains("type") || !seen.Contains("title") || !seen.Contains("message")))throw new ArgumentException("Basic notifications require type, title and message.");
        if(Read("type",32,"basic")!="basic")throw new NotSupportedException("Only basic notifications are supported.");
        foreach(var key in new[]{"isClickable","requireInteraction","silent"})if(value.TryGetProperty(key,out var boolean) && boolean.ValueKind is not (JsonValueKind.True or JsonValueKind.False))throw new ArgumentException("Expected Boolean notification option.");
        var buttons=previous?.Buttons??[];
        if(value.TryGetProperty("buttons",out var list)){
            if(list.ValueKind!=JsonValueKind.Array || list.GetArrayLength()>2)throw new ArgumentException("At most two notification buttons are supported.");
            buttons=list.EnumerateArray().Select(button=>{
                if(button.ValueKind!=JsonValueKind.Object || button.EnumerateObject().Count()!=1 || !button.TryGetProperty("title",out var title) || title.ValueKind!=JsonValueKind.String || title.GetString() is not {Length:>0 and <=80} text || text.Contains('\0'))throw new ArgumentException("Notification buttons require one title; button images are unavailable.");return text;
            }).ToArray();
        }
        var priority=previous?.Priority??0;
        if(value.TryGetProperty("priority",out var number) && (!number.TryGetInt32(out priority) || priority is <-2 or >2))throw new ArgumentException("Invalid notification priority.");
        var result=new ExtensionNotificationOptions(Read("title",256,previous?.Title??""),Read("message",4096,previous?.Message??""),Read("contextMessage",512,previous?.ContextMessage??""),Read("iconUrl",2048,previous?.IconUrl??""),buttons,value.TryGetProperty("isClickable",out var clickable)?clickable.GetBoolean():previous?.Clickable??true,priority);
        if(result.TextBytes>16*1024)throw new ArgumentException("Notification text exceeds16 KiB.");return result;
    }
}

internal sealed record ExtensionNotificationView(string Key,string Token,string ExtensionName,ExtensionNotificationOptions Options,byte[]? Icon);
internal interface IExtensionNotificationHost
{
    bool Available {get;}
    // Both operations run on the browser dispatcher outside sync bundle IPC.
    // Show replaces the exact key, and must not synthesize click/close events.
    void Show(ExtensionNotificationView value,Action<string,int> interaction);
    void Remove(string key);
}

internal sealed partial class ExtensionManager
{
    internal byte[] ReadNotificationIcon(InstalledExtension owner,string relative,CancellationToken cancellation)
    {
        PackageFiles files;
        lock(gate){if(!installed.Any(value=>ReferenceEquals(value,owner) && value.Enabled && value.Unsupported.Length==0))throw new UnauthorizedAccessException("The notification package changed.");files=Files(owner);}
        cancellation.ThrowIfCancellationRequested();
        var bytes=files.Read(NormalizeResourcePath(relative),512*1024);
        if(bytes.Length==0)throw new InvalidDataException("Notification icon exceeds512 KiB.");
        cancellation.ThrowIfCancellationRequested();
        lock(gate)if(!installed.Any(value=>ReferenceEquals(value,owner) && value.Enabled && value.Unsupported.Length==0))throw new UnauthorizedAccessException("The notification package changed.");
        return bytes;
    }
    internal static string NotificationIconPath(string value,string ownerId)
    {
        if(value.Length==0)return "";
        string path=value;
        if(!value.StartsWith("/",StringComparison.Ordinal) && Uri.TryCreate(value,UriKind.Absolute,out var absolute)){
            if(absolute.Scheme!="moz-extension" || absolute.Host!=ownerId || !absolute.IsDefaultPort || absolute.UserInfo.Length!=0 || absolute.Query.Length!=0 || absolute.Fragment.Length!=0)throw new UnauthorizedAccessException("Notification icons must belong to the current extension package.");path=absolute.AbsolutePath;
        }else if(value.StartsWith("//",StringComparison.Ordinal) || value.IndexOfAny(['?','#',':'])>=0)throw new UnauthorizedAccessException("Notification icons must be package resources.");
        path=NormalizeResourcePath(Uri.UnescapeDataString(path));
        if(Path.GetExtension(path).ToLowerInvariant() is not (".png" or ".jpg" or ".jpeg" or ".gif" or ".bmp" or ".ico"))throw new NotSupportedException("Notification icons currently support packaged raster images only.");return path;
    }
}
