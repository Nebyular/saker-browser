using System.Text.Json;

namespace SakerBrowser.Extensions;

internal sealed partial class ExtensionManager
{
    // This host only grants HTTP(S) document access. Firefox's <all_urls>
    // includes other schemes, so returning that token would invent file/FTP
    // authority. Static content matches are injection scope, not a privileged
    // background host grant in the current embedding architecture.
    private static string[] EffectiveOrigins(InstalledExtension package)=>package.Permissions.Concat(package.HostPermissions??[]).Where(ValidPattern).Select(value=>value=="<all_urls>"?"*://*/*":value).Distinct(StringComparer.Ordinal).ToArray();
    internal object RequiredPermissions(InstalledExtension owner)
    {
        lock(gate){CheckPermissionOwner(owner);return new {permissions=owner.Permissions.Where(value=>!ValidPattern(value)).Concat(OptionalGrants(owner).Permissions).Distinct(StringComparer.Ordinal).ToArray(),origins=EffectiveHostPatterns(owner)};}
    }
    private void CheckPermissionOwner(InstalledExtension owner)
    {if(!installed.Any(value=>ReferenceEquals(value,owner) && value.Enabled && value.Unsupported.Length==0))throw new UnauthorizedAccessException("The extension package has changed.");}
    internal bool ContainsPermissions(InstalledExtension owner,JsonElement request)
    {
        lock(gate){CheckPermissionOwner(owner);if(request.ValueKind!=JsonValueKind.Object)throw new ArgumentException("Expected a permissions object.");
            var permissions=Array.Empty<string>();var origins=Array.Empty<string>();var seen=new HashSet<string>(StringComparer.Ordinal);
            foreach(var property in request.EnumerateObject()){
                if(!seen.Add(property.Name) || property.Name is not ("permissions" or "origins") || property.Value.ValueKind!=JsonValueKind.Array || property.Value.GetArrayLength()>256)throw new ArgumentException("Invalid permissions request.");
                var values=property.Value.EnumerateArray().Select(value=>value.ValueKind==JsonValueKind.String && value.GetString() is {Length:>0 and <=2048} text && !text.Any(char.IsControl)?text:throw new ArgumentException("Invalid permission item.")).Distinct(StringComparer.Ordinal).ToArray();
                if(property.Name=="permissions")permissions=values;else origins=values;
            }
            var grants=EffectiveHostPatterns(owner);
            // A syntactically valid unsupported scheme is absent, rather than
            // being widened into this host's HTTP(S)-only <all_urls> subset.
            foreach(var origin in origins){if(origin=="<all_urls>")continue;if(!ValidPermissionQueryPattern(origin))throw new ArgumentException("Invalid origin match pattern.");}
            if(origins.Any(origin=>origin=="<all_urls>" || !ValidPattern(origin)))return false;
            if(!permissions.All(value=>!ValidPattern(value) && HasPermission(owner,value)))return false;
            // This runs in synchronous authenticated IPC. One budget covers
            // the entire request, not each origin/grant product separately.
            // Duplicate selectors cannot multiply expensive proofs.
            var budget=250_000;
            foreach(var origin in origins)if(!PermissionPatternCovered(origin,grants,ref budget))return false;
            return true;
        }
    }
    private static bool ValidPermissionQueryPattern(string pattern)
    {
        var split=pattern.IndexOf("://",StringComparison.Ordinal);if(split<0 || pattern[..split] is not ("http" or "https" or "*" or "file" or "ftp" or "ws" or "wss"))return false;
        var rest=pattern[(split+3)..];var slash=rest.IndexOf('/');if(slash<0)return false;var host=rest[..slash];
        if(pattern[..split]=="file")return host is "" or "*";
        return host=="*" || host.Length>0 && Uri.CheckHostName(host.StartsWith("*.",StringComparison.Ordinal)?host[2..]:host)!=UriHostNameType.Unknown;
    }
    private static void SpendPermissionProof(ref int budget,int work)
    {if(work>budget)throw new NotSupportedException("Origin pattern containment exceeds the request work limit.");budget-=work;}
    private static bool PermissionPatternCovered(string requested,string[] grants,ref int budget)
    {
        static (string Scheme,string Host,string Path) Parts(string pattern){var split=pattern.IndexOf("://",StringComparison.Ordinal);var rest=pattern[(split+3)..];var slash=rest.IndexOf('/');return(pattern[..split],rest[..slash],rest[slash..]);}
        static bool HostCovers(string grant,string request){if(grant=="*")return true;if(request=="*")return false;var wildcard=request.StartsWith("*.",StringComparison.Ordinal);var root=wildcard?request[2..]:request;if(!grant.StartsWith("*.",StringComparison.Ordinal))return !wildcard && root.Equals(grant,StringComparison.OrdinalIgnoreCase);var suffix=grant[2..];return root.Equals(suffix,StringComparison.OrdinalIgnoreCase) || root.EndsWith("."+suffix,StringComparison.OrdinalIgnoreCase);}
        SpendPermissionProof(ref budget,requested.Length+grants.Sum(value=>value.Length));
        var request=Parts(requested);var allowed=grants.Select(Parts).ToArray();var schemes=request.Scheme=="*"?new[]{"http","https"}:new[]{request.Scheme};
        foreach(var scheme in schemes){var covered=false;foreach(var grant in allowed){SpendPermissionProof(ref budget,1+grant.Host.Length+request.Host.Length);if((grant.Scheme=="*" || grant.Scheme==scheme) && HostCovers(grant.Host,request.Host) && GlobContains(grant.Path,request.Path,ref budget)){covered=true;break;}}if(!covered)return false;}
        return true;
    }
    // Decide glob-language inclusion rather than checking example URLs. Each
    // '*' is a zero-or-more transition. Explore the product of the two subset
    // automata; a request-accepting/grant-rejecting state proves noncoverage.
    // The bounded proof rejects complexity instead of manufacturing a grant.
    private static bool GlobContains(string grant,string request,ref int budget)
    {
        static string Compact(string pattern){var result=new System.Text.StringBuilder(pattern.Length);var star=false;foreach(var symbol in pattern){if(symbol!='*' || !star)result.Append(symbol);star=symbol=='*';}return result.ToString();}
        // Consecutive stars have the same language as one star. Compact them
        // before epsilon closure so closure is linear in active states and its
        // work cannot hide a quadratic star-run walk from the shared budget.
        grant=Compact(grant);request=Compact(request);
        if(grant==request || grant=="/*")return true;
        static int[] Close(string pattern,IEnumerable<int> states){var result=new SortedSet<int>(states);foreach(var state in states.ToArray()){var next=state;while(next<pattern.Length && pattern[next]=='*')result.Add(++next);}return result.ToArray();}
        static int[] Step(string pattern,int[] states,char symbol){var next=new HashSet<int>();foreach(var state in states){if(state==pattern.Length)continue;if(pattern[state]=='*')next.Add(state);else if(pattern[state]==symbol)next.Add(state+1);}return Close(pattern,next);}
        var alphabet=grant.Concat(request).Where(value=>value!='*').Distinct().ToList();var other='\0';while(alphabet.Contains(other))other++;alphabet.Add(other);
        if(alphabet.Count>256)throw new NotSupportedException("Origin pattern containment is too complex.");
        var queue=new Queue<(int[] Grant,int[] Request)>();queue.Enqueue((Close(grant,new[]{0}),Close(request,new[]{0})));var visited=new HashSet<string>(StringComparer.Ordinal);var work=0;
        while(queue.TryDequeue(out var pair)){
            SpendPermissionProof(ref budget,1+pair.Grant.Length+pair.Request.Length);
            var key=string.Join(',',pair.Grant)+"/"+string.Join(',',pair.Request);if(!visited.Add(key))continue;
            var nextWork=alphabet.Count*(pair.Grant.Length+pair.Request.Length);SpendPermissionProof(ref budget,nextWork);
            if(visited.Count>4096 || (work+=nextWork)>2_000_000)throw new NotSupportedException("Origin pattern containment is too complex.");
            if(pair.Request.Contains(request.Length) && !pair.Grant.Contains(grant.Length))return false;
            foreach(var symbol in alphabet){var nextRequest=Step(request,pair.Request,symbol);if(nextRequest.Length!=0)queue.Enqueue((Step(grant,pair.Grant,symbol),nextRequest));}
        }
        return true;
    }
    internal ExtensionSyncStorageResult DispatchSync(string id,string url,string method,JsonElement arguments,bool trusted=false,bool dynamic=false,string? effectiveUrl=null,bool registered=false,bool nativeInheritedStatic=false,int grantTabId=-1)
    {
        lock(gate){Dispatch(id,url,"runtime.id",JsonSerializer.SerializeToElement<object?>(null),trusted,dynamic,effectiveUrl,registered,nativeInheritedStatic,grantTabId);
            if(!HasPermission(installed.Single(value=>value.Id==id),"storage"))throw new UnauthorizedAccessException("Missing storage permission.");
            return ExtensionSyncStorage.Execute(Path.Combine(root,id+".sync-storage.json"),method,arguments);}
    }
}

internal sealed partial class ExtensionRuntimeCoordinator
{
    private readonly Dictionary<Endpoint,HashSet<string>> permissionListeners=[];
    private Func<ExtensionPermissionReview,Task<bool>>? permissionReview;
    internal void AttachPermissions(Func<ExtensionPermissionReview,Task<bool>> review)
    {permissionReview=review;UpdateRuntimeCapabilities();}
    private object? DispatchPermissions(Endpoint sender,string method,JsonElement args,bool userGesture)
    {
        if(sender.Role is not ("background" or "popup" or "options"))throw new UnauthorizedAccessException("Permissions require an authenticated extension page.");
        var package=EnabledExtension(sender.Id);
        switch(method){
            case "permissions.getAll":Keys(args);return manager.RequiredPermissions(package);
            case "permissions.contains":return manager.ContainsPermissions(package,args);
            case "permissions.request":
                if(manager.ContainsPermissions(package,args))return true;
                var additions=manager.PrepareOptionalRequest(package,args);
                if(additions.Empty)return true;
                if(!userGesture)throw new UnauthorizedAccessException("Optional access must be requested directly from a user action.");
                if(permissionReview==null)throw new NotSupportedException("The browser permission review is unavailable.");
                if(pending.Count>=1024)throw new InvalidOperationException("Too many pending extension requests.");
                var request=Token();pending[request]=new(sender,long.MaxValue){DiagnosticName="permissions.request"};
                if(!TryQueueCreationWork(()=>RunPermissionRequest(request,sender,package,additions),()=>DrainPermissionRequest(request))){DrainPermissionRequest(request);throw new OperationCanceledException("The extension permission request was retired.");}
                return new {pendingId=request};
            case "permissions.remove":return manager.RemoveOptionalPermissions(package,args);
            case "permissions.listen":
                Keys(args,"name","enabled");var name=Text(args,"name");if(name is not ("onAdded" or "onRemoved"))throw new ArgumentException("Unknown permissions event.");var enabled=Boolean(args,"enabled")??throw new ArgumentException("Expected listener state.");
                if(enabled){if(!permissionListeners.TryGetValue(sender,out var names))permissionListeners[sender]=names=[];names.Add(name);}else if(permissionListeners.TryGetValue(sender,out var names)){names.Remove(name);if(names.Count==0)permissionListeners.Remove(sender);}return null;
            default:throw new NotSupportedException("This permissions API is not implemented.");
        }
    }
    private async void RunPermissionRequest(string request,Endpoint sender,InstalledExtension owner,ExtensionPermissionSet additions)
    {
        try{
            if(disposed || !bridge.CreationWorkIsCurrent || !pending.ContainsKey(request) || !manager.Installed.Any(value=>ReferenceEquals(value,owner) && value.Enabled)){DrainPermissionRequest(request);return;}
            var allowed=await permissionReview!(new(owner.Id,owner.Name,owner.SourceId,additions));
            // A popup may close when browser chrome takes focus. Consent is a
            // captured browser intent for this exact package, never a new grant
            // to a replacement endpoint/package. A closed caller gets no reply.
            if(disposed || !bridge.CreationWorkIsCurrent || !manager.Installed.Any(value=>ReferenceEquals(value,owner) && value.Enabled)){DrainPermissionRequest(request);return;}
            if(allowed)manager.ChangeOptionalPermissions(owner,additions,true);
            if(pending.ContainsKey(request) && !TryQueueCreationWork(()=>Reply(request,allowed,null),()=>DrainPermissionRequest(request)))DrainPermissionRequest(request);
        }catch(Exception error){if(!disposed && pending.ContainsKey(request))Reply(request,null,error.Message,failure:PendingFailureForException(error));}
        finally{if(!disposed)Schedule();}
    }
    private void DrainPermissionRequest(string request)
    {pending.Remove(request);if(!disposed)Schedule();}
    private void OptionalPermissionChange(InstalledExtension owner,ExtensionPermissionSet changed,bool added)
    {
        InvalidateBackgroundFetches();
        InvalidateWebRequests();
        InvalidateDnsRequests();InvalidatePrivacy();InvalidateWebNavigation();
        if(!added && changed.Permissions.Contains("nativeMessaging",StringComparer.Ordinal))InvalidateNativeMessaging();
        if(!added && changed.Permissions.Contains("scripting",StringComparer.Ordinal))
            foreach(var operation in scriptOperations.Values.Where(value=>value.Id==owner.Id && !value.Legacy).ToArray())CancelInjection(operation,"Scripting permission was revoked.");
        // UI APIs and browser chrome mutate on this dispatcher. Queue native
        // work out of synchronous bundle IPC, preserving host-update/event order.
        Queue(()=>{
            if(!manager.Installed.Any(value=>ReferenceEquals(value,owner) && value.Enabled))return;
            bridge.SendCommand("FluentExtensions.UpdateOptionalHosts",new {id=owner.Id,hosts=manager.GrantedOptionalHostPatterns(owner)});
            // Retain saved definitions for regrant, but publish only currently
            // authorized scripts. registrationReady independently closes the
            // window before this queued native update or cancellation arrives.
            if(changed.Permissions.Contains("scripting",StringComparer.Ordinal))bridge.SendCommand("FluentExtensions.UpdateRegisteredScripts",manager.BuildRegisteredScriptsUpdate(owner.Id));
            foreach(var pair in permissionListeners.Where(pair=>pair.Key.Id==owner.Id && pair.Value.Contains(added?"onAdded":"onRemoved")).ToArray())
                if(endpoints.TryGetValue(pair.Key.DocumentId,out var current) && current==pair.Key)
                    bridge.SendEvent(new {target=pair.Key.Target,type="permissions.event",name=added?"onAdded":"onRemoved",permissions=changed.Wire});
        });
    }
}
