using System.Net.Http;
using System.Text;

namespace SakerBrowser.Extensions;

internal sealed partial class ExtensionBackgroundFetchTransport
{
    internal const int MaximumXhrBodyBytes=32*1024*1024;
    internal sealed record StreamHeaders(int Status,string StatusText,string Url,string[][] Headers,bool Bodyless);

    // XHR list updates are streamed with one acknowledged chunk in flight.
    // The original fetch API retains its smaller whole-response quota. Both
    // share the cookie-less TLS/proxy client and per-hop host/document proof.
    internal async Task StreamAsync(Uri initial,Request original,
        Func<Uri,CancellationToken,Task> authorize,
        Func<StreamHeaders,CancellationToken,Task> headersReady,
        Func<byte[],int,CancellationToken,Task> dataReady,CancellationToken cancellation,DnrManagedHeaderHooks? declarative=null,Func<Uri,bool,CancellationToken,Task>? connectPolicy=null)
    {
        var current=ValidateUrl(initial.AbsoluteUri);var method=original.Method;
        var body=original.Body;var requestHeaders=original.Headers;
        for(var hop=0;;hop++){
            cancellation.ThrowIfCancellationRequested();await authorize(current,cancellation).ConfigureAwait(false);
            if(connectPolicy!=null)await connectPolicy(current,hop!=0,cancellation).ConfigureAwait(false);cancellation.ThrowIfCancellationRequested();
            using var request=new HttpRequestMessage(new HttpMethod(method),current);
            if(body!=null)request.Content=new ByteArrayContent(body);
            foreach(var pair in requestHeaders)if(!request.Headers.TryAddWithoutValidation(pair[0],pair[1])){
                request.Content??=new ByteArrayContent([]);
                if(!request.Content.Headers.TryAddWithoutValidation(pair[0],pair[1]))throw new ArgumentException("Unsupported extension HTTP header.");
            }
            request.Headers.CacheControl=new(){NoCache=true};
            if(HttpClient.DefaultProxy.Credentials!=null)throw new NotSupportedException("Credential-bearing proxy configurations are not supported by the anonymous extension transport.");
            await ApplyDeclarativeRequest(declarative,request,cancellation).ConfigureAwait(false);
            if(connectPolicy!=null)await connectPolicy(current,hop!=0,cancellation).ConfigureAwait(false);cancellation.ThrowIfCancellationRequested();
            using var response=await client.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,cancellation).ConfigureAwait(false);
            var status=(int)response.StatusCode;
            if(status<200 || status>599)throw new HttpRequestException("Unsupported HTTP response status.");
            await ApplyDeclarativeResponse(declarative,response,cancellation).ConfigureAwait(false);
            if(status is 301 or 302 or 303 or 307 or 308 && response.Headers.Location is {} location){
                if(hop>=MaximumRedirects)throw new HttpRequestException("Too many extension redirects.");
                var next=ValidateUrl(new Uri(current,location).AbsoluteUri);
                if((status is 301 or 302 && method=="POST") || status==303 && method is not ("GET" or "HEAD")){
                    method="GET";body=null;requestHeaders=requestHeaders.Where(pair=>!BodyHeaders.Contains(pair[0])).ToArray();
                }
                if(current.Scheme!=next.Scheme || current.IdnHost!=next.IdnHost || current.Port!=next.Port)
                    requestHeaders=requestHeaders.Where(pair=>!pair[0].Equals("authorization",StringComparison.OrdinalIgnoreCase)).ToArray();
                current=next;continue;
            }
            List<string[]> headers=[];int headerBytes=0,headerCount=0;
            foreach(var pair in response.Headers.Concat(response.Content.Headers))foreach(var value in pair.Value){
                if(++headerCount>128 || (headerBytes+=Encoding.UTF8.GetByteCount(pair.Key)+Encoding.UTF8.GetByteCount(value)+4)>16*1024)throw new HttpRequestException("Extension response headers exceed their limit.");
                if(!pair.Key.Equals("Set-Cookie",StringComparison.OrdinalIgnoreCase) && !pair.Key.Equals("Set-Cookie2",StringComparison.OrdinalIgnoreCase))headers.Add([pair.Key,value]);
            }
            var bodyless=method=="HEAD" || status is 204 or 205 or 304;
            if(!bodyless && response.Content.Headers.ContentLength>MaximumXhrBodyBytes)throw new HttpRequestException("Extension XHR body exceeds 32 MiB.");
            await authorize(current,cancellation).ConfigureAwait(false);
            await headersReady(new(status,response.ReasonPhrase??"",current.AbsoluteUri,headers.ToArray(),bodyless),cancellation).ConfigureAwait(false);
            if(bodyless)return;
            using var stream=await response.Content.ReadAsStreamAsync(cancellation).ConfigureAwait(false);
            var buffer=new byte[64*1024];long received=0;
            while(true){
                var count=await stream.ReadAsync(buffer,cancellation).ConfigureAwait(false);if(count==0)break;
                if((received+=count)>MaximumXhrBodyBytes)throw new HttpRequestException("Extension XHR body exceeds 32 MiB.");
                // dataReady must finish its native renderer acknowledgement
                // before this buffer is reused. No complete managed body copy.
                await dataReady(buffer,count,cancellation).ConfigureAwait(false);
            }
            await authorize(current,cancellation).ConfigureAwait(false);return;
        }
    }
}
