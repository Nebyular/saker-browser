using System.Net;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;

namespace SakerBrowser;

// What Saker needs to ask a server for the rest of a file: the server's mark for
// this version of it, how long it is, and where the part so far is kept.
internal sealed record DownloadResumePoint(string PartPath,long Total,string? ETag,string? LastModified);

internal sealed partial class BrowserDownload
{
    internal DateTimeOffset StartedUtc=DateTimeOffset.UtcNow;
    internal DownloadResumePoint? Resume;
    internal bool PausePending;
    // The server's copy of a piece of the file, to compare with the saved part.
    internal (long Start,byte[] Data)? ResumeSample;
    internal bool CheckingPart;
    // Saker's own transfer of the rest of a paused file.
    internal CancellationTokenSource? Transfer;
    internal bool IsPaused=>Status=="Paused";
}

// The engine can cancel a download but not continue one. Pausing therefore keeps
// the part already saved, and Saker asks the server for the rest itself with
// ordinary HTTP byte ranges. It sends no cookies or sign-ins, so before a
// download is paused the server must hand out a piece of the file that way;
// otherwise the download simply continues. The engine keeps its file locked, so
// that piece is compared with the saved part once the engine has let go.
internal sealed partial class WebKitHost
{
    private const int ResumeProbeBytes=65536;
    internal const string PartExtension=".sakerdownload";
    private static readonly HttpClient resumeClient=new(new SocketsHttpHandler{UseCookies=false,Credentials=null,PreAuthenticate=false,
        MaxAutomaticRedirections=10,ConnectTimeout=TimeSpan.FromSeconds(20),AutomaticDecompression=DecompressionMethods.None}){Timeout=Timeout.InfiniteTimeSpan};

    internal bool CanPauseDownload(BrowserDownload item)=>CurrentDownload(item) && item.Status=="Downloading" && !item.PausePending
        && (item.Transfer!=null || item.Native!=IntPtr.Zero && item.RequestMethod=="GET" && item.Expected>0 && item.Bytes>0 && item.FilePath.Length!=0 && ResumableUrl(item.Url,out _));
    internal bool CanResumeDownload(BrowserDownload item)=>CurrentDownload(item) && item.IsPaused && item.Resume!=null && item.Transfer==null && ResumableUrl(item.Url,out _);
    private static bool ResumableUrl(string text,out Uri url)=>Uri.TryCreate(text,UriKind.Absolute,out url!) && url.Scheme is "http" or "https" && url.UserInfo.Length==0;

    // False when this download can't be paused; it then carries on untouched.
    internal async Task<bool> PauseDownloadAsync(BrowserDownload item)
    {
        if(!CanPauseDownload(item))return false;
        if(item.Transfer is {} transfer){item.PausePending=true;transfer.Cancel();NotifyDownload(item);return true;}
        item.PausePending=true;NotifyDownload(item);
        string? part=null;
        try{
            var path=item.FilePath;var url=item.Url;var expected=item.Expected;var bytes=item.Bytes;
            var probe=await Task.Run(()=>ProbeResumeAsync(url,bytes,expected));
            if(probe is not {} answer || !CurrentDownload(item) || item.Status!="Downloading" || item.Native==IntPtr.Zero || item.FilePath!=path)return false;
            // A second name keeps the data when the engine deletes its cancelled file.
            part=FreePartPath(path);
            if(!CreateHardLinkW(part,path,IntPtr.Zero)){Log.Write("Download pause: this drive can't keep the part, error="+Marshal.GetLastWin32Error());part=null;return false;}
            item.Resume=answer.Point with{PartPath=part};item.ResumeSample=(answer.Start,answer.Data);part=null;
            item.Status="Cancelling";cancellingDownloads[item.Id]=item;
            try{FileWK.WKDownloadCancel(item.Native,new IntPtr(item.Id),downloadCancelled);}
            catch{cancellingDownloads.TryRemove(item.Id,out _);CompleteDownload(item,"Cancelled","");}
            return true;
        }catch(Exception error){
            Log.Write("Download pause: "+error.GetType().Name);
            if(part!=null)DeletePart(part);return false;
        }finally{if(item.Resume==null)item.PausePending=false;NotifyDownload(item);}
    }
    internal bool ResumeDownload(BrowserDownload item)
    {
        if(!CanResumeDownload(item) || downloads.Count(value=>value.IsActive)>=32 || item.Resume is not {} point || !ResumableUrl(item.Url,out var url))return false;
        if(InsecureAddress(url)){
            item.InsecureHost=url.IdnHost;item.Error=InsecureDownloadText(url.IdnHost);NotifyDownload(item);InsecureDownloadRequested?.Invoke(item);return true;
        }
        item.InsecureHost=null;
        var transfer=new CancellationTokenSource();
        item.Transfer=transfer;item.ManagedCancel=transfer.Cancel;item.PausePending=false;item.Error="";item.Status="Downloading";NotifyDownload(item);
        _=RunTransferAsync(item,url,point,transfer);return true;
    }
    private async Task RunTransferAsync(BrowserDownload item,Uri url,DownloadResumePoint point,CancellationTokenSource transfer)
    {
        long shown=item.Bytes;var error="";var done=false;
        var progress=downloadDispatcher.CreateTimer();progress.Interval=TimeSpan.FromMilliseconds(250);
        progress.Tick+=(_,_)=>{var bytes=Interlocked.Read(ref shown);if(!disposed && item.Bytes!=bytes){item.Bytes=bytes;NotifyDownload(item);}};
        progress.Start();
        try{
            var result=await Task.Run(()=>TransferRestAsync(url,point,bytes=>Interlocked.Exchange(ref shown,bytes),value=>point=value,transfer.Token));
            done=result.Length==0;error=result;
        }catch(OperationCanceledException){}
        catch(Exception failure){Log.Write("Download resume: "+failure.GetType().Name);error=failure is IOException {HResult:unchecked((int)0x80070070)}?"The disk is full.":"The connection was lost.";}
        finally{progress.Stop();transfer.Dispose();}
        // Back on the UI thread. After shutdown the saved list already describes the part.
        item.Transfer=null;item.ManagedCancel=null;item.Resume=point;
        if(disposed)return;
        item.Bytes=PartLength(point.PartPath);item.Expected=point.Total;
        if(done && item.Status!="Cancelling"){
            try{
                item.FilePath=FreeDownloadPath(item,item.FilePath);
                File.Move(point.PartPath,item.FilePath);item.Resume=null;item.Name=Path.GetFileName(item.FilePath);
                CompleteDownload(item,"Completed","");item.PausePending=false;return;
            }catch(Exception failure){Log.Write("Download finish: "+failure.GetType().Name);error="The finished file could not be put in its folder.";}
        }
        if(item.Status=="Cancelling"){item.Resume=null;DeletePart(point.PartPath);CompleteDownload(item,"Cancelled","");}
        else {item.PausePending=false;item.Status="Paused";item.Error=error;NotifyDownload(item);}
    }
    // "" when the whole file is there, or why it stopped.
    private static async Task<string> TransferRestAsync(Uri url,DownloadResumePoint point,Action<long> progress,Action<DownloadResumePoint> changed,CancellationToken cancellation)
    {
        await using var file=new FileStream(point.PartPath,FileMode.Open,FileAccess.ReadWrite,FileShare.Read,131072,FileOptions.Asynchronous);
        var offset=file.Length;
        if(offset>point.Total)return "The saved part no longer matches this file.";
        if(offset<point.Total){
            using var request=new HttpRequestMessage(HttpMethod.Get,url);
            request.Headers.Range=new RangeHeaderValue(offset,null);
            request.Headers.TryAddWithoutValidation("If-Range",point.ETag??point.LastModified);
            AddResumeHeaders(request);
            using var headers=CancellationTokenSource.CreateLinkedTokenSource(cancellation);headers.CancelAfter(TimeSpan.FromSeconds(60));
            HttpResponseMessage response;
            try{response=await resumeClient.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,headers.Token);}
            catch(OperationCanceledException) when(!cancellation.IsCancellationRequested){return "The website did not answer.";}
            using(response){
                if(response.StatusCode==HttpStatusCode.OK && Plain(response) && response.Content.Headers.ContentLength is > 0 and var whole
                    && Marks(response) is {} marks && !HtmlInsteadOfFile(response,point)){
                    // The file changed on the server: this answer is all of the new one.
                    point=point with{Total=whole,ETag=marks.ETag,LastModified=marks.LastModified};changed(point);
                    offset=0;file.SetLength(0);
                }else if(!IsRest(response,point,offset))return "The website no longer offers the rest of this file.";
                file.Position=offset;
                await using var input=await response.Content.ReadAsStreamAsync(cancellation);
                var buffer=new byte[131072];
                while(offset<point.Total){
                    using var stall=CancellationTokenSource.CreateLinkedTokenSource(cancellation);stall.CancelAfter(TimeSpan.FromSeconds(60));
                    int count;
                    try{count=await input.ReadAsync(buffer.AsMemory(0,(int)Math.Min(buffer.Length,point.Total-offset)),stall.Token);}
                    catch(OperationCanceledException) when(!cancellation.IsCancellationRequested){throw new IOException("stalled");}
                    if(count==0)throw new IOException("ended early");
                    await file.WriteAsync(buffer.AsMemory(0,count),CancellationToken.None);offset+=count;progress(offset);
                }
            }
        }
        await file.FlushAsync(CancellationToken.None);file.Flush(true);return "";
    }
    // Asks for the last piece the engine reported.
    private static async Task<(DownloadResumePoint Point,long Start,byte[] Data)?> ProbeResumeAsync(string address,long end,long expected)
    {
        if(!ResumableUrl(address,out var url))return null;
        var start=Math.Max(0,end-ResumeProbeBytes);if(end<=0)return null;
        using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var request=new HttpRequestMessage(HttpMethod.Get,url);
        request.Headers.Range=new RangeHeaderValue(start,end-1);AddResumeHeaders(request);
        using var response=await resumeClient.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,deadline.Token);
        if(response.StatusCode!=HttpStatusCode.PartialContent || !Plain(response) || Marks(response) is not {} marks
            || response.Content.Headers.ContentRange is not {Unit:"bytes",Length:{} total} range || range.From!=start || range.To!=end-1
            // The engine reports lengths in 32 bits.
            || total<end || total!=expected && (total&uint.MaxValue)!=expected)return null;
        var answer=new byte[end-start];
        await using var input=await response.Content.ReadAsStreamAsync(deadline.Token);
        await input.ReadExactlyAsync(answer,deadline.Token);
        return (new("",total,marks.ETag,marks.LastModified),start,answer);
    }
    private static void AddResumeHeaders(HttpRequestMessage request)
    {
        request.Headers.TryAddWithoutValidation("User-Agent",WebsiteBrowserIdentity.DesktopUserAgent);
        // Compressed answers are counted in compressed bytes, which say nothing about the file.
        request.Headers.TryAddWithoutValidation("Accept-Encoding","identity");
        request.Headers.CacheControl=new CacheControlHeaderValue{NoCache=true};
    }
    private static bool Plain(HttpResponseMessage response)=>response.Content.Headers.ContentEncoding.All(value=>value.Equals("identity",StringComparison.OrdinalIgnoreCase));
    private static (string? ETag,string? LastModified)? Marks(HttpResponseMessage response)
    {
        var etag=response.Headers.ETag is {IsWeak:false} strong?strong.Tag:null;
        var modified=response.Content.Headers.NonValidated.TryGetValues("Last-Modified",out var values)?values.ToString():null;
        return etag==null && string.IsNullOrEmpty(modified)?null:(etag,modified);
    }
    private static bool IsRest(HttpResponseMessage response,DownloadResumePoint point,long offset)
        =>response.StatusCode==HttpStatusCode.PartialContent && Plain(response) && response.Content.Headers.ContentRange is {Unit:"bytes"} range
            && range.From==offset && range.To==point.Total-1 && range.Length==point.Total && Marks(response) is {} marks
            && (point.ETag!=null?marks.ETag==point.ETag:marks.LastModified==point.LastModified);
    // A sign-in or error page must never replace the file.
    private static bool HtmlInsteadOfFile(HttpResponseMessage response,DownloadResumePoint point)
        =>response.Content.Headers.ContentType?.MediaType is "text/html" or "application/xhtml+xml" && !Path.GetFileName(point.PartPath).Contains(".htm",StringComparison.OrdinalIgnoreCase);

    private static string FreePartPath(string path)
    {
        var part=path+PartExtension;for(var suffix=1;File.Exists(part) || Directory.Exists(part);suffix++)part=path+" ("+suffix+")"+PartExtension;return part;
    }
    private string FreeDownloadPath(BrowserDownload item,string path)
    {
        var directory=Path.GetDirectoryName(path)!;var name=Path.GetFileNameWithoutExtension(path);var extension=Path.GetExtension(path);var free=path;
        for(var suffix=1;File.Exists(free) || Directory.Exists(free) || downloads.Any(value=>value!=item && StringComparer.OrdinalIgnoreCase.Equals(value.FilePath,free));suffix++)free=Path.Combine(directory,name+" ("+suffix+")"+extension);
        return free;
    }
    private static long PartLength(string path){try{return new FileInfo(path).Length;}catch(Exception){return 0;}}
    private static void DeletePart(string path)
    {
        if(!path.EndsWith(PartExtension,StringComparison.OrdinalIgnoreCase))return;
        try{File.Delete(path);}catch(Exception error){Log.Write("Download part removal: "+error.GetType().Name);}
    }
    // The engine's cancellation of a paused download ends here instead of as "Cancelled".
    private async void FinishPause(BrowserDownload item,DownloadResumePoint point)
    {
        if(item.CheckingPart)return;
        item.CheckingPart=true;var sample=item.ResumeSample;item.ResumeSample=null;var usable=false;
        try{usable=sample is {} piece && await Task.Run(()=>PartMatchesAsync(point,piece.Start,piece.Data));}
        catch(Exception error){Log.Write("Download pause check: "+error.GetType().Name);}
        item.CheckingPart=item.PausePending=false;item.Bytes=PartLength(point.PartPath);item.Expected=point.Total;item.Error="";
        if(usable)item.Status="Paused";
        else{item.Resume=null;DeletePart(point.PartPath);item.Status="Failed";item.Error="The part already downloaded could not be kept.";}
        NotifyDownload(item);
    }
    private static async Task<bool> PartMatchesAsync(DownloadResumePoint point,long start,byte[] sample)
    {
        for(var attempt=0;;attempt++)
            try{
                await using var file=new FileStream(point.PartPath,FileMode.Open,FileAccess.Read,FileShare.Read);
                // The engine may not have written everything it reported.
                var overlap=(int)Math.Min(sample.Length,file.Length-start);
                if(overlap<=0 || file.Length>point.Total)return false;
                var have=new byte[overlap];file.Position=start;await file.ReadExactlyAsync(have);
                return have.AsSpan().SequenceEqual(sample.AsSpan(0,overlap));
            }catch(IOException) when(attempt<20){await Task.Delay(150);}
    }
    private void CancelPausedDownload(BrowserDownload item)
    {
        if(item.Resume is {} point){item.Resume=null;DeletePart(point.PartPath);}
        item.Status="Cancelled";item.Error="";NotifyDownload(item);
    }
    // At exit a transfer of ours stops and keeps its part for next time.
    private static void StopTransferKeepingPart(BrowserDownload item){item.PausePending=true;try{item.Transfer?.Cancel();}catch(ObjectDisposedException){}}

    internal void RemoveFinishedDownloads()
    {
        downloads.RemoveAll(value=>!value.IsActive && !value.IsPaused);DownloadsReset?.Invoke();
    }
    // Takes one download off the list. Its file is kept.
    internal bool RemoveDownload(BrowserDownload item)
    {
        if(!CurrentDownload(item) || item.IsActive || item.IsPaused || item.RetryPending)return false;
        downloads.Remove(item);DownloadsReset?.Invoke();return true;
    }
    internal bool CanDeleteDownloadedFile(BrowserDownload item)=>CurrentDownload(item) && item.Status=="Completed" && Path.IsPathFullyQualified(item.FilePath) && File.Exists(item.FilePath);
    // Moves the file to the Recycle Bin and takes the download off the list.
    internal async Task<bool> DeleteDownloadedFileAsync(BrowserDownload item,IntPtr window)
    {
        if(!CanDeleteDownloadedFile(item))return false;
        var path=item.FilePath;var done=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        // The shell needs its own single-threaded apartment.
        var shell=new Thread(()=>{
            try{
                var request=new ShellFileOperation{Window=window,Operation=3,From=path+"\0\0",Flags=RecycleFlags};
                done.SetResult(SHFileOperationW(ref request)==0 && !request.Aborted && !File.Exists(path));
            }catch(Exception error){Log.Write("Delete download: "+error.GetType().Name);done.TrySetResult(false);}
        }){IsBackground=true};
        shell.SetApartmentState(ApartmentState.STA);shell.Start();
        if(!await done.Task)return false;
        RemoveDownload(item);return true;
    }
    // Recycle, without a question or progress window, but let Windows warn
    // before it deletes for good on a drive without a Recycle Bin.
    private const ushort RecycleFlags=0x0004|0x0010|0x0040|0x0400|0x4000;
    [StructLayout(LayoutKind.Sequential,CharSet=CharSet.Unicode)]
    private struct ShellFileOperation
    {
        public IntPtr Window;public uint Operation;public string From;public string? To;public ushort Flags;
        [MarshalAs(UnmanagedType.Bool)] public bool Aborted;public IntPtr Mappings;public string? Title;
    }
    [DllImport("shell32.dll",CharSet=CharSet.Unicode)] private static extern int SHFileOperationW(ref ShellFileOperation request);
    internal Action? DownloadsReset;
    internal void RestoreDownloads(IEnumerable<BrowserDownload> saved)
    {
        ObjectDisposedException.ThrowIf(disposed,this);
        foreach(var item in saved){item.Id=Interlocked.Increment(ref nextDownloadId);item.Host=this;downloads.Add(item);}
        DownloadsReset?.Invoke();
    }
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)] [return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLinkW(string name,string existing,IntPtr security);
}
