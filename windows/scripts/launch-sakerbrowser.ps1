<# Launches only a pinned experimental developer bundle with a child-only opt-in.
   Never mutates a normal profile or the parent environment. #>
[CmdletBinding()]
param(
    [ValidatePattern('^[A-Za-z0-9][A-Za-z0-9._-]*$')][string]$StageName='sakerbrowser-x64-dev-r1',
    [string]$SourceRoot,
    [Parameter(Mandatory)][ValidatePattern('^[a-f0-9]{64}$')][string]$ReviewedStageManifestSHA256,
    [Parameter(Mandatory)][ValidatePattern('^[a-z0-9-]+$')][string]$RunName,
    [ValidatePattern('^[a-z0-9-]+$')][string]$ProfileName='real-addons-r1',
    [switch]$ReuseOwnedProfile,
    [ValidatePattern('\A[a-f0-9]{32}\z')][string]$EnableReviewedExtension,
    [string]$Url
)
$ErrorActionPreference='Stop';Set-StrictMode -Version Latest
$root=if($SourceRoot){if(-not[IO.Path]::IsPathFullyQualified($SourceRoot)){throw 'Absolute source root required'};[IO.Path]::GetFullPath($SourceRoot)}else{[IO.Path]::GetFullPath((Split-Path $PSScriptRoot -Parent))}
function Hash([string]$path){(Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant()}
function Json([string]$path){Get-Content -LiteralPath $path -Raw|ConvertFrom-Json -Depth 40 -DateKind String}
function Plain([string]$path){$cursor=[IO.Path]::GetFullPath($path);while($cursor){if(Test-Path -LiteralPath $cursor){if((Get-Item -LiteralPath $cursor -Force).Attributes-band[IO.FileAttributes]::ReparsePoint){throw 'Reparse path refused'}};$parent=[IO.Directory]::GetParent($cursor);$cursor=if($parent){$parent.FullName}else{$null}}}
if($StageName.Contains('..')){throw 'Use a simple stage name'}
if($EnableReviewedExtension-and-not$ReuseOwnedProfile){throw 'Reviewed startup activation requires explicit owned-profile reuse'}
$stage=Join-Path $root ('artifacts/staged/'+$StageName);Plain $stage
$metadata=Join-Path $stage '_evidence';$manifestPath=Join-Path $metadata 'manifest.json'
if((Hash $manifestPath)-cne$ReviewedStageManifestSHA256){throw 'Exact reviewed developer bundle required'}
$manifest=Json $manifestPath
if($manifest.Kind-cne'compiled-firefox-extensions-developer'-or$manifest.EntryPoint-cne'SakerBrowser.exe'-or$manifest.Architecture-cne'x64'-or$manifest.ProductionAdmissionCreated-ne$false-or(Hash $PSCommandPath)-cne$manifest.LaunchScriptSHA256){throw 'Developer launcher authority differs'}
foreach($name in @('runtimeTested','initialStaticPreparation','nativeGenerationDispatch','retirementBarrier')){if($manifest.AllRuntimeEvidence.$name-isnot[bool]-or$manifest.AllRuntimeEvidence.$name){throw 'Broad runtime flags must remain false'}}
$payloadPath=Join-Path $metadata 'payload.json';$admissionPath=Join-Path $metadata 'native-creator-first-runtime-test.json'
if((Hash $payloadPath)-cne$manifest.PayloadSHA256-or(Hash $admissionPath)-cne$manifest.TestAdmissionSHA256){throw 'Packaged authority changed'}
foreach($file in (Json $payloadPath)){
    if([IO.Path]::IsPathRooted($file.Path)-or$file.Path.Contains('\')-or$file.Path.Contains(':')-or@($file.Path.Split('/')|Where-Object {$_-in@('','.','..')}).Count){throw 'Invalid payload path'}
    $path=Join-Path $stage $file.Path;Plain $path;if((Get-Item -LiteralPath $path).Length-ne$file.Bytes-or(Hash $path)-cne$file.SHA256){throw "Payload changed: $($file.Path)"}
}
if($manifest.ProfileNamespace-cne'artifacts/profiles/firefox-compatibility-v1-20261105'){throw 'Wrong developer profile namespace'}
$profile=Join-Path $root ($manifest.ProfileNamespace+'/'+$ProfileName);Plain $profile;$ownerPath=Join-Path $profile 'firefox-dev-profile-owner.json'
if(Test-Path -LiteralPath $profile){
    if(-not$ReuseOwnedProfile){throw 'Existing profile requires explicit owned reuse'};$owner=Json $ownerPath
    if($owner.Kind-cne'owned-firefox-developer-profile'-or$owner.Profile-ine$profile){throw 'Profile ownership differs'}
}else{
    if($ReuseOwnedProfile){throw 'Requested profile does not exist'};[IO.Directory]::CreateDirectory($profile)|Out-Null
    @{Kind='owned-firefox-developer-profile';Profile=$profile;CreatedForStage=$ReviewedStageManifestSHA256}|ConvertTo-Json|Set-Content -LiteralPath $ownerPath -Encoding utf8NoBOM
}
$receipt=Join-Path $metadata ('launches/'+$RunName+'.json');if(Test-Path -LiteralPath $receipt){throw 'Preserve the prior launch record; choose another run name'}
if($Url){$uri=$null;if(-not[Uri]::TryCreate($Url,[UriKind]::Absolute,[ref]$uri)-or$uri.Scheme-notin@('http','https','file','about')-or$uri.UserInfo){throw 'Use an ordinary absolute URL without credentials'}}
$psi=[Diagnostics.ProcessStartInfo]::new();$psi.FileName=Join-Path $stage 'SakerBrowser.exe';$psi.WorkingDirectory=$stage;$psi.UseShellExecute=$false;$psi.CreateNoWindow=$true
foreach($key in @($psi.Environment.Keys)){if($key.StartsWith('WEBKIT_',[StringComparison]::OrdinalIgnoreCase)){$null=$psi.Environment.Remove($key)}}
$psi.Environment['WEBKIT_NATIVE_CREATOR_TEST_OPT_IN']='I_ACCEPT_UNPROVEN_CREATOR_V2';$psi.Environment['WEBKIT_NATIVE_CREATOR_TEST_ADMISSION']=$admissionPath
$psi.ArgumentList.Add('--profile-directory='+$profile);if($Url){$psi.ArgumentList.Add($Url)}
if($EnableReviewedExtension){$psi.ArgumentList.Add('--enable-reviewed-extension='+$EnableReviewedExtension)}
$process=[Diagnostics.Process]::Start($psi)
[IO.Directory]::CreateDirectory((Split-Path $receipt -Parent))|Out-Null
@{Kind='owned-firefox-developer-launch';PID=$process.Id;StartUtc=$process.StartTime.ToUniversalTime().ToString('o');Executable=$psi.FileName;Profile=$profile;StageManifestSHA256=$ReviewedStageManifestSHA256;AdmissionSHA256=(Hash $admissionPath);ChildOnlyOptIn=$true;ParentEnvironmentChanged=$false;RuntimeTested=$false;ReviewedStartupActivationRequested=[bool]$EnableReviewedExtension;ReviewedStartupExtensionId=$EnableReviewedExtension;StartupActivationOutcome='not-observed-by-launcher'}|ConvertTo-Json|Set-Content -LiteralPath $receipt -Encoding utf8NoBOM
Get-Content -LiteralPath $receipt
