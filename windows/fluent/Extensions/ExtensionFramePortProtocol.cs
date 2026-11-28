using System.Text;
using System.Text.Json;

namespace SakerBrowser.Extensions;

internal sealed record ExtensionFramePortReply(bool Accepted,string? Error=null)
{
    internal static ExtensionFramePortReply Failed(string error)=>new(false,error);
    internal static readonly ExtensionFramePortReply Success=new(true);
}
// Only the native host constructs a peer after exact C participant checks. Its
// delegates retain that real selection; no URL/SourceId/legacy Endpoint is made.
internal sealed record ExtensionFramePortPeer(ExtensionFrameMessageSource Source,ExtensionFramePortKey Key,Func<bool> Current,
    Func<ulong,JsonElement,Task<ExtensionFramePortReply>> Deliver,Action<string?> Close)
{internal ulong EndpointEpoch=>Key.Endpoint;internal ulong PortEpoch=>Key.Port;}
internal sealed record ExtensionFramePortOpen(ExtensionFramePortPeer Peer,Task<ExtensionFramePortReply> Ready);
internal sealed record ExtensionFramePortTarget(ExtensionFrameMessageSource Source,ExtensionFramePortKey Key,Func<string,JsonElement,ExtensionFramePortOpen?> Open);
internal interface IExtensionFramePortRouter
{
    ExtensionFramePortBudget Budget {get;}
    Task<ExtensionFramePortReply> Connect(ExtensionFramePortPeer peer,string name,CancellationToken cancellation);
    void Opened(ExtensionFramePortPeer peer);
    Task<ExtensionFramePortReply> Post(ExtensionFramePortPeer peer,ulong sequence,JsonElement message,CancellationToken cancellation);
    void Closed(ExtensionFramePortPeer peer,string? error);
}
internal static class ExtensionFramePortProtocol
{
    internal const int MaximumName=1024,MaximumMessage=65536;
    internal static string Name(JsonElement value)
    {
        if(value.ValueKind!=JsonValueKind.String || value.GetString() is not {} name || Encoding.UTF8.GetByteCount(name)>MaximumName)throw new ArgumentException("Invalid extension Port name.");return name;
    }
    internal static string Name(string value)
    {if(Encoding.UTF8.GetByteCount(value)>MaximumName)throw new ArgumentException("Extension Port name exceeds its bound.");return value;}
    internal static (ulong Port,string Name) Connect(JsonElement value)
    {ExtensionFrameMessageEventProtocol.Keys(value,"portEpoch","name");var port=ExtensionFrameMessageEventProtocol.Number(value,"portEpoch");if((port&1)==0)throw new ArgumentException("Native creator Port epoch must be odd.");return(port,Name(value.GetProperty("name")));}
    internal static (ulong Port,ulong Sequence,JsonElement Message) Post(JsonElement value)
    {ExtensionFrameMessageEventProtocol.Keys(value,"portEpoch","sequence","message");var message=value.GetProperty("message");_=ExtensionFrameMessageEventProtocol.JSON(message);return(ExtensionFrameMessageEventProtocol.Number(value,"portEpoch"),ExtensionFrameMessageEventProtocol.Number(value,"sequence"),message);}
    internal static ulong Disconnect(JsonElement value)
    {ExtensionFrameMessageEventProtocol.Keys(value,"portEpoch");return ExtensionFrameMessageEventProtocol.Number(value,"portEpoch");}
    internal static (ulong Endpoint,ulong Port,ulong Sequence,uint Kind,bool Ok,string? Error) Credit(JsonElement value,bool timeout)
    {
        ExtensionFrameMessageEventProtocol.Keys(value,"endpointEpoch","portEpoch","sequence","eventKind","ok","error");
        var key=Key(value);var ok=value.GetProperty("ok").GetBoolean();var text=value.GetProperty("error");
        if(text.ValueKind!=JsonValueKind.String || text.GetString() is not {Length:<=512} error || error.Contains('\0') || ok && error.Length!=0 || timeout && ok)throw new ArgumentException("Invalid Port delivery credit.");
        return(key.Endpoint,key.Port,key.Sequence,key.Kind,ok,error.Length==0?null:error);
    }
    internal static (ulong Endpoint,ulong Port,ulong Sequence,uint Kind) Release(JsonElement value)
    {ExtensionFrameMessageEventProtocol.Keys(value,"endpointEpoch","portEpoch","sequence","eventKind");return Key(value);}
    private static (ulong Endpoint,ulong Port,ulong Sequence,uint Kind) Key(JsonElement value)
    {
        var kind=value.GetProperty("eventKind").GetUInt32();var sequence=ExtensionFrameMessageEventProtocol.Number(value,"sequence");
        if(kind is not (1 or 2 or 3) || kind!=2 && sequence!=1)throw new ArgumentException("Invalid Port event tuple.");
        return(ExtensionFrameMessageEventProtocol.Number(value,"endpointEpoch"),ExtensionFrameMessageEventProtocol.Number(value,"portEpoch"),sequence,kind);
    }
}
