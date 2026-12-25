using SakerBrowser.Extensions;

namespace SakerBrowser;

internal sealed partial class WebKitHost
{
    internal bool SupportsExtensionBlobDownloads=>OperatingSystem.IsWindows();
    internal string ExtensionDownloadDirectory=>string.IsNullOrWhiteSpace(DownloadDirectory)?FileWK.DownloadsDirectory():DownloadDirectory;
    internal BrowserDownload AddExtensionDownload(string filename,long expected,Action cancel)
    {
        ObjectDisposedException.ThrowIf(disposed,this);
        var item=new BrowserDownload{Id=Interlocked.Increment(ref nextDownloadId),Host=this,Name=filename,Expected=expected,ManagedCancel=cancel};
        downloads.Add(item);while(downloads.Count>100 && downloads.FirstOrDefault(value=>!value.IsActive && !value.IsPaused) is {} old)downloads.Remove(old);
        NotifyDownload(item);return item;
    }
    internal void UpdateExtensionDownload(BrowserDownload item,string path,long bytes,string status,string error="")
    {
        if(!ReferenceEquals(item.Host,this))throw new UnauthorizedAccessException();
        item.FilePath=path;item.Name=path.Length==0?item.Name:Path.GetFileName(path);item.Bytes=bytes;item.Status=status;item.Error=error;
        if(!item.IsActive)item.ManagedCancel=null;
        NotifyDownload(item);
    }
}
