using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace SakerBrowser;

public sealed partial class MainWindow
{
    private const string PerformancePhaseOutputArgument="--performance-phase-output=";
    private const int PerformancePhasePayloadBytes=4*1024*1024;
    private CancellationTokenSource? performancePhaseLifetime;
    private string? performancePhaseOutput;
    private bool performancePhaseAttempted;
    private static bool PerformancePhaseDiagnosticRequested()=>Environment.GetCommandLineArgs().Any(value=>value.StartsWith(PerformancePhaseOutputArgument,StringComparison.Ordinal));

    private void InitializePerformancePhaseDiagnostics()
    {
        if(!PerformancePhaseDiagnosticRequested())return;
        try{
            var arguments=Environment.GetCommandLineArgs();
            var outputs=arguments.Where(value=>value.StartsWith(PerformancePhaseOutputArgument,StringComparison.Ordinal)).ToArray();
            var profiles=arguments.Where(value=>value.StartsWith("--profile-directory=",StringComparison.Ordinal)).ToArray();
            if(ProtectedBrowserEntry.IsProtectedLaunch || outputs.Length!=1 || profiles.Length!=1 || profile==null)throw new InvalidOperationException();
            var requested=outputs[0][PerformancePhaseOutputArgument.Length..];
            var requestedProfile=profiles[0]["--profile-directory=".Length..];
            if(!Path.IsPathFullyQualified(requested) || !Path.IsPathFullyQualified(requestedProfile))throw new InvalidOperationException();
            var output=Path.TrimEndingDirectorySeparator(Path.GetFullPath(requested));
            var ownedProfile=Path.Combine(output,"Profile");
            if(!Directory.Exists(output) || !SamePerformancePhasePath(requestedProfile,ownedProfile) || !SamePerformancePhasePath(profile.DirectoryPath,ownedProfile)
                || (File.GetAttributes(output)&FileAttributes.ReparsePoint)!=0 || (File.GetAttributes(ownedProfile)&FileAttributes.ReparsePoint)!=0)throw new InvalidOperationException();
            performancePhaseOutput=Path.Combine(output,$"phase-diagnostics-{Environment.ProcessId}.json");
            if(File.Exists(performancePhaseOutput) || File.Exists(performancePhaseOutput+".partial"))throw new IOException();
            performancePhaseLifetime=new();
            Log.Write("PERFORMANCE_PHASE_DIAGNOSTIC armed; manual Ctrl+Shift+F10 only, one attempt");
        }catch{
            performancePhaseOutput=null;
            Log.Write("PERFORMANCE_PHASE_DIAGNOSTIC disabled: explicit raw-preview owned output/Profile required");
        }
    }
    private static bool SamePerformancePhasePath(string left,string right)=>Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)).Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)),StringComparison.OrdinalIgnoreCase);
    private void DisposePerformancePhaseDiagnostics()
    {
        performancePhaseLifetime?.Cancel();performancePhaseLifetime?.Dispose();performancePhaseLifetime=null;
    }

    // There is no page observer, poller or script until the operator sends the
    // shortcut AFTER the scored run. These fixed scripts only read the timeline;
    // they neither clear entries nor accept caller-supplied source or a URL.
    private const string PerformancePhaseMeasuresScript="""
        (() => {
            const entries = performance.getEntriesByType('measure');
            if (entries.length > 16384) return JSON.stringify({schema:1,error:'entry-bound'});
            const measures = entries.map((entry, index) => ({name:entry.name,startTime:entry.startTime,duration:entry.duration,index}));
            if (measures.some(entry => typeof entry.name !== 'string' || entry.name.length > 512 ||
                !Number.isFinite(entry.startTime) || entry.startTime < 0 || !Number.isFinite(entry.duration) || entry.duration < 0))
                return JSON.stringify({schema:1,error:'entry-shape'});
            measures.sort((left, right) => left.startTime - right.startTime || left.index - right.index);
            const ordered = measures.map(entry => ({name:entry.name,startTime:entry.startTime,duration:entry.duration}));
            const result = JSON.stringify({schema:1,kind:'measures',timeOrigin:performance.timeOrigin,now:performance.now(),measures:ordered});
            return result.length <= 4194304 ? result : JSON.stringify({schema:1,error:'payload-bound'});
        })()
        """;
    private const string PerformancePhaseClockScript="""
        JSON.stringify({schema:1,kind:'clock',timeOrigin:performance.timeOrigin,now:performance.now()})
        """;
    private sealed record PerformancePhaseSample(int Sequence,long QpcBefore,long QpcAfter,JsonElement Page);

    private async void CollectPerformancePhaseDiagnostics()
    {
        if(performancePhaseAttempted || performancePhaseLifetime==null || performancePhaseOutput==null || closing || windowCloseRequested || host==null
            || SelectedTab is not {Closed:false,IsExtensionHost:false,Loading:false,RendererTerminated:false,Error:""} tab)return;
        performancePhaseAttempted=true;
        var cancellation=performancePhaseLifetime.Token;var output=performancePhaseOutput;
        var engine=host;var generation=tab.DocumentGeneration;var selection=selectionGeneration;
        var startedUtc=DateTimeOffset.UtcNow;var signalQpc=Stopwatch.GetTimestamp();
        var samples=new List<PerformancePhaseSample>();string? failure=null;double? origin=null;
        void RequireCurrent(){cancellation.ThrowIfCancellationRequested();if(closing || windowCloseRequested || !ReferenceEquals(host,engine) || !ReferenceEquals(SelectedTab,tab)
            || selectionGeneration!=selection || tab.Closed || tab.RendererTerminated || tab.Loading || tab.DocumentGeneration!=generation)throw new OperationCanceledException();}
        try{
            for(var sequence=0;sequence<5;sequence++){
                RequireCurrent();
                // The browser clock sample lies somewhere inside these native
                // QPC bounds. IPC/dispatch delay is uncertainty, never subtracted.
                var before=Stopwatch.GetTimestamp();
                var response=await engine.EvaluateJavaScriptAsync(tab,sequence==0?PerformancePhaseMeasuresScript:PerformancePhaseClockScript)
                    .WaitAsync(TimeSpan.FromSeconds(12),cancellation);
                var after=Stopwatch.GetTimestamp();
                RequireCurrent();
                var page=ReadPerformancePhasePayload(response,sequence==0);
                var currentOrigin=page.GetProperty("timeOrigin").GetDouble();
                if(origin.HasValue && currentOrigin!=origin.Value)throw new InvalidDataException();origin=currentOrigin;
                samples.Add(new(sequence,before,after,page));
            }
        }catch(OperationCanceledException){Log.Write("PERFORMANCE_PHASE_DIAGNOSTIC canceled");return;}
        catch(Exception error){failure=error is TimeoutException?"timeout":error is InvalidDataException or JsonException?"invalid-payload":"evaluation-failed";}
        try{
            RequireCurrent();
            var report=new {Schema=1,Kind="post-run-performance-measures",ProcessId=Environment.ProcessId,StartedUtc=startedUtc,SignalQpc=signalQpc,
                QpcFrequency=Stopwatch.Frequency,QpcHighResolution=Stopwatch.IsHighResolution,Complete=failure==null,Failure=failure,Samples=samples};
            var bytes=JsonSerializer.SerializeToUtf8Bytes(report);
            if(bytes.Length>5*1024*1024)throw new InvalidDataException();
            // CreateNew never replaces another receipt. Only a fully written,
            // current-lifetime report receives the final .json name.
            await using(var stream=new FileStream(output+".partial",FileMode.CreateNew,FileAccess.Write,FileShare.None,4096,FileOptions.Asynchronous)){
                await stream.WriteAsync(bytes,cancellation);await stream.FlushAsync(cancellation);
            }
            RequireCurrent();File.Move(output+".partial",output);
            Log.Write("PERFORMANCE_PHASE_DIAGNOSTIC "+(failure==null?"saved":"saved failure "+failure));
        }catch(OperationCanceledException){Log.Write("PERFORMANCE_PHASE_DIAGNOSTIC canceled before publication");}
        catch{Log.Write("PERFORMANCE_PHASE_DIAGNOSTIC output failed; any .partial is incomplete");}
    }
    private static JsonElement ReadPerformancePhasePayload(string response,bool measures)
    {
        if(response.Length>PerformancePhasePayloadBytes || Encoding.UTF8.GetByteCount(response)>PerformancePhasePayloadBytes)throw new InvalidDataException();
        using var document=JsonDocument.Parse(response,new JsonDocumentOptions{MaxDepth=8});var root=document.RootElement;
        var expected=measures?new[]{"schema","kind","timeOrigin","now","measures"}:new[]{"schema","kind","timeOrigin","now"};
        if(root.ValueKind!=JsonValueKind.Object || root.EnumerateObject().Count()!=expected.Length || !root.EnumerateObject().Select(item=>item.Name).ToHashSet(StringComparer.Ordinal).SetEquals(expected)
            || root.GetProperty("schema").GetInt32()!=1 || root.GetProperty("kind").GetString()!=(measures?"measures":"clock"))throw new InvalidDataException();
        foreach(var key in new[]{"timeOrigin","now"})if(!root.GetProperty(key).TryGetDouble(out var number) || !double.IsFinite(number) || number<0)throw new InvalidDataException();
        if(measures){
            var entries=root.GetProperty("measures");if(entries.ValueKind!=JsonValueKind.Array || entries.GetArrayLength()>16384)throw new InvalidDataException();
            double previous=-1;
            foreach(var entry in entries.EnumerateArray()){
                if(entry.ValueKind!=JsonValueKind.Object || entry.EnumerateObject().Count()!=3 || !entry.EnumerateObject().Select(item=>item.Name).ToHashSet(StringComparer.Ordinal).SetEquals(new[]{"name","startTime","duration"}))throw new InvalidDataException();
                var name=entry.GetProperty("name").GetString();
                if(name==null || name.Length>512 || !entry.GetProperty("startTime").TryGetDouble(out var start) || !double.IsFinite(start) || start<previous || start<0
                    || !entry.GetProperty("duration").TryGetDouble(out var duration) || !double.IsFinite(duration) || duration<0)throw new InvalidDataException();
                previous=start;
            }
        }
        return root.Clone();
    }
}
