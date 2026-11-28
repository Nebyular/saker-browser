// SPDX-FileCopyrightText: 2026 Jack Ford
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Security.Cryptography;
using System.Text.Json;

namespace SakerBrowser;

// Product filenames are a finite, matched tuple. A known filename alone grants
// no authority: receipt selection below hashes the protected stage, joins its
// copied rows and relocated admission, and the caller retains its existing full
// byte/security closure verification. Historical protocol/profile labels stay
// unchanged; this policy is not a general filename or executable-path fallback.
internal sealed class SakerBrowserHostIdentity
{
    internal const string AdapterFile="FluentExtensionAdapter.dll";
    internal static readonly SakerBrowserHostIdentity Current=new("SakerBrowser.exe","SakerBrowser.dll","scripts/stage-sakerbrowser-x64.ps1","scripts/launch-sakerbrowser.ps1","fluent/SakerBrowser.csproj");
    private static readonly SakerBrowserHostIdentity Legacy=new("FluentWebKit.exe","FluentWebKit.dll","scripts/stage-fluent-firefox-dev-x64.ps1","scripts/launch-fluent-firefox-dev.ps1","fluent/FluentWebKit.csproj");
    internal string ExecutableFile {get;}
    internal string AssemblyFile {get;}
    internal string StagingScript {get;}
    internal string LaunchScript {get;}
    internal string ProjectFile {get;}
    private readonly IReadOnlyDictionary<string,CopiedFile>? copied;
    private sealed record CopiedFile(string Name,long Bytes,string Sha256);

    private SakerBrowserHostIdentity(string executable,string assembly,string staging,string launch,string project,IReadOnlyDictionary<string,CopiedFile>? copied=null)
    {ExecutableFile=executable;AssemblyFile=assembly;StagingScript=staging;LaunchScript=launch;ProjectFile=project;this.copied=copied;}

    internal static SakerBrowserHostIdentity FromReceipt(byte[] stageBytes,JsonElement receipt,byte[] relocatedAdmissionBytes,string installationRoot)
    {
        string reviewed=Digest(Text(receipt,"ReviewedStageManifestSHA256"));
        Need(SHA(stageBytes)==reviewed,"Receipt-bound stage bytes differ.");
        using var stageDocument=Document(stageBytes);var stage=stageDocument.RootElement;
        Need(Text(stage,"Kind")=="compiled-firefox-extensions-developer"&&Text(stage,"Architecture")=="x64"&&Text(stage,"Configuration")=="Release"&&stage.GetProperty("NativeExtensionCreationABI").GetInt32()==2&&!stage.GetProperty("ProductionAdmissionCreated").GetBoolean(),"Supported protected host stage required.");
        FalseFlags(stage.GetProperty("AllRuntimeEvidence"));
        var selected=Text(stage,"EntryPoint") switch{"SakerBrowser.exe"=>Current,"FluentWebKit.exe"=>Legacy,_=>throw new InvalidDataException("Unknown protected host identity.")};
        var other=ReferenceEquals(selected,Current)?Legacy:Current;
        var rows=receipt.GetProperty("CopiedFiles");Need(rows.ValueKind==JsonValueKind.Array&&rows.GetArrayLength() is >0 and <=10000,"Bounded copied host rows required.");
        var map=new Dictionary<string,CopiedFile>(StringComparer.OrdinalIgnoreCase);
        foreach(var row in rows.EnumerateArray()){
            Fields(row,"Path","Bytes","SHA256");string name=Relative(Text(row,"Path"));long length=row.GetProperty("Bytes").GetInt64();
            Need(length is >=0 and <=268435456&&map.TryAdd(name,new(name,length,Digest(Text(row,"SHA256")))),"Duplicate or invalid copied host row.");
        }
        Need(!map.ContainsKey(other.ExecutableFile)&&!map.ContainsKey(other.AssemblyFile),"Mixed protected host identities refused.");
        CopiedFile Required(string name){Need(map.TryGetValue(name,out var file)&&file.Name==name&&file.Bytes>0,"Exact protected host tuple member missing.");return file!;}
        _=Required(selected.ExecutableFile);var host=Required(selected.AssemblyFile);var adapter=Required(AdapterFile);var manifest=Required("_evidence/manifest.json");var relocated=Required("_development/relocated-test-admission.json");
        Need(manifest.Bytes==stageBytes.Length&&manifest.Sha256==reviewed&&relocated.Bytes==relocatedAdmissionBytes.Length&&relocated.Sha256==SHA(relocatedAdmissionBytes),"Protected metadata differs from receipt rows.");
        Need(host.Sha256==Digest(Text(stage,"HostSHA256"))&&adapter.Sha256==Digest(Text(stage,"AdapterSHA256")),"Stage host/adapter tuple hashes differ.");
        using var admissionDocument=Document(relocatedAdmissionBytes);var admission=admissionDocument.RootElement;
        Need(admission.GetProperty("version").GetInt32()==1&&Text(admission,"kind")=="native-creator-first-runtime-test"&&Text(admission,"admission")=="test-only"&&Text(admission,"sourceRole")=="frozen-isolated-host-fork"&&admission.GetProperty("nativeExtensionCreationABI").GetInt32()==2&&Text(admission,"architecture")=="x64","Existing native admission contract required.");
        FalseFlags(admission.GetProperty("runtimeEvidence"));
        Need(Same(Text(receipt,"TargetDirectory"),installationRoot)&&Same(Text(admission,"hostBinaryPath"),Path.Combine(installationRoot,selected.AssemblyFile))&&Same(Text(admission,"adapterBinaryPath"),Path.Combine(installationRoot,AdapterFile))&&Same(Text(admission,"runtimeDirectory"),Path.Combine(installationRoot,"engine"))&&Same(Text(admission,"hostSourceRoot"),Path.Combine(installationRoot,"_evidence","source")),"Relocated admission paths do not match the selected host tuple.");
        Need(Digest(Text(admission,"hostBinarySHA256"))==host.Sha256&&Digest(Text(admission,"adapterBinarySHA256"))==adapter.Sha256,"Admission host/adapter hashes differ.");
        var sources=admission.GetProperty("hostSourceHashes");JsonElement staging=default,launch=default,project=default;Need(sources.ValueKind==JsonValueKind.Object&&sources.TryGetProperty(selected.StagingScript,out staging)&&sources.TryGetProperty(selected.LaunchScript,out launch)&&sources.TryGetProperty(selected.ProjectFile,out project),"Captured source names do not match the selected host tuple.");
        _=Digest(staging.GetString()??"");_=Digest(launch.GetString()??"");_=Digest(project.GetString()??"");
        return new(selected.ExecutableFile,selected.AssemblyFile,selected.StagingScript,selected.LaunchScript,selected.ProjectFile,map);
    }

    internal void VerifyActualHostFiles(Func<string,(long Bytes,string Sha256)> read)
    {
        Need(copied!=null,"A filename tuple without receipt authority cannot verify installed files.");
        foreach(string name in new[]{ExecutableFile,AssemblyFile}){
            var expected=copied![name];var actual=read(name);Need(actual.Bytes==expected.Bytes&&actual.Sha256==expected.Sha256,"Actual protected host bytes differ from the selected receipt tuple.");
        }
    }
    internal void RequireProcessImage(string image,string installationRoot)
    {Need(copied!=null&&Same(image,Path.Combine(installationRoot,ExecutableFile)),"Parent process image differs from its receipt-authenticated host tuple.");}
    private static JsonDocument Document(byte[] bytes)
    {
        Need(bytes.Length is >0 and <=4194304,"Bounded host metadata required.");
        var document=JsonDocument.Parse(bytes,new(){MaxDepth=24});
        try{
            void Check(JsonElement node){if(node.ValueKind==JsonValueKind.Object){var names=new HashSet<string>(StringComparer.OrdinalIgnoreCase);foreach(var p in node.EnumerateObject()){Need(names.Add(p.Name),"Duplicate host metadata field.");Check(p.Value);}}else if(node.ValueKind==JsonValueKind.Array)foreach(var child in node.EnumerateArray())Check(child);}
            Check(document.RootElement);return document;
        }catch{document.Dispose();throw;}
    }
    private static void Fields(JsonElement value,params string[] fields)
    {Need(value.ValueKind==JsonValueKind.Object,"Host row object required.");var names=value.EnumerateObject().Select(p=>p.Name).ToArray();Need(names.Length==fields.Length&&names.Distinct(StringComparer.OrdinalIgnoreCase).Count()==names.Length&&new HashSet<string>(names,StringComparer.Ordinal).SetEquals(fields),"Host row fields differ.");}
    private static void FalseFlags(JsonElement value)
    {foreach(string key in new[]{"runtimeTested","initialStaticPreparation","nativeGenerationDispatch","retirementBarrier"})Need(value.GetProperty(key).ValueKind==JsonValueKind.False,"Naming does not grant runtime admission.");}
    private static string Text(JsonElement value,string name)
    {string text=value.GetProperty(name).GetString()??throw new InvalidDataException("Required host text missing.");Need(text.Length<=32700,"Host metadata text exceeds its bound.");return text;}
    private static string Digest(string value)
    {Need(value.Length==64&&value.All(c=>c is >= '0' and <= '9' or >= 'a' and <= 'f'),"Canonical host digest required.");return value;}
    private static string Relative(string value)
    {Need(value.Length is >0 and <=2048&&!Path.IsPathRooted(value)&&!value.Any(c=>c<32||"\\:*?\"<>|".Contains(c))&&!value.Split('/').Any(p=>p is "" or "." or ".."||p.EndsWith('.')||p.EndsWith(' ')),"Canonical copied host path required.");return value;}
    private static bool Same(string left,string right)
    {Need(Path.IsPathFullyQualified(left)&&Path.IsPathFullyQualified(right),"Absolute host binding required.");return Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)).Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)),StringComparison.OrdinalIgnoreCase);}
    private static string SHA(byte[] bytes)=>Convert.ToHexStringLower(SHA256.HashData(bytes));
    private static void Need(bool condition,string message){if(!condition)throw new InvalidDataException(message);}
}
