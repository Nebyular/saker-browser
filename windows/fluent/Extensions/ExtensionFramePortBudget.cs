namespace SakerBrowser.Extensions;

internal readonly record struct ExtensionFramePortKey(ulong Attachment,ulong Endpoint,ulong Port);
// UI-thread input/queue bounds, not a measurement of JS heap/native allocations.
// The actual native side independently enforces its Port and wire limits.
internal sealed class ExtensionFramePortBudget
{
    private sealed class Entry(string owner){internal readonly string Owner=owner;internal int Messages,Bytes;internal bool Closed;}
    private readonly Dictionary<ExtensionFramePortKey,Entry> entries=[];
    // One extension's share stays well below the total for the whole browser.
    private const int MaximumBytes=32*1024*1024,BytesPerOwner=8*1024*1024;
    private readonly Dictionary<string,int> ownerBytes=new(StringComparer.Ordinal);
    private bool Space(string owner,int bytes)=>ownerBytes.GetValueOrDefault(owner)+bytes<=BytesPerOwner && queuedBytes+bytes<=MaximumBytes;
    private void Add(string owner,int bytes)
    {
        queuedBytes+=bytes;var value=ownerBytes.GetValueOrDefault(owner)+bytes;if(value==0)ownerBytes.Remove(owner);else ownerBytes[owner]=value;
    }
    private int queuedBytes;private readonly Dictionary<(ulong Attachment,ulong Endpoint),int> pendingBytes=[];
    internal bool CanOpen(ulong attachment,ulong endpoint,string owner)=>entries.Count<256 && entries.Count(pair=>pair.Value.Owner==owner)<64 && entries.Keys.Count(value=>value.Attachment==attachment && value.Endpoint==endpoint)<16;
    internal bool Open(ExtensionFramePortKey key,string owner)
    {
        if(key.Attachment==0 || key.Endpoint==0 || key.Port==0 || entries.ContainsKey(key) || entries.Count>=256
            || entries.Count(pair=>pair.Value.Owner==owner)>=64 || entries.Keys.Count(value=>value.Attachment==key.Attachment && value.Endpoint==key.Endpoint)>=16)return false;
        entries.Add(key,new(owner));return true;
    }
    internal void Close(ExtensionFramePortKey key)
    {
        if(entries.TryGetValue(key,out var value) && value.Messages==0)entries.Remove(key);
        else if(value!=null)value.Closed=true;
    }
    internal IDisposable? Enqueue(ExtensionFramePortKey key,int bytes)
    {
        if(bytes<0 || bytes>65536 || !entries.TryGetValue(key,out var entry) || entry.Closed || entry.Messages>=64 || entry.Bytes+bytes>1024*1024 || !Space(entry.Owner,bytes)
            || entries.Where(pair=>pair.Key.Attachment==key.Attachment && pair.Key.Endpoint==key.Endpoint).Sum(pair=>pair.Value.Bytes)+pendingBytes.GetValueOrDefault((key.Attachment,key.Endpoint))+bytes>4*1024*1024)return null;
        entry.Messages++;entry.Bytes+=bytes;Add(entry.Owner,bytes);return new Charge(this,key,entry,bytes);
    }
    internal IDisposable? Pending(ExtensionFramePortKey key,int bytes,string package)
    {
        var doc=(key.Attachment,key.Endpoint);
        if(key.Attachment==0 || key.Endpoint==0 || bytes<0 || bytes>65536 || !Space(package,bytes) || pendingBytes.GetValueOrDefault(doc)+entries.Where(pair=>pair.Key.Attachment==key.Attachment && pair.Key.Endpoint==key.Endpoint).Sum(pair=>pair.Value.Bytes)+bytes>4*1024*1024)return null;
        Add(package,bytes);pendingBytes[doc]=pendingBytes.GetValueOrDefault(doc)+bytes;return new PendingCharge(this,doc,bytes,package);
    }
    private sealed class PendingCharge(ExtensionFramePortBudget owner,(ulong Attachment,ulong Endpoint) doc,int bytes,string package):IDisposable
    {private bool disposed;public void Dispose(){if(disposed)return;disposed=true;owner.Add(package,-bytes);var value=owner.pendingBytes[doc]-bytes;if(value==0)owner.pendingBytes.Remove(doc);else owner.pendingBytes[doc]=value;}}
    private sealed class Charge(ExtensionFramePortBudget owner,ExtensionFramePortKey key,Entry entry,int bytes):IDisposable
    {
        private bool disposed;
        public void Dispose(){if(disposed)return;disposed=true;entry.Messages--;entry.Bytes-=bytes;owner.Add(entry.Owner,-bytes);if(entry.Closed && entry.Messages==0)owner.entries.Remove(key);}
    }
}
