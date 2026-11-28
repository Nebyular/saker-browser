<# Packages an existing actual-IDE build with the pinned complete creator engine.
   CaptureSources runs before that build. Staging never builds or launches. #>
[CmdletBinding()]
param(
    [switch]$CaptureSources,
    [Parameter(Mandatory)][string]$SourceManifestPath,
    [ValidatePattern('^[A-Za-z0-9][A-Za-z0-9._-]*$')][string]$StageName='sakerbrowser-x64-dev-r1',
    [string]$BuildEvidencePath,
    [string]$SourceRoot,
    [string]$BuildOutputDirectory,
    [string]$EngineCaptureRoot,
    [ValidatePattern('^[a-f0-9]{64}$')][string]$ReviewedHostSHA256,
    [ValidatePattern('^[a-f0-9]{64}$')][string]$ReviewedAdapterSHA256,
    [string]$EngineRuntimeDirectory,
    [ValidatePattern('^[a-f0-9]{64}$')][string]$ReviewedEngineManifestSHA256
)
$ErrorActionPreference='Stop';Set-StrictMode -Version Latest
$root=if($SourceRoot){if(-not[IO.Path]::IsPathFullyQualified($SourceRoot)){throw 'Absolute source root required'};[IO.Path]::GetFullPath($SourceRoot)}else{[IO.Path]::GetFullPath((Split-Path $PSScriptRoot -Parent))}
$runtime=$null;$engineManifestSHA=$null
if(-not$CaptureSources){
    if(-not$EngineRuntimeDirectory-or-not$ReviewedEngineManifestSHA256-or-not$EngineCaptureRoot-or-not$BuildOutputDirectory){throw 'Explicit captured engine root/runtime/hash and fresh SakerBrowser build output are required; no fallback'}
    foreach($candidate in @($EngineCaptureRoot,$EngineRuntimeDirectory,$BuildOutputDirectory)){if(-not[IO.Path]::IsPathFullyQualified($candidate)){throw 'Absolute reviewed engine/build paths required'}}
    $captureRoot=[IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath($EngineCaptureRoot))
    $runtime=[IO.Path]::GetFullPath($EngineRuntimeDirectory)
    if(-not(Test-Path -LiteralPath $captureRoot -PathType Container)-or-not(Test-Path -LiteralPath $runtime -PathType Container)-or-not$runtime.StartsWith($captureRoot+[IO.Path]::DirectorySeparatorChar,[StringComparison]::OrdinalIgnoreCase)){throw 'Use an existing captured runtime strictly inside the explicit reviewed engine root'}
    $engineManifestSHA=$ReviewedEngineManifestSHA256
}
function Hash([string]$path){(Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant()}
function Json([string]$path){Get-Content -LiteralPath $path -Raw|ConvertFrom-Json -Depth 40 -DateKind String}
function WriteJson([string]$path,$value){$value|ConvertTo-Json -Depth 40|Set-Content -LiteralPath $path -Encoding utf8NoBOM}
function Plain([string]$path){
    $cursor=[IO.Path]::GetFullPath($path)
    while($cursor){if(Test-Path -LiteralPath $cursor){if((Get-Item -LiteralPath $cursor -Force).Attributes-band[IO.FileAttributes]::ReparsePoint){throw "Reparse path refused: $cursor"}};$parent=[IO.Directory]::GetParent($cursor);$cursor=if($parent){$parent.FullName}else{$null}}
}
function Child([string]$directory,[string]$relative){
    if([IO.Path]::IsPathRooted($relative)-or$relative.Contains('\')-or$relative.Contains(':')-or@($relative.Split('/')|Where-Object {$_-in@('','.','..')-or$_.EndsWith('.')-or$_.EndsWith(' ')}).Count){throw 'Noncanonical packaged path'}
    $path=[IO.Path]::GetFullPath((Join-Path $directory $relative));if(-not$path.StartsWith($directory.TrimEnd('\')+'\',[StringComparison]::OrdinalIgnoreCase)){throw 'Packaged path escaped its owner'};Plain $path;$path
}
# Finite source-reviewed native topologies only. The audio metadata digest is
# derived from the immutable windows-web-audio-v1 source-input authority; this
# checks expected names/lengths/hashes before the existing actual-byte copies.
function NativeRuntimeFileCount($engine){
    $audioEnabled=$false
    $featureProperty=$engine.PSObject.Properties['FeatureFlags']
    if($null-ne$featureProperty){
        if($featureProperty.Value-isnot[pscustomobject]){throw 'Native FeatureFlags must be an object'}
        $audioProperty=$featureProperty.Value.PSObject.Properties['ENABLE_WEB_AUDIO']
        if($null-ne$audioProperty){
            if($audioProperty.Value-isnot[string]-or$audioProperty.Value-cnotin@('ON','OFF')){throw 'Unsupported native WebAudio feature value'}
            $audioEnabled=$audioProperty.Value-ceq'ON'
        }
    }
    $rows=@($engine.files);$audioRows=[Collections.Generic.List[string]]::new()
    $names=[Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    $prefix='WebKit.resources/audio/'
    foreach($row in $rows){
        $relative=$row.path
        if($relative-isnot[string]-or-not$names.Add($relative)){throw 'Duplicate or invalid native topology path'}
        if($relative.Equals('WebKit.resources/audio',[StringComparison]::OrdinalIgnoreCase)){throw 'Audio resource directory cannot be a payload file'}
        if($relative.StartsWith($prefix,[StringComparison]::OrdinalIgnoreCase)){
            $leaf=$relative.Substring($prefix.Length)
            if(-not$relative.StartsWith($prefix,[StringComparison]::Ordinal)-or$leaf.Contains('/')-or$leaf.Contains('\')-or$leaf.Contains(':')-or-not$leaf.EndsWith('.wav',[StringComparison]::Ordinal)){throw 'Noncanonical audio resource path'}
            [long]$length=$row.bytes
            if($length-lt0-or$row.sha256-isnot[string]-or$row.sha256-cnotmatch'^[a-f0-9]{64}$'){throw 'Invalid audio resource metadata'}
            $audioRows.Add($relative+"`t"+$length.ToString([Globalization.CultureInfo]::InvariantCulture)+"`t"+$row.sha256)
        }
    }
    [int]$expected=1303
    if($audioEnabled){
        $expected=1544
        if($audioRows.Count-ne241){throw 'Exactly241 adopted audio resources required'}
        [string[]]$lines=$audioRows.ToArray();[Array]::Sort($lines,[StringComparer]::Ordinal)
        $canonical=[string]::Join("`n",$lines)+"`n"
        $digest=[Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($canonical))).ToLowerInvariant()
        if($digest-cne'8b4bb90297ea533441fea2337838af3c61424908bbe4ad4ef4f87ba315a9fe1d'){throw 'Audio resource source authority differs'}
    }elseif($audioRows.Count-ne0){throw 'Legacy native topology cannot contain audio resources'}
    if($engine.runtimeFiles-ne$expected-or$rows.Count-ne$expected){throw 'Unsupported finite native runtime topology'}
    $expected
}

function Files([string]$directory,[switch]$SourceOnly){
    Plain $directory;$pending=[Collections.Generic.Stack[string]]::new();$pending.Push($directory)
    while($pending.Count){foreach($entry in Get-ChildItem -LiteralPath $pending.Pop() -Force){
        if($entry.Attributes-band[IO.FileAttributes]::ReparsePoint){throw "Reparse input refused: $($entry.FullName)"}
        if($entry.PSIsContainer){if($SourceOnly-and$entry.Name-in@('bin','obj','.vs')){continue};$pending.Push($entry.FullName)}
        elseif(-not$SourceOnly-or$entry.Extension-notin@('.user','.suo')){$entry}
    }}
}
function Sources {
    $paths=@('global.json','scripts/build-extension-adapter.ps1','scripts/stage-sakerbrowser-x64.ps1','scripts/launch-sakerbrowser.ps1')
    if(Test-Path -LiteralPath (Join-Path $root '.tooling/native-build.props')){$paths+='.tooling/native-build.props'}
    # The separately compiled updater is an output artifact, not a compiler
    # source. It remains in the normal payload inventory/full protected closure.
    # Its independent source/publication join owns its compiler inputs; copying
    # this37MiB single-file executable into the16MiB-per-source lane is invalid.
    $paths+=@(Files (Join-Path $root 'fluent') -SourceOnly|ForEach-Object {[IO.Path]::GetRelativePath($root,$_.FullName).Replace('\','/')}|Where-Object {$_ -cne 'fluent/Assets/UpdateHelper/SakerUpdateHelper.exe'})
    $paths+=@(Get-ChildItem -LiteralPath (Join-Path $root 'native/extensions') -File|Where-Object {$_.Extension-in@('.cpp','.h')}|ForEach-Object {[IO.Path]::GetRelativePath($root,$_.FullName).Replace('\','/')})
    @($paths|Sort-Object -Unique|ForEach-Object {$path=Child $root $_;$item=Get-Item -LiteralPath $path;[ordered]@{Path=$_;Bytes=$item.Length;SHA256=(Hash $path)}})
}

# This new staging guard carries the approved test fork's floors into the
# portable recipe. GlobalMemoryStatusEx avoids a CIM process/query per file;
# it changes build-tool overhead only, never browser runtime admission.
function Initialize-SakerStagingMemory {
    if('SakerBrowserStagingMemory' -as [type]){return}
    Add-Type -TypeDefinition @'
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
public static class SakerBrowserStagingMemory {
    [StructLayout(LayoutKind.Sequential)] struct Status {
        public uint Length,Load;
        public ulong TotalPhysical,AvailablePhysical,TotalPageFile,AvailablePageFile,TotalVirtual,AvailableVirtual,AvailableExtendedVirtual;
    }
    [DllImport("kernel32.dll",SetLastError=true)] [return:MarshalAs(UnmanagedType.Bool)] static extern bool GlobalMemoryStatusEx(ref Status status);
    public static ulong Available() {
        var status=new Status { Length=(uint)Marshal.SizeOf<Status>() };
        if(!GlobalMemoryStatusEx(ref status))throw new Win32Exception(Marshal.GetLastWin32Error());
        return status.AvailablePhysical;
    }
}
'@
}
function Assert-SakerStagingResources([long]$FreeDiskBytes,[ulong]$AvailablePhysicalBytes,[long]$CopyBytes){
    if($CopyBytes-lt0){throw 'Negative staging copy length refused'}
    # This phase only copies an already-built finite bundle; compiler/linker
    # scratch belongs to a separate guarded phase. Apply the native build's
    # 2GiB system-space floor after each entire-file copy; the 600MiB finite
    # copy budget and every source/payload/admission check remain independent.
    if($FreeDiskBytes-$CopyBytes-lt2GB-or$AvailablePhysicalBytes-lt8GB){throw 'Staging requires2GiB projected free disk and8GiB available physical RAM'}
}
function GuardCopy([string]$Destination,[long]$Bytes){
    [long]$free=[IO.DriveInfo]::new([IO.Path]::GetPathRoot([IO.Path]::GetFullPath($Destination))).AvailableFreeSpace
    Assert-SakerStagingResources $free ([SakerBrowserStagingMemory]::Available()) $Bytes
}

$SourceManifestPath=[IO.Path]::GetFullPath($SourceManifestPath);Plain $SourceManifestPath
if($CaptureSources){
    if(Test-Path -LiteralPath $SourceManifestPath){throw 'Preserve the existing source capture; choose a fresh filename'}
    [IO.Directory]::CreateDirectory((Split-Path $SourceManifestPath -Parent))|Out-Null
    WriteJson $SourceManifestPath ([ordered]@{Kind='fluent-firefox-dev-source-snapshot';CreatedUtc=[DateTime]::UtcNow.ToString('o');SourceRoot=$root;Architecture='x64';Files=@(Sources)})
    Write-Output "Captured scoped active source: $SourceManifestPath";return
}
if(-not$BuildEvidencePath-or-not$ReviewedHostSHA256-or-not$ReviewedAdapterSHA256){throw 'Build evidence and exact reviewed host/adapter hashes are required'}
$snapshot=Json $SourceManifestPath
if($snapshot.Kind-cne'fluent-firefox-dev-source-snapshot'-or$snapshot.SourceRoot-ine$root-or$snapshot.Architecture-cne'x64'){throw 'Wrong source capture'}
$sources=@(Sources)
# Packaging recipes are not compiled inputs. Retain the prebuild capture and
# permit only this recipe's own recorded correction without rebuilding the app.
$capturedSources=@{};foreach($file in $snapshot.Files){if($capturedSources.ContainsKey($file.Path)){throw 'Duplicate captured source'};$capturedSources[$file.Path]=$file}
if($sources.Count-ne$capturedSources.Count){throw 'Source set changed since the IDE capture'}
$recipeChange=$null
foreach($file in $sources){
    if(-not$capturedSources.ContainsKey($file.Path)){throw 'Source set changed since the IDE capture'}
    $before=$capturedSources[$file.Path]
    if($file.SHA256-cne$before.SHA256-or$file.Bytes-ne$before.Bytes){
        if($file.Path-cne'scripts/stage-sakerbrowser-x64.ps1'){throw 'Compiled/launcher source changed since the IDE capture; compile the changed source'}
        $recipeChange=[ordered]@{Path=$file.Path;BeforeSHA256=$before.SHA256;CurrentSHA256=$file.SHA256;CompiledInputsUnchanged=$true;Reason='Packaging-recipe-only correction after the retained successful IDE build'}
    }
}
$BuildEvidencePath=[IO.Path]::GetFullPath($BuildEvidencePath);Plain $BuildEvidencePath
$buildText=Get-Content -LiteralPath $BuildEvidencePath -Raw
if($buildText-notmatch'(?:Build|Rebuild All): 1 succeeded, 0 failed'-or$buildText-notmatch'Release x64'){throw 'Retain the original successful Release/x64 IDE output'}
$output=[IO.Path]::GetFullPath($BuildOutputDirectory)
$ownedBuildRoot=[IO.Path]::GetFullPath((Join-Path $root 'fluent/bin/SakerBrowser'))+[IO.Path]::DirectorySeparatorChar
if(-not$output.StartsWith($ownedBuildRoot,[StringComparison]::OrdinalIgnoreCase)){throw 'Use fresh SakerBrowser-scoped build output; legacy bin output is refused'}
Plain $output;Plain $captureRoot;Plain $runtime
foreach($legacyName in @('FluentWebKit.exe','FluentWebKit.dll')){if(Test-Path -LiteralPath (Join-Path $output $legacyName)){throw 'Mixed legacy/new host outputs refused'}}
Initialize-SakerStagingMemory;GuardCopy $output 0
if((Hash (Join-Path $output 'SakerBrowser.dll'))-cne$ReviewedHostSHA256-or(Hash (Join-Path $output 'FluentExtensionAdapter.dll'))-cne$ReviewedAdapterSHA256){throw 'IDE binary hash differs'}
if((Get-Item -LiteralPath (Join-Path $output 'SakerBrowser.dll')).LastWriteTimeUtc-lt[DateTime]::Parse($snapshot.CreatedUtc).ToUniversalTime().AddSeconds(-1)){throw 'Expected freshly compiled managed host after source capture'}
# UI-only changes need no redundant C++ compilation. Bind the existing native
# build receipt to the packaged binary and every current C++/header input.
$nativeReceiptPath=Join-Path $root 'artifacts/extension-adapter/x64/build.json'
$nativeReceipt=Json $nativeReceiptPath
if($nativeReceipt.Architecture-cne'x64'-or$nativeReceipt.NativeExtensionCreationABI-ne2-or$nativeReceipt.BinarySHA256-cne$ReviewedAdapterSHA256){throw 'Native build receipt does not identify the packaged adapter'}
$nativePaths=@(Get-ChildItem -LiteralPath (Join-Path $root 'native/extensions') -File|Where-Object {$_.Extension-ceq'.h'-or$_.Name-ceq'ExtensionAdapter.cpp'}|ForEach-Object {[IO.Path]::GetRelativePath($root,$_.FullName).Replace('\','/')})
if($nativeReceipt.Inputs.Count-ne$nativePaths.Count){throw 'Native build source set differs'}
foreach($path in $nativePaths){$rows=@($nativeReceipt.Inputs|Where-Object Path -CEQ $path);if($rows.Count-ne1-or(Hash (Child $root $path))-cne$rows[0].SHA256){throw 'Native build input changed; compile the adapter'}}
$nativeReused=(Get-Item -LiteralPath (Join-Path $output 'FluentExtensionAdapter.dll')).LastWriteTimeUtc-lt[DateTime]::Parse($snapshot.CreatedUtc).ToUniversalTime()
$engineManifestPath=Join-Path $runtime 'creator-build-manifest.json';Plain $engineManifestPath
if((Hash $engineManifestPath)-cne$engineManifestSHA){throw 'Pinned complete creator engine manifest differs'}
$engine=Json $engineManifestPath;$completion=Json (Join-Path $runtime 'capture-completion.json')
if($completion.manifestSHA256-cne$engineManifestSHA-or$completion.productAdmissionCreated-ne$false-or$engine.nativeExtensionCreationABI-ne2-or$engine.architecture-cne'x64'){throw 'Wrong complete creator engine capture'}
$nativeRuntimeFiles=NativeRuntimeFileCount $engine
foreach($name in @('WKExtensionFrameDocumentOpenPortV1','WKExtensionFrameDocumentDeliverPortEventV1')){if($name-notin$engine.requiredCExports){throw 'Actual E2 Port exports are required'}}
$flags=[ordered]@{runtimeTested=$false;initialStaticPreparation=$false;nativeGenerationDispatch=$false;retirementBarrier=$false}
foreach($name in $flags.Keys){if($engine.$name-isnot[bool]-or$engine.$name){throw 'Broad runtime evidence must remain false'}}
$stage=Join-Path $root ('artifacts/staged/'+$StageName);Plain $stage
if($StageName.Contains('..')-or(Test-Path -LiteralPath $stage)){throw 'Use a fresh simple stage name; existing output is preserved'}
$metadata=Join-Path $stage '_evidence';$sourceRoot=Join-Path $metadata 'source';[IO.Directory]::CreateDirectory($sourceRoot)|Out-Null
$payload=[Collections.Generic.List[object]]::new()
function CopyPayload([string]$source,[string]$relative,[long]$bytes,[string]$sha){
    $destination=Child $stage $relative;[IO.Directory]::CreateDirectory((Split-Path $destination -Parent))|Out-Null
    if((Get-Item -LiteralPath $source).Length-ne$bytes-or(Hash $source)-cne$sha){throw "Input differs: $relative"}
    GuardCopy $destination $bytes;Copy-Item -LiteralPath $source -Destination $destination;GuardCopy $destination 0
    if((Hash $destination)-cne$sha){throw "Copied payload differs: $relative"};$payload.Add([ordered]@{Path=$relative;Bytes=$bytes;SHA256=$sha})
}
foreach($file in @(Files $output|Sort-Object FullName)){
    $relative=[IO.Path]::GetRelativePath($output,$file.FullName).Replace('\','/')
    if($relative.Split('/')[0]-in@('engine','_evidence')){throw 'IDE output contains a reserved staged path'}
    CopyPayload $file.FullName $relative $file.Length (Hash $file.FullName)
}
foreach($file in $engine.files){CopyPayload (Child $runtime $file.path) ('engine/'+$file.path) $file.bytes $file.sha256}
$sourceHashes=[ordered]@{}
foreach($file in $sources){$source=Child $root $file.Path;$destination=Child $sourceRoot $file.Path;[IO.Directory]::CreateDirectory((Split-Path $destination -Parent))|Out-Null;GuardCopy $destination $file.Bytes;Copy-Item -LiteralPath $source -Destination $destination;GuardCopy $destination 0;if((Hash $destination)-cne$file.SHA256){throw 'Source snapshot changed while packaging'};$sourceHashes[$file.Path]=$file.SHA256}
$moduleHashes=[ordered]@{};foreach($file in $engine.files){if([IO.Path]::GetExtension($file.path)-in@('.dll','.exe')){$moduleHashes[$file.path]=$file.sha256}}
if($moduleHashes.Count-ne64){throw 'Expected all64 paired native modules'}
if(Test-Path -LiteralPath (Join-Path $stage 'engine/native-extension-creation-admission.json')){throw 'Production admission is not part of this developer build'}
$admission=[ordered]@{version=1;kind='native-creator-first-runtime-test';admission='test-only';sourceRole='frozen-isolated-host-fork';nativeExtensionCreationABI=2;architecture='x64';runtimeEvidence=$flags;runtimeDirectory=(Join-Path $stage 'engine');moduleHashes=$moduleHashes;hostBinaryPath=(Join-Path $stage 'SakerBrowser.dll');hostBinarySHA256=$ReviewedHostSHA256;adapterBinaryPath=(Join-Path $stage 'FluentExtensionAdapter.dll');adapterBinarySHA256=$ReviewedAdapterSHA256;hostSourceRoot=$sourceRoot;hostSourceHashes=$sourceHashes}
$admissionPath=Join-Path $metadata 'native-creator-first-runtime-test.json';WriteJson $admissionPath $admission
WriteJson (Join-Path $metadata 'payload.json') @($payload|Sort-Object {$_['Path']})
foreach($item in @(@($BuildEvidencePath,'ide-build-evidence.txt'),@($SourceManifestPath,'prebuild-source.json'),@($engineManifestPath,'creator-build-manifest.json'),@($nativeReceiptPath,'native-adapter-build.json'))){
    $destination=Join-Path $metadata $item[1];GuardCopy $destination (Get-Item -LiteralPath $item[0]).Length;Copy-Item -LiteralPath $item[0] -Destination $destination;GuardCopy $destination 0
}
[long]$payloadBytes=0;foreach($file in $payload){$payloadBytes+=[long]$file['Bytes']}
$manifest=[ordered]@{Kind='compiled-firefox-extensions-developer';ProtectedInstallReceiptVersion=3;CreatedUtc=[DateTime]::UtcNow.ToString('o');Architecture='x64';Configuration='Release';EntryPoint='SakerBrowser.exe';SourceCopies=$sources.Count;SourceManifestSHA256=(Hash $SourceManifestPath);PackagingRecipeChange=$recipeChange;HostSHA256=$ReviewedHostSHA256;AdapterSHA256=$ReviewedAdapterSHA256;NativeAdapterReused=$nativeReused;NativeAdapterBuildReceiptSHA256=(Hash $nativeReceiptPath);BuildEvidenceSHA256=(Hash $BuildEvidencePath);EngineManifestSHA256=$engineManifestSHA;NativeExtensionCreationABI=2;AllRuntimeEvidence=$flags;ProductionAdmissionCreated=$false;RuntimeLaunched=$false;RuntimeTested=$false;PayloadFiles=$payload.Count;PayloadBytes=$payloadBytes;PayloadSHA256=(Hash (Join-Path $metadata 'payload.json'));TestAdmissionSHA256=(Hash $admissionPath);LaunchScriptSHA256=(Hash (Join-Path $root 'scripts/launch-sakerbrowser.ps1'));ProfileNamespace='artifacts/profiles/firefox-compatibility-v1-20261105';Limitations=@('Experimental developer activation; broad compatibility/regression/security/ARM64 testing deferred.','No production admission or public-release claim.','Legacy sourceRole identifier denotes this immutable packaged host snapshot.')}
WriteJson (Join-Path $metadata 'manifest.json') $manifest
Write-Output "Packaged Firefox-extension developer build: $stage"
Write-Output "Payload: $($payload.Count) files. No app launched; broader testing deferred."
