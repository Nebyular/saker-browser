using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace SakerBrowser;

// Finds and draws websites' icons. Saker never decodes an icon in its own
// process: a separate WebKit context with its own web process, nothing saved
// and no network access turns it into plain 64 x 64 pixels.
internal sealed partial class WebKitHost
{
    internal const int SiteIconSide=64;
    private const int SiteIconBytesLimit=1<<20,SiteIconAnswerLimit=2<<20;
    private static readonly WK.JavaScriptEvaluated siteIconEvaluated=SiteIconEvaluated;
    private static readonly ConcurrentDictionary<long,TaskCompletionSource<string?>> siteIconEvaluations=new();
    private static long nextSiteIconEvaluation;
    private readonly SemaphoreSlim siteIconGate=new(1,1);
    private SiteIconDecoder? siteIconDecoder;
    private long siteIconUse;

    // Asks the page to load the picture first, so that its own rules, blocked
    // addresses and extensions decide whether that server is contacted at all.
    private const string SiteIconProbe="""
        return await new Promise(done => {
            const image = new Image(), timer = setTimeout(() => done("0"), 10000);
            image.onload = () => { clearTimeout(timer); done("1"); };
            image.onerror = () => { clearTimeout(timer); done("0"); };
            image.referrerPolicy = "no-referrer";
            image.src = href;
        });
        """;

    // The page's icons, best first: the smallest of at least 32 pixels,
    // scalable ones, then the rest.
    private const string SiteIconList="""
        const found = [];
        for (const link of document.querySelectorAll("link[rel][href]")) {
            const icon = link.relList.contains("icon"), touch = link.relList.contains("apple-touch-icon");
            if (!icon && !touch) continue;
            if (link.media && !matchMedia(link.media).matches) continue;
            const size = Math.max(0, ...Array.from(link.sizes, s => parseInt(s) || 0));
            const scalable = link.type === "image/svg+xml" || link.sizes.contains("any");
            const score = touch ? 300 + Math.abs(size - 64) / 1000 : scalable ? 50 : size >= 32 ? size : 200 - size;
            found.push({ href: link.href, type: link.type || "", score });
        }
        found.sort((a, b) => a.score - b.score);
        return JSON.stringify(found.slice(0, 4).map(i => [i.href, i.type]));
        """;
    private const string SiteIconRead="""
        const stop = new AbortController();
        const timer = setTimeout(() => stop.abort(), 10000);
        try {
            const answer = await fetch(href, { credentials: "same-origin", signal: stop.signal });
            if (!answer.ok) return "[]";
            const bytes = new Uint8Array(await answer.arrayBuffer());
            if (!bytes.length || bytes.length > limit) return "[]";
            let text = "";
            for (let i = 0; i < bytes.length; i += 8192) text += String.fromCharCode(...bytes.subarray(i, i + 8192));
            return JSON.stringify([btoa(text), (answer.headers.get("Content-Type") || "").split(";")[0].trim()]);
        } catch { return "[]"; } finally { clearTimeout(timer); }
        """;
    private const string SiteIconDraw="""
        const bytes = Uint8Array.from(atob(data), c => c.charCodeAt(0));
        const address = URL.createObjectURL(new Blob([bytes], { type }));
        try {
            const image = new Image();
            image.src = address;
            await image.decode();
            const canvas = document.createElement("canvas");
            canvas.width = canvas.height = side;
            const context = canvas.getContext("2d");
            context.imageSmoothingQuality = "high";
            const w = image.naturalWidth || side, h = image.naturalHeight || side, scale = side / Math.max(w, h);
            context.drawImage(image, (side - w * scale) / 2, (side - h * scale) / 2, w * scale, h * scale);
            const pixels = context.getImageData(0, 0, side, side).data;
            let text = "";
            for (let i = 0; i < pixels.length; i += 8192) text += String.fromCharCode(...pixels.subarray(i, i + 8192));
            return btoa(text);
        } finally { URL.revokeObjectURL(address); }
        """;

    // RGBA pixels of the page's icon, or null. Every answer from the page is
    // untrusted: it can at most choose a different picture for its own tab.
    internal async Task<byte[]?> LoadSiteIconAsync(EngineTab tab)
    {
        var generation=tab.DocumentGeneration;
        bool Current()=>!disposed && !tab.Closed && !tab.IsExtensionHost && !tab.RendererTerminated && tab.Page!=IntPtr.Zero && tab.DocumentGeneration==generation;
        if(!Current() || !Uri.TryCreate(tab.Committed,UriKind.Absolute,out var page) || page.Scheme is not ("http" or "https"))return null;
        var candidates=new List<(Uri Url,string Type)>();
        foreach(var entry in ParseSiteIconPairs(await EvaluatePlainAsync(tab.Page,SiteIconList)))
            if(entry.Length==2 && entry[0].Length<=SiteIconAnswerLimit && Uri.TryCreate(entry[0],UriKind.Absolute,out var url))candidates.Add((url,entry[1]));
        candidates.Add((new Uri(page,"/favicon.ico"),""));
        foreach(var (url,type) in candidates.Take(5)){
            if(!Current())return null;
            (byte[] Data,string Type)? found=null;
            if(url.Scheme=="data" || Uri.Compare(url,page,UriComponents.SchemeAndServer,UriFormat.Unescaped,StringComparison.OrdinalIgnoreCase)==0){
                var script="const href="+JsonSerializer.Serialize(url.OriginalString)+",limit="+SiteIconBytesLimit+";\n"+SiteIconRead;
                var answer=ParseSiteIconStrings(await EvaluatePlainAsync(tab.Page,script));
                if(answer.Length==2 && TryBase64(answer[0],SiteIconBytesLimit,out var bytes))found=(bytes,answer[1]);
                if(!Current())return null;
            }
            // Saker's own request goes around the engine, so never for a private window.
            if(found==null && !PrivateWindowSettings.Active && PublicIconAddress(url)
                && await EvaluatePlainAsync(tab.Page,"const href="+JsonSerializer.Serialize(url.AbsoluteUri)+";\n"+SiteIconProbe)=="1" && Current())found=await FetchSiteIconAsync(url);
            if(!Current())return null;
            if(found is not {} icon)continue;
            var pixels=await DecodeSiteIconAsync(icon.Data,icon.Type.Length!=0?icon.Type:type);
            if(pixels!=null)return Current()?pixels:null;
        }
        return null;
    }
    // An icon on another server, or one the page may not read: HTTPS on the usual
    // port only, without cookies, sign-ins or a cache. The page never sees the answer.
    private static async Task<(byte[],string)?> FetchSiteIconAsync(Uri url)
    {
        try{
            using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(15));
            using var handler=new SocketsHttpHandler{UseCookies=false,Credentials=null,PreAuthenticate=false,AllowAutoRedirect=false,
                ConnectTimeout=TimeSpan.FromSeconds(10),AutomaticDecompression=DecompressionMethods.All,SslOptions=QuietTls(),ConnectCallback=ConnectSiteIconAsync};
            using var client=new HttpClient(handler);
            for(var step=0;step<=5;step++){
                if(!PublicIconAddress(url))return null;
                using var request=new HttpRequestMessage(HttpMethod.Get,url);
                request.Headers.TryAddWithoutValidation("User-Agent",WebsiteBrowserIdentity.DesktopUserAgent);
                using var response=await client.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,deadline.Token);
                if((int)response.StatusCode is 301 or 302 or 303 or 307 or 308 && response.Headers.Location is {} next){url=next.IsAbsoluteUri?next:new Uri(url,next);continue;}
                if(response.StatusCode!=HttpStatusCode.OK || response.Content.Headers.ContentLength>SiteIconBytesLimit)return null;
                await using var input=await response.Content.ReadAsStreamAsync(deadline.Token);
                using var output=new MemoryStream();var buffer=new byte[16384];int count;
                while((count=await input.ReadAsync(buffer,deadline.Token))>0){if(output.Length+count>SiteIconBytesLimit)return null;output.Write(buffer,0,count);}
                return output.Length==0?null:(output.ToArray(),response.Content.Headers.ContentType?.MediaType??"");
            }
            return null;
        }catch(Exception error) when(error is HttpRequestException or IOException or SocketException or OperationCanceledException or InvalidOperationException or UriFormatException){return null;}
    }
    private static bool PublicIconAddress(Uri url)=>url.Scheme=="https" && url.IsDefaultPort && url.UserInfo.Length==0
        && (!IPAddress.TryParse(url.IdnHost.Trim('[',']'),out var address) || IsPublicAddress(address));
    // A public website must not make Saker contact devices on the user's network.
    private static async ValueTask<Stream> ConnectSiteIconAsync(SocketsHttpConnectionContext context,CancellationToken token)
    {
        var target=context.DnsEndPoint;
        // A proxy that Windows is set to use looks up and reaches the server itself.
        var direct=context.InitialRequestMessage.RequestUri is {} url && url.Port==target.Port && url.IdnHost.Trim('[',']').Equals(target.Host.Trim('[',']'),StringComparison.OrdinalIgnoreCase);
        var addresses=await Dns.GetHostAddressesAsync(target.Host.Trim('[',']'),token);
        if(direct)addresses=addresses.Where(IsPublicAddress).ToArray();
        if(addresses.Length==0)throw new IOException("The icon has no public address");
        var socket=new Socket(SocketType.Stream,ProtocolType.Tcp){NoDelay=true};
        try{await socket.ConnectAsync(addresses,target.Port,token);return new NetworkStream(socket,ownsSocket:true);}
        catch{socket.Dispose();throw;}
    }
    private static bool IsPublicAddress(IPAddress address)
    {
        if(address.IsIPv4MappedToIPv6)address=address.MapToIPv4();
        var part=address.GetAddressBytes();
        // 2000::/3 holds the public addresses of IPv6; 2002::/16 can hide an IPv4 one.
        if(address.AddressFamily!=AddressFamily.InterNetwork)return (part[0]&0xE0)==0x20 && !(part[0]==0x20 && part[1]==0x02);
        return !(part[0] is 0 or 10 or 127 or >=224 || part[0]==100 && part[1] is >=64 and <128 || part[0]==169 && part[1]==254 || part[0]==172 && part[1] is >=16 and <32
            || part[0]==192 && (part[1]==168 || part[1]==0 && part[2]==0) || part[0]==198 && part[1] is 18 or 19);
    }
    private async Task<byte[]?> DecodeSiteIconAsync(byte[] data,string type)
    {
        await siteIconGate.WaitAsync();
        try{
            if(disposed)return null;
            siteIconUse++;
            var decoder=siteIconDecoder??=new SiteIconDecoder(container);
            if(!await decoder.Ready.WaitAsync(TimeSpan.FromSeconds(15)) || disposed || decoder.Failed){RetireSiteIconDecoder();return null;}
            // WebKit recognises bitmaps itself; only SVG needs its type.
            var svg=type=="image/svg+xml" || Encoding.UTF8.GetString(data,0,Math.Min(data.Length,512)).Contains("<svg",StringComparison.OrdinalIgnoreCase);
            var script="const data="+JsonSerializer.Serialize(Convert.ToBase64String(data))+",type="+(svg?"\"image/svg+xml\"":"\"\"")+",side="+SiteIconSide+";\n"+SiteIconDraw;
            var answer=await EvaluatePlainAsync(decoder.Page,script);
            if(decoder.Failed)RetireSiteIconDecoder();
            const int size=SiteIconSide*SiteIconSide*4;
            if(answer==null || !TryBase64(answer,size,out var pixels) || pixels.Length!=size)return null;
            // A fully transparent picture is no icon.
            for(var index=3;index<size;index+=4)if(pixels[index]>8)return pixels;
            return null;
        }catch(Exception error){Log.Write("Site icon decoder: "+error.GetType().Name);RetireSiteIconDecoder();return null;}
        finally{siteIconGate.Release();_=RetireIdleSiteIconDecoderAsync(siteIconUse);}
    }
    // The extra web process ends when no icon has been needed for a while.
    private async Task RetireIdleSiteIconDecoderAsync(long use)
    {
        await Task.Delay(TimeSpan.FromSeconds(20));
        if(disposed || use!=siteIconUse || siteIconGate.CurrentCount==0)return;
        RetireSiteIconDecoder();
    }
    private void RetireSiteIconDecoder(){siteIconDecoder?.Dispose();siteIconDecoder=null;}

    // Not EvaluateJavaScriptAsync: that uses eval(), which many sites forbid.
    private static async Task<string?> EvaluatePlainAsync(IntPtr page,string body)
    {
        var completion=new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var id=Interlocked.Increment(ref nextSiteIconEvaluation);siteIconEvaluations[id]=completion;
        IntPtr text=IntPtr.Zero,arguments=IntPtr.Zero;
        try{
            text=WK.WKStringCreateWithUTF8CString(Encoding.UTF8.GetBytes(body+"\0"));
            // Required even when empty; see EvaluateJavaScriptAsync.
            arguments=WK.WKDictionaryCreate(IntPtr.Zero,IntPtr.Zero,UIntPtr.Zero);
            if(text==IntPtr.Zero || arguments==IntPtr.Zero)return null;
            WK.WKPageCallAsyncJavaScriptWithoutUserGesture(page,text,arguments,IntPtr.Zero,new IntPtr(id),siteIconEvaluated);
        }finally{if(arguments!=IntPtr.Zero)WK.WKRelease(arguments);if(text!=IntPtr.Zero)WK.WKRelease(text);}
        try{return await completion.Task.WaitAsync(TimeSpan.FromSeconds(15));}
        catch(TimeoutException){return null;}
        finally{siteIconEvaluations.TryRemove(id,out _);}
    }
    private static void SiteIconEvaluated(IntPtr value,IntPtr error,IntPtr context)
    {
        if(!siteIconEvaluations.TryRemove(context.ToInt64(),out var completion))return;
        string? result=null;
        try{
            if(error==IntPtr.Zero && value!=IntPtr.Zero && WK.WKGetTypeID(value)==WK.WKStringGetTypeID()
                && WK.WKStringGetMaximumUTF8CStringSize(value).ToUInt64()<=4*(ulong)SiteIconAnswerLimit)result=WK.BorrowedString(value);
        }catch(Exception failure){Log.Write("Site icon answer: "+failure.GetType().Name);}
        completion.TrySetResult(result);
    }
    private static string[][] ParseSiteIconPairs(string? text)
    {
        try{return text==null?[]:JsonSerializer.Deserialize<string[][]>(text)?.Where(value=>value!=null && value.All(part=>part!=null)).Take(4).ToArray()??[];}
        catch(JsonException){return [];}
    }
    private static string[] ParseSiteIconStrings(string? text)
    {
        try{return text==null?[]:JsonSerializer.Deserialize<string[]>(text)?.Where(value=>value!=null).ToArray()??[];}
        catch(JsonException){return [];}
    }
    private static bool TryBase64(string text,int limit,out byte[] bytes)
    {
        bytes=[];if(text.Length==0 || text.Length>(limit+2L)/3*4)return false;
        var buffer=new byte[text.Length/4*3+3];
        if(!Convert.TryFromBase64String(text,buffer,out var count) || count==0 || count>limit)return false;
        bytes=buffer[..count];return true;
    }

    [DllImport("WebKit2.dll",CallingConvention=CallingConvention.Cdecl)] private static extern IntPtr WKWebsiteDataStoreCreateNonPersistentDataStore();

    private sealed class SiteIconDecoder:IDisposable
    {
        private const string Html="<!doctype html><meta http-equiv=\"Content-Security-Policy\" content=\"default-src 'none'; img-src blob:\">";
        private readonly TaskCompletionSource<bool> ready=new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly WK.NavigationChanged finished;
        private readonly WK.NavigationFailed failed;
        private readonly WK.ProcessTerminated terminated;
        private IntPtr context,store,preferences,view,window;
        internal IntPtr Page {get;private set;}
        internal bool Failed {get;private set;}
        internal Task<bool> Ready=>ready.Task;
        internal SiteIconDecoder(IntPtr parent)
        {
            finished=(_,_,_,_)=>ready.TrySetResult(true);
            failed=(_,_,_,_,_)=>{Failed=true;ready.TrySetResult(false);};
            terminated=(_,_,_)=>{Failed=true;ready.TrySetResult(false);};
            var previousFocus=NativeWindow.GetFocus();
            try{
                var contextOptions=WK.WKContextConfigurationCreate();
                try{context=WK.WKContextCreateWithConfiguration(contextOptions);}finally{WK.WKRelease(contextOptions);}
                store=WKWebsiteDataStoreCreateNonPersistentDataStore();preferences=WK.WKPreferencesCreate();
                var options=WK.WKPageConfigurationCreate();
                try{
                    WK.WKPageConfigurationSetContext(options,context);WK.WKPageConfigurationSetWebsiteDataStore(options,store);WK.WKPageConfigurationSetPreferences(options,preferences);
                    view=WK.WKViewCreate(new WK.Rect{Right=1,Bottom=1},options,parent);
                }finally{WK.WKRelease(options);}
                if(view==IntPtr.Zero)throw new InvalidOperationException("The icon decoder has no view");
                Page=WK.WKViewGetPage(view);window=WK.WKViewGetWindow(view);WK.ShowWindow(window,0);
                var callbacks=new IntPtr[22];
                callbacks[5]=callbacks[8]=Marshal.GetFunctionPointerForDelegate(failed);callbacks[7]=Marshal.GetFunctionPointerForDelegate(finished);callbacks[21]=Marshal.GetFunctionPointerForDelegate(terminated);
                var client=new WK.NavigationClient{Version=1,Callbacks=callbacks};WK.WKPageSetPageNavigationClient(Page,ref client);
                var html=WK.WKStringCreateWithUTF8CString(Encoding.UTF8.GetBytes(Html+"\0"));
                try{WKPageLoadHTMLString(Page,html,IntPtr.Zero);}finally{WK.WKRelease(html);}
            }catch{Dispose();throw;}
            finally{if(previousFocus!=IntPtr.Zero && NativeWindow.GetFocus()!=previousFocus)WK.SetFocus(previousFocus);}
        }
        public void Dispose()
        {
            Failed=true;ready.TrySetResult(false);
            if(Page!=IntPtr.Zero){var empty=new WK.NavigationClient{Version=1,Callbacks=new IntPtr[22]};WK.WKPageSetPageNavigationClient(Page,ref empty);Page=IntPtr.Zero;}
            if(window!=IntPtr.Zero){WK.DestroyWindow(window);window=IntPtr.Zero;}
            foreach(var value in new[]{view,preferences,store,context})if(value!=IntPtr.Zero)WK.WKRelease(value);
            view=preferences=store=context=IntPtr.Zero;
        }
        [DllImport("WebKit2.dll",CallingConvention=CallingConvention.Cdecl)] private static extern void WKPageLoadHTMLString(IntPtr page,IntPtr html,IntPtr baseUrl);
    }
}
