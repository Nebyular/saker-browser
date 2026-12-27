using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SakerBrowser.Extensions;

internal sealed partial class ExtensionRuntimeCoordinator
{
    private sealed record NavigationUrlRule(Dictionary<string,string> Text,string[] Schemes,int[][] Ports,Regex? UrlRegex,Regex? OriginRegex)
    {
        internal bool Matches(Uri uri)
        {
            if(Schemes.Length!=0 && !Schemes.Contains(uri.Scheme,StringComparer.OrdinalIgnoreCase) || Ports.Length!=0 && !Ports.Any(range=>uri.Port>=range[0] && uri.Port<=range[^1]))return false;
            var full=uri.GetLeftPart(UriPartial.Query);var originPath=uri.GetLeftPart(UriPartial.Path);
            foreach(var pair in Text){
                var source=pair.Key.StartsWith("host",StringComparison.Ordinal)?uri.IdnHost:pair.Key.StartsWith("path",StringComparison.Ordinal)?uri.AbsolutePath:pair.Key.StartsWith("query",StringComparison.Ordinal)?uri.Query.TrimStart('?'):full;
                var comparison=pair.Key.StartsWith("host",StringComparison.Ordinal)?StringComparison.OrdinalIgnoreCase:StringComparison.Ordinal;
                var match=pair.Key.EndsWith("Equals",StringComparison.Ordinal)?source.Equals(pair.Value,comparison)
                    :pair.Key.EndsWith("Contains",StringComparison.Ordinal)?source.Contains(pair.Value,comparison)
                    :pair.Key.EndsWith("Prefix",StringComparison.Ordinal)?source.StartsWith(pair.Value,comparison):source.EndsWith(pair.Value,comparison);
                if(!match)return false;
            }
            // An expression that is too slow for one address does not match it.
            try{return (UrlRegex==null || UrlRegex.IsMatch(full)) && (OriginRegex==null || OriginRegex.IsMatch(originPath));}
            catch(RegexMatchTimeoutException){return false;}
        }
    }
    private sealed record NavigationFilter(NavigationUrlRule[] Rules)
    {
        internal bool Matches(Uri uri)
        {
            if(Rules.Length==0)return true;
            var started=Stopwatch.GetTimestamp();
            foreach(var rule in Rules){if(rule.Matches(uri))return true;if(Stopwatch.GetElapsedTime(started).TotalMilliseconds>50)return false;}
            return false;
        }
    }
    private sealed record NavigationListener(Endpoint Sender,InstalledExtension Owner,string EventName,string Token,NavigationFilter Filter);
    private sealed class NavigationInterest(InstalledExtension owner,string epoch)
    {internal readonly InstalledExtension Owner=owner;internal string Epoch=epoch;internal readonly Dictionary<string,(string Event,NavigationFilter Filter)> Filters=[];}
    private sealed class NavigationDelivery(EngineTab tab,string name,Uri url,object details,NativeCreationLease? creation,EngineTab? source=null,Uri? sourceUrl=null)
    {
        internal readonly EngineTab Tab=tab;
        internal readonly IntPtr Page=tab.Page,SourcePage=source?.Page??IntPtr.Zero;
        internal readonly string Name=name,Token=Guid.NewGuid().ToString("N");
        internal readonly Uri Url=url;
        internal readonly EngineTab? Source=source;
        internal readonly Uri? SourceUrl=sourceUrl;
        internal readonly object Details=details;
        internal readonly NativeCreationLease? Creation=creation;
        internal readonly HashSet<string> Owners=[];
    }
    private readonly Dictionary<(string Document,string Event,string Token),NavigationListener> navigationListeners=[];
    private readonly Dictionary<string,NavigationInterest> navigationInterests=[];
    private readonly Dictionary<string,NavigationDelivery> navigationDeliveries=[];
    private static readonly HashSet<string> NavigationEvents=["onBeforeNavigate","onCommitted","onDOMContentLoaded","onCompleted","onErrorOccurred","onHistoryStateUpdated","onReferenceFragmentUpdated","onCreatedNavigationTarget"];
    private static readonly string[] NavigationTextFilters=(from part in new[]{"host","path","query","url"} from suffix in new[]{"Equals","Contains","Prefix","Suffix"} select part+suffix).ToArray();
    private bool NavigationOwnerCurrent(InstalledExtension owner)=>manager.Installed.Any(value=>ReferenceEquals(value,owner) && value.Enabled && value.Unsupported.Length==0) && manager.HasPermission(owner,"webNavigation");
    private static bool NavigationWebsite(string address,out Uri uri)=>Uri.TryCreate(address,UriKind.Absolute,out uri!) && uri.Scheme is "http" or "https" && uri.UserInfo.Length==0 && address.Length<=8192 && !address.Any(char.IsControl);
    private bool NavigationGranted(InstalledExtension owner,NavigationDelivery delivery)=>NavigationOwnerCurrent(owner)
        && manager.HasHostPermission(owner.Id,delivery.Url.AbsoluteUri,delivery.Tab.ExtensionTabId)
        && (delivery.SourceUrl==null || manager.HasHostPermission(owner.Id,delivery.SourceUrl.AbsoluteUri,delivery.Source!.ExtensionTabId));
    private static string NavigationToken(JsonElement args,string name)
    {var token=Text(args,name);if(token.Length is <1 or >128 || token.Any(char.IsControl))throw new ArgumentException("Invalid navigation listener token.");return token;}
    private sealed class NavigationExpressionUse{internal long Started=Stopwatch.GetTimestamp();internal double Milliseconds;}
    private readonly Dictionary<string,NavigationExpressionUse> navigationExpressionUse=new(StringComparer.Ordinal);
    // Building an expression has no time limit of its own. It runs on a worker,
    // this call waits a bounded time, and an extension that used up its time has
    // to wait a minute. Normal filters take a few milliseconds.
    private Dictionary<string,Regex> BuildNavigationExpressions(string owner,HashSet<string> patterns)
    {
        if(patterns.Count==0)return [];
        static int Classes(string value){var count=0;for(var i=0;i<value.Length;i++)if(value[i]=='[' || value[i]=='\\' && i+1<value.Length && "pPwWdDsS".Contains(value[++i]))count++;return count;}
        if(patterns.Sum(value=>value.Length)>16384 || patterns.Sum(value=>Classes(value))>256)throw new ArgumentException("The navigation URL expressions are too large.");
        if(!navigationExpressionUse.TryGetValue(owner,out var use) || Stopwatch.GetElapsedTime(use.Started).TotalSeconds>=60)navigationExpressionUse[owner]=use=new();
        if(use.Milliseconds>=1500)throw new InvalidOperationException("Navigation URL expressions are not available right now. Try again in a minute.");
        var started=Stopwatch.GetTimestamp();
        var build=Task.Run(()=>patterns.ToDictionary(value=>value,value=>new Regex(value,RegexOptions.CultureInvariant|RegexOptions.NonBacktracking,TimeSpan.FromMilliseconds(10)),StringComparer.Ordinal));
        // Not Task.Wait: on this thread it can run other callbacks in the middle
        // of a synchronous native request.
        var done=SpinWait.SpinUntil(()=>build.IsCompleted,500);use.Milliseconds+=Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        if(!done){
            use.Milliseconds=double.MaxValue;_=build.ContinueWith(task=>{_=task.Exception;},TaskScheduler.Default);
            throw new InvalidOperationException("The navigation URL expressions took too long to prepare.");
        }
        try{return build.GetAwaiter().GetResult();}
        catch(NotSupportedException){throw;}
        catch(Exception){throw new ArgumentException("Invalid navigation URL expression.");}
    }
    private NavigationFilter ReadNavigationFilter(string owner,JsonElement args)
    {
        if(!args.TryGetProperty("filter",out var filter) || filter.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)return new([]);
        WebRequestKeys(filter,"url");if(!filter.TryGetProperty("url",out var list))return new([]);
        if(list.ValueKind!=JsonValueKind.Array || list.GetArrayLength() is <1 or >64)throw new ArgumentException("Expected one to64 navigation URL filters.");
        var rules=new List<(Dictionary<string,string> Text,string[] Schemes,int[][] Ports,string? Url,string? Origin)>();var expressions=new HashSet<string>(StringComparer.Ordinal);
        foreach(var item in list.EnumerateArray()){
            WebRequestKeys(item,NavigationTextFilters.Concat(["schemes","ports","urlMatches","originAndPathMatches"]).ToArray());
            var text=new Dictionary<string,string>();
            foreach(var key in NavigationTextFilters)if(item.TryGetProperty(key,out var value)){
                if(value.ValueKind!=JsonValueKind.String || value.GetString() is not {Length:<=2048} pattern || pattern.Any(char.IsControl))throw new ArgumentException("Invalid navigation URL condition.");text[key]=pattern;
            }
            var schemes=WebRequestStrings(item,"schemes");if(schemes.Any(value=>value is not ("http" or "https")))throw new NotSupportedException("Navigation URL schemes currently support HTTP(S).");
            var ports=new List<int[]>();
            if(item.TryGetProperty("ports",out var portList)){
                if(portList.ValueKind!=JsonValueKind.Array || portList.GetArrayLength()>64)throw new ArgumentException("Invalid navigation ports.");
                foreach(var port in portList.EnumerateArray()){
                    var range=port.ValueKind==JsonValueKind.Array?port.EnumerateArray().Select(value=>value.TryGetInt32(out var itemPort)?itemPort:-1).ToArray():[port.TryGetInt32(out var scalarPort)?scalarPort:-1];
                    if(range.Length is <1 or >2 || range.Any(value=>value is <0 or >65535) || range[0]>range[^1])throw new ArgumentException("Invalid navigation port range.");ports.Add(range);
                }
            }
            string? Pattern(string key){if(!item.TryGetProperty(key,out var value))return null;if(value.ValueKind!=JsonValueKind.String || value.GetString() is not {Length:<=2048} pattern)throw new ArgumentException("Invalid navigation URL expression.");expressions.Add(pattern);return pattern;}
            rules.Add((text,schemes,ports.ToArray(),Pattern("urlMatches"),Pattern("originAndPathMatches")));
        }
        var built=BuildNavigationExpressions(owner,expressions);
        return new(rules.Select(rule=>new NavigationUrlRule(rule.Text,rule.Schemes,rule.Ports,rule.Url==null?null:built[rule.Url],rule.Origin==null?null:built[rule.Origin])).ToArray());
    }
    private object? DispatchWebNavigation(Endpoint sender,string method,JsonElement args)
    {
        if(sender.Role is not ("background" or "popup" or "options"))throw new UnauthorizedAccessException("Navigation APIs require an authenticated extension page.");
        var owner=EnabledExtension(sender.Id);if(!NavigationOwnerCurrent(owner))throw new UnauthorizedAccessException("The webNavigation permission is not granted.");
        if(method=="webNavigation.capabilities"){WebRequestKeys(args);return new {mainFrameEvents=true,createdTarget=host.SupportsWebNavigationTargets,getFrame=true,getAllFrames=host.SupportsExtensionFrameInventory};}
        if(method is "webNavigation.getAllFrames" or "webNavigation.getFrame" && host.SupportsExtensionFrameInventory)return ReadNavigationFrames(owner,method,args);
        if(method=="webNavigation.getAllFrames")throw new NotSupportedException("Complete native frame-tree enumeration is unavailable in this engine.");
        if(method=="webNavigation.getFrame"){
            WebRequestKeys(args,"tabId","frameId");var frame=Integer(args,"frameId",-1);if(frame!=0)throw new NotSupportedException("Only native main-frame queries are currently supported.");
            var tab=host.ExtensionRequestTarget(Integer(args,"tabId",-1));
            // Committed is populated by native UI navigation callbacks, never
            // extension/website URL JSON. No native IPC occurs in this API call.
            if(!NavigationWebsite(tab.Committed,out var url) || !manager.HasHostPermission(owner.Id,url.AbsoluteUri,tab.ExtensionTabId))return null;
            return new {url=url.AbsoluteUri,parentFrameId=-1,errorOccurred=tab.Error.Length!=0};
        }
        var eventName=Text(args,"eventName");if(!NavigationEvents.Contains(eventName))throw new NotSupportedException("This navigation event is unavailable.");
        if(eventName=="onCreatedNavigationTarget" && !host.SupportsWebNavigationTargets)throw new NotSupportedException("Native source-frame proof for created targets is unavailable.");
        var token=NavigationToken(args,"listenerToken");var key=(sender.DocumentId,eventName,token);var interestKey=eventName+"/"+token;
        switch(method){
            case "webNavigation.listen":
                WebRequestKeys(args,"eventName","listenerToken","filter");if(!navigationListeners.ContainsKey(key) && (navigationListeners.Count>=256 || navigationListeners.Values.Count(value=>value.Owner.Id==owner.Id)>=64))throw new InvalidOperationException("Too many navigation listeners.");
                var filter=ReadNavigationFilter(owner.Id,args);navigationListeners[key]=new(sender,owner,eventName,token,filter);
                if(sender.Role=="background")NavigationBackground(owner,sender.Epoch).Filters[interestKey]=(eventName,filter);return null;
            case "webNavigation.unlisten":
                WebRequestKeys(args,"eventName","listenerToken");navigationListeners.Remove(key);
                if(sender.Role=="background" && navigationInterests.TryGetValue(owner.Id,out var interest) && interest.Epoch==sender.Epoch)interest.Filters.Remove(interestKey);return null;
            case "webNavigation.has":WebRequestKeys(args,"eventName","listenerToken");return navigationListeners.TryGetValue(key,out var listener) && listener.Sender==sender;
            default:throw new NotSupportedException("This navigation API is unavailable.");
        }
    }
    private NavigationInterest NavigationBackground(InstalledExtension owner,string epoch)
    {
        if(!navigationInterests.TryGetValue(owner.Id,out var interest) || !ReferenceEquals(interest.Owner,owner))navigationInterests[owner.Id]=interest=new(owner,epoch);
        if(interest.Epoch!=epoch){interest.Epoch=epoch;interest.Filters.Clear();}return interest;
    }
    private void WebNavigationBackgroundReady(Endpoint sender){if(sender.Role=="background")NavigationBackground(EnabledExtension(sender.Id),sender.Epoch);}
    private bool NavigationDeliveryCurrent(NavigationDelivery delivery)=>!disposed && navigationDeliveries.TryGetValue(delivery.Token,out var current) && ReferenceEquals(current,delivery) && bridge.IsCurrentCreationLease(delivery.Creation)
        && !delivery.Tab.Closed && !delivery.Tab.RendererTerminated && !delivery.Tab.IsExtensionHost && delivery.Tab.Page==delivery.Page
        && (delivery.Source==null || !delivery.Source.Closed && !delivery.Source.RendererTerminated && !delivery.Source.IsExtensionHost && delivery.Source.Page==delivery.SourcePage);
    private bool NavigationListenerCurrent(NavigationListener listener)=>NavigationOwnerCurrent(listener.Owner) && endpoints.TryGetValue(listener.Sender.DocumentId,out var endpoint) && endpoint==listener.Sender
        && bridge.IsCurrentNativeIdentity(listener.Sender.NativeCreation) && navigationListeners.TryGetValue((listener.Sender.DocumentId,listener.EventName,listener.Token),out var current) && ReferenceEquals(current,listener);
    internal void WebNavigationEvent(EngineTab tab,string eventName,string nativeUrl,string transitionType="",string error="",int processId=-1)
    {
        if(eventName=="onCreatedNavigationTarget" || !NavigationEvents.Contains(eventName) || tab.IsExtensionHost || !NavigationWebsite(nativeUrl,out var uri))return;
        var details=new Dictionary<string,object?>{{"tabId",tab.ExtensionTabId},{"frameId",0},{"parentFrameId",-1},{"url",uri.AbsoluteUri},{"timeStamp",DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}};
        if(processId>0)details["processId"]=processId;
        if(eventName=="onCommitted" && transitionType is "link" or "typed" or "form_submit" or "reload" or "auto_toplevel"){details["transitionType"]=transitionType;details["transitionQualifiers"]=Array.Empty<string>();}
        if(eventName=="onErrorOccurred")details["error"]=error.Length<=4096?error:error[..4096];
        QueueNavigationDelivery(new(tab,eventName,uri,details,bridge.CaptureCreationLease()));
    }
    internal void WebNavigationCreatedTarget(EngineTab source,EngineTab target,int sourceFrameId,string sourceNativeUrl,string targetNativeUrl,int sourceProcessId=-1)
    {
        if(source.IsExtensionHost || target.IsExtensionHost || sourceFrameId<0 || !NavigationWebsite(sourceNativeUrl,out var sourceUrl) || !NavigationWebsite(targetNativeUrl,out var targetUrl))return;
        var details=new Dictionary<string,object?>{{"sourceTabId",source.ExtensionTabId},{"sourceFrameId",sourceFrameId},{"tabId",target.ExtensionTabId},{"url",targetUrl.AbsoluteUri},{"timeStamp",DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}};
        if(sourceProcessId>0)details["sourceProcessId"]=sourceProcessId;
        QueueNavigationDelivery(new(target,"onCreatedNavigationTarget",targetUrl,details,bridge.CaptureCreationLease(),source,sourceUrl));
    }
    private void QueueNavigationDelivery(NavigationDelivery delivery)
    {
        if(disposed || navigationDeliveries.Count>=512)return;navigationDeliveries.Add(delivery.Token,delivery);
        if(!NavigationDeliveryCurrent(delivery)){navigationDeliveries.Remove(delivery.Token);return;}
        void Drop(){navigationDeliveries.Remove(delivery.Token);}
        if(!TryQueueCreationWork(()=>_=DeliverNavigation(delivery),Drop))Drop();
    }
    private async Task DeliverNavigation(NavigationDelivery delivery)
    {
        try{
            var late=await WebRequestUI(()=>{
                if(!NavigationDeliveryCurrent(delivery))return Array.Empty<(string Id,Task Ready)>();
                var owners=navigationInterests.Values.Where(value=>NavigationGranted(value.Owner,delivery) && value.Filters.Values.Any(filter=>filter.Event==delivery.Name && filter.Filter.Matches(delivery.Url))).ToArray();
                foreach(var owner in owners)delivery.Owners.Add(owner.Owner.Id);
                var waiting=owners.Where(value=>value.Owner.Background!=null).Select(value=>(Id:value.Owner.Id,Ready:PassiveBackground(value.Owner.Id,5))).Where(value=>!value.Ready.IsCompleted).ToArray();
                SendNavigation(delivery,id=>!waiting.Any(value=>value.Id==id));return waiting;
            }).ConfigureAwait(false);
            // Each extension waits only for its own background.
            await Task.WhenAll(late.Select(async value=>{
                await value.Ready.ConfigureAwait(false);
                await WebRequestUI(()=>{SendNavigation(delivery,id=>id==value.Id);return true;}).ConfigureAwait(false);
            })).ConfigureAwait(false);
        }catch(Exception error){Log.Write("Extension navigation delivery: "+error.GetType().Name);}
        finally{try{await WebRequestUI(()=>{navigationDeliveries.Remove(delivery.Token);if(!disposed)Schedule();return true;}).ConfigureAwait(false);}catch{}}
    }
    private void SendNavigation(NavigationDelivery delivery,Func<string,bool> selected)
    {
        if(!NavigationDeliveryCurrent(delivery))return;
        foreach(var listener in navigationListeners.Values.Where(value=>value.EventName==delivery.Name && selected(value.Owner.Id)).ToArray())try{
            if(!NavigationListenerCurrent(listener) || !NavigationGranted(listener.Owner,delivery) || !listener.Filter.Matches(delivery.Url))continue;
            delivery.Owners.Add(listener.Owner.Id);Touch(listener.Owner.Id);
            bridge.SendEvent(new {target=listener.Sender.Target,type="webNavigation.event",eventName=delivery.Name,listenerToken=listener.Token,details=delivery.Details});
        }catch(Exception error){Log.Write("Extension navigation listener: "+error.GetType().Name);}
    }
    private bool HasWebNavigationWork(string id)=>navigationDeliveries.Values.Any(value=>value.Owners.Contains(id));
    private void RemoveWebNavigationEndpoint(Endpoint sender){foreach(var key in navigationListeners.Where(pair=>pair.Value.Sender==sender).Select(pair=>pair.Key).ToArray())navigationListeners.Remove(key);}
    private void ReconcileWebNavigation(Dictionary<string,InstalledExtension> enabled)
    {
        foreach(var pair in navigationListeners.ToArray())if(!enabled.TryGetValue(pair.Value.Owner.Id,out var owner) || !ReferenceEquals(owner,pair.Value.Owner) || !NavigationListenerCurrent(pair.Value))navigationListeners.Remove(pair.Key);
        foreach(var pair in navigationInterests.ToArray())if(!enabled.TryGetValue(pair.Key,out var owner) || !ReferenceEquals(owner,pair.Value.Owner) || !NavigationOwnerCurrent(owner))navigationInterests.Remove(pair.Key);
    }
    private void InvalidateWebNavigation(){foreach(var value in navigationDeliveries.Values.ToArray())navigationDeliveries.Remove(value.Token);}
    // Called for a page change and when a tab closes.
    internal void WebNavigationPageChanged(EngineTab tab){RetireTabDocuments(tab);foreach(var value in navigationDeliveries.Values.Where(value=>(ReferenceEquals(value.Tab,tab) || ReferenceEquals(value.Source,tab)) && !NavigationDeliveryCurrent(value)).ToArray())navigationDeliveries.Remove(value.Token);}
    private void DisposeWebNavigation(){navigationListeners.Clear();navigationInterests.Clear();navigationDeliveries.Clear();}
}
