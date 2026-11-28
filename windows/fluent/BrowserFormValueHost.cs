using System.Security.Cryptography;
using System.Text.Json;

namespace SakerBrowser;

internal sealed record BrowserFormValueProbe(string OperationId,EngineTab Tab,FormValueFillBinding Binding,IReadOnlyList<FormValueFieldMetadata> Fields);

internal sealed partial class WebKitHost
{
    private sealed record FormValueRequest(EngineTab Tab,IntPtr Page,long Generation,TaskCompletionSource<JsonElement> Completion);
    private readonly Dictionary<string,FormValueRequest> formValueRequests=[];
    private bool formValueBridgeAttached;

    private void RequireFormValueTarget(EngineTab tab)
    {
        ObjectDisposedException.ThrowIf(disposed,this);
        if(extensionBridge==null || !SupportsExtensionStyles)throw new InvalidOperationException("The browser saved-value adapter is unavailable.");
        if(tab.Closed || tab.IsExtensionHost || Selected!=tab || !tabs.Contains(tab) || tab.Page==IntPtr.Zero || tab.Loading || tab.RendererTerminated || tab.Error!="" || tab.DeferredRestoreUrl!=null || tab.CloseNegotiationPending || tab.ResourceDiscardPending)
            throw new InvalidOperationException("Select a loaded webpage before filling a saved value.");
        if(!formValueBridgeAttached){extensionBridge.BrowserNotification+=FormValueNotification;formValueBridgeAttached=true;}
    }
    private void FormValueNotification(string name,JsonElement data)
    {
        if(name!="FluentBrowser.FormValueResult" || data.ValueKind!=JsonValueKind.Object || !data.TryGetProperty("operationId",out var id) || id.ValueKind!=JsonValueKind.String || id.GetString() is not {} key || !formValueRequests.TryGetValue(key,out var request))return;
        if(!data.TryGetProperty("tabId",out var tab) || !tab.TryGetInt32(out var tabId) || tabId!=request.Tab.ExtensionTabId || !data.TryGetProperty("windowId",out var window) || !window.TryGetInt32(out var windowId) || windowId!=1)return;
        if(request.Tab.Page!=request.Page || request.Tab.DocumentGeneration!=request.Generation)return;
        request.Completion.TrySetResult(data);
    }
    private async Task<JsonElement> FormValueReplyAsync(EngineTab tab,string operation,Action send,CancellationToken cancellation)
    {
        RequireFormValueTarget(tab);cancellation.ThrowIfCancellationRequested();
        var completion=new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        if(!formValueRequests.TryAdd(operation,new(tab,tab.Page,tab.DocumentGeneration,completion)))throw new InvalidOperationException("A saved-value operation is already pending.");
        try{send();return await completion.Task.WaitAsync(TimeSpan.FromSeconds(5),cancellation);}
        catch{CancelFormValueProbe(tab,operation);throw;}
        finally{formValueRequests.Remove(operation);}
    }
    internal async Task<BrowserFormValueProbe> ProbeFormValuesAsync(EngineTab tab,CancellationToken cancellation=default)
    {
        RequireFormValueTarget(tab);var generation=tab.DocumentGeneration;var url=tab.Committed;var operation=Guid.NewGuid().ToString("N");
        var result=await FormValueReplyAsync(tab,operation,()=>extensionBridge!.SendToPage(tab.Page,"FluentBrowser.FormValueProbe",new {operationId=operation}),cancellation);
        try{
            RequireFormValueTarget(tab);
            if(tab.DocumentGeneration!=generation || tab.Committed!=url)throw new InvalidOperationException("The webpage changed; choose the field again.");
            if(!FormValueFlag(result,"ok") || FormValueRequired(result,"status",16)!="Ready" || !FormValueFlag(result,"isMainFrame"))throw new InvalidOperationException("This page has no supported form fields.");
            var document=FormValueRequired(result,"documentId",128);var navigation=FormValueRequired(result,"navigationId",128);var nativeUrl=FormValueRequired(result,"url",32768);
            if(nativeUrl!=url)throw new InvalidOperationException("The webpage address changed; choose the field again.");
            var binding=FormValueBinding(tab,document,navigation);var fields=new List<FormValueFieldMetadata>();var ids=new HashSet<string>(StringComparer.Ordinal);
            var collection=result.GetProperty("fields");if(collection.ValueKind!=JsonValueKind.Array)throw new InvalidDataException("Invalid saved-value response.");
            foreach(var field in collection.EnumerateArray()){
                if(fields.Count==64)throw new InvalidDataException("Too many form fields.");
                var fieldId=FormValueRequired(field,"fieldId",128);if(!ids.Add(fieldId))throw new InvalidDataException("Ambiguous form field response.");
                var type=FormValueRequired(field,"type",16);var maximum=field.GetProperty("maxLength").GetInt32();if(type is not ("text" or "search") || maximum< -1)throw new InvalidDataException("Invalid form field response.");
                fields.Add(new(FormValueRequired(field,"formId",128),fieldId,document,navigation,url,FormValueRequired(field,"actionUrl",32768),type,FormValueOptional(field,"nameHint",128),FormValueOptional(field,"idHint",128),maximum,FormValueBoolean(field,"nonempty"),true));
            }
            return new(operation,tab,binding,fields.AsReadOnly());
        }catch{CancelFormValueProbe(tab,operation);throw;}
    }
    private FormValueFillBinding FormValueBinding(EngineTab tab,string document,string navigation)=>new(tab.ExtensionTabId,1,document,navigation,tab.DocumentGeneration,tab.Committed,true,Selected==tab,!tabs.Contains(tab)||tab.DeferredRestoreUrl!=null||tab.ResourceDiscardPending,tab.RendererTerminated||tab.Closed||tab.Page==IntPtr.Zero||tab.Error!=""||tab.Loading||tab.CloseNegotiationPending||tab.IsExtensionHost);

    // This entry is intentionally NOT async: no vault span survives this call.
    // Caller compares the exact current vault snapshot before invoking it. Only
    // the owned binary buffer crosses the async boundary, and send copies it.
    internal Task<FormValueFillResult> FillFormValueAsync(BrowserFormValueProbe probe,FormValueFieldMetadata field,FormValueSavedScope saved,ReadOnlySpan<byte> valueUtf8,FormValueFillIntent intent,CancellationToken cancellation=default)
    {
        try{
            var tab=probe.Tab;RequireFormValueTarget(tab);cancellation.ThrowIfCancellationRequested();
            if(!probe.Fields.Any(candidate=>ReferenceEquals(candidate,field)))throw new InvalidOperationException("Choose a current form field.");
            var decision=FormValueSelectionPolicy.Revalidate(saved,probe.Binding,field,FormValueBinding(tab,probe.Binding.DocumentId,probe.Binding.NavigationId),field,intent);
            if(!decision.Allowed){CancelFormValueProbe(probe);return Task.FromResult(new FormValueFillResult(FormValueFillStatus.Refused));}
            var wire=BrowserFormValueWire.Encode(probe.OperationId,field,probe.Binding.CommittedUrl,intent.ApprovedLoopbackOrigin,valueUtf8,intent.AllowOverwrite);
            return SendFormValueAsync(probe,wire,cancellation);
        }catch{CancelFormValueProbe(probe);throw;}
    }
    private async Task<FormValueFillResult> SendFormValueAsync(BrowserFormValueProbe probe,byte[] wire,CancellationToken cancellation)
    {
        JsonElement result;
        try{
            result=await FormValueReplyAsync(probe.Tab,probe.OperationId,()=>{
                try{extensionBridge!.SendBrowserDataToPage(probe.Tab.Page,"FluentBrowser.FormValueFill",wire);}
                finally{CryptographicOperations.ZeroMemory(wire);}
            },cancellation);
        }finally{CryptographicOperations.ZeroMemory(wire);}
        // A lost/cancelled reply throws rather than claiming no DOM mutation.
        // Only an actual native terminal status produces a result.
        var status=FormValueRequired(result,"status",16) switch {
            "Changed"=>FormValueFillStatus.Changed,"NoChange"=>FormValueFillStatus.NoChange,
            "Refused"=>FormValueFillStatus.Refused,"Expired"=>FormValueFillStatus.Expired,
            _=>throw new InvalidDataException("Invalid saved-value outcome.")};
        if(FormValueBoolean(result,"ok")!=(status is FormValueFillStatus.Changed or FormValueFillStatus.NoChange))throw new InvalidDataException("Inconsistent saved-value outcome.");
        return new(status);
    }
    internal void CancelFormValueProbe(BrowserFormValueProbe probe)=>CancelFormValueProbe(probe.Tab,probe.OperationId);
    private void CancelFormValueProbe(EngineTab tab,string operation)
    {
        if(extensionBridge==null || tab.Page==IntPtr.Zero)return;
        try{extensionBridge.SendToPage(tab.Page,"FluentBrowser.FormValueCancel",new {operationId=operation});}catch(ObjectDisposedException){}
    }
    private void CancelFormValueRequests(EngineTab tab)
    {
        if(formValueBridgeAttached)CancelFormValueProbe(tab,"");
        foreach(var pair in formValueRequests.Where(pair=>pair.Value.Tab==tab).ToArray())pair.Value.Completion.TrySetCanceled();
    }
    private static string FormValueRequired(JsonElement value,string key,int bound)=>FormValueOptional(value,key,bound) is {Length:>0} text?text:throw new InvalidDataException("Invalid saved-value response.");
    private static string FormValueOptional(JsonElement value,string key,int bound)=>value.TryGetProperty(key,out var field)&&field.ValueKind==JsonValueKind.String&&field.GetString() is {} text&&text.Length<=bound&&!text.Any(char.IsControl)?text:throw new InvalidDataException("Invalid saved-value response.");
    private static bool FormValueFlag(JsonElement value,string key)=>value.TryGetProperty(key,out var field)&&field.ValueKind==JsonValueKind.True;
    private static bool FormValueBoolean(JsonElement value,string key)=>value.TryGetProperty(key,out var field)&&field.ValueKind is JsonValueKind.True or JsonValueKind.False?field.GetBoolean():throw new InvalidDataException("Invalid saved-value response.");
}
