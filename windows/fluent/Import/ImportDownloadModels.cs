using System.Text.Json.Serialization;

namespace SakerBrowser;

internal enum DownloadMetadataField { Referrer,SiteUrl,TabUrl,TabReferrerUrl,UrlChain,EmbedderDownloadData }
internal enum DownloadMetadataOmissionReason { CredentialBearingUrl,InlineDataUrl,OpaqueEmbedderData }
internal sealed record DownloadMetadataOmission(DownloadMetadataField Field,int? Index,DownloadMetadataOmissionReason Reason,int OriginalByteLength);
internal sealed record ChromiumDownloadUrlChain(int Index,string? Url);
internal sealed record ChromiumDownloadSlice(long Offset,long ReceivedBytes,bool Finished);

// Inert source metadata. Paths/URLs do not carry any open/stat/resume capability.
// Opaque embedder bytes never enter this model: their typed omission includes
// original byte length. HashBase64 is immutable raw-content-hash representation,
// not verification of a local file. TotalBytes zero means source-unknown.
internal sealed record ChromiumDownloadMetadata(
    uint SourceId,string Guid,string CurrentPath,string TargetPath,
    long StartTimeMicroseconds,long EndTimeMicroseconds,long LastAccessTimeMicroseconds,
    long ReceivedBytes,long TotalBytes,int State,int DangerType,int InterruptReason,
    string HashBase64,bool Opened,bool Transient,string? Referrer,string? SiteUrl,
    string? TabUrl,string? TabReferrerUrl,string HttpMethod,string ByExtensionId,
    string ByExtensionName,string ByWebAppId,string Etag,string LastModified,
    string MimeType,string OriginalMimeType,IReadOnlyList<ChromiumDownloadUrlChain> UrlChain,
    IReadOnlyList<ChromiumDownloadSlice> Slices,IReadOnlyList<DownloadMetadataOmission> Omissions)
{
    [JsonIgnore] internal DateTimeOffset? StartTimeUtc=>Time(StartTimeMicroseconds);
    [JsonIgnore] internal DateTimeOffset? EndTimeUtc=>Time(EndTimeMicroseconds);
    [JsonIgnore] internal DateTimeOffset? LastAccessTimeUtc=>Time(LastAccessTimeMicroseconds);
    [JsonIgnore] internal bool TotalBytesUnknown=>TotalBytes==0;
    private static DateTimeOffset? Time(long microseconds)
    {
        if(microseconds==0)return null;
        try{return new DateTimeOffset(1601,1,1,0,0,0,TimeSpan.Zero).AddTicks(checked(microseconds*10));}
        catch(Exception e)when(e is OverflowException or ArgumentOutOfRangeException){return null;}
    }
}
internal sealed record DownloadHistoryProvenance(string SourceBrowser,string SourceProfile,
    string SourceFileName,string SHA256,long Bytes,DateTimeOffset LastWriteUtc,
    DateTimeOffset CapturedUtc,string FileIdentity,bool ClosedWalHeaderNormalized,
    int HistoryVersion,int HistoryCompatibleVersion,string ChromiumRevision);
internal sealed record DownloadHistoryImportRecord(ChromiumDownloadMetadata Metadata,IReadOnlyList<DownloadHistoryProvenance> Provenance);
internal sealed record DownloadHistoryImportSnapshot(IReadOnlyList<DownloadHistoryImportRecord> Records,
    IReadOnlyList<ProfileImportVisit> Visits,int VisitsSkipped,DownloadHistoryProvenance Source,
    IReadOnlyList<string> Warnings,int OmissionCount);

// Shared by the source reader and durable validation. Opaque URL wrappers must
// not hide credentials/inline content merely because outer Uri.UserInfo is empty.
internal static class ImportDownloadUrlPolicy
{
    internal static DownloadMetadataOmissionReason? OmissionReason(string value)
    {
        var candidate=value.Trim();
        for(int depth=0;depth<5;depth++){
            if(!Uri.TryCreate(candidate,UriKind.Absolute,out var uri))return null;
            if(uri.Scheme=="data")return DownloadMetadataOmissionReason.InlineDataUrl;
            if(uri.UserInfo.Length!=0)return DownloadMetadataOmissionReason.CredentialBearingUrl;
            var colon=candidate.IndexOf(':');
            if(colon>=0&&candidate.AsSpan(colon+1).StartsWith("//",StringComparison.Ordinal)){
                var authority=candidate.AsSpan(colon+3);var end=authority.IndexOfAny('/','?','#');if(end>=0)authority=authority[..end];
                if(authority.Contains('@'))return DownloadMetadataOmissionReason.CredentialBearingUrl;
            }
            if(uri.Scheme is not ("blob" or "filesystem" or "view-source"))return null;
            candidate=candidate[(colon+1)..].TrimStart();
        }
        throw new InvalidDataException("Download URL wrapper nesting exceeds its metadata limit");
    }
}
