using System.Text.Json;
using System.Text.Json.Serialization;

namespace SakerBrowser;

// Tab groups and shared tabs as plain data: no WinUI here, so that Saker Sync
// and its tests can use this file by itself.
internal sealed record TabGroupInfo(Guid Id,string Name,string Colour,bool Collapsed);            // colour "#rrggbb" lower case
internal sealed record SharedTabInfo(Guid Id,string Title,string Url,bool Pinned,Guid? Group,string? Colour);
internal sealed record SharedTabsSnapshot(IReadOnlyList<TabGroupInfo> Groups,IReadOnlyList<SharedTabInfo> Tabs); // both in strip order

// What the session keeps for a pinned or grouped tab. Url and Title are the last
// ones that could be shared. Held: another device chose Url, but the page that
// was open here stayed.
internal sealed record SavedTabShare(Guid Id,Guid? Group=null,string? Colour=null,string? Url=null,string? Title=null,bool Held=false);

// A group or tab identity that can't be read is left out. It must not make the
// whole profile unreadable.
internal sealed class OptionalTabShare:JsonConverter<SavedTabShare?>
{
    public override SavedTabShare? Read(ref Utf8JsonReader reader,Type type,JsonSerializerOptions options)
    {using var json=JsonDocument.ParseValue(ref reader);return Entry<SavedTabShare>(json.RootElement,options);}
    public override void Write(Utf8JsonWriter writer,SavedTabShare? value,JsonSerializerOptions options)=>JsonSerializer.Serialize(writer,value,options);
    internal static T? Entry<T>(JsonElement json,JsonSerializerOptions options) where T:class
    {try{return json.Deserialize<T>(options);}catch(JsonException){return null;}}
}
internal sealed class OptionalTabGroups:JsonConverter<IReadOnlyList<TabGroupInfo>?>
{
    public override IReadOnlyList<TabGroupInfo>? Read(ref Utf8JsonReader reader,Type type,JsonSerializerOptions options)
    {
        using var json=JsonDocument.ParseValue(ref reader);
        return json.RootElement.ValueKind==JsonValueKind.Array?json.RootElement.EnumerateArray().Select(entry=>OptionalTabShare.Entry<TabGroupInfo>(entry,options)).OfType<TabGroupInfo>().ToArray():null;
    }
    public override void Write(Utf8JsonWriter writer,IReadOnlyList<TabGroupInfo>? value,JsonSerializerOptions options)=>JsonSerializer.Serialize(writer,value,options);
}

internal static class TabColours
{
    internal static readonly IReadOnlyList<(string Name,string Value)> Presets=[("Blue","#1a73e8"),("Red","#d93025"),("Yellow","#f9ab00"),("Green","#188038"),
        ("Pink","#d01884"),("Purple","#9334e6"),("Cyan","#007b83"),("Orange","#e8710a")];
    internal static string Default=>Presets[0].Value;
    internal static string? Valid(string? value)=>value is {Length:7} && value[0]=='#' && value.Skip(1).All(char.IsAsciiHexDigitLower)?value:null;
    internal static string Name(string colour)=>Presets.FirstOrDefault(preset=>preset.Value==colour).Name??colour;
    internal static (byte R,byte G,byte B) Parts(string colour)
    {var value=Convert.ToInt32(colour[1..],16);return((byte)(value>>16),(byte)(value>>8),(byte)value);}
    // Black or white, whichever has the higher contrast (WCAG 2). It is never below 4.5:1.
    internal static bool NeedsBlackText(string colour)
    {
        static double Linear(byte part){var value=part/255.0;return value<=0.04045?value/12.92:Math.Pow((value+0.055)/1.055,2.4);}
        var (r,g,b)=Parts(colour);var light=0.2126*Linear(r)+0.7152*Linear(g)+0.0722*Linear(b)+0.05;
        return light/0.05>=1.05/light;
    }
}

internal static class TabOrder
{
    // target[i] is the wanted position of the row that is now at i. Returns the
    // rows that can stay in the strip while the others are taken out and put
    // back: as many as possible, and always `anchor` (-1 for none).
    internal static bool[] Staying(IReadOnlyList<int> target,int anchor)
    {
        var length=new int[target.Count];var before=new int[target.Count];var last=-1;
        for(var row=0;row<target.Count;row++){
            before[row]=-1;
            if(anchor>=0 && row!=anchor && row<anchor!=target[row]<target[anchor])continue;
            length[row]=1;
            for(var other=0;other<row;other++)if(length[other]!=0 && target[other]<target[row] && length[other]>=length[row]){length[row]=length[other]+1;before[row]=other;}
            if(last<0 || length[row]>length[last])last=row;
        }
        var staying=new bool[target.Count];
        for(;last>=0;last=before[last])staying[last]=true;
        return staying;
    }
    // Puts `wanted` in this order in the places its entries have now. Entries
    // without a place follow the last one, or go to the start or the end.
    internal static List<T> Refill<T>(IReadOnlyList<T> current,IReadOnlyList<T> wanted,bool atStart) where T:class
    {
        var moving=new HashSet<T>(wanted,ReferenceEqualityComparer.Instance);var places=current.Count(moving.Contains);
        var result=new List<T>(current.Count+wanted.Count);var next=0;
        if(places==0 && atStart)result.AddRange(wanted);
        foreach(var entry in current){
            if(!moving.Contains(entry)){result.Add(entry);continue;}
            result.Add(wanted[next++]);
            if(--places==0)while(next<wanted.Count)result.Add(wanted[next++]);
        }
        if(next==0 && !atStart)result.AddRange(wanted);
        return result;
    }
}
