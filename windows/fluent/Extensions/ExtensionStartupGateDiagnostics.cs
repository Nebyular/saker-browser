using System.Text.Json;

namespace SakerBrowser.Extensions;

// Observations only. The coordinator confines this object to its UI dispatcher.
// Every output is a fixed label. Never retain/serialize payloads or inspect URLs,
// IDs, restore JSON, errors or package-controlled getters. The one initial-view
// observation compares only its source-bound public discriminator literals.
internal sealed class ExtensionStartupGateDiagnostics(Action<string> write)
{
    internal enum Gate { Config, Restore, ActiveTab }
    internal enum Event { Admitted, Settled, Delivery, Abandoned, BudgetExhausted }
    internal enum Outcome { Unobserved, TransportSuccess, TransportError, Timeout, NoReceiver, SendReturnedUnobserved, DropRetired, SendThrew, QueueRejected, SenderRetired, Disposed }
    internal enum Type { Unobserved, Missing, Undefined, Null, Object, Array, String, Number, Boolean, Unsupported }
    internal enum Tag { Unobserved, Success, Error, NoListener, Other }
    internal enum Responder { None, Background, Popup, Tab }
    internal sealed class Trace(Gate gate,int sample)
    {
        internal readonly Gate Kind=gate;
        internal readonly int Sample=sample;
        internal bool Settled,Closed;
        internal Type Outer=Type.Unobserved,Data=Type.Unobserved;
        internal Tag Protocol=Tag.Unobserved;
        internal Responder Winner=Responder.None;
    }
    private readonly int[] admitted=new int[3];
    private readonly bool[] exhausted=new bool[3];
    private enum ClientPhase { Registered,AckRejected,AckThrew,ReplyMatched,ReplyMissing,ReplyReturned,ReplyThrew,Timeout,TagMismatch,BudgetExhausted }
    private readonly bool[] clientSeen=new bool[3*5*9];
    private readonly bool[] callbackInputSeen=new bool[4];
    private int clientRows;
    private bool clientBudgetReported,clientStopped;

    // Internal transport metadata only; never an extension API result. Unknown
    // trace values cannot manufacture an unbounded tag or a real identifier.
    internal static string? WireTag(Trace? trace)=>trace==null?null:(trace.Kind,trace.Sample) switch {
        (Gate.Config,1)=>"config:one",(Gate.Config,2)=>"config:two",(Gate.Config,3)=>"config:three",(Gate.Config,4)=>"config:four",
        (Gate.Restore,1)=>"restore:one",(Gate.Restore,2)=>"restore:two",(Gate.Restore,3)=>"restore:three",(Gate.Restore,4)=>"restore:four",
        (Gate.ActiveTab,1)=>"active-tab:one",(Gate.ActiveTab,2)=>"active-tab:two",(Gate.ActiveTab,3)=>"active-tab:three",(Gate.ActiveTab,4)=>"active-tab:four",_=>null};

    internal void StopClient()=>clientStopped=true;
    internal void Client(string role,bool authenticated,JsonElement args)
    {
        try{
            if(clientStopped || role!="popup" || !authenticated || args.ValueKind!=JsonValueKind.Object
                || !args.TryGetProperty("kind",out var kindValue) || kindValue.ValueKind!=JsonValueKind.String
                || !args.TryGetProperty("sample",out var sampleValue) || sampleValue.ValueKind!=JsonValueKind.String
                || !args.TryGetProperty("phase",out var phaseValue) || phaseValue.ValueKind!=JsonValueKind.String)return;
            Gate kind;
            if(kindValue.ValueEquals("config"))kind=Gate.Config;
            else if(kindValue.ValueEquals("restore"))kind=Gate.Restore;
            else if(kindValue.ValueEquals("active-tab"))kind=Gate.ActiveTab;
            else return;
            int sample;
            if(sampleValue.ValueEquals("none"))sample=0;
            else if(sampleValue.ValueEquals("one"))sample=1;
            else if(sampleValue.ValueEquals("two"))sample=2;
            else if(sampleValue.ValueEquals("three"))sample=3;
            else if(sampleValue.ValueEquals("four"))sample=4;
            else return;
            if(phaseValue.ValueEquals("input")){if(kind==Gate.Config && sample is >=1 and <=4)CallbackInput(sample,args);return;}
            ClientPhase phase;
            if(phaseValue.ValueEquals("registered"))phase=ClientPhase.Registered;
            else if(phaseValue.ValueEquals("ack-rejected"))phase=ClientPhase.AckRejected;
            else if(phaseValue.ValueEquals("ack-threw"))phase=ClientPhase.AckThrew;
            else if(phaseValue.ValueEquals("reply-matched"))phase=ClientPhase.ReplyMatched;
            else if(phaseValue.ValueEquals("reply-missing"))phase=ClientPhase.ReplyMissing;
            else if(phaseValue.ValueEquals("reply-returned"))phase=ClientPhase.ReplyReturned;
            else if(phaseValue.ValueEquals("reply-threw"))phase=ClientPhase.ReplyThrew;
            else if(phaseValue.ValueEquals("timeout"))phase=ClientPhase.Timeout;
            else if(phaseValue.ValueEquals("tag-mismatch"))phase=ClientPhase.TagMismatch;
            else if(phaseValue.ValueEquals("budget-exhausted"))phase=ClientPhase.BudgetExhausted;
            else return;
            if(phase!=ClientPhase.BudgetExhausted){
                int index=(int)kind*5*9+sample*9+(int)phase;
                if(clientSeen[index])return;
                clientSeen[index]=true;
                if(clientRows<64){clientRows++;EmitClient(kind,sample,phase);return;}
            }
            if(clientBudgetReported)return;
            clientBudgetReported=true;EmitClient(kind,sample,ClientPhase.BudgetExhausted);
        }catch{/* Malformed metadata and logger failure cannot change an API. */}
    }
    // Independent of v1 client/gate quotas. Consume one valid row per admitted
    // config sample, before the logger, and retain no response or endpoint data.
    private void CallbackInput(int sample,JsonElement args)
    {
        if(callbackInputSeen[sample-1])return;
        string? outer=CallbackType(args,"outer",false),data=CallbackType(args,"data",true),tag=null,lastError=null,route=null;
        if(outer==null || data==null || !args.TryGetProperty("tag",out var tagValue) || tagValue.ValueKind!=JsonValueKind.String
            || !args.TryGetProperty("lastError",out var errorValue) || errorValue.ValueKind!=JsonValueKind.String
            || !args.TryGetProperty("route",out var routeValue) || routeValue.ValueKind!=JsonValueKind.String)return;
        if(tagValue.ValueEquals("success"))tag="success";else if(tagValue.ValueEquals("error"))tag="error";
        else if(tagValue.ValueEquals("no-listener"))tag="no-listener";else if(tagValue.ValueEquals("missing"))tag="missing";
        else if(tagValue.ValueEquals("other"))tag="other";else if(tagValue.ValueEquals("unsupported"))tag="unsupported";else return;
        if(errorValue.ValueEquals("present"))lastError="present";else if(errorValue.ValueEquals("absent"))lastError="absent";else return;
        if(routeValue.ValueEquals("fulfilled"))route="fulfilled";else if(routeValue.ValueEquals("error"))route="error";else return;
        callbackInputSeen[sample-1]=true;
        try{write("Extension popup callback v1 sample="+SampleName(sample)+" outer="+outer+" tag="+tag+" data="+data+" last-error="+lastError+" route="+route);}catch{}
    }
    private static string? CallbackType(JsonElement args,string field,bool allowMissing)
    {
        if(!args.TryGetProperty(field,out var value) || value.ValueKind!=JsonValueKind.String)return null;
        if(allowMissing && value.ValueEquals("missing"))return "missing";
        if(value.ValueEquals("undefined"))return "undefined";if(value.ValueEquals("null"))return "null";
        if(value.ValueEquals("object"))return "object";if(value.ValueEquals("array"))return "array";
        if(value.ValueEquals("string"))return "string";if(value.ValueEquals("number"))return "number";
        if(value.ValueEquals("boolean"))return "boolean";if(value.ValueEquals("unsupported"))return "unsupported";
        return null;
    }
    private void EmitClient(Gate kind,int sample,ClientPhase phase)
    {
        string label=phase switch {ClientPhase.Registered=>"registered",ClientPhase.AckRejected=>"ack-rejected",ClientPhase.AckThrew=>"ack-threw",
            ClientPhase.ReplyMatched=>"reply-matched",ClientPhase.ReplyMissing=>"reply-missing",ClientPhase.ReplyReturned=>"reply-returned",
            ClientPhase.ReplyThrew=>"reply-threw",ClientPhase.Timeout=>"timeout",ClientPhase.TagMismatch=>"tag-mismatch",_=>"budget-exhausted"};
        try{write("Extension startup client v1 kind="+KindName(kind)+" sample="+SampleName(sample)+" phase="+label);}catch{}
    }

    // Independent of the old route quota: four samples per kind reserve at most
    // three rows each, plus one exhaustion row per kind = 39 rows per coordinator.
    internal Trace? Begin(string role,bool sameOwner,JsonElement arguments)
    {
        try {
            if(role!="popup" || !sameOwner || arguments.ValueKind!=JsonValueKind.Object
                || !arguments.TryGetProperty("message",out var message) || message.ValueKind!=JsonValueKind.Object
                || !message.TryGetProperty("name",out var name) || name.ValueKind!=JsonValueKind.String)return null;
            Gate kind;
            if(name.ValueEquals("get-popup-config"))kind=Gate.Config;
            else if(name.ValueEquals("get-popup-restore-point"))kind=Gate.Restore;
            else if(name.ValueEquals("get-active-tab"))kind=Gate.ActiveTab;
            else return null;
            int index=(int)kind;
            if(admitted[index]>=4){
                if(!exhausted[index]){exhausted[index]=true;Emit(new(kind,0),Event.BudgetExhausted,Outcome.Unobserved);}
                return null;
            }
            var trace=new Trace(kind,++admitted[index]);Emit(trace,Event.Admitted,Outcome.Unobserved);return trace;
        }catch{return null;}
    }
    internal static Responder Role(string role)=>role switch {"background"=>Responder.Background,"popup"=>Responder.Popup,"options" or "content"=>Responder.Tab,_=>Responder.None};
    internal void Settle(Trace? trace,object? response,bool error,bool undefined,Outcome failure,Responder responder=Responder.None)
    {
        if(trace==null || trace.Closed || trace.Settled)return;
        trace.Settled=true;
        trace.Winner=responder is Responder.Background or Responder.Popup or Responder.Tab?responder:Responder.None;
        try {
            if(!error){
                try{CaptureTypes(trace,response,undefined);}
                catch{trace.Outer=Type.Unsupported;trace.Protocol=Tag.Other;trace.Data=Type.Unsupported;}
            }
            Emit(trace,Event.Settled,error?failure is Outcome.Timeout or Outcome.NoReceiver?failure:Outcome.TransportError:Outcome.TransportSuccess);
            ObserveInitialView(trace,response,error,undefined);
        }catch{/* Diagnostics cannot change an existing response or exception. */}
    }
    internal void Delivery(Trace? trace,Outcome outcome)
    {
        if(trace==null || trace.Closed)return;
        if(!trace.Settled){Abandon(trace,Outcome.TransportError);return;}
        trace.Closed=true;
        Emit(trace,Event.Delivery,outcome is Outcome.SendReturnedUnobserved or Outcome.DropRetired or Outcome.SendThrew?outcome:Outcome.TransportError);
    }
    internal void Abandon(Trace? trace,Outcome outcome)
    {
        if(trace==null || trace.Closed)return;
        trace.Closed=true;
        Emit(trace,Event.Abandoned,outcome is Outcome.QueueRejected or Outcome.SenderRetired or Outcome.Disposed?outcome:Outcome.TransportError);
    }
    private static void CaptureTypes(Trace trace,object? response,bool undefined)
    {
        if(undefined){trace.Outer=Type.Undefined;return;}
        if(response==null){trace.Outer=Type.Null;trace.Protocol=Tag.Other;return;}
        if(response is not JsonElement value){trace.Outer=Type.Unsupported;trace.Protocol=Tag.Other;return;}
        trace.Outer=JsonType(value);trace.Protocol=Tag.Other;
        if(value.ValueKind!=JsonValueKind.Object)return;
        if(value.TryGetProperty("type",out var tag) && tag.ValueKind==JsonValueKind.String){
            if(tag.ValueEquals("Success"))trace.Protocol=Tag.Success;
            else if(tag.ValueEquals("Error"))trace.Protocol=Tag.Error;
            else if(tag.ValueEquals("NoListener"))trace.Protocol=Tag.NoListener;
        }
        trace.Data=value.TryGetProperty("data",out var data)?JsonType(data):Type.Missing;
    }
    // Begin admits four config traces; Settle consumes each once, before any
    // logger runs. This adds at most four rows without retaining any view data.
    private void ObserveInitialView(Trace trace,object? response,bool error,bool undefined)
    {
        try{
            if(error || undefined || trace.Kind!=Gate.Config || trace.Sample is <1 or >4
                || trace.Winner!=Responder.Background || trace.Protocol!=Tag.Success
                || response is not JsonElement value || value.ValueKind!=JsonValueKind.Object)return;
            string state="unavailable";
            if(value.TryGetProperty("data",out var data) && data.ValueKind==JsonValueKind.Object
                && data.TryGetProperty("initialView",out var view) && view.ValueKind==JsonValueKind.Object
                && view.TryGetProperty("state",out var discriminator) && discriminator.ValueKind==JsonValueKind.String)
                state=InitialViewName(discriminator);
            write("Extension popup initial view v1 sample="+SampleName(trace.Sample)+" state="+state);
        }catch{/* Classifier or logger failure cannot change the original reply. */}
    }
    private static string InitialViewName(JsonElement value)
    {
        if(value.ValueEquals("Loading"))return "loading";
        if(value.ValueEquals("AttemptingToConnectToDesktopApp"))return "connecting-to-desktop";
        if(value.ValueEquals("SyncingViaDesktopApp"))return "syncing-via-desktop";
        if(value.ValueEquals("PendingDesktopUnlock"))return "pending-desktop-unlock";
        if(value.ValueEquals("UnlockingViaDesktopApp"))return "unlocking-via-desktop";
        if(value.ValueEquals("NoSavedAccountsInOPI"))return "no-saved-accounts";
        if(value.ValueEquals("OnlyStandaloneVaultsInOPI"))return "only-standalone-vaults";
        if(value.ValueEquals("AccountPasswordRequired"))return "account-password-required";
        if(value.ValueEquals("Unlocked"))return "unlocked";
        if(value.ValueEquals("AccountCredentialProtection"))return "account-credential-protection";
        if(value.ValueEquals("BrowserPrompt"))return "browser-prompt";
        if(value.ValueEquals("ExtensionFirstSsoOnboarding"))return "extension-first-sso-onboarding";
        return "unavailable";
    }
    private static Type JsonType(JsonElement value)=>value.ValueKind switch {
        JsonValueKind.Undefined=>Type.Undefined,JsonValueKind.Null=>Type.Null,JsonValueKind.Object=>Type.Object,
        JsonValueKind.Array=>Type.Array,JsonValueKind.String=>Type.String,JsonValueKind.Number=>Type.Number,
        JsonValueKind.True or JsonValueKind.False=>Type.Boolean,_=>Type.Unsupported};
    private static string KindName(Gate value)=>value switch {Gate.Config=>"config",Gate.Restore=>"restore",_=>"active-tab"};
    private static string SampleName(int value)=>value switch {1=>"one",2=>"two",3=>"three",4=>"four",_=>"none"};
    private static string EventName(Event value)=>value switch {Event.Admitted=>"admitted",Event.Settled=>"settled",Event.Delivery=>"delivery",Event.Abandoned=>"abandoned",_=>"budget-exhausted"};
    private static string OutcomeName(Outcome value)=>value switch {
        Outcome.TransportSuccess=>"transport-success",Outcome.TransportError=>"transport-error",Outcome.Timeout=>"timeout",Outcome.NoReceiver=>"no-receiver",
        Outcome.SendReturnedUnobserved=>"send-returned-unobserved",Outcome.DropRetired=>"drop-retired",Outcome.SendThrew=>"send-threw",
        Outcome.QueueRejected=>"queue-rejected",Outcome.SenderRetired=>"sender-retired",Outcome.Disposed=>"disposed",_=>"unobserved"};
    private static string TypeName(Type value)=>value switch {Type.Missing=>"missing",Type.Undefined=>"undefined",Type.Null=>"null",Type.Object=>"object",Type.Array=>"array",Type.String=>"string",Type.Number=>"number",Type.Boolean=>"boolean",Type.Unsupported=>"unsupported",_=>"unobserved"};
    private static string TagName(Tag value)=>value switch {Tag.Success=>"success",Tag.Error=>"error",Tag.NoListener=>"no-listener",Tag.Other=>"other",_=>"unobserved"};
    private static string ResponderName(Responder value)=>value switch {Responder.Background=>"background",Responder.Popup=>"popup",Responder.Tab=>"tab",_=>"none"};
    private void Emit(Trace trace,Event code,Outcome outcome)
    {
        try{write("Extension startup gate v1 kind="+KindName(trace.Kind)+" sample="+SampleName(trace.Sample)+" event="+EventName(code)+" outcome="+OutcomeName(outcome)+" responder="+ResponderName(trace.Winner)
            +" outer="+TypeName(trace.Outer)+" tag="+TagName(trace.Protocol)+" data="+TypeName(trace.Data));}catch{}
    }
}
