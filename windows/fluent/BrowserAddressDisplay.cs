namespace SakerBrowser;

// Security identity follows committed content. Error pages are browser-owned,
// so their failed address may be shown for retry; drafts are presented by UI.
internal static class BrowserAddressDisplay
{
    internal static string ForCommittedDocument(string committed,bool failed,string failedUrl)
    {
        var value=WithoutUserInformation(failed?failedUrl:committed);
        return value=="about:blank"?"":value;
    }
    // Where the authority (user, host and port) of an address starts and ends.
    private static bool Authority(string address,out int start,out int end)
    {
        end=0;start=address.IndexOf("://",StringComparison.Ordinal);
        if(start<1 || !address.AsSpan(0,start).ToString().All(value=>char.IsAsciiLetterOrDigit(value) || value is '+' or '-' or '.'))return false;
        start+=3;end=address.IndexOfAny(['/','\\','?','#'],start);if(end<0)end=address.Length;
        return true;
    }
    // A link chooses its user name, which can look like another site.
    internal static string WithoutUserInformation(string address)
    {
        if(!Authority(address,out var start,out var end) || end==start)return address;
        var at=address.LastIndexOf('@',end-1,end-start);
        return at<0?address:address[..start]+address[(at+1)..];
    }
    // The end of a host name says whose site it is. When the host does not fit,
    // drop its first labels so that the end stays visible.
    internal static string FitHost(string address,Func<string,bool> fits)
    {
        if(!Authority(address,out var start,out var end) || fits(address[..end]))return address;
        var scheme=address[..start]+"…";var host=address[start..end];
        while(host.IndexOf('.') is >=0 and var dot && host.IndexOf('.',dot+1)>=0){host=host[(dot+1)..];if(fits(scheme+host))return scheme+host+address[end..];}
        while(host.Length>8 && !fits(scheme+host))host=host[1..];
        return scheme+host+address[end..];
    }
}
