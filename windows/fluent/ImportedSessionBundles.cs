using System.Text;
using System.Text.RegularExpressions;

namespace SakerBrowser;

internal sealed record ImportedSessionBundleRecord(Guid Id,string Label,string SourceBrowser,
    string SourceProfile,DateTimeOffset ImportedUtc,ImportedSessionPreview Snapshot);

// Exact object identity is the publication permit. No mutable collection or
// setter escapes this object; callers can retain it safely across an await.
internal sealed class ImportedSessionArchiveSnapshot
{
    internal IReadOnlyList<ImportedSessionBundleRecord> Bundles {get;}
    internal ImportedSessionArchiveSnapshot(IReadOnlyList<ImportedSessionBundleRecord> bundles)
        =>Bundles=ImportedSessionBundles.CopyArchive(bundles);
}

internal static class ImportedSessionBundles
{
    internal const int MaxBundles=16,MaxWindows=128,MaxTabs=2000,MaxNavigations=10000;
    const string Revision="a4a389ea3bf009efff920c3c77e3fac751354f5f";
    static readonly UTF8Encoding Utf8=new(false,true);
    static InvalidDataException Bad()=>new("Invalid or oversized imported session archive");
    static IReadOnlyList<T> Frozen<T>(IEnumerable<T> values)=>Array.AsReadOnly(values.ToArray());

    internal static ImportedSessionBundleRecord Create(string label,string sourceBrowser,
        string sourceProfile,ImportedSessionPreview snapshot)
        =>Copy(new(Guid.NewGuid(),label,sourceBrowser,sourceProfile,DateTimeOffset.UtcNow,snapshot));

    // Validation and deep copy happen on import/read boundaries, including
    // caller-supplied records that did not originate in the trusted parser.
    // Source path is deliberately reduced to a filename before persistence.
    internal static ImportedSessionBundleRecord Copy(ImportedSessionBundleRecord value)
    {
        var budget=new Budget();return Copy(value,budget);
    }
    internal static IReadOnlyList<ImportedSessionBundleRecord> CopyArchive(IReadOnlyList<ImportedSessionBundleRecord> values)
    {
        if(values==null || values.Count>MaxBundles)throw Bad();
        var budget=new Budget();var ids=new HashSet<Guid>();var hashes=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result=new List<ImportedSessionBundleRecord>();
        foreach(var value in values){var copy=Copy(value,budget);if(!ids.Add(copy.Id)||!hashes.Add(copy.Snapshot.Source.SHA256))throw Bad();result.Add(copy);}
        return Frozen(result);
    }
    sealed class Budget
    {
        internal int Windows,Tabs,Navigations;long bytes;
        internal string Text(string? value,int max,bool required=false)
        {
            if(value==null || value.Length>max || (required && string.IsNullOrWhiteSpace(value)) || value.Any(c=>c=='\0'||(char.IsControl(c)&&c!='\t'&&c!='\n'&&c!='\r')))throw Bad();
            try{bytes=checked(bytes+Utf8.GetByteCount(value));}catch(EncoderFallbackException){throw Bad();}
            if(bytes>16*1024*1024)throw Bad();return value;
        }
        internal string? Optional(string? value,int max)=>value==null?null:Text(value,max);
    }
    static DateTimeOffset? Utc(DateTimeOffset? value)=>value?.ToUniversalTime();
    static string Url(string value,Budget b)
    {
        b.Text(value,32768,true);
        if(value.Any(char.IsControl)||!Uri.TryCreate(value,UriKind.Absolute,out var u)||u.Scheme is not ("http" or "https")||u.UserInfo.Length!=0||u.Host.Length==0||u.AbsoluteUri.Length>32768||u.AbsoluteUri!=value)throw Bad();
        return value;
    }
    static string Token(string value,Budget b){b.Text(value,32,true);if(!Regex.IsMatch(value,@"\A[0-9a-f]{32}\z",RegexOptions.CultureInvariant))throw Bad();return value;}
    static ImportedSessionBundleRecord Copy(ImportedSessionBundleRecord value,Budget b)
    {
        if(value==null||value.Id==Guid.Empty||value.ImportedUtc==DateTimeOffset.MinValue||value.ImportedUtc>DateTimeOffset.UtcNow.AddDays(1)||value.Snapshot==null)throw Bad();
        b.Text(value.Label,512,true);b.Text(value.SourceBrowser,64,true);b.Text(value.SourceProfile,1024);
        if(value.SourceBrowser is not ("Chrome" or "Edge" or "Chromium")||value.SourceProfile.Any(char.IsControl))throw Bad();
        var p=value.Snapshot;var s=p.Source;
        if(s==null||s.FormatVersion!=3||s.ChromiumRevision!=Revision||s.Bytes<8||s.Bytes>32*1024*1024||s.CommandCount<1||s.CommandCount>100000||s.CapturedUtc==DateTimeOffset.MinValue||s.LastWriteUtc==DateTimeOffset.MinValue)throw Bad();
        string file=Path.GetFileName(s.Path??"");b.Text(file,64,true);b.Text(s.SHA256,64,true);b.Text(s.FileTimestamp,20,true);b.Text(s.FileIdentity,25,true);
        if(!Regex.IsMatch(file,@"\ASession_[0-9]{1,20}\z",RegexOptions.CultureInvariant)||file!="Session_"+s.FileTimestamp||!long.TryParse(s.FileTimestamp,out long stamp)||stamp<=0||!Regex.IsMatch(s.SHA256,@"\A[0-9a-fA-F]{64}\z",RegexOptions.CultureInvariant)||!Regex.IsMatch(s.FileIdentity,@"\A[0-9a-f]{8}:[0-9a-f]{16}\z",RegexOptions.CultureInvariant))throw Bad();
        var source=s with{Path=file,SHA256=s.SHA256.ToLowerInvariant(),CapturedUtc=s.CapturedUtc.ToUniversalTime(),LastWriteUtc=s.LastWriteUtc.ToUniversalTime()};
        if(p.Windows==null||p.ExcludedWindows==null||p.Groups==null||p.Splits==null||p.Exclusions==null||p.Warnings==null||p.Windows.Count+p.ExcludedWindows.Count>64||p.Groups.Count>500||p.Splits.Count>500||p.Exclusions.Count>10000||p.Warnings.Count>64||p.OmittedSensitiveFields<0||p.OmittedSensitiveFields>10000000||p.SourceActiveWindowId<0)throw Bad();
        var groups=new List<ImportedSessionGroup>();var groupIds=new HashSet<string>();
        foreach(var g in p.Groups){if(g==null||!groupIds.Add(Token(g.Token,b)))throw Bad();b.Text(g.Title,16384);if(g.SavedGuid!=null&&!Guid.TryParse(b.Text(g.SavedGuid,64),out _))throw Bad();groups.Add(g with{});}
        var splits=new List<ImportedSessionSplit>();var splitIds=new HashSet<string>();
        foreach(var v in p.Splits){if(v==null||!splitIds.Add(Token(v.Token,b))||!double.IsFinite(v.Ratio)||v.Ratio<=0||v.Ratio>=1||v.Layout is not ("Horizontal" or "Vertical"))throw Bad();splits.Add(v with{});}
        var windowIds=new HashSet<int>();var tabIds=new HashSet<int>();int perTabs=0;
        ImportedSessionWindow Window(ImportedSessionWindow w,bool excluded)
        {
            if(w==null||w.SourceId<=0||!windowIds.Add(w.SourceId)||w.Type is < -1 or >4||w.SelectedVisualIndex< -1||w.Tabs==null||(excluded && w.Tabs.Count!=0)||(!excluded && (w.Type!=0||w.Tabs.Count==0))||w.Width<0||w.Height<0||w.ShowState is not (null or 1 or 2 or 3 or 5 or 6 or 7)||w.Active!=(w.SourceId==p.SourceActiveWindowId))throw Bad();
            if(++b.Windows>MaxWindows)throw Bad();b.Optional(w.Workspace,32768);b.Optional(w.UserTitle,32768);
            var tabs=new List<ImportedSessionTab>();
            foreach(var t in w.Tabs){
                if(t==null||t.SourceId<=0||!tabIds.Add(t.SourceId)||t.Navigations==null||t.Navigations.Count==0||t.Navigations.Count>1000||t.VisualIndex< -1||t.SourceSelectedNavigationIndex< -1||++perTabs>500||++b.Tabs>MaxTabs)throw Bad();
                if(t.GroupToken!=null)Token(t.GroupToken,b);if(t.SplitToken!=null)Token(t.SplitToken,b);
                if(t.Guid!=null&&!Guid.TryParse(b.Text(t.Guid,64),out _))throw Bad();b.Optional(t.UserAgent,32768);
                var nav=new List<ImportedSessionNavigation>();int last=-1;
                foreach(var n in t.Navigations){if(n==null||n.Index<=last||n.Index<0||++b.Navigations>MaxNavigations)throw Bad();last=n.Index;Url(n.Url,b);b.Text(n.Title,16384);nav.Add(n with{TimestampUtc=Utc(n.TimestampUtc)});}
                if((nav.FirstOrDefault(n=>n.Index>=t.SourceSelectedNavigationIndex)??nav[^1]).Index!=t.CurrentNavigationIndex)throw Bad();
                tabs.Add(t with{Navigations=Frozen(nav),LastActiveUtc=Utc(t.LastActiveUtc)});
            }
            if(w.SelectedTabSourceId!=null&&!tabs.Any(t=>t.SourceId==w.SelectedTabSourceId&&t.VisualIndex==w.SelectedVisualIndex))throw Bad();
            if(!tabs.Select(t=>(t.VisualIndex,t.SourceId)).SequenceEqual(tabs.OrderBy(t=>t.VisualIndex).ThenBy(t=>t.SourceId).Select(t=>(t.VisualIndex,t.SourceId))))throw Bad();
            return w with{Tabs=Frozen(tabs)};
        }
        var windows=p.Windows.Select(w=>Window(w,false)).ToArray();var excludedWindows=p.ExcludedWindows.Select(w=>Window(w,true)).ToArray();
        if(!windows.Select(w=>w.SourceId).SequenceEqual(windows.Select(w=>w.SourceId).Order()))throw Bad();
        var exclusions=new List<ImportedSessionExclusion>();
        foreach(var e in p.Exclusions){if(e==null||e.TabSourceId<=0||e.NavigationIndex<0||e.Reason is not ("non-normal-or-app-window/tab" or "unsafe-internal-or-unsupported-url" or "no-eligible-current-navigation" or "missing-or-closed-window"))throw Bad();b.Text(e.Reason,128,true);exclusions.Add(e with{});}
        var warnings=p.Warnings.Select(w=>b.Text(w,4096,true)).ToArray();
        return value with{ImportedUtc=value.ImportedUtc.ToUniversalTime(),Snapshot=p with{Source=source,Windows=Frozen(windows),ExcludedWindows=Frozen(excludedWindows),Groups=Frozen(groups),Splits=Frozen(splits),Exclusions=Frozen(exclusions),Warnings=Frozen(warnings)}};
    }
}
