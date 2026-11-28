using System.Text;
using System.Text.Json;

namespace SakerBrowser.Extensions;

// A value snapshot is never an Endpoint/principal or resource grant. The manager
// creates it only while the exact installed package object is still current.
internal sealed record ExtensionFrameRuntimeMetadata(string SourceId,string ManifestJSON)
{
    internal const int MaximumSourceBytes=256,MaximumManifestBytes=256*1024;
    private static readonly UTF8Encoding UTF8=new(false,true);
    internal void Validate()
    {
        if(string.IsNullOrEmpty(SourceId) || SourceId.Any(char.IsControl) || UTF8.GetByteCount(SourceId)>MaximumSourceBytes
            || string.IsNullOrEmpty(ManifestJSON) || UTF8.GetByteCount(ManifestJSON)>MaximumManifestBytes)throw new InvalidDataException("Private runtime metadata exceeds its supported shape.");
        using var parsed=JsonDocument.Parse(ManifestJSON,new JsonDocumentOptions{MaxDepth=64});
        if(parsed.RootElement.ValueKind!=JsonValueKind.Object)throw new InvalidDataException("Private runtime manifest must be an object.");
    }
}
internal sealed partial class ExtensionManager
{
    internal ExtensionFrameRuntimeMetadata CaptureFrameRuntimeMetadata(InstalledExtension owner)
    {
        lock(gate){
            if(!installed.Any(value=>ReferenceEquals(value,owner) && value.Enabled && value.Unsupported.Length==0)
                || !localizedManifests.TryGetValue(owner.Id,out var manifest))throw new UnauthorizedAccessException("The exact private runtime package changed.");
            // Match this manager's existing runtime.id/getManifest projection:
            // SourceId is add-on identity, not the internal moz origin host.
            var snapshot=new ExtensionFrameRuntimeMetadata(owner.SourceId.Length==0?owner.Id:owner.SourceId,manifest.GetRawText());
            snapshot.Validate();return snapshot;
        }
    }
}
