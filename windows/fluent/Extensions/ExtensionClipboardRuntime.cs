using System.Diagnostics;
using System.Text.Json;

namespace SakerBrowser.Extensions;

internal sealed partial class ExtensionRuntimeCoordinator
{
    private sealed class ClipboardWrite(string token,Endpoint sender,InstalledExtension owner,NativeCreationLease? creation,string text)
    {
        internal readonly string Token=token;
        internal readonly Endpoint Sender=sender;
        internal readonly InstalledExtension Owner=owner;
        internal readonly NativeCreationLease? Creation=creation;
        internal readonly int Bytes=checked(text.Length*2);
        internal string? Text=text;
    }
    private readonly Dictionary<string,ClipboardWrite> clipboardWrites=[];
    private int clipboardWriteBytes;
    private bool clipboardReconcileQueued;
    private bool CurrentClipboardCaller(Endpoint sender,InstalledExtension owner)
    {
        if(disposed || !ExtensionClipboardNative.Supported || !manager.Installed.Any(value=>ReferenceEquals(value,owner) && value.Enabled && value.Unsupported.Length==0)
            || !manager.HasPermission(owner,"clipboardWrite") || !endpoints.TryGetValue(sender.DocumentId,out var live) || live!=sender || !bridge.IsCurrentNativeIdentity(sender.NativeCreation))return false;
        if(sender.Role is "background" or "popup" or "options")return sender.NativeCreation?.Role==1;
        // The adapter supplies actual current Document facts, not caller URLs.
        // Inherited about:blank/srcdoc and pending extension-frame principals
        // stay outside this first projection, even if an ancestor is HTTPS.
        return sender.Role=="content" && sender.NativeCreation is {Role:2,Inherited:false} native
            && Uri.TryCreate(native.ActualUrl,UriKind.Absolute,out var actual) && actual.Scheme=="https" && native.EffectiveUrl==native.ActualUrl
            && sender.Url==native.ActualUrl && sender.EffectiveUrl==native.ActualUrl;
    }
    private object DispatchClipboard(Endpoint sender,string method,JsonElement args)
    {
        if(method!="clipboard.writeText")throw new NotSupportedException("Only text clipboard writes are implemented.");
        Keys(args,"text");var owner=EnabledExtension(sender.Id);
        if(!CurrentClipboardCaller(sender,owner))throw new UnauthorizedAccessException("Clipboard access requires a current authorized secure extension context and clipboardWrite permission.");
        if(!args.TryGetProperty("text",out var value) || value.ValueKind!=JsonValueKind.String)throw new ArgumentException("Clipboard text must be a string.");
        var text=value.GetString()!;if(text.Length>65536)throw new InvalidOperationException("Clipboard text exceeds the 64 Ki character limit.");
        var bytes=checked(text.Length*2);
        RequirePendingSpace(sender);
        if(clipboardWrites.Count>=16 || clipboardWrites.Values.Count(item=>item.Owner.Id==owner.Id)>=4
            || clipboardWriteBytes+bytes>512*1024 || clipboardWrites.Values.Where(item=>item.Owner.Id==owner.Id).Sum(item=>item.Bytes)+bytes>256*1024)throw new InvalidOperationException("Clipboard write queue is full.");
        var token=Token();var write=new ClipboardWrite(token,sender,owner,bridge.CaptureCreationLease(),text);
        pending[token]=new(sender,Stopwatch.GetTimestamp()+IdleTicks){DiagnosticName="clipboard.writeText"};clipboardWrites.Add(token,write);clipboardWriteBytes+=bytes;
        if(!TryQueueCreationWork(()=>RunClipboardWrite(write),()=>FinishClipboardWrite(write,"The clipboard caller was retired."))){ForgetClipboardWrite(write);pending.Remove(token);throw new InvalidOperationException("Clipboard write could not be queued.");}
        return new{pendingId=token};
    }
    private void RunClipboardWrite(ClipboardWrite write)
    {
        if(!clipboardWrites.TryGetValue(write.Token,out var current) || !ReferenceEquals(current,write))return;
        try{
            if(!dispatcher.HasThreadAccess || !pending.ContainsKey(write.Token) || !bridge.IsCurrentCreationLease(write.Creation) || !CurrentClipboardCaller(write.Sender,write.Owner))throw new UnauthorizedAccessException();
            // Repeat the manager's actual content-script/static/dynamic/registered
            // grant checks after leaving synchronous IPC. No DOM or clipboard API
            // is invoked during the initial injected-bundle request.
            _=Local(write.Sender,"runtime.id",JsonSerializer.SerializeToElement<object?>(null));
            if(!ExtensionClipboardNative.WriteText(write.Text!))throw new InvalidOperationException();
            FinishClipboardWrite(write,null);
        }catch{
            // API/COM errors must not echo user text or a native data payload.
            // Windows false (busy/unavailable/focus) is a failed promise too.
            FinishClipboardWrite(write,"Windows clipboard text could not be written.");
        }
    }
    private void ForgetClipboardWrite(ClipboardWrite write)
    {
        if(clipboardWrites.TryGetValue(write.Token,out var current) && ReferenceEquals(current,write)){clipboardWrites.Remove(write.Token);clipboardWriteBytes-=write.Bytes;write.Text=null;}
    }
    private void FinishClipboardWrite(ClipboardWrite write,string? error)
    {
        ForgetClipboardWrite(write);if(!disposed && pending.ContainsKey(write.Token))Reply(write.Token,null,error,true);
    }
    private bool HasClipboardWork(string id)=>clipboardWrites.Values.Any(value=>value.Owner.Id==id);
    private void RemoveClipboardEndpoint(Endpoint endpoint)
    {
        foreach(var write in clipboardWrites.Values.Where(value=>value.Sender==endpoint).ToArray())FinishClipboardWrite(write,"The clipboard caller was closed.");
    }
    private void InvalidateClipboardWrites()
    {
        if(disposed || clipboardReconcileQueued)return;clipboardReconcileQueued=true;
        dispatcher.TryEnqueue(()=>{
            clipboardReconcileQueued=false;if(disposed)return;
            foreach(var write in clipboardWrites.Values.Where(value=>!bridge.IsCurrentCreationLease(value.Creation) || !CurrentClipboardCaller(value.Sender,value.Owner)).ToArray())FinishClipboardWrite(write,"Clipboard access was revoked.");
        });
    }
    private void DisposeClipboardWrites()
    {
        foreach(var write in clipboardWrites.Values)write.Text=null;
        clipboardWrites.Clear();clipboardWriteBytes=0;
    }
}
