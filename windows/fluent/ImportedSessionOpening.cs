namespace SakerBrowser;

// Opening is an explicit projection of one archived window into background
// logical tabs. The durable archive retains its complete original hierarchy;
// this projection never invents native history, form state or a window layout.
internal static class ImportedSessionOpening
{
    internal static IReadOnlyList<SessionTab> Prepare(ImportedSessionWindow window,int existingTabCount)
    {
        if(existingTabCount<0 || window.Type!=0 || window.Tabs.Count==0 || window.Tabs.Count>500-existingTabCount)
            throw new InvalidOperationException("This window would exceed the 500-tab session limit. Close tabs before adding it.");
        return Array.AsReadOnly(window.Tabs.Select(tab=>{
            var current=tab.Navigations.Single(n=>n.Index==tab.CurrentNavigationIndex);
            if(!ProfileStore.IsImportUrl(current.Url,false))throw new InvalidDataException("The archived tab has no supported current address.");
            // Live session captions have a smaller bound than source metadata.
            // Normalize only their display copy; the archive remains exact.
            var caption=new string(current.Title.Select(c=>char.IsControl(c)?' ':c).ToArray());
            int length=Math.Min(caption.Length,4096);
            if(length<caption.Length && length>0 && char.IsHighSurrogate(caption[length-1]))length--;
            return new SessionTab(current.Url,1,caption[..length],tab.Pinned);
        }).ToArray());
    }
}
