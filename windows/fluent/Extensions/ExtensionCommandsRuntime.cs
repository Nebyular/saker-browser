using System.Text.Json;

namespace SakerBrowser.Extensions;

internal sealed partial class ExtensionRuntimeCoordinator
{
    private sealed record CommandInvocation(ExtensionCommandBinding Binding,long Generation,long Revision,int TabId,EngineTab? Target,IntPtr Page,long DocumentGeneration)
    {
        // The key press allows access to the page it was made on, not to a
        // page that replaced it while the command waited.
        internal bool SameDocument=>Target is {Closed:false} && Page!=IntPtr.Zero && Target.Page==Page && Target.DocumentGeneration==DocumentGeneration;
    }
    private readonly HashSet<Endpoint> commandListeners=[];
    private readonly Dictionary<string,Queue<CommandInvocation>> commandQueues=[];
    private readonly Dictionary<string,int> commandCounts=[];
    private readonly HashSet<string> commandDraining=[];
    private ExtensionCommandBindings commandBindings=new(Array.Empty<InstalledExtension>(),(_,_,_,_)=>true);
    private Func<uint,bool,bool,bool,bool>? commandReserved;
    private long commandRevision,commandCacheRevision=-1,commandGeneration;
    private int commandCount;
    private bool commandsAttached;

    internal void AttachCommands(Func<uint,bool,bool,bool,bool> isReserved)
    {
        ArgumentNullException.ThrowIfNull(isReserved);
        commandReserved=isReserved;commandsAttached=true;InvalidateCommands();
        UpdateRuntimeCapabilities();Queue(Reconcile);
    }
    // Manager changes can originate on an extraction worker. Invalidate before
    // its queued UI reconcile: stale bindings must never consume fresh input.
    private void InvalidateCommands()=>Interlocked.Increment(ref commandRevision);
    private void ReconcileCommands(Dictionary<string,InstalledExtension> enabled,long revision)
    {
        commandGeneration++;
        var ordered=manager.Installed.Where(value=>enabled.TryGetValue(value.Id,out var current) && ReferenceEquals(current,value)).ToArray();
        Dictionary<string,IReadOnlyList<ExtensionCommand>> effective=[];
        foreach(var owner in ordered){
            try{effective[owner.Id]=manager.EffectiveCommands(owner);}
            catch(Exception error)when(error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or InvalidOperationException){
                // An unreadable/future preference file must not disable other
                // packages or silently reactivate this one's manifest keys.
                effective[owner.Id]=(owner.Commands??[]).Select(command=>command with{Key=null,Shortcut=""}).ToArray();
                Log.Write("Extension command preferences unavailable: "+error.GetType().Name);
            }
        }
        commandBindings=new(ordered,commandReserved??((_,_,_,_)=>true),owner=>effective[owner.Id]);commandCacheRevision=revision;
        commandListeners.RemoveWhere(endpoint=>!enabled.ContainsKey(endpoint.Id));
    }
    internal bool TryInvokeCommand(uint key,bool control,bool shift,bool alt,int triggerTabId)
    {
        // This method is called from HWND input and XAML tunnelling routes. It
        // performs only cached matching, bounded bookkeeping and enqueue. In
        // particular GetTabs, package IO and WebKit calls belong to the drainer.
        var revision=Volatile.Read(ref commandRevision);
        if(disposed || !bridge.CreationWorkIsCurrent || !commandsAttached || browser==null || triggerTabId<=0 || commandCacheRevision!=revision || commandCount>=128)return false;
        var binding=commandBindings.Find(key,control,shift,alt);
        if(binding==null || commandCounts.GetValueOrDefault(binding.Owner.Id)>=16)return false;
        EngineTab? target=null;try{target=host.ExtensionScriptTarget(triggerTabId);}catch(InvalidOperationException){/* No web page to allow access to. */}
        var invocation=new CommandInvocation(binding,commandGeneration,revision,triggerTabId,target,target?.Page??IntPtr.Zero,target?.DocumentGeneration??0);
        commandCount++;commandCounts[binding.Owner.Id]=commandCounts.GetValueOrDefault(binding.Owner.Id)+1;
        if(TryQueueCreationWork(()=>EnqueueCommand(invocation),()=>CompleteCommand(binding.Owner.Id)))return true;
        CompleteCommand(binding.Owner.Id);return false;
    }
    private bool CurrentCommand(CommandInvocation invocation)
    {
        if(disposed || !bridge.CreationWorkIsCurrent || !commandsAttached || browser==null || host.CanShowExtensionUi?.Invoke()!=true || invocation.Generation!=commandGeneration || invocation.Revision!=Volatile.Read(ref commandRevision) || commandCacheRevision!=invocation.Revision)return false;
        var owner=manager.Installed.SingleOrDefault(value=>value.Id==invocation.Binding.Owner.Id && value.Enabled && value.Unsupported.Length==0);
        return ReferenceEquals(owner,invocation.Binding.Owner);
    }
    private void EnqueueCommand(CommandInvocation invocation)
    {
        var id=invocation.Binding.Owner.Id;
        if(!CurrentCommand(invocation)){CompleteCommand(id);return;}
        if(!commandQueues.TryGetValue(id,out var queue))commandQueues[id]=queue=new();
        queue.Enqueue(invocation);
        if(commandDraining.Add(id))DrainCommands(id);
    }
    private async void DrainCommands(string id)
    {
        try {
            while(commandQueues.TryGetValue(id,out var queue) && queue.TryDequeue(out var invocation)) {
                try {
                    if(!CurrentCommand(invocation))continue;
                    var extension=invocation.Binding.Owner;var command=invocation.Binding.Command;
                    // Freeze the triggering logical tab outside native input,
                    // before a background wake can change selection/metadata.
                    var tab=browser!.GetTabs().SingleOrDefault(value=>value.Id==invocation.TabId);
                    if(tab==null)continue;
                    if(invocation.SameDocument)GrantUserActiveTab(id,tab.Id);
                    var tabValue=TabValue(id,tab);
                    if(extension.Background!=null){var background=EnsureBackground(id);await background.Ready.Task.WaitAsync(TimeSpan.FromSeconds(15));}
                    if(!CurrentCommand(invocation) || !browser!.GetTabs().Any(value=>value.Id==invocation.TabId))continue;
                    if(command.Name is "_execute_browser_action" or "_execute_action") {
                        // Reserved action shortcuts use the existing click/popup
                        // path and never onCommand. With a ready background its
                        // own await completes inline. Do not retarget a tab that
                        // changed while the user gesture was queued or waking.
                        if(ActiveTab()==invocation.TabId)ClickAction(id,invocation.SameDocument);
                        continue;
                    }
                    foreach(var endpoint in commandListeners.Where(value=>value.Id==id && endpoints.TryGetValue(value.DocumentId,out var current) && current==value).ToArray())bridge.SendEvent(new {target=endpoint.Target,type="commands.command",name=command.Name,tab=tabValue});
                }catch(Exception error){Log.Write("Extension command: "+error.GetType().Name);}
                finally{CompleteCommand(id);}
            }
        }finally{
            commandDraining.Remove(id);commandQueues.Remove(id);
            // Pending wake/queued input is the keepalive, never an installed
            // command declaration by itself. Idle event pages can still unload.
            Touch(id);Schedule();
        }
    }
    private void CompleteCommand(string id)
    {
        if(!commandCounts.TryGetValue(id,out var count))return;
        if(count<=1)commandCounts.Remove(id);else commandCounts[id]=count-1;
        commandCount--;
    }
    private bool HasCommandWork(string id)=>commandCounts.ContainsKey(id);
    private object? DispatchCommands(Endpoint sender,string method,JsonElement args)
    {
        if(!commandsAttached || browser==null || sender.Role is not ("background" or "popup" or "options"))throw new UnauthorizedAccessException("Commands require an authenticated extension page.");
        var extension=EnabledExtension(sender.Id);
        if(extension.Commands==null)throw new UnauthorizedAccessException("This extension did not declare commands.");
        if(method=="commands.listen") {
            Keys(args,"enabled");var enabled=Boolean(args,"enabled")??throw new ArgumentException("Expected command listener state.");
            if(enabled)commandListeners.Add(sender);else commandListeners.Remove(sender);return null;
        }
        if(method=="commands.getAll") {
            Keys(args);
            var current=commandCacheRevision==Volatile.Read(ref commandRevision);
            return manager.EffectiveCommands(extension).Select(command=>new {name=command.Name,description=command.Description,shortcut=current?commandBindings.Shortcut(extension.Id,command.Name):""}).ToArray();
        }
        if(method is "commands.update" or "commands.reset"){
            var reset=method=="commands.reset";if(reset)Keys(args,"name");else Keys(args,"name","description","shortcut");
            var name=Text(args,"name");if(extension.Commands.All(command=>command.Name!=name))throw new ArgumentException("The command does not exist.");
            if(!reset)ExtensionManager.ValidateCommandPreferenceUpdate(args);
            RequirePendingSpace(sender);
            var token=Token();var creation=bridge.CaptureCreationLease();var captured=args.Clone();pending[token]=new(sender,System.Diagnostics.Stopwatch.GetTimestamp()+IdleTicks){DiagnosticName=StartupDiagnosticOperation(method)};
            // File publication and binding replacement happen after synchronous
            // IPC. Invalidate queued invocations without retiring the package.
            if(!TryQueueCreationWork(()=>{
                if(disposed || !pending.ContainsKey(token))return;
                try{
                    if(!bridge.IsCurrentCreationLease(creation) || !bridge.IsCurrentNativeIdentity(sender.NativeCreation) || !endpoints.TryGetValue(sender.DocumentId,out var live) || live!=sender)throw new UnauthorizedAccessException("The command caller was retired.");
                    manager.UpdateCommandPreference(extension,name,captured,reset);InvalidateCommands();
                    ReconcileCommands(manager.Installed.Where(value=>value.Enabled && value.Unsupported.Length==0).ToDictionary(value=>value.Id),Volatile.Read(ref commandRevision));Reply(token,null,null,true);
                }catch(Exception error){Reply(token,null,error is ArgumentException or InvalidDataException or UnauthorizedAccessException?error.Message:"Command preferences could not be saved.",true,failure:PendingFailureForException(error));}
            },()=>{if(!disposed && pending.ContainsKey(token))Reply(token,null,"The command caller was retired.",true);})){pending.Remove(token);throw new InvalidOperationException("The command update could not be queued.");}
            return new{pendingId=token};
        }
        throw new NotSupportedException("This commands method is not implemented.");
    }
    private void DisposeCommands()
    {
        commandsAttached=false;InvalidateCommands();commandListeners.Clear();commandQueues.Clear();commandCounts.Clear();commandDraining.Clear();commandCount=0;
        commandBindings=new(Array.Empty<InstalledExtension>(),(_,_,_,_)=>true);
    }
}
