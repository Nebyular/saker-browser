using System.Globalization;
using System.Text.Json;

namespace SakerBrowser.Extensions;

// These are captured native menu data, never a document/injection permission.
// Token validity, typed native frame/page joins and package authority belong to
// the native/runtime owners; this parser only bounds and validates the snapshot.
internal sealed record ExtensionMenuContext(string Token,string PageId,string FrameId,string NavigationId,string NativeDocumentId,int TabId,int WindowId,int BrowserFrameId,string FrameUrl,string PageUrl,string LinkUrl,string LinkText,string SrcUrl,string MediaType,bool IsSelected,bool Editable=false,bool Password=false)
{
    internal static ExtensionMenuContext Parse(JsonElement value)
    {
        if(value.ValueKind!=JsonValueKind.Object || System.Text.Encoding.UTF8.GetByteCount(value.GetRawText())>64*1024)throw new InvalidDataException("Invalid or oversized native menu context.");
        var allowed=new HashSet<string>(StringComparer.Ordinal){"token","pageId","frameId","navigationId","nativeDocumentId","tabId","windowId","browserFrameId","frameUrl","pageUrl","linkUrl","linkText","srcUrl","mediaType","isSelected","editable","password"};
        var seen=new HashSet<string>(StringComparer.Ordinal);foreach(var field in value.EnumerateObject())if(!allowed.Contains(field.Name) || !seen.Add(field.Name))throw new InvalidDataException("Unknown or duplicate native menu context field.");
        string Text(string name,int maximum,bool empty=false,bool textContent=false){if(!value.TryGetProperty(name,out var item) || item.ValueKind!=JsonValueKind.String || item.GetString() is not {} text || text.Length>maximum || !empty && text.Length==0 || !textContent && text.Any(char.IsControl))throw new InvalidDataException("Invalid native menu string: "+name);return text;}
        int Number(string name,int minimum){if(!value.TryGetProperty(name,out var item) || item.ValueKind!=JsonValueKind.Number || !item.TryGetInt32(out var number) || number<minimum)throw new InvalidDataException("Invalid native menu number: "+name);return number;}
        bool Boolean(string name,bool optional=false){if(!value.TryGetProperty(name,out var item)){if(optional)return false;throw new InvalidDataException("Missing native menu boolean: "+name);}return item.ValueKind is JsonValueKind.True or JsonValueKind.False?item.GetBoolean():throw new InvalidDataException("Invalid native menu boolean: "+name);}
        var window=Number("windowId",1);if(window!=1)throw new InvalidDataException("Unknown browser menu window.");var media=Text("mediaType",16,true);if(media is not ("" or "image" or "audio" or "video"))throw new InvalidDataException("Invalid native media context.");
        return new(Text("token",256),Text("pageId",128),Text("frameId",128),Text("navigationId",128),Text("nativeDocumentId",256),Number("tabId",1),window,Number("browserFrameId",0),Text("frameUrl",8192),Text("pageUrl",8192),Text("linkUrl",8192,true),Text("linkText",4096,true,true),Text("srcUrl",8192,true),media,Boolean("isSelected"),Boolean("editable",true),Boolean("password",true));
    }
}
internal readonly record struct ExtensionMenuId(string Key,object Value)
{
    internal static ExtensionMenuId Parse(JsonElement value)
    {
        if(value.ValueKind==JsonValueKind.String && value.GetString() is {Length:>0 and <=128} text && !text.Any(char.IsControl))return new("s:"+text,text);
        if(value.ValueKind==JsonValueKind.Number && value.TryGetInt32(out var number) && number>0)return new("n:"+number.ToString(CultureInfo.InvariantCulture),number);
        throw new ArgumentException("Menu IDs must be a bounded nonempty string or a generated positive integer.");
    }
}
internal sealed record ExtensionMenuItem(ExtensionMenuId Id,long Revision,string Title,string Type,bool Enabled,bool Visible,bool Checked,ExtensionMenuId? ParentId,IReadOnlyList<string> Contexts,IReadOnlyList<string>? DocumentPatterns,IReadOnlyList<string>? TargetPatterns);
internal sealed record ExtensionMenuNode(ExtensionMenuItem Item,string DisplayTitle,IReadOnlyList<ExtensionMenuNode> Children,bool IsSubmenu=false);
internal sealed record ExtensionMenuClick(ExtensionMenuItem Item,bool? WasChecked,bool? Checked);

// A dispatcher-owned per-package registry. Returned records and lists are
// immutable snapshots. Candidate validation precedes publication, including
// parent/depth/radio and aggregate quotas, so invalid updates are atomic.
internal sealed class ExtensionMenuRegistry
{
    internal const int MaximumItems=128,MaximumDepth=8,MaximumBytes=256*1024;
    private List<ExtensionMenuItem> items=[];
    private int nextId;
    internal int Count=>items.Count;
    internal long Revision {get;private set;}
    internal int AllocateId()=>nextId=checked(nextId+1);
    internal ExtensionMenuItem? Find(ExtensionMenuId id)=>items.SingleOrDefault(item=>item.Id.Key==id.Key);
    internal ExtensionMenuId Create(JsonElement properties)
    {
        if(items.Count>=MaximumItems)throw new InvalidOperationException("Extension menu item quota exceeded.");
        var fields=Fields(properties,true);if(!fields.TryGetValue("id",out var supplied))throw new ArgumentException("A normalized menu ID is required.");var id=ExtensionMenuId.Parse(supplied);
        if(id.Value is int generated && generated>nextId)throw new ArgumentException("Numeric menu IDs must come from AllocateId.");
        if(Find(id)!=null)throw new ArgumentException("Menu ID already exists.");
        var candidate=Apply(new(id,0,"","normal",true,true,false,null,Array.AsReadOnly(new[]{"all"}),null,null),fields);
        var next=new List<ExtensionMenuItem>(items){candidate};Publish(next,candidate.Id,fields.ContainsKey("checked") && candidate.Checked);return id;
    }
    internal void Update(JsonElement suppliedId,JsonElement properties)
    {
        var id=ExtensionMenuId.Parse(suppliedId);var existing=Find(id)??throw new KeyNotFoundException("The menu item does not exist.");var fields=Fields(properties,false);var candidate=Apply(existing,fields);
        var next=new List<ExtensionMenuItem>(items);var index=next.FindIndex(item=>item.Id.Key==id.Key);
        // A supplied parent is detached/reappended even if it is the same
        // parent, matching Firefox's ordered parent setter behavior.
        if(fields.ContainsKey("parentId")){next.RemoveAt(index);next.Add(candidate);}else next[index]=candidate;
        Publish(next,candidate.Id,candidate.Checked && (fields.ContainsKey("checked") || fields.ContainsKey("type") || fields.ContainsKey("parentId")));
    }
    internal void Remove(JsonElement suppliedId)
    {
        var id=ExtensionMenuId.Parse(suppliedId);if(Find(id)==null)throw new KeyNotFoundException("The menu item does not exist.");var removing=new HashSet<string>(StringComparer.Ordinal){id.Key};
        for(var previous=-1;previous!=removing.Count;){previous=removing.Count;foreach(var item in items)if(item.ParentId is {} parent && removing.Contains(parent.Key))removing.Add(item.Id.Key);}
        var next=items.Where(item=>!removing.Contains(item.Id.Key)).ToList();var revision=checked(Revision+1);Validate(next);items=next;Revision=revision;
    }
    internal void Clear(){var revision=checked(Revision+1);items=[];Revision=revision;} // Never recycle generated IDs.
    private static Dictionary<string,JsonElement> Fields(JsonElement value,bool create)
    {
        if(value.ValueKind!=JsonValueKind.Object || System.Text.Encoding.UTF8.GetByteCount(value.GetRawText())>16*1024)throw new ArgumentException("Expected bounded menu properties.");
        var allowed=new HashSet<string>(StringComparer.Ordinal){"title","type","parentId","contexts","enabled","visible","checked","documentUrlPatterns","targetUrlPatterns"};if(create)allowed.Add("id");
        var fields=new Dictionary<string,JsonElement>(StringComparer.Ordinal);foreach(var field in value.EnumerateObject()){
            if(!allowed.Contains(field.Name))throw new NotSupportedException("This menu property is not implemented: "+field.Name);
            if(!fields.TryAdd(field.Name,field.Value))throw new ArgumentException("Duplicate menu property.");
        }
        return fields;
    }
    private ExtensionMenuItem Apply(ExtensionMenuItem item,Dictionary<string,JsonElement> fields)
    {
        string Text(string name,int maximum,bool empty=false){var value=fields[name];if(value.ValueKind!=JsonValueKind.String || value.GetString() is not {} text || text.Length>maximum || !empty && text.Length==0 || text.Any(char.IsControl))throw new ArgumentException("Invalid menu string: "+name);return text;}
        bool Boolean(string name){var value=fields[name];return value.ValueKind is JsonValueKind.True or JsonValueKind.False?value.GetBoolean():throw new ArgumentException("Invalid menu boolean: "+name);}
        var type=fields.ContainsKey("type")?Text("type",16):item.Type;if(type is not ("normal" or "checkbox" or "radio" or "separator"))throw new NotSupportedException("Unsupported menu item type.");
        var title=fields.ContainsKey("title")?Text("title",1024,true):item.Title;if(type!="separator" && title.Length==0)throw new ArgumentException("A menu title is required.");if(title.Contains("%s",StringComparison.Ordinal))throw new NotSupportedException("Selection-text menu titles are not implemented.");
        var parent=fields.TryGetValue("parentId",out var parentValue)?ExtensionMenuId.Parse(parentValue):item.ParentId;
        if(parent is {} parentId && (parentId.Key==item.Id.Key || Find(parentId)==null))throw new ArgumentException("The menu parent does not exist or is the item itself.");
        var contexts=fields.TryGetValue("contexts",out var contextValue)?Strings(contextValue,"contexts",32):fields.ContainsKey("parentId") && parent is {} inherited?Find(inherited)!.Contexts:item.Contexts;
        var supported=new HashSet<string>(StringComparer.Ordinal){"all","page","frame","link","image","audio","video","editable","browser_action","action","selection","password","tab"};if(contexts.Any(context=>!supported.Contains(context)))throw new NotSupportedException("This menu context is not implemented.");
        var checkedValue=fields.ContainsKey("checked")?Boolean("checked"):type is "checkbox" or "radio" && item.Type is "checkbox" or "radio" && item.Checked;
        if(fields.ContainsKey("checked") && type is not ("checkbox" or "radio"))throw new ArgumentException("Checked is only supported for checkbox/radio menu items.");
        IReadOnlyList<string>? Patterns(string name,IReadOnlyList<string>? old){if(!fields.TryGetValue(name,out var value))return old;var patterns=Strings(value,name,32,true);if(patterns.Any(pattern=>!ValidPattern(pattern,name=="targetUrlPatterns")))throw new ArgumentException("Invalid or unsupported menu match pattern.");return patterns;}
        return item with {Title=title,Type=type,Enabled=fields.ContainsKey("enabled")?Boolean("enabled"):item.Enabled,Visible=fields.ContainsKey("visible")?Boolean("visible"):item.Visible,Checked=checkedValue,ParentId=parent,Contexts=contexts,DocumentPatterns=Patterns("documentUrlPatterns",item.DocumentPatterns),TargetPatterns=Patterns("targetUrlPatterns",item.TargetPatterns)};
    }
    private static IReadOnlyList<string> Strings(JsonElement value,string name,int maximum,bool empty=false)
    {
        if(value.ValueKind!=JsonValueKind.Array || !empty && value.GetArrayLength()<1 || value.GetArrayLength()>maximum)throw new ArgumentException("Invalid menu array: "+name);
        var values=value.EnumerateArray().Select(item=>item.ValueKind==JsonValueKind.String && item.GetString() is {Length:>0 and <=2048} text && !text.Any(char.IsControl)?text:throw new ArgumentException("Invalid menu array item: "+name)).Distinct(StringComparer.Ordinal).ToArray();return Array.AsReadOnly(values);
    }
    private void Publish(List<ExtensionMenuItem> next,ExtensionMenuId changed,bool makeRadioExclusive)
    {
        var revision=checked(Revision+1);var position=next.FindIndex(item=>item.Id.Key==changed.Key);next[position]=next[position] with {Revision=revision};
        Validate(next);
        if(makeRadioExclusive && next[position].Type=="radio")foreach(var sibling in RadioGroup(next,next[position]).Where(item=>item.Id.Key!=changed.Key && item.Checked).ToArray()){
            var index=next.FindIndex(item=>item.Id.Key==sibling.Id.Key);next[index]=sibling with {Checked=false,Revision=revision};
        }
        Validate(next);items=next;Revision=revision;
    }
    private static void Validate(List<ExtensionMenuItem> values)
    {
        if(values.Count>MaximumItems || JsonSerializer.SerializeToUtf8Bytes(values).Length>MaximumBytes)throw new InvalidOperationException("Extension menu registry quota exceeded.");
        foreach(var item in values){var current=item;var seen=new HashSet<string>(StringComparer.Ordinal){item.Id.Key};var depth=1;
            while(current.ParentId is {} parent){current=values.SingleOrDefault(candidate=>candidate.Id.Key==parent.Key)??throw new ArgumentException("Missing menu parent.");if(current.Type!="normal")throw new NotSupportedException("Only normal menu items can own a submenu.");if(!seen.Add(current.Id.Key))throw new ArgumentException("A menu item cannot be its own ancestor.");if(++depth>MaximumDepth)throw new InvalidOperationException("Extension menu nesting limit exceeded.");}
        }
    }
    private static IEnumerable<ExtensionMenuItem> RadioGroup(IReadOnlyList<ExtensionMenuItem> values,ExtensionMenuItem item)
    {
        var siblings=values.Where(candidate=>candidate.ParentId?.Key==item.ParentId?.Key).ToArray();var index=Array.FindIndex(siblings,candidate=>candidate.Id.Key==item.Id.Key);var first=index;var last=index;
        while(first>0 && siblings[first-1].Type=="radio")first--;while(last+1<siblings.Length && siblings[last+1].Type=="radio")last++;return siblings[first..(last+1)];
    }
    internal IReadOnlyList<ExtensionMenuNode> Build(ExtensionMenuContext context)
    {
        var work=250_000;return Build(context,ref work);
    }
    // The coordinator can share one budget across every extension represented
    // in the synchronous native popup. Do not multiply a per-pattern allowance
    // by every declared URL filter and registry.
    internal IReadOnlyList<ExtensionMenuNode> Build(ExtensionMenuContext context,ref int remainingWork)=>BuildChildren(context,null,ref remainingWork);
    private IReadOnlyList<ExtensionMenuNode> BuildChildren(ExtensionMenuContext context,string? parent,ref int work)
    {
        var result=new List<ExtensionMenuNode>();foreach(var item in items){Spend(ref work,1);if(item.ParentId?.Key!=parent || !Eligible(item,context,ref work))continue;var children=BuildChildren(context,item.Id.Key,ref work);result.Add(new(item,item.Title,children,items.Any(candidate=>candidate.ParentId?.Key==item.Id.Key)));}return result.AsReadOnly();
    }
    private static void Spend(ref int work,long amount)
    {if(amount>work)throw new NotSupportedException("Menu URL filtering exceeds the shared work limit.");work-=(int)amount;}
    private static bool Eligible(ExtensionMenuItem item,ExtensionMenuContext context,ref int work)
    {
        if(!item.Visible)return false;
        var actual=new HashSet<string>(StringComparer.Ordinal){"all"};if(context.BrowserFrameId>0)actual.Add("frame");if(context.LinkUrl.Length!=0)actual.Add("link");if(context.MediaType.Length!=0)actual.Add(context.MediaType);if(context.Editable)actual.Add("editable");if(context.IsSelected)actual.Add("selection");if(context.Password)actual.Add("password");
        if(actual.Count==1 && !context.IsSelected)actual.Add("page");
        if(!item.Contexts.Any(actual.Contains))return false;
        if(item.DocumentPatterns is {} documents){var matched=false;foreach(var pattern in documents)if(Matches(pattern,context.FrameUrl,ref work)){matched=true;break;}if(!matched)return false;}
        if(item.TargetPatterns is {} targets){var matched=false;foreach(var pattern in targets)if(context.LinkUrl.Length!=0 && Matches(pattern,context.LinkUrl,ref work) || context.SrcUrl.Length!=0 && Matches(pattern,context.SrcUrl,ref work)){matched=true;break;}if(!matched)return false;}
        return true;
    }
    private ExtensionMenuItem Selectable(ExtensionMenuId id,long revision,ExtensionMenuContext context)
    {
        var item=Find(id)??throw new InvalidOperationException("The menu item has been removed.");if(item.Revision!=revision || !item.Enabled || item.Type=="separator" || items.Any(candidate=>candidate.ParentId?.Key==id.Key))throw new InvalidOperationException("The captured menu item is not selectable.");
        var work=250_000;for(var current=item;;){if(!current.Enabled || !Eligible(current,context,ref work))throw new InvalidOperationException("The captured menu item is no longer eligible.");if(current.ParentId is not {} parent)break;current=Find(parent)??throw new InvalidOperationException("The menu parent has been removed.");}
        return item;
    }
    // Capture user intent before any event-page wake can remove/recreate the
    // registry. This computes the click's public state without publishing it.
    // The coordinator decides whether the original registry still owns a later
    // Select, or only the immutable captured click should be delivered.
    internal ExtensionMenuClick PreviewSelect(ExtensionMenuId id,long revision,ExtensionMenuContext context)
    {
        var item=Selectable(id,revision,context);if(item.Type is not ("checkbox" or "radio"))return new(item,null,null);
        var selected=item.Type=="radio" || !item.Checked;return new(item with {Checked=selected},item.Checked,selected);
    }
    internal ExtensionMenuClick Select(ExtensionMenuId id,long revision,ExtensionMenuContext context)
    {
        var click=PreviewSelect(id,revision,context);if(click.Checked==null)return click;
        var next=new List<ExtensionMenuItem>(items);var index=next.FindIndex(candidate=>candidate.Id.Key==id.Key);next[index]=click.Item;Publish(next,id,click.Item.Type=="radio");return new(Find(id)!,click.WasChecked,Find(id)!.Checked);
    }
    // Toolbar intent has no hit-test token, Frame or Document. URL patterns
    // filter the actual selected tab URL only; it is never exported as pageUrl.
    internal const int ActionMenuTopLevelLimit=6;
    internal IReadOnlyList<ExtensionMenuNode> BuildAction(string contextName,string? tabUrl)
    {
        var work=250_000;
        IReadOnlyList<ExtensionMenuNode> Children(string? parent) {
            var result=new List<ExtensionMenuNode>();
            foreach(var item in items){Spend(ref work,1);if(item.ParentId?.Key!=parent || !ActionEligible(item,contextName,tabUrl,ref work))continue;
                result.Add(new(item,item.Title,Children(item.Id.Key),items.Any(candidate=>candidate.ParentId?.Key==item.Id.Key)));}
            return result.AsReadOnly();
        }
        var roots=Children(null);return contextName=="tab"?roots:Array.AsReadOnly(roots.Take(ActionMenuTopLevelLimit).ToArray());
    }
    private static bool ActionEligible(ExtensionMenuItem item,string contextName,string? tabUrl,ref int work)
    {
        if(!item.Visible || !item.Contexts.Any(value=>value==contextName || contextName!="tab" && value=="all"))return false;
        // There is no link/media target in a toolbar menu.
        if(item.TargetPatterns!=null)return false;
        if(item.DocumentPatterns is {} patterns){if(tabUrl==null)return false;var matched=false;
            foreach(var pattern in patterns)if(Matches(pattern,tabUrl,ref work)){matched=true;break;}if(!matched)return false;}
        return true;
    }
    internal ExtensionMenuClick PreviewActionSelect(ExtensionMenuItem captured,string contextName,string? tabUrl)
    {
        var item=Find(captured.Id)??throw new InvalidOperationException("The menu item was removed.");
        if(!ReferenceEquals(item,captured) || !item.Enabled || item.Type=="separator" || items.Any(value=>value.ParentId?.Key==item.Id.Key))throw new InvalidOperationException("The toolbar item is no longer selectable.");
        var work=250_000;for(var current=item;;){if(!current.Enabled || !ActionEligible(current,contextName,tabUrl,ref work))throw new InvalidOperationException("The toolbar item is no longer eligible.");
            if(current.ParentId is not {} parent)break;current=Find(parent)??throw new InvalidOperationException("The parent was removed.");}
        if(item.Type is not ("checkbox" or "radio"))return new(item,null,null);
        var selected=item.Type=="radio" || !item.Checked;return new(item with {Checked=selected},item.Checked,selected);
    }
    internal ExtensionMenuClick SelectAction(ExtensionMenuItem captured,string contextName,string? tabUrl)
    {
        var click=PreviewActionSelect(captured,contextName,tabUrl);if(click.Checked==null)return click;
        var next=new List<ExtensionMenuItem>(items);var index=next.FindIndex(value=>value.Id.Key==captured.Id.Key);next[index]=click.Item;
        Publish(next,captured.Id,click.Item.Type=="radio");return new(Find(captured.Id)!,click.WasChecked,Find(captured.Id)!.Checked);
    }
    private static bool ValidPattern(string pattern,bool target=false)
    {
        // Subscription links are opaque targets, not loadable website grants.
        // Firefox uBO declares this exact target-only pattern alongside HTTPS.
        // Admitting it here does not register/navigate an external protocol.
        if(target && pattern=="abp:*")return true;
        if(pattern=="<all_urls>")return true;var split=pattern.IndexOf("://",StringComparison.Ordinal);if(split<0 || pattern[..split] is not ("http" or "https" or "*"))return false;var rest=pattern[(split+3)..];var slash=rest.IndexOf('/');if(slash<1)return false;var host=rest[..slash];return host=="*" || Uri.CheckHostName(host.StartsWith("*.",StringComparison.Ordinal)?host[2..]:host)!=UriHostNameType.Unknown;
    }
    private static bool Matches(string pattern,string address,ref int work)
    {
        Spend(ref work,(long)pattern.Length+address.Length+1);
        if(pattern=="abp:*")return Uri.TryCreate(address,UriKind.Absolute,out var subscription) && subscription.Scheme=="abp";
        if(!Uri.TryCreate(address,UriKind.Absolute,out var uri) || uri.Scheme is not ("http" or "https"))return false;if(pattern=="<all_urls>")return true;
        var split=pattern.IndexOf("://",StringComparison.Ordinal);var scheme=pattern[..split];if(scheme!="*" && scheme!=uri.Scheme)return false;var rest=pattern[(split+3)..];var slash=rest.IndexOf('/');var host=rest[..slash];
        if(host!="*"){var wildcard=host.StartsWith("*.",StringComparison.Ordinal);var expected=wildcard?host[2..]:host;
            if(System.Net.IPAddress.TryParse(expected,out var expectedAddress)){if(!System.Net.IPAddress.TryParse(uri.IdnHost,out var actual) || !actual.Equals(expectedAddress))return false;}
            else{try{expected=new IdnMapping().GetAscii(expected);}catch(ArgumentException){return false;}if(!uri.IdnHost.Equals(expected,StringComparison.OrdinalIgnoreCase) && (!wildcard || !uri.IdnHost.EndsWith("."+expected,StringComparison.OrdinalIgnoreCase)))return false;}}
        var path=rest[slash..];var value=uri.PathAndQuery;int p=0,v=0,star=-1,retry=0;while(v<value.Length){Spend(ref work,1);if(p<path.Length && path[p]==value[v]){p++;v++;}else if(p<path.Length && path[p]=='*'){star=p++;retry=v;}else if(star>=0){p=star+1;v=++retry;}else return false;}while(p<path.Length && path[p]=='*'){Spend(ref work,1);p++;}return p==path.Length;
    }
}
