using System.Security.Cryptography;
using System.Text.Json;

namespace SakerBrowser;

internal sealed record BrowserCredentialProbe(string OperationId,EngineTab Tab,CredentialFillBinding Binding,IReadOnlyList<CredentialFormMetadata> Forms);

internal sealed partial class WebKitHost
{
    private sealed record CredentialRequest(EngineTab Tab,TaskCompletionSource<JsonElement> Completion);
    private readonly Dictionary<string,CredentialRequest> credentialRequests=[];
    private bool credentialBridgeAttached;

    private void RequireCredentialTarget(EngineTab tab)
    {
        ObjectDisposedException.ThrowIf(disposed,this);
        if(extensionBridge==null || !SupportsExtensionStyles)throw new InvalidOperationException("The browser credential adapter is unavailable.");
        if(tab.Closed || tab.IsExtensionHost || Selected!=tab || tab.Page==IntPtr.Zero || tab.Loading || tab.RendererTerminated || tab.Error!="" || tab.DeferredRestoreUrl!=null || tab.CloseNegotiationPending || tab.ResourceDiscardPending)
            throw new InvalidOperationException("Select a loaded webpage before filling a saved password.");
        if(!credentialBridgeAttached){extensionBridge.BrowserNotification+=CredentialNotification;credentialBridgeAttached=true;}
    }
    private void CredentialNotification(string name,JsonElement data)
    {
        if(name!="FluentBrowser.AutofillResult" || data.ValueKind!=JsonValueKind.Object || !data.TryGetProperty("operationId",out var id) || id.ValueKind!=JsonValueKind.String)return;
        if(id.GetString() is not {} key || !credentialRequests.TryGetValue(key,out var request))return;
        if(!data.TryGetProperty("tabId",out var tab) || !tab.TryGetInt32(out var tabId) || tabId!=request.Tab.ExtensionTabId)return;
        request.Completion.TrySetResult(data);
    }
    private async Task<JsonElement> CredentialReplyAsync(EngineTab tab,string operation,Action send,CancellationToken cancellation)
    {
        RequireCredentialTarget(tab);
        var completion=new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        if(!credentialRequests.TryAdd(operation,new(tab,completion)))throw new InvalidOperationException("A credential operation is already pending.");
        try{send();return await completion.Task.WaitAsync(TimeSpan.FromSeconds(5),cancellation);}
        catch{CancelCredentialProbe(tab,operation);throw;}
        finally{credentialRequests.Remove(operation);}
    }
    internal async Task<BrowserCredentialProbe> ProbeCredentialsAsync(EngineTab tab,CancellationToken cancellation=default)
    {
        if(PasswordManagerPolicy.UsesExternalManagers)throw new NotSupportedException("Password filling is provided by the selected password manager extension.");
        RequireCredentialTarget(tab);var generation=tab.DocumentGeneration;var url=tab.Committed;var operation=Guid.NewGuid().ToString("N");
        var result=await CredentialReplyAsync(tab,operation,()=>extensionBridge!.SendToPage(tab.Page,"FluentBrowser.AutofillProbe",new {operationId=operation}),cancellation);
        try{
            RequireCredentialTarget(tab);
            if(tab.DocumentGeneration!=generation || tab.Committed!=url)throw new InvalidOperationException("The webpage changed; try filling again.");
            if(!result.GetProperty("ok").GetBoolean())throw new InvalidOperationException("This page has no supported sign-in form.");
            var document=Required(result,"documentId",128);var navigation=Required(result,"navigationId",128);
            var nativeUrl=Required(result,"url",32768);
            if(nativeUrl!=url)throw new InvalidOperationException("The webpage address changed; try filling again.");
            var binding=CredentialBinding(tab,document,navigation);
            var forms=new List<CredentialFormMetadata>();
            foreach(var form in result.GetProperty("forms").EnumerateArray()){
                if(forms.Count==16)throw new InvalidDataException("Too many sign-in forms.");
                forms.Add(new(Required(form,"formId",128),Optional(form,"usernameFieldId",128),Required(form,"passwordFieldId",128),document,navigation,url,Required(form,"actionUrl",32768),Flag(form,"usernamePresent"),Flag(form,"passwordPresent"),Flag(form,"usernameNonempty"),Flag(form,"passwordNonempty"),true));
            }
            return new(operation,tab,binding,forms);
        }catch{CancelCredentialProbe(tab,operation);throw;}
    }
    private CredentialFillBinding CredentialBinding(EngineTab tab,string document,string navigation)=>new(tab.ExtensionTabId,document,navigation,tab.DocumentGeneration,tab.Committed,true,Selected==tab,!tabs.Contains(tab)||tab.DeferredRestoreUrl!=null||tab.ResourceDiscardPending,tab.RendererTerminated||tab.Closed||tab.Page==IntPtr.Zero||tab.Error!=""||tab.Loading||tab.CloseNegotiationPending);
    internal async Task FillCredentialAsync(BrowserCredentialProbe probe,CredentialFormMetadata form,VaultPasswordMetadata credential,VaultPasswordReadLease secret,CredentialFillIntent intent,CancellationToken cancellation=default)
    {
        if(PasswordManagerPolicy.UsesExternalManagers)throw new NotSupportedException("Password filling is provided by the selected password manager extension.");
        var tab=probe.Tab;RequireCredentialTarget(tab);
        if(!probe.Forms.Contains(form))throw new InvalidOperationException("The sign-in form is no longer available.");
        var decision=CredentialSelectionPolicy.Revalidate(credential,probe.Binding,form,CredentialBinding(tab,probe.Binding.DocumentId,probe.Binding.NavigationId),form,intent);
        if(!decision.Allowed)throw new InvalidOperationException("The webpage or sign-in form changed, or the saved password belongs to another site.");
        var wire=BrowserCredentialWire.Encode(probe.OperationId,form,probe.Binding.CommittedUrl,intent.ApprovedLoopbackOrigin,secret.UsernameUtf8,secret.PasswordUtf8,intent.AllowOverwrite);
        JsonElement result;
        try{
            result=await CredentialReplyAsync(tab,probe.OperationId,()=>{
                // WKData copies bytes synchronously; wipe this sole wire buffer
                // immediately after posting, before awaiting the renderer reply.
                try{extensionBridge!.SendBrowserDataToPage(tab.Page,"FluentBrowser.AutofillFill",wire);}
                finally{CryptographicOperations.ZeroMemory(wire);}
            },cancellation);
        }finally{CryptographicOperations.ZeroMemory(wire);}
        if(!Flag(result,"ok") || !Flag(result,"filled"))throw new InvalidOperationException("The sign-in form changed or expired. No supported fill was completed; try again.");
    }
    internal void CancelCredentialProbe(BrowserCredentialProbe probe)=>CancelCredentialProbe(probe.Tab,probe.OperationId);
    private void CancelCredentialProbe(EngineTab tab,string operation)
    {
        if(extensionBridge==null || tab.Page==IntPtr.Zero)return;
        try{extensionBridge.SendToPage(tab.Page,"FluentBrowser.AutofillCancel",new {operationId=operation});}catch(ObjectDisposedException){}
    }
    private void CancelCredentialRequests(EngineTab tab)
    {
        if(credentialBridgeAttached)CancelCredentialProbe(tab,"");
        foreach(var pair in credentialRequests.Where(pair=>pair.Value.Tab==tab).ToArray())pair.Value.Completion.TrySetCanceled();
    }
    private static string Required(JsonElement value,string key,int bound)=>Optional(value,key,bound) is {Length:>0} text?text:throw new InvalidDataException("Invalid browser form response.");
    private static string Optional(JsonElement value,string key,int bound)=>value.TryGetProperty(key,out var field)&&field.ValueKind==JsonValueKind.String&&field.GetString() is {} text&&text.Length<=bound?text:throw new InvalidDataException("Invalid browser form response.");
    private static bool Flag(JsonElement value,string key)=>value.TryGetProperty(key,out var field)&&field.ValueKind==JsonValueKind.True;
}

