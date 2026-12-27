using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using SakerBrowser.Extensions;

namespace SakerBrowser;

internal sealed record BrowserNavigationFrame(int FrameId,int ParentFrameId,string Url,string Origin,bool ErrorOccurred);

internal sealed partial class WebKitHost
{
    internal bool SupportsExtensionFrameInventory=>nativeModule!=IntPtr.Zero && NativeLibrary.TryGetExport(nativeModule,"WKPageCopyBrowserFrameInventoryV1",out _);

    private EngineTab NavigationInventoryTarget(InstalledExtension owner,int tabId)
    {
        ObjectDisposedException.ThrowIf(disposed,this);
        var tab=tabs.SingleOrDefault(value=>value.ExtensionTabId==tabId && !value.Closed && !value.RendererTerminated && value.Page!=IntPtr.Zero)
            ??throw new KeyNotFoundException("The navigation tab is no longer open.");
        if(tab.IsExtensionHost && (!ReferenceEquals(tab.PrivateViewOwner,owner) || tab.ExtensionOwnerId!=owner.Id
            || tab.PrivateViewLease is not {} lease || extensionBridge?.IsCurrentCreationLease(lease)!=true
            || tab.ExtensionSurfaceRetired || tab.ExtensionSurfaceRetirementPending || !OwnedExtensionPageIsIsolated(tab.Page,owner.Id)))
            throw new UnauthorizedAccessException("The navigation tab does not belong to this extension.");
        return tab;
    }

    internal IReadOnlyList<BrowserNavigationFrame> ExtensionNavigationFrames(InstalledExtension owner,int tabId)
    {
        if(!SupportsExtensionFrameInventory)throw new NotSupportedException("Native frame enumeration is unavailable in this engine.");
        var tab=NavigationInventoryTarget(owner,tabId);var page=tab.Page;var generation=tab.DocumentGeneration;
        // This native export reads UI proxy state only; it cannot evaluate
        // JavaScript, send synchronous IPC, or materialize deferred pages.
        var text=WK.TakeString(FrameInventoryNative.WKPageCopyBrowserFrameInventoryV1(page));
        if(text.Length is <1 or >1024*1024)throw new InvalidDataException("The native frame inventory is unavailable or exceeds its bound.");
        using var parsed=JsonDocument.Parse(text,new JsonDocumentOptions{MaxDepth=16});var root=parsed.RootElement;
        if(root.GetProperty("version").GetInt32()!=1 || !root.GetProperty("complete").GetBoolean())throw new InvalidDataException("The native frame inventory is incomplete.");
        var array=root.GetProperty("frames");if(array.ValueKind!=JsonValueKind.Array || array.GetArrayLength() is <1 or >1024)throw new InvalidDataException("Invalid native frame count.");
        static string Identifier(JsonElement item,string key)
        {
            var value=item.GetProperty(key).GetString();
            if(value is not {Length:>0 and <=20} || !ulong.TryParse(value,NumberStyles.None,CultureInfo.InvariantCulture,out _))throw new InvalidDataException("Invalid native frame identifier.");
            return value;
        }
        static string Field(JsonElement item,string key)
        {var value=item.GetProperty(key).GetString();return value is {Length:<=8192}?value:throw new InvalidDataException("Invalid native frame text.");}
        var main=Identifier(root,"mainNativeFrameId");
        var native=new Dictionary<string,(string Parent,bool Main,string Url,string Origin,bool Error)>(StringComparer.Ordinal);
        foreach(var item in array.EnumerateArray()){
            var id=Identifier(item,"nativeFrameId");var parent=Identifier(item,"nativeParentFrameId");var isMain=item.GetProperty("isMainFrame").GetBoolean();
            if(id=="0" || isMain!=(id==main) || isMain!=(parent=="0") || !native.TryAdd(id,(parent,isMain,Field(item,"url"),Field(item,"origin"),item.GetProperty("errorOccurred").GetBoolean())))throw new InvalidDataException("The native frame tree has inconsistent identities.");
        }
        if(!native.ContainsKey(main))throw new InvalidDataException("The native frame tree has no main frame.");
        foreach(var pair in native){
            var parent=pair.Value.Parent;var visited=new HashSet<string>(StringComparer.Ordinal){pair.Key};var depth=0;
            while(parent!="0"){
                if(++depth>128 || !visited.Add(parent) || !native.TryGetValue(parent,out var ancestor))throw new InvalidDataException("The native frame ancestry is invalid.");
                parent=ancestor.Parent;
            }
        }
        var expected=NetworkFrameNative.WKPageGetMainFrame(page);
        if(expected==IntPtr.Zero || NativeNetworkFrameIdentity(expected).ToString(CultureInfo.InvariantCulture)!=main
            || tab.Page!=page || tab.DocumentGeneration!=generation || !ReferenceEquals(NavigationInventoryTarget(owner,tabId),tab))throw new OperationCanceledException("The navigation document changed during enumeration.");
        var result=new List<BrowserNavigationFrame>(native.Count);
        foreach(var pair in native){var value=pair.Value;result.Add(new(NetworkFrameId(tab,pair.Key,value.Main),value.Main?-1:NetworkFrameId(tab,value.Parent,value.Parent==main),value.Url,value.Origin,value.Error));}
        return result;
    }

    // The address that decides access for a child frame whose own document is
    // still blank: the nearest ancestor with a website address. It comes from
    // the browser's own frame tree, never from the page's process. Empty: refuse.
    internal string BlankFramePrincipal(EngineTab tab,string nativeFrameId)
    {
        if(disposed || tab.Closed || tab.RendererTerminated || tab.IsExtensionHost || tab.Page==IntPtr.Zero || !SupportsExtensionFrameInventory)return "";
        try{
            var text=WK.TakeString(FrameInventoryNative.WKPageCopyBrowserFrameInventoryV1(tab.Page));if(text.Length is <1 or >1024*1024)return "";
            using var parsed=JsonDocument.Parse(text,new JsonDocumentOptions{MaxDepth=16});var root=parsed.RootElement;
            if(root.GetProperty("version").GetInt32()!=1 || !root.GetProperty("complete").GetBoolean())return "";
            var frames=root.GetProperty("frames").EnumerateArray().ToDictionary(item=>item.GetProperty("nativeFrameId").GetString()??"",item=>(Parent:item.GetProperty("nativeParentFrameId").GetString()??"",Url:item.GetProperty("url").GetString()??""),StringComparer.Ordinal);
            var id=nativeFrameId;
            for(var depth=0;depth<=128;depth++){
                if(!frames.TryGetValue(id,out var frame) || frame.Parent is "" or "0" || !frames.TryGetValue(frame.Parent,out var parent))return "";
                if(Uri.TryCreate(parent.Url,UriKind.Absolute,out var url) && url.Scheme is "http" or "https")return url.UserInfo.Length==0 && !parent.Url.Any(char.IsControl)?parent.Url:"";
                if(!IsBlankDocument(parent.Url))return "";
                id=frame.Parent;
            }
        }catch(Exception error) when(error is JsonException or KeyNotFoundException or InvalidOperationException or ArgumentException or FormatException){}
        return "";
    }
    internal static bool IsBlankDocument(string address)=>address.Split('?','#')[0] is "" or "about:blank" or "about:srcdoc";

    private static class FrameInventoryNative
    {
        [DllImport("WebKit2.dll",CallingConvention=CallingConvention.Cdecl)]internal static extern IntPtr WKPageCopyBrowserFrameInventoryV1(IntPtr page);
    }
}
