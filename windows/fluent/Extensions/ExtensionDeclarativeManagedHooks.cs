using System.Net.Http;
using System.Text;

namespace SakerBrowser.Extensions;

// Browser-created hooks only. No JS-facing init/header option can construct
// one or bypass PrepareRequest's existing forbidden/credential header guards.
internal sealed class DnrManagedHeaderHooks(
    Func<HttpRequestMessage,CancellationToken,Task> request,
    Func<HttpResponseMessage,CancellationToken,Task> response)
{
    internal Task BeforeSend(HttpRequestMessage value,CancellationToken token)=>request(value,token);
    internal Task BeforeExpose(HttpResponseMessage value,CancellationToken token)=>response(value,token);
}

internal sealed partial class ExtensionBackgroundFetchTransport
{
    private static void ValidateDeclarativeHeaderBound(IEnumerable<KeyValuePair<string,IEnumerable<string>>> fields)
    {
        var count=0;var bytes=0;
        foreach(var field in fields)foreach(var value in field.Value)
            if(++count>128 || (bytes+=Encoding.UTF8.GetByteCount(field.Key)+Encoding.UTF8.GetByteCount(value)+4)>16*1024)throw new HttpRequestException("Prepared declarative headers exceed the transport bound.");
    }
    private static async Task ApplyDeclarativeRequest(DnrManagedHeaderHooks? policy,HttpRequestMessage request,CancellationToken token)
    {
        if(policy==null)return;
        await policy.BeforeSend(request,token).ConfigureAwait(false);token.ThrowIfCancellationRequested();
        ValidateDeclarativeHeaderBound(request.Headers.Concat(request.Content?.Headers??Enumerable.Empty<KeyValuePair<string,IEnumerable<string>>>()));
    }
    private static async Task ApplyDeclarativeResponse(DnrManagedHeaderHooks? policy,HttpResponseMessage response,CancellationToken token)
    {
        if(policy==null)return;
        // A removal must not turn an oversized original response into an
        // admitted one. Check both the original and rewritten header blocks.
        ValidateDeclarativeHeaderBound(response.Headers.Concat(response.Content.Headers));
        await policy.BeforeExpose(response,token).ConfigureAwait(false);token.ThrowIfCancellationRequested();
        ValidateDeclarativeHeaderBound(response.Headers.Concat(response.Content.Headers));
    }
}
