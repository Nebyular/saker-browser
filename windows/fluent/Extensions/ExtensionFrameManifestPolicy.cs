using System.Text;
using System.Text.Json;

namespace SakerBrowser.Extensions;

// This validates the bounded MV2 policy shape; WebCore remains the CSP parser
// and enforcement authority. Preserve the original policy, including spacing.
internal sealed record ExtensionFrameManifestPolicy(string ContentSecurityPolicy)
{
    internal const string DefaultMV2="script-src 'self'; object-src 'self'";
    internal static ExtensionFrameManifestPolicy Read(byte[] manifest)
    {
        if(manifest.Length>256*1024)throw new InvalidDataException("Manifest exceeds its package limit.");
        using var document=JsonDocument.Parse(manifest,new JsonDocumentOptions{MaxDepth=64});
        var root=document.RootElement;
        if(root.ValueKind!=JsonValueKind.Object)throw new InvalidDataException("Invalid manifest.");
        var names=new HashSet<string>(StringComparer.Ordinal);
        foreach(var entry in root.EnumerateObject())if(!names.Add(entry.Name))throw new InvalidDataException("Duplicate manifest property.");
        return FromManifest(root);
    }
    // The one decision for an extension page's policy: the manifest reader
    // uses it at admission (FF2a, FF5) and the pages use it when served, so the
    // two cannot differ. MV3 pages are refused: the native frame paths for
    // private pages still take Manifest V2 only (ExtensionFrameResourceNative,
    // ExtensionPrivateRootFrameEntryPolicy), so a policy alone would not do.
    internal static ExtensionFrameManifestPolicy FromManifest(JsonElement root)
    {
        if(!root.TryGetProperty("manifest_version",out var version) || !version.TryGetInt32(out var number) || number!=2)throw new NotSupportedException("Private frames currently require Manifest V2 policy.");
        string text=DefaultMV2;
        if(root.TryGetProperty("content_security_policy",out var declared) && declared.ValueKind!=JsonValueKind.Null){ // null is absent (FF4)
            if(declared.ValueKind!=JsonValueKind.String)throw new InvalidDataException("Manifest V2 CSP must be a string.");
            text=declared.GetString()!;
        }
        Validate(text);return new(text);
    }
    internal static void Validate(string text)
    {
        if(text.Length is <1 or >8192 || Encoding.UTF8.GetByteCount(text)>8192 || text.Any(value=>value<' ' || value>'~'))throw new InvalidDataException("Invalid bounded extension CSP.");
        var directives=new Dictionary<string,string[]>(StringComparer.Ordinal);
        foreach(var part in text.Split(';')){
            var fields=part.Split(' ',StringSplitOptions.RemoveEmptyEntries);if(fields.Length==0)continue;
            var name=fields[0];
            if(fields.Length is <2 or >256 || name.Any(value=>value is not (>= 'a' and <= 'z') and not '-') || !directives.TryAdd(name,fields[1..]))throw new InvalidDataException("Invalid or duplicate CSP directive.");
        }
        // MV2 extension script execution cannot acquire HTTP/inline/eval
        // sources. Wasm has its separate explicit keyword in the vendor policy.
        if(!directives.TryGetValue("script-src",out var scripts) || scripts.Length==0
            || scripts.Any(value=>value is not ("'self'" or "'none'" or "'wasm-unsafe-eval'"))
            || !scripts.Contains("'self'") && !scripts.Contains("'none'")
            || scripts.Contains("'none'") && scripts.Length!=1)throw new NotSupportedException("Unsupported extension script policy.");
        // These directives can alter script policy or trigger outbound reports;
        // they need a separate native implementation before private execution.
        if(directives.Keys.Any(value=>value is not ("default-src" or "script-src" or "style-src" or "object-src" or "base-uri" or "form-action" or "frame-ancestors" or "frame-src" or "child-src" or "img-src" or "font-src" or "connect-src" or "media-src" or "worker-src" or "manifest-src")))throw new NotSupportedException("Unsupported private-frame CSP directive.");
    }
}
