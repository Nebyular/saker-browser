using System;
using System.Collections.Generic;

namespace SakerBrowser;

// These are durable URL-only import descriptions, not native WebKit session state.
// Collections are copied into read-only wrappers by the parser before publication.
internal sealed record ImportedSessionSource(string Path, string SHA256, long Bytes,
    DateTimeOffset LastWriteUtc, DateTimeOffset CapturedUtc, string FileTimestamp,
    string ChromiumRevision, int FormatVersion, int CommandCount, string FileIdentity);
internal sealed record ImportedSessionNavigation(int Index, string Url, string Title,
    int Transition, bool HasPostData, bool OverridesUserAgent, DateTimeOffset? TimestampUtc,
    int? HttpStatus);
internal sealed record ImportedSessionTab(int SourceId, int VisualIndex, bool Pinned,
    int SourceSelectedNavigationIndex, int CurrentNavigationIndex,
    IReadOnlyList<ImportedSessionNavigation> Navigations, string? GroupToken,
    string? SplitToken, string? Guid, string? UserAgent, DateTimeOffset? LastActiveUtc);
internal sealed record ImportedSessionWindow(int SourceId, int Type, int SelectedVisualIndex,
    int? SelectedTabSourceId, bool Active, int? X, int? Y, int? Width, int? Height,
    int? ShowState, string? Workspace, string? UserTitle, bool VisibleOnAllWorkspaces,
    IReadOnlyList<ImportedSessionTab> Tabs);
internal sealed record ImportedSessionGroup(string Token, string Title, uint Color,
    bool Collapsed, string? SavedGuid);
internal sealed record ImportedSessionSplit(string Token, double Ratio, string Layout);
internal sealed record ImportedSessionExclusion(int TabSourceId, int? NavigationIndex, string Reason);
internal sealed record ImportedSessionPreview(ImportedSessionSource Source,
    IReadOnlyList<ImportedSessionWindow> Windows, IReadOnlyList<ImportedSessionGroup> Groups,
    IReadOnlyList<ImportedSessionSplit> Splits, IReadOnlyList<ImportedSessionExclusion> Exclusions,
    int OmittedSensitiveFields, IReadOnlyList<string> Warnings, int SourceActiveWindowId,
    IReadOnlyList<ImportedSessionWindow> ExcludedWindows);
