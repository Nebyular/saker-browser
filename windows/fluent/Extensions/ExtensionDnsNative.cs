using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace SakerBrowser.Extensions;

// Windows owns resolution, recursion, hosts/cache policy and transport. This
// wrapper parses its A/AAAA/CNAME answer records; it never builds DNS packets.
internal static class ExtensionDnsNative
{
    internal sealed record Request(string Hostname,bool Canonical,bool Ipv4,bool Ipv6,bool Offline,bool BypassCache,bool AllowCollisions,int Priority,IPAddress? Literal);
    internal sealed class DnsFailure(int status):Exception($"NS_ERROR_UNKNOWN_HOST (Windows DNS status {status}).")
    {internal readonly int Status=status;}
    private sealed record AddressRecord(string Owner,IPAddress Address);
    private sealed record NativeResult(int Status,List<AddressRecord> Addresses,Dictionary<string,string> Aliases);
    internal static bool Supported=>OperatingSystem.IsWindows() && IntPtr.Size==8;
    internal static Request Parse(JsonElement args)
    {
        if(args.ValueKind!=JsonValueKind.Object)throw new ArgumentException("Expected DNS arguments.");
        var keys=new HashSet<string>(StringComparer.Ordinal);
        foreach(var property in args.EnumerateObject())if(!keys.Add(property.Name) || property.Name is not ("hostname" or "flags"))throw new ArgumentException("Invalid DNS argument.");
        if(!args.TryGetProperty("hostname",out var name) || name.ValueKind!=JsonValueKind.String)throw new ArgumentException("DNS hostname must be a string.");
        var hostname=name.GetString()!;
        if(hostname.Length is 0 or >1024 || hostname.Any(c=>char.IsControl(c) || char.IsWhiteSpace(c) || c is '/' or '\\' or '@' or '?' or '#'))throw new ArgumentException("Invalid DNS hostname.");
        var flags=new HashSet<string>(StringComparer.Ordinal);
        if(args.TryGetProperty("flags",out var list)){
            if(list.ValueKind!=JsonValueKind.Array || list.GetArrayLength()>32)throw new ArgumentException("DNS flags must be an array.");
            foreach(var value in list.EnumerateArray()){
                if(value.ValueKind!=JsonValueKind.String)throw new ArgumentException("Invalid DNS flag.");
                var flag=value.GetString()!;
                if(flag is not ("allow_name_collisions" or "bypass_cache" or "canonical_name" or "disable_ipv4" or "disable_ipv6" or "disable_trr" or "offline" or "priority_low" or "priority_medium" or "speculate"))throw new ArgumentException("Unknown DNS flag.");
                flags.Add(flag);
            }
        }
        // The old DNS-prefetch preference export is a no-op in our port. Do
        // not pretend that speculative-policy integration exists yet.
        if(flags.Contains("speculate"))throw new NotSupportedException("Speculative DNS requires a working browser prediction-policy adapter.");
        IPAddress.TryParse(hostname,out var literal);
        if(literal==null)hostname=NormalizeName(hostname,true)??throw new ArgumentException("Invalid DNS hostname.");
        else hostname=literal.ToString();
        return new(hostname,flags.Contains("canonical_name"),!flags.Contains("disable_ipv4"),!flags.Contains("disable_ipv6"),flags.Contains("offline"),flags.Contains("bypass_cache"),flags.Contains("allow_name_collisions"),flags.Contains("priority_medium")?1:flags.Contains("priority_low")?2:0,literal);
    }
    private static string? NormalizeName(string name,bool preserveRoot=false)
    {
        if(name.Length is 0 or >1024)return null;
        bool rooted=name.EndsWith('.');var source=rooted?name[..^1]:name;
        string ascii;try{ascii=new IdnMapping().GetAscii(source).ToLowerInvariant();}catch(ArgumentException){return null;}
        if(ascii.Length is 0 or >253)return null;
        foreach(var label in ascii.Split('.')){
            if(label.Length is 0 or >63 || label.Any(c=>!char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_')))return null;
        }
        return ascii+(rooted && preserveRoot?".":"");
    }
    internal static async Task<Dictionary<string,object>> ResolveAsync(Request request,CancellationToken token)
    {
        if(!Supported)throw new PlatformNotSupportedException("Windows DNS resolver is unavailable.");
        token.ThrowIfCancellationRequested();
        if(!request.Ipv4 && !request.Ipv6)throw new DnsFailure(9501);
        if(request.Literal is {} literal){
            if(literal.AddressFamily==AddressFamily.InterNetwork && !request.Ipv4 || literal.AddressFamily==AddressFamily.InterNetworkV6 && !request.Ipv6)throw new DnsFailure(9501);
            return Build([new(0,[new(literal.ToString(),literal)],[])],request);
        }
        // Offline plus bypass has no eligible cache entries. Literal handling
        // above remains valid and this branch cannot cause a network query.
        if(request.Offline && request.BypassCache)throw new DnsFailure(9501);
        // Queries refer to the supplied DNS name, never an implicit suffix
        // search that could make unrelated owner records look authoritative.
        ulong options=0x1000UL|(request.BypassCache?0x8UL:0)|(request.Offline?0x10UL:0);
        var queries=new List<Task<NativeResult>>(2);
        if(request.Ipv4)queries.Add(new Query(request.Hostname,1,options).Start(token));
        if(request.Ipv6)queries.Add(new Query(request.Hostname,28,options).Start(token));
        var results=await Task.WhenAll(queries).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return Build(results,request);
    }
    private static Dictionary<string,object> Build(IEnumerable<NativeResult> results,Request request)
    {
        var addresses=new List<string>();string? canonical=null;int failure=9501;
        foreach(var result in results){
            if(result.Status!=0){if(failure==9501 || result.Status is not (9501 or 9003))failure=result.Status;continue;}
            var cursor=NormalizeName(request.Hostname)??request.Hostname;
            var seen=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            while(result.Aliases.TryGetValue(cursor,out var target)){
                if(!seen.Add(cursor) || seen.Count>32)throw new DnsFailure(9502);
                cursor=target;
            }
            foreach(var record in result.Addresses){
                // Windows parsed the packet, but only the queried owner or
                // its terminal CNAME target supplies this host's addresses.
                // Additional/unrelated answer owners cannot widen the result.
                if(!string.Equals(record.Owner,cursor,StringComparison.OrdinalIgnoreCase))continue;
                var address=record.Address;
                if(address.AddressFamily==AddressFamily.InterNetwork && !request.Ipv4 || address.AddressFamily==AddressFamily.InterNetworkV6 && !request.Ipv6)continue;
                var collision=address.IsIPv4MappedToIPv6?address.MapToIPv4():address;
                if(!request.AllowCollisions && collision.Equals(IPAddress.Parse("127.0.53.53")))throw new DnsFailure(9003);
                var text=address.ToString();if(!addresses.Contains(text,StringComparer.Ordinal))addresses.Add(text);
                if(canonical==null && record.Owner.Length!=0)canonical=cursor;
            }
        }
        if(addresses.Count==0)throw new DnsFailure(failure);
        // isTRR reports browser-managed Firefox TRR, not the OS resolver's
        // encryption policy. Windows may independently use configured DoH.
        var response=new Dictionary<string,object>{{"addresses",addresses.ToArray()},{"isTRR",false}};
        if(request.Canonical && !string.IsNullOrEmpty(canonical))response["canonicalName"]=canonical;
        return response;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct QueryRequest {internal uint Version;internal nint Name;internal ushort Type;internal ulong Options;internal nint Servers;internal uint Interface;internal nint Callback;internal nint Context;}
    [StructLayout(LayoutKind.Sequential)]
    private struct QueryResult {internal uint Version;internal int Status;internal ulong Options;internal nint Records;internal nint Reserved;}
    [StructLayout(LayoutKind.Sequential)]
    private struct RecordHeader {internal nint Next,Name;internal ushort Type,Length;internal uint Flags,Ttl,Reserved;}
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void Completion(nint context,nint result);
    [DllImport("dnsapi.dll",ExactSpelling=true)]
    private static extern int DnsQueryEx(nint request,nint result,nint cancel);
    [DllImport("dnsapi.dll",ExactSpelling=true)]
    private static extern int DnsCancelQuery(nint cancel);
    [DllImport("dnsapi.dll",ExactSpelling=true)]
    private static extern void DnsRecordListFree(nint records,int freeType);
    private static readonly Completion NativeCompletion=Completed;
    private static readonly nint CompletionPointer=Marshal.GetFunctionPointerForDelegate(NativeCompletion);
    private static void Completed(nint context,nint result)
    {
        // No exception may cross the reverse P/Invoke boundary.
        try{if(GCHandle.FromIntPtr(context).Target is Query query)query.Finish(result);}catch{ }
    }
    private static string ReadName(nint pointer)
    {
        if(pointer==0)return "";
        var chars=new char[256];int length=0;
        for(;length<chars.Length;length++){var next=(char)Marshal.ReadInt16(pointer,length*2);if(next=='\0')return NormalizeName(new(chars,0,length))??"";chars[length]=next;}
        return "";
    }
    private static NativeResult ReadRecords(int status,nint records)
    {
        var addresses=new List<AddressRecord>();var aliases=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        if(status!=0)return new(status,addresses,aliases);
        var seen=new HashSet<nint>();
        for(var record=records;record!=0;){
            if(!seen.Add(record) || seen.Count>512)throw new InvalidDataException("Windows DNS returned an excessive record list.");
            var header=Marshal.PtrToStructure<RecordHeader>(record);var data=nint.Add(record,32);
            // Windows synthesizes local/hosts results with section zero even
            // though these records contain real address data (localhost is one
            // example). Accept those and answer records; authority/additional
            // glue stays excluded. Build still requires the exact query owner
            // or its terminal returned CNAME, so section zero grants no alias.
            if((header.Flags&3) is 0 or 1){
                var owner=ReadName(header.Name);
                if(header.Type is 1 or 28 && header.Length>=(header.Type==1?4:16)){
                    var bytes=new byte[header.Type==1?4:16];Marshal.Copy(data,bytes,0,bytes.Length);addresses.Add(new(owner,new IPAddress(bytes)));
                }else if(header.Type==5 && header.Length>=IntPtr.Size && owner.Length!=0){
                    var target=ReadName(Marshal.ReadIntPtr(data));if(target.Length!=0)aliases[owner]=target;
                }
            }
            record=header.Next;
        }
        return new(status,addresses,aliases);
    }
    private sealed class Query(string name,ushort type,ulong options)
    {
        private const int Pending=9506;
        private readonly object gate=new();
        private readonly TaskCompletionSource<NativeResult> completion=new(TaskCreationOptions.RunContinuationsAsynchronously);
        private nint request,result,cancel,nativeName,records;
        private GCHandle self;
        private CancellationTokenRegistration registration;
        private CancellationToken token;
        private bool returned,pending,finished,cancelRequested;
        private int cancelling;
        internal Task<NativeResult> Start(CancellationToken cancellation)
        {
            lock(gate){
                token=cancellation;
                try{
                    if(Marshal.SizeOf<QueryRequest>()!=64 || Marshal.SizeOf<QueryResult>()!=32 || Marshal.SizeOf<RecordHeader>()!=32)throw new PlatformNotSupportedException("Unexpected Windows DNS ABI.");
                    token.ThrowIfCancellationRequested();
                    nativeName=Marshal.StringToHGlobalUni(name);request=Marshal.AllocHGlobal(64);result=Marshal.AllocHGlobal(32);cancel=Marshal.AllocHGlobal(32);
                    Marshal.Copy(new byte[32],0,cancel,32);self=GCHandle.Alloc(this);
                    Marshal.StructureToPtr(new QueryResult{Version=1},result,false);
                    Marshal.StructureToPtr(new QueryRequest{Version=1,Name=nativeName,Type=type,Options=options,Callback=CompletionPointer,Context=GCHandle.ToIntPtr(self)},request,false);
                    registration=token.Register(static state=>((Query)state!).Cancel(),this);
                    if(cancelRequested){finished=returned=true;completion.TrySetCanceled(token);Release();return completion.Task;}
                    var status=DnsQueryEx(request,result,cancel);returned=true;
                    if(finished){Release();return completion.Task;} // Inline completion retained native storage until this return.
                    pending=status==Pending;
                    if(!pending){if(status!=0)Marshal.WriteInt32(result,4,status);Finish(result);}
                    else if(cancelRequested)Cancel();
                }catch(Exception error){returned=finished=true;completion.TrySetException(error);Release();}
            }
            return completion.Task;
        }
        private void Cancel()
        {
            lock(gate){
                cancelRequested=true;
                if(!returned || !pending || finished)return;
                cancelling++;
                try{DnsCancelQuery(cancel);}finally{cancelling--;Release();}
            }
        }
        internal void Finish(nint completedResult)
        {
            lock(gate){
                if(finished)return;
                finished=true;pending=false;
                try{
                    var value=Marshal.PtrToStructure<QueryResult>(completedResult);records=value.Records;
                    if(cancelRequested || token.IsCancellationRequested)completion.TrySetCanceled(token);
                    else completion.TrySetResult(ReadRecords(value.Status,records));
                }catch(Exception error){completion.TrySetException(error);}
                finally{Release();}
            }
        }
        private void Release()
        {
            // DnsCancelQuery does not wait. Every native allocation and GCHandle
            // survives BOTH the completion callback and an in-flight cancel.
            // Unregister never blocks waiting for a callback holding this gate.
            if(!returned || !finished || cancelling!=0)return;
            registration.Unregister();
            if(records!=0){DnsRecordListFree(records,1);records=0;}
            if(request!=0){Marshal.FreeHGlobal(request);request=0;}
            if(result!=0){Marshal.FreeHGlobal(result);result=0;}
            if(cancel!=0){Marshal.FreeHGlobal(cancel);cancel=0;}
            if(nativeName!=0){Marshal.FreeHGlobal(nativeName);nativeName=0;}
            if(self.IsAllocated)self.Free();
        }
    }
}
