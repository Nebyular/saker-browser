using System.Text.Json;

namespace SakerBrowser;

// The downloads list of one profile, kept between runs in its own file. The
// imported history of other browsers stays separate, in profile.json.
internal sealed class DownloadListStore(string profileDirectory)
{
    private const int Limit=100;
    private sealed record Saved(string Name,string Url,string FilePath,string Status,string Error,long Bytes,long Expected,DateTimeOffset StartedUtc,DownloadResumePoint? Resume);
    private static readonly JsonSerializerOptions Options=new(){WriteIndented=true,PropertyNamingPolicy=JsonNamingPolicy.CamelCase};
    private readonly string file=Path.Combine(profileDirectory,"downloads.json");
    private readonly object gate=new();
    private byte[] written=[];
    private Task writing=Task.CompletedTask;

    internal async Task<IReadOnlyList<BrowserDownload>> LoadAsync()
    {
        try{
            if(!File.Exists(file) || new FileInfo(file).Length>4<<20)return [];
            var saved=JsonSerializer.Deserialize<List<Saved>>(await File.ReadAllBytesAsync(file),Options)??[];
            return saved.Where(Valid).TakeLast(Limit).Select(value=>new BrowserDownload{Name=value.Name,Url=value.Url,FilePath=value.FilePath,Status=value.Status,Error=value.Error??"",
                Bytes=value.Bytes,Expected=value.Expected,StartedUtc=value.StartedUtc,Resume=value.Status=="Paused"?value.Resume:null,RequestMethod="GET"}).ToArray();
        }catch(Exception error){Log.Write("Downloads list unavailable: "+error.GetType().Name);return [];}
    }
    private static bool Valid(Saved? value)
    {
        if(value is not {Name.Length:>0 and <=1024,Url.Length:<=8192,FilePath:not null,Status:"Completed" or "Failed" or "Cancelled" or "Paused"})return false;
        if(value.FilePath.Length!=0 && !Path.IsPathFullyQualified(value.FilePath))return false;
        return value.Status!="Paused" || value.Resume is {Total:>0} point && (point.ETag??point.LastModified)!=null
            && Path.IsPathFullyQualified(point.PartPath) && point.PartPath.EndsWith(WebKitHost.PartExtension,StringComparison.OrdinalIgnoreCase)
            && StringComparer.OrdinalIgnoreCase.Equals(Path.GetDirectoryName(point.PartPath),Path.GetDirectoryName(value.FilePath)) && File.Exists(point.PartPath);
    }
    // Progress alone changes nothing here: an unfinished download is saved as it
    // would be found after Saker closes.
    internal Task Save(IEnumerable<BrowserDownload> downloads)
    {
        var content=JsonSerializer.SerializeToUtf8Bytes(downloads.TakeLast(Limit).Select(item=>item switch{
            {Resume:{} point} when item.IsPaused || item.Transfer!=null=>new Saved(item.Name,item.Url,item.FilePath,"Paused",item.IsPaused?item.Error:"",item.IsPaused?item.Bytes:0,point.Total,item.StartedUtc,point),
            {IsActive:true}=>new Saved(item.Name,item.Url,item.FilePath,"Failed","Saker closed before this download finished.",0,item.Expected,item.StartedUtc,null),
            _=>new Saved(item.Name,item.Url,item.FilePath,item.Status,item.Error,item.Bytes,item.Expected,item.StartedUtc,null)}).ToArray(),Options);
        lock(gate){
            if(content.AsSpan().SequenceEqual(written))return writing;
            written=content;var previous=writing;return writing=Task.Run(()=>WriteAsync(previous,content));
        }
    }
    private async Task WriteAsync(Task previous,byte[] content)
    {
        await previous.ConfigureAwait(false);
        try{await ProfileSideFile.WriteAsync(file,content).ConfigureAwait(false);}
        catch(Exception error){Log.Write("Downloads list save: "+error.GetType().Name);lock(gate)if(ReferenceEquals(written,content))written=[];}
    }
}

public sealed partial class MainWindow
{
    private DownloadListStore? downloadList;
    private async Task InitializeDownloadListAsync(ProfileStore owner,WebKitHost engine)
    {
        var store=new DownloadListStore(owner.DirectoryPath);var saved=await store.LoadAsync();
        if(closing || !ReferenceEquals(profile,owner) || !ReferenceEquals(host,engine))return;
        // Anything started while the file was read belongs after the older entries.
        downloadList=store;engine.RestoreDownloads(saved);
    }
    private void DownloadListChanged(){SaveDownloadList();RefreshDownloadToolbar();if(downloadsDialogVisible)RefreshDownloads();}
    private async Task DeleteDownloadedFileAsync(WebKitHost owner,BrowserDownload item)
    {
        var name=item.Name;var deleted=await owner.DeleteDownloadedFileAsync(item,WinRT.Interop.WindowNative.GetWindowHandle(this));
        if(!closing && ReferenceEquals(host,owner))StatusText.Text=deleted?name+" was moved to the Recycle Bin.":name+" was not deleted.";
    }
    private void SaveDownloadList(){if(downloadList is {} store && host is {} engine)_=store.Save(engine.Downloads);}
    // At exit the list is written before the process ends.
    private void SaveDownloadListAtExit()
    {
        if(downloadList is not {} store || host is not {} engine)return;
        try{if(!store.Save(engine.Downloads).Wait(TimeSpan.FromSeconds(3)))Log.Write("Downloads list save timed out at exit");}
        catch(Exception error){Log.Write("Downloads list save at exit: "+error.GetType().Name);}
        downloadList=null;
    }
    private async void PauseDownload(WebKitHost owner,BrowserDownload item)
    {
        if(!owner.CanPauseDownload(item))return;
        var paused=await owner.PauseDownloadAsync(item);
        if(!closing && !paused && item.Status=="Downloading")StatusText.Text="This website doesn't let Saker pause this download. It is still downloading.";
    }
    private void ResumeDownload(WebKitHost owner,BrowserDownload item)
    {if(!owner.ResumeDownload(item) && !closing)StatusText.Text="The download could not be resumed.";}
}
