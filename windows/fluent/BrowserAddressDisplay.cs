namespace SakerBrowser;

// Security identity follows committed content. Error pages are browser-owned,
// so their failed address may be shown for retry; drafts are presented by UI.
internal static class BrowserAddressDisplay
{
    internal static string ForCommittedDocument(string committed,bool failed,string failedUrl)
    {
        var value=failed?failedUrl:committed;
        return value=="about:blank"?"":value;
    }
}
