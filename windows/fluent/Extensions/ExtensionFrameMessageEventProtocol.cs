using System.Globalization;
using System.Text;
using System.Text.Json;

namespace SakerBrowser.Extensions;

internal sealed record ExtensionFrameEventReply(bool Ok,bool Handled,ExtensionFrameMessageReply Reply)
{
    internal static ExtensionFrameEventReply Failed(string error)=>new(false,false,ExtensionFrameMessageReply.Failed(error));
}
// All selectors come from native callback arguments. JSON carries only bounded
// revision/result data. Duplicate keys and ambiguous value/undefined/error
// combinations are rejected before any participant/continuation is changed.
internal static class ExtensionFrameMessageEventProtocol
{
    internal static void Keys(JsonElement value,params string[] allowed)
    {
        if(value.ValueKind!=JsonValueKind.Object)throw new ArgumentException("Expected native event object.");
        var seen=new HashSet<string>(StringComparer.Ordinal);
        foreach(var item in value.EnumerateObject())if(!seen.Add(item.Name) || !allowed.Contains(item.Name,StringComparer.Ordinal))throw new ArgumentException("Unexpected native event field.");
    }
    internal static ulong Number(JsonElement value,string key)
    {
        if(!value.TryGetProperty(key,out var field) || field.ValueKind!=JsonValueKind.String || field.GetString() is not {} text || !ulong.TryParse(text,NumberStyles.None,CultureInfo.InvariantCulture,out var result) || result==0 || result.ToString(CultureInfo.InvariantCulture)!=text)throw new ArgumentException("Invalid native event identifier.");return result;
    }
    internal static (ulong Revision,bool Enabled) Interest(JsonElement value)
    {
        Keys(value,"revision","enabled");return(Number(value,"revision"),value.GetProperty("enabled").GetBoolean());
    }
    internal static (ulong Endpoint,ulong Delivery,ExtensionFrameEventReply Result) Result(JsonElement value)
    {
        Keys(value,"endpointEpoch","deliveryId","ok","handled","response","responseUndefined","error");var endpoint=Number(value,"endpointEpoch");var id=Number(value,"deliveryId");var ok=value.GetProperty("ok").GetBoolean();var handled=value.GetProperty("handled").GetBoolean();
        var undefined=value.GetProperty("responseUndefined").GetBoolean();var hasResponse=value.TryGetProperty("response",out var response);
        string? error=null;if(value.TryGetProperty("error",out var errorValue)){if(errorValue.ValueKind!=JsonValueKind.String || (error=errorValue.GetString()) is not {Length:<=512} || error.Contains('\0'))throw new ArgumentException("Invalid native event error.");if(error.Length==0)error=null;}
        if(!ok){if(hasResponse && response.ValueKind!=JsonValueKind.Null || !undefined)throw new ArgumentException("Ambiguous failed delivery.");return(endpoint,id,ExtensionFrameEventReply.Failed(error??"Extension message failed."));}
        if(error!=null || !handled && !undefined || !handled && hasResponse && response.ValueKind!=JsonValueKind.Null || undefined && hasResponse && response.ValueKind!=JsonValueKind.Null || handled && !undefined && !hasResponse)throw new ArgumentException("Ambiguous native response.");
        var json=handled && !undefined?response.GetRawText():null;
        if(json!=null && Encoding.UTF8.GetByteCount(json)>ExtensionFrameRuntimeHost.MaximumJSONBytes)throw new ArgumentException("Native response exceeds its bound.");
        return(endpoint,id,new(true,handled,new(json,!handled || undefined,null)));
    }
    // Kind111 is actual wire cleanup after semantic/Document retirement. It
    // carries no response and must never need a live native Document or owner.
    internal static (ulong Endpoint,ulong Delivery) WireReleased(JsonElement value)
    {
        Keys(value,"endpointEpoch","deliveryId");return(Number(value,"endpointEpoch"),Number(value,"deliveryId"));
    }
    internal static (ulong Endpoint,ulong Delivery) Timeout(JsonElement value)
    {
        var result=Result(value);
        if(result.Result.Ok || value.GetProperty("handled").GetBoolean() || !value.GetProperty("responseUndefined").GetBoolean() || value.TryGetProperty("response",out _))throw new ArgumentException("Invalid semantic timeout notification.");
        return(result.Endpoint,result.Delivery);
    }
    internal static string JSON(JsonElement value)
    {
        var json=value.GetRawText();if(Encoding.UTF8.GetByteCount(json)>ExtensionFrameRuntimeHost.MaximumJSONBytes)throw new ArgumentException("Private message exceeds its bound.");
        using var parsed=JsonDocument.Parse(json,new JsonDocumentOptions{MaxDepth=64});return json;
    }
}
