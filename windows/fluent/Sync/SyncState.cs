using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace SakerBrowser;

// What this device knows of one record: its newest version, made here or received, and how the local item looked when it matched.
internal sealed class SyncRecord(string collection,string id,string? key,string changed,bool deleted,byte[]? payload)
{
    internal string Collection {get;}=collection;
    internal string Id {get;}=id;
    // The natural key its id is made from, where its collection has one (spec 3.4).
    internal string? Key {get;}=key;
    internal string Changed {get;}=changed;
    internal bool Deleted {get;}=deleted;
    // The exact bytes, unknown fields included, so sending it again gives other devices the version they know.
    internal byte[]? Payload {get;}=payload;
    // A digest of the local item's synced fields when it last matched; "" when there is no local item.
    internal string Digest {get;set;}="";
    // Needs uploading.
    internal bool Dirty {get;set;}
    // Kept but not shown here (a value this device refuses); never deleted for being absent locally.
    internal bool Held {get;set;}

    private string? position,url,canonical;
    internal SyncJson? Json()=>Payload==null?null:SyncJson.Parse(Payload);
    internal string Position{get{Look();return position!;}}
    // The address as the device that made this version wrote it, or "".
    internal string Url{get{Look();return url!;}}
    internal string CanonicalUrl=>canonical??=SyncText.CanonicalUrl(Url);
    private void Look()
    {
        if(position!=null)return;
        var json=Deleted?null:Json();url=json?["url"]?.Text??"";position=json?["position"]?.Text is {} text&&SyncPositions.Valid(text)?text:"";
    }
    internal SyncRecord Moved(string newId)=>new(Collection,newId,Key,Changed,Deleted,Payload){Digest=Digest,Dirty=Dirty,Held=Held};
}

// A record version this device opened, sent or applied (spec 3.5): the payload's hash covers its stamp and whether it is a deletion.
internal readonly record struct SyncKnown(UInt128 Hash,string? Key);

// A range of history cleared by a `history-clear` command, in whole seconds, both ends included.
internal sealed record SyncClear(long After,long Before,string Changed)
{
    internal bool Contains(long seconds)=>After<=seconds&&seconds<=Before;
    // Whether this range makes `other` pointless: it holds all of it, and is no older.
    internal bool Covers(SyncClear other)=>After<=other.After&&other.Before<=Before&&SyncStamp.Compare(other.Changed,Changed)<=0;
    // Only history from before the command can be cleared (give or take five minutes): a range that reaches into the future would go
    // on deleting every new visit.
    internal bool Possible=>After<=Before&&SyncStamp.Parse(Changed) is {} made&&Before<=made.Millis/1000+300;
}

// What this device knows of the space's history (spec 5.6). Visits never change, so an id, a time and a hash are enough.
internal sealed class SyncHistoryState
{
    internal const int MaxClears=512,MaxDeleted=100_000;
    // Visits the server holds.
    internal Dictionary<Guid,(long Time,UInt128 Hash)> Known {get;}=[];
    // Deletions waiting to be sent.
    internal HashSet<Guid> Deletions {get;}=[];
    internal List<SyncClear> Clears {get;}=[];
    // Visits deleted from sync, here or elsewhere, with when (seconds since 1970): an old copy can't bring one back.
    internal Dictionary<Guid,long> Deleted {get;}=[];

    internal void RememberDeleted(Guid id,long seconds)
    {
        Deleted[id]=seconds;
        if(Deleted.Count>MaxDeleted)foreach(var old in Deleted.OrderBy(d=>d.Value).Take(Deleted.Count-MaxDeleted*9/10).Select(d=>d.Key).ToArray())Deleted.Remove(old);
    }
    // A received visit is dropped when a command newer than it cleared its time.
    internal bool IsCleared(long seconds,string stamp)=>Clears.Any(c=>c.Contains(seconds)&&SyncStamp.Compare(stamp,c.Changed)<0);
    internal void Remember(SyncClear clear)
    {
        if(Clears.Any(c=>c.Covers(clear)))return;
        Clears.RemoveAll(clear.Covers);Clears.Add(clear);
        // Full: the shortest of the earlier ranges goes, never a wide one because many small ones followed it.
        if(Clears.Count>MaxClears)Clears.Remove(Clears.SkipLast(1).MinBy(c=>c.Before-c.After)!);
    }
    // Known visits whose time matches are deleted from sync.
    internal void Prune(Func<long,bool> matches)
    {
        foreach(var id in Known.Where(v=>matches(v.Value.Time)).Select(v=>v.Key).ToArray()){Known.Remove(id);Deletions.Add(id);}
    }
}

// A profile's sync state for its space.
internal sealed class SyncState(string device)
{
    internal long Cursor {get;set;}
    internal SyncClock Clock {get;private set;}=new(device);
    internal Dictionary<string,SyncRecord> Records {get;}=new(StringComparer.Ordinal);
    internal Dictionary<string,SyncKnown> Known {get;}=new(StringComparer.Ordinal);
    internal SyncHistoryState History {get;}=new();
    // The first sync's merge (spec 6.3) is done, and when it was confirmed.
    internal bool Merged {get;set;}
    internal long Joined {get;set;}
    // Milliseconds since 1970; 0 for never.
    internal long LastSync {get;set;}
    internal long LastFull {get;set;}
    // The device id this device's tabs record was last written under.
    internal string? TabsDevice {get;set;}
    // Natural keys of add-ons the user removed or dismissed here.
    internal HashSet<string> Dismissed {get;}=new(StringComparer.Ordinal);
    // Natural keys of add-ons that were in the space before this device joined, but not in the summary the user agreed to.
    internal HashSet<string> Unnamed {get;}=new(StringComparer.Ordinal);
    // Marks (SyncSpaceKeys.Mark) of the id key the ids above are made with, and of the data key of the last completed full resync.
    internal string IdMark {get;set;}="";
    internal string ResyncMark {get;set;}="";
    // Where records moved when the id key changed, until the full resync after it is done.
    internal Dictionary<string,string> OldIds {get;}=new(StringComparer.Ordinal);
    // The rotation under way as this device first saw it: the mark of its key, and whether the device had been away for long (spec 3.5).
    internal string RotationMark {get;set;}="";
    internal bool RotationLate {get;set;}
    internal long RotationSeen {get;set;}
    // The user said no other device is left to finish the rotation with this mark.
    internal string ForcedMark {get;set;}="";
    // Records stamped too far ahead were refused; at this time by this device's clock.
    internal long RefusedFuture {get;set;}
    // The user's answers about late history removals, by the command's stamp: whether to keep the visits.
    internal Dictionary<string,bool> Answers {get;}=new(StringComparer.Ordinal);

    internal static string Name(string collection,string id)=>collection+"/"+id;
    internal SyncRecord? Find(string collection,string id)=>Records.GetValueOrDefault(Name(collection,id));

    // MARK: Saving

    internal byte[] Encode()
    {
        var output=new ArrayBufferWriter<byte>();
        using(var w=new Utf8JsonWriter(output)){
            w.WriteStartObject();w.WriteNumber("version",1);w.WriteNumber("cursor",Cursor);w.WriteString("device",Clock.Device);w.WriteString("last",Clock.Last);
            w.WriteBoolean("merged",Merged);w.WriteNumber("joined",Joined);w.WriteNumber("lastSync",LastSync);w.WriteNumber("lastFull",LastFull);
            w.WriteString("tabsDevice",TabsDevice);w.WriteString("idMark",IdMark);w.WriteString("resyncMark",ResyncMark);w.WriteString("rotationMark",RotationMark);
            w.WriteBoolean("rotationLate",RotationLate);w.WriteNumber("rotationSeen",RotationSeen);w.WriteString("forcedMark",ForcedMark);w.WriteNumber("refusedFuture",RefusedFuture);
            w.WriteStartArray("dismissed");foreach(string key in Dismissed)w.WriteStringValue(key);w.WriteEndArray();
            w.WriteStartArray("unnamed");foreach(string key in Unnamed)w.WriteStringValue(key);w.WriteEndArray();
            w.WriteStartObject("oldIds");foreach(var (old,now) in OldIds)w.WriteString(old,now);w.WriteEndObject();
            w.WriteStartObject("answers");foreach(var (stamp,keep) in Answers)w.WriteBoolean(stamp,keep);w.WriteEndObject();
            w.WriteStartArray("records");
            foreach(var r in Records.Values)Write(w,r);
            w.WriteEndArray();w.WriteStartArray("known");
            // Left out where the record itself says the same.
            foreach(var (name,known) in Known)if(!(Records.TryGetValue(name,out var r)&&Implies(r,known))){
                w.WriteStartObject();w.WriteString("n",name);w.WriteString("h",known.Hash.ToString("x32",CultureInfo.InvariantCulture));if(known.Key!=null)w.WriteString("k",known.Key);w.WriteEndObject();
            }
            w.WriteEndArray();w.WriteStartObject("history");
            w.WriteBase64String("known",Pack(History.Known,40,(span,v)=>{v.Key.TryWriteBytes(span);BinaryPrimitives.WriteInt64BigEndian(span[16..],v.Value.Time);BinaryPrimitives.WriteUInt128BigEndian(span[24..],v.Value.Hash);}));
            w.WriteBase64String("deletions",Pack(History.Deletions,16,(span,v)=>v.TryWriteBytes(span)));
            w.WriteBase64String("deleted",Pack(History.Deleted,24,(span,v)=>{v.Key.TryWriteBytes(span);BinaryPrimitives.WriteInt64BigEndian(span[16..],v.Value);}));
            w.WriteStartArray("clears");
            foreach(var c in History.Clears){w.WriteStartObject();w.WriteNumber("after",c.After);w.WriteNumber("before",c.Before);w.WriteString("changed",c.Changed);w.WriteEndObject();}
            w.WriteEndArray();w.WriteEndObject();w.WriteEndObject();
        }
        return output.WrittenSpan.ToArray();
    }

    private static void Write(Utf8JsonWriter w,SyncRecord r)
    {
        w.WriteStartObject();w.WriteString("c",r.Collection);w.WriteString("i",r.Id);if(r.Key!=null)w.WriteString("k",r.Key);w.WriteString("s",r.Changed);
        if(r.Deleted)w.WriteBoolean("x",true);if(r.Dirty)w.WriteBoolean("u",true);if(r.Held)w.WriteBoolean("h",true);
        if(r.Digest!="")w.WriteString("d",r.Digest);if(r.Payload!=null)w.WriteBase64String("p",r.Payload);
        w.WriteEndObject();
    }
    private static SyncRecord Read(JsonElement r)
    {
        string? Maybe(string name)=>r.TryGetProperty(name,out var value)?value.GetString():null;bool Flag(string name)=>r.TryGetProperty(name,out _);
        return new(Maybe("c")!,Maybe("i")!,Maybe("k"),Maybe("s")!,Flag("x"),r.TryGetProperty("p",out var payload)?payload.GetBytesFromBase64():null){
            Dirty=Flag("u"),Held=Flag("h"),Digest=Maybe("d")??""};
    }
    // Some records by themselves, for the ones being applied (SyncSession).
    internal static byte[] EncodeRecords(IEnumerable<SyncRecord> records)
    {
        var output=new ArrayBufferWriter<byte>();
        using(var w=new Utf8JsonWriter(output)){w.WriteStartArray();foreach(var r in records)Write(w,r);w.WriteEndArray();}
        return output.WrittenSpan.ToArray();
    }
    internal static List<SyncRecord> DecodeRecords(ReadOnlyMemory<byte> data){using var document=JsonDocument.Parse(data);return document.RootElement.EnumerateArray().Select(Read).ToList();}

    private static bool Implies(SyncRecord record,SyncKnown known)=>!record.Dirty&&record.Payload!=null&&record.Key==known.Key&&SyncCrypto.Digest(record.Payload)==known.Hash;

    private delegate void Put<T>(Span<byte> span,T item);
    private static byte[] Pack<T>(IReadOnlyCollection<T> items,int size,Put<T> put)
    {
        var data=new byte[items.Count*size];int at=0;
        foreach(var item in items){put(data.AsSpan(at,size),item);at+=size;}
        return data;
    }
    private static byte[] Packed(JsonElement value,int size)=>value.GetBytesFromBase64() is {} data&&data.Length%size==0?data:throw new FormatException();

    internal static SyncState Decode(ReadOnlyMemory<byte> data)
    {
        using var document=JsonDocument.Parse(data);var root=document.RootElement;
        if(root.GetProperty("version").GetInt32()!=1)throw new FormatException("Unknown sync state version");
        string Text(string name)=>root.GetProperty(name).GetString()??"";long Number(string name)=>root.GetProperty(name).GetInt64();
        var state=new SyncState(Text("device")){
            Cursor=Number("cursor"),Merged=root.GetProperty("merged").GetBoolean(),Joined=Number("joined"),LastSync=Number("lastSync"),LastFull=Number("lastFull"),
            TabsDevice=root.GetProperty("tabsDevice").GetString(),IdMark=Text("idMark"),ResyncMark=Text("resyncMark"),RotationMark=Text("rotationMark"),
            RotationLate=root.GetProperty("rotationLate").GetBoolean(),RotationSeen=Number("rotationSeen"),ForcedMark=Text("forcedMark"),RefusedFuture=Number("refusedFuture"),
        };
        state.Clock=new(state.Clock.Device,root.GetProperty("last").GetString());
        foreach(var key in root.GetProperty("dismissed").EnumerateArray())state.Dismissed.Add(key.GetString()!);
        foreach(var key in root.GetProperty("unnamed").EnumerateArray())state.Unnamed.Add(key.GetString()!);
        foreach(var entry in root.GetProperty("oldIds").EnumerateObject())state.OldIds[entry.Name]=entry.Value.GetString()!;
        foreach(var entry in root.GetProperty("answers").EnumerateObject())state.Answers[entry.Name]=entry.Value.GetBoolean();
        foreach(var r in root.GetProperty("records").EnumerateArray()){
            var record=Read(r);string name=Name(record.Collection,record.Id);state.Records[name]=record;
            if(!record.Dirty&&record.Payload!=null)state.Known[name]=new(SyncCrypto.Digest(record.Payload),record.Key);
        }
        foreach(var k in root.GetProperty("known").EnumerateArray())
            state.Known[k.GetProperty("n").GetString()!]=new(UInt128.Parse(k.GetProperty("h").GetString()!,NumberStyles.AllowHexSpecifier,CultureInfo.InvariantCulture),k.TryGetProperty("k",out var key)?key.GetString():null);
        var history=root.GetProperty("history");
        var known=Packed(history.GetProperty("known"),40);
        for(int i=0;i<known.Length;i+=40)state.History.Known[new(known.AsSpan(i,16))]=(BinaryPrimitives.ReadInt64BigEndian(known.AsSpan(i+16)),BinaryPrimitives.ReadUInt128BigEndian(known.AsSpan(i+24)));
        var deletions=Packed(history.GetProperty("deletions"),16);
        for(int i=0;i<deletions.Length;i+=16)state.History.Deletions.Add(new(deletions.AsSpan(i,16)));
        var deleted=Packed(history.GetProperty("deleted"),24);
        for(int i=0;i<deleted.Length;i+=24)state.History.Deleted[new(deleted.AsSpan(i,16))]=BinaryPrimitives.ReadInt64BigEndian(deleted.AsSpan(i+16));
        foreach(var c in history.GetProperty("clears").EnumerateArray()){
            var clear=new SyncClear(c.GetProperty("after").GetInt64(),c.GetProperty("before").GetInt64(),c.GetProperty("changed").GetString()!);
            if(clear.Possible)state.History.Clears.Add(clear);
        }
        return state;
    }
}

// Fractional indexes (spec 5.3): base-62 text compared as bytes, so an item can move between two others without renumbering them.
internal static class SyncPositions
{
    private const string Digits="0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz";
    internal static bool Valid(string text)=>text.Length is >=1 and <=256&&text.All(char.IsAsciiLetterOrDigit);
    private static string Text(IEnumerable<int> values)=>string.Concat(values.Select(v=>Digits[v]));

    private static List<int> After(List<int> values)
    {
        int index=values.FindIndex(v=>v<61);
        return index>=0?[..values[..index],(values[index]+62)/2]:[..values,31];
    }

    // A key strictly between `a` and `b` (either may be null for an open end), or null if none exists.
    internal static string? Between(string? a,string? b)
    {
        var low=(a??"").Select(c=>Digits.IndexOf(c)).ToList();if(low.Contains(-1))return null;
        if(b==null)return Text(After(low));
        var high=b.Select(c=>Digits.IndexOf(c)).ToList();if(high.Contains(-1)||string.CompareOrdinal(a??"",b)>=0)return null;
        int i=0;while(i<low.Count&&i<high.Count&&low[i]==high[i])i++;
        if(i>=high.Count)return null;
        // Never one that ends in 0, since nothing fits before it.
        if(i==low.Count)return high[i]>1?Text([..low,high[i]/2]):high[i]==1?Text([..low,0,31]):Between(null,b[(i+1)..]) is {} rest?Text([..low,0])+rest:null;
        return high[i]-low[i]>=2?Text([..low[..i],(low[i]+high[i])/2]):Text([..low[..(i+1)],..After(low[(i+1)..])]);
    }

    // `count` keys of the same length, spread evenly.
    internal static string[] Even(int count)
    {
        if(count==0)return [];
        int width=1;long range=62;while(range<2L*count+2){width++;range*=62;}
        long step=range/(count+1);
        return Enumerable.Range(1,count).Select(i=>{
            var text=new char[width];long value=i*step;
            for(int place=width-1;place>=0;place--){text[place]=Digits[(int)(value%62)];value/=62;}
            return new string(text);
        }).ToArray();
    }

    // Positions for items in the order shown. The known ones keep theirs where their order still holds (the longest run in order); the
    // others get new ones between their neighbours. When the order isn't the user's own, all known ones keep theirs and new ones go last.
    internal static string[] Assign(IReadOnlyList<(string Id,string Known)> items,bool ordered)
    {
        var result=new string[items.Count];
        if(!ordered){
            string? last=items.Select(i=>i.Known).Where(p=>p!="").Max(StringComparer.Ordinal);
            var added=new string[items.Count(i=>i.Known=="")];int at=0;
            if(last==null)added=Even(added.Length);else Spread(added,last,null);
            for(int i=0;i<result.Length;i++)result[i]=items[i].Known!=""?items[i].Known:added[at++];
            if(result.All(p=>p.Length<=256))return result;
            // Too long after many additions at the end: all are numbered again, in the order they have.
            var order=Enumerable.Range(0,result.Length).OrderBy(i=>items[i].Known=="").ThenBy(i=>result[i],StringComparer.Ordinal).ThenBy(i=>items[i].Id,StringComparer.Ordinal).ToArray();var fresh=Even(result.Length);
            for(int i=0;i<order.Length;i++)result[order[i]]=fresh[i];
            return result;
        }
        var keep=LongestIncreasing(items);string? previous=null;
        if(keep.Count==0)return Even(result.Length);
        for(int i=0;i<result.Length;){
            if(keep.Contains(i)){previous=result[i]=items[i].Known;i++;continue;}
            int end=i;while(end<result.Length&&!keep.Contains(end))end++;
            string? next=end<result.Length?items[end].Known:null;
            if(!Spread(result.AsSpan(i,end-i),previous,next))return Even(result.Length);
            i=end;
        }
        return result.Any(p=>p.Length>256)?Even(result.Length):result;
    }
    // Fills in keys between two others, halving the gap each time so that they stay short.
    private static bool Spread(Span<string> output,string? low,string? high)
    {
        if(output.Length==0)return true;
        int middle=output.Length/2;
        if(Between(low,high) is not {} key)return false;
        output[middle]=key;
        return Spread(output[..middle],low,key)&&Spread(output[(middle+1)..],key,high);
    }

    // Indexes of a longest strictly increasing run (by position, then id) among the known items.
    private static HashSet<int> LongestIncreasing(IReadOnlyList<(string Id,string Known)> items)
    {
        var tails=new List<int>();var previous=new int[items.Count];
        bool Less(int a,int b){int order=string.CompareOrdinal(items[a].Known,items[b].Known);return order<0||order==0&&string.CompareOrdinal(items[a].Id,items[b].Id)<0;}
        for(int i=0;i<items.Count;i++){
            previous[i]=-1;if(items[i].Known=="")continue;
            int low=0,high=tails.Count;
            while(low<high){int middle=(low+high)/2;if(Less(tails[middle],i))low=middle+1;else high=middle;}
            if(low>0)previous[i]=tails[low-1];
            if(low==tails.Count)tails.Add(i);else tails[low]=i;
        }
        var result=new HashSet<int>();
        for(int i=tails.Count>0?tails[^1]:-1;i>=0;i=previous[i])result.Add(i);
        return result;
    }
}
