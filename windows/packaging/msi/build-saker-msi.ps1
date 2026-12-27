<# Builds an offline, MSI-owned x64 alpha package. This script never invokes
   InstallProduct/msiexec or the native install/update/profile/launch commands. #>
[CmdletBinding()]
param(
 [Parameter(Mandatory)][string]$StageDirectory,
 [Parameter(Mandatory)][ValidatePattern('^[a-f0-9]{64}$')][string]$ReviewedStageManifestSHA256,
 [Parameter(Mandatory)][string]$NativeToolPath,
 [Parameter(Mandatory)][ValidatePattern('^[a-f0-9]{64}$')][string]$ReviewedNativeToolSHA256,
 [Parameter(Mandatory)][string]$IconPath,
 [Parameter(Mandatory)][string]$OutputDirectory,
 [ValidatePattern('^0\.1\.(0|[1-9][0-9]*)$')][string]$ProductVersion='0.1.0'
)
$ErrorActionPreference='Stop';Set-StrictMode -Version Latest
Import-Module (Join-Path $PSScriptRoot 'MsiAuthor.psm1') -Force
Import-Module (Join-Path $PSScriptRoot 'MsiBrowserHost.psm1') -Force
$upgrade='{9C77B11C-D5A4-46B6-8ED2-DF9AD14EF189}'
$identity='35a5d89ebf62470973fbbda8612a3c2cdb3c4b73c8267cbdb6e91128ca14db23'
$policy='stable-msi-user-namespace-v1';$version=$ProductVersion;$product='Saker '+$version+' Alpha'
$target='C:\Program Files\Saker'
$rendererRuntimePolicy='fixed-sid-runtime-rx-v1'
function Hash([string]$Path){(Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant()}
function Plain([string]$Path){
 $cursor=[IO.Path]::GetFullPath($Path)
 while($cursor){if(Test-Path -LiteralPath $cursor){if((Get-Item -LiteralPath $cursor -Force).Attributes-band[IO.FileAttributes]::ReparsePoint){throw 'Linked packaging path refused'}};$p=[IO.Directory]::GetParent($cursor);$cursor=if($p){$p.FullName}else{$null}}
}
function Relative([string]$Path){if([IO.Path]::IsPathRooted($Path)-or$Path.Contains('\')-or$Path.Contains(':')-or@($Path.Split('/')|Where-Object {$_-in@('','.','..')-or$_.EndsWith('.')-or$_.EndsWith(' ')}).Count){throw 'Noncanonical MSI payload path'};$Path}
function ReadJson([string]$Path){Get-Content -LiteralPath $Path -Raw|ConvertFrom-Json -AsHashtable -Depth 40 -DateKind String}
function Json([string]$Path,$Value){$Value|ConvertTo-Json -Depth 40|Set-Content -LiteralPath $Path -Encoding utf8NoBOM}
function GuidFor([string]$Value,[switch]$LegacyLayout){
 # Component key paths move in0.1.1, requiring new component identities. This
 # layout namespace stays stable for subsequent upgrades in the Saker root.
 $prefix=if($LegacyLayout){'Saker.MSI.Component.v1:'}else{'Saker.MSI.Component.v2.SakerRoot:'}
 $bytes=[Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($prefix+ $Value.ToLowerInvariant()))
 $first=[byte[]]$bytes[0..15];$first[7]=($first[7]-band15)-bor80;$first[8]=($first[8]-band63)-bor128
 '{'+([guid]::new($first)).ToString('D').ToUpperInvariant()+'}'
}
$StageDirectory=[IO.Path]::GetFullPath($StageDirectory);$NativeToolPath=[IO.Path]::GetFullPath($NativeToolPath);$IconPath=[IO.Path]::GetFullPath($IconPath);$OutputDirectory=[IO.Path]::GetFullPath($OutputDirectory)
foreach($path in @($StageDirectory,$NativeToolPath,$IconPath,$OutputDirectory)){Plain $path}
if(Test-Path -LiteralPath $OutputDirectory){throw 'Preserve previous MSI artifacts; select a new output directory'}
$manifestPath=Join-Path $StageDirectory '_evidence/manifest.json'
if((Hash $manifestPath)-cne$ReviewedStageManifestSHA256-or(Hash $NativeToolPath)-cne$ReviewedNativeToolSHA256){throw 'Reviewed stage/native artifact differs'}
$manifest=ReadJson $manifestPath
$browserHost=Assert-SakerMsiStageIdentity $manifest
$osInfo=Get-CimInstance Win32_OperatingSystem
if((Get-PSDrive C).Free-lt3GB-or$osInfo.FreePhysicalMemory*1KB-lt8GB){throw 'MSI packaging requires 3GiB disk and 8GiB RAM before CAB creation'}
[IO.Directory]::CreateDirectory($OutputDirectory)|Out-Null
$generated=Join-Path $OutputDirectory 'generated';[IO.Directory]::CreateDirectory($generated)|Out-Null
# Packaging sources have their own immutable input list: they are intentionally
# outside the already frozen managed application's IDE source snapshot.
$packagingSources=@('build-saker-msi.ps1','MsiAuthor.psm1','MsiBrowserHost.psm1','verify-saker-msi.ps1')|ForEach-Object {
 $path=Join-Path $PSScriptRoot $_
 [ordered]@{Path=('packaging/msi/'+$_);Bytes=(Get-Item -LiteralPath $path).Length;SHA256=Hash $path}
}
Json (Join-Path $OutputDirectory 'packaging-source-inputs.json') @($packagingSources)
$files=[Collections.Generic.Dictionary[string,object]]::new([StringComparer]::OrdinalIgnoreCase)
function AddFile([string]$Relative,[string]$Path,[long]$Bytes,[string]$SHA256){
 [void](Relative $Relative);Plain $Path
 if($Bytes-lt0-or$Bytes-gt268435456-or(Get-Item -LiteralPath $Path).Length-ne$Bytes-or(Hash $Path)-cne$SHA256){throw ('Exact packaging member differs: '+$Relative)}
 if(-not$files.TryAdd($Relative,[pscustomobject]@{Path=$Relative;Source=$Path;Bytes=$Bytes;SHA256=$SHA256})){throw 'Duplicate Windows packaging member'}
}
$metadata=[ordered]@{'manifest.json'=$null;'payload.json'='PayloadSHA256';'native-creator-first-runtime-test.json'='TestAdmissionSHA256';'prebuild-source.json'='SourceManifestSHA256';'creator-build-manifest.json'='EngineManifestSHA256';'native-adapter-build.json'='NativeAdapterBuildReceiptSHA256';'ide-build-evidence.txt'='BuildEvidenceSHA256'}
foreach($name in $metadata.Keys){$path=Join-Path $StageDirectory ('_evidence/'+$name);$sha=Hash $path;if($null-ne$metadata[$name]-and$sha-cne$manifest[$metadata[$name]]){throw 'Stage evidence binding differs'};AddFile ('_evidence/'+$name) $path (Get-Item -LiteralPath $path).Length $sha}
$payload=ReadJson (Join-Path $StageDirectory '_evidence/payload.json')
if($payload.Count-ne$manifest.PayloadFiles){throw 'Stage payload count differs'}
[long]$payloadBytes=0
foreach($row in $payload){if($row.Path.StartsWith('_evidence/',[StringComparison]::OrdinalIgnoreCase)-or$row.Path.StartsWith('_development/',[StringComparison]::OrdinalIgnoreCase)-or$row.Path.Equals('Saker.exe',[StringComparison]::OrdinalIgnoreCase)){throw 'Reserved package payload path'};AddFile $row.Path (Join-Path $StageDirectory $row.Path) $row.Bytes $row.SHA256;$payloadBytes+=$row.Bytes}
if($payloadBytes-ne$manifest.PayloadBytes){throw 'Stage payload length differs'}
Assert-SakerMsiHostPayload $browserHost @($files.Values) $manifest.HostSHA256 $manifest.AdapterSHA256
$snapshot=ReadJson (Join-Path $StageDirectory '_evidence/prebuild-source.json')
if($snapshot.Files.Count-ne$manifest.SourceCopies){throw 'Frozen source count differs'}
Assert-SakerMsiHostSources $browserHost @($snapshot.Files)
foreach($row in $snapshot.Files){AddFile ('_evidence/source/'+$row.Path) (Join-Path $StageDirectory ('_evidence/source/'+$row.Path)) $row.Bytes $row.SHA256}
$admission=ReadJson (Join-Path $StageDirectory '_evidence/native-creator-first-runtime-test.json')
$admission.runtimeDirectory=$target+'\engine';$admission.hostBinaryPath=Join-Path $target $browserHost.AssemblyFile;$admission.adapterBinaryPath=$target+'\FluentExtensionAdapter.dll';$admission.hostSourceRoot=$target+'\_evidence\source'
$admissionPath=Join-Path $generated 'relocated-test-admission.json';Json $admissionPath $admission
AddFile '_development/relocated-test-admission.json' $admissionPath (Get-Item $admissionPath).Length (Hash $admissionPath)
AddFile '_development/WebKitDevelopment.exe' $NativeToolPath (Get-Item $NativeToolPath).Length $ReviewedNativeToolSHA256
AddFile 'Saker.exe' $NativeToolPath (Get-Item $NativeToolPath).Length $ReviewedNativeToolSHA256
$copies=@($files.Values|Sort-Object Path|ForEach-Object {[ordered]@{Path=$_.Path;Bytes=$_.Bytes;SHA256=$_.SHA256}})
$receipt=[ordered]@{Kind='protected-per-machine-development-install';Version=4;RendererRuntimeAccessPolicy=$rendererRuntimePolicy;InstallerKind='windows-installer';MSIUpgradeCode=$upgrade;ProfilePolicy=$policy;ReviewedStageManifestSHA256=$ReviewedStageManifestSHA256;ProfileManifestSHA256=$identity;InstallDirectoryIdentity=$identity;TargetDirectory=$target;OriginalMetadataPreserved=$true;DeveloperAdmissionOnly=$true;ProductionAdmissionCreated=$false;EligibleBrowserVerified=$false;PairingVerified=$false;ProviderExecuted=$false;LauncherSHA256=$ReviewedNativeToolSHA256;CopiedFiles=$copies}
$receiptPath=Join-Path $generated 'install-receipt.json';Json $receiptPath $receipt
AddFile '_development/install-receipt.json' $receiptPath (Get-Item $receiptPath).Length (Hash $receiptPath)
$orderedFiles=@($files.Values|Sort-Object Path)
Json (Join-Path $OutputDirectory 'packaged-files.json') $orderedFiles
$recipeHash=Hash (Join-Path $OutputDirectory 'packaging-source-inputs.json')
$productCode=GuidFor ('product/'+$version+'/'+$ReviewedStageManifestSHA256+'/'+$ReviewedNativeToolSHA256);$packageCode=GuidFor ('package/'+$version+'/'+$ReviewedStageManifestSHA256+'/'+$ReviewedNativeToolSHA256+'/recipe/'+$recipeHash)
$msi=Join-Path $OutputDirectory ('Saker-'+$version+'-Alpha-x64.msi');$context=Open-MsiAuthorDatabase $msi
Initialize-MsiAuthorSchema $context
$properties=[ordered]@{ProductName=$product;ProductVersion=$version;ProductLanguage='1033';Manufacturer='Saker';ProductCode=$productCode;UpgradeCode=$upgrade;ALLUSERS='1';INSTALLLEVEL='1';ARPNOMODIFY='1';ARPNOREPAIR='1';ARPPRODUCTICON='SakerIcon';SAKER_EXPLICIT_RELEASE_REVERT='0';ARPCOMMENTS=($product+'. x64 payload; Windows 11 on ARM uses x64 emulation. Profiles are preserved on uninstall.');SecureCustomProperties='SAKER_OLDER_PRODUCTS;WIX_DOWNGRADE_DETECTED;SAKER_NEWER_PRODUCTS;SAKER_EXPLICIT_RELEASE_REVERT;SAKER_MSI_OWNED;SAKER_MSI_ROOT;SAKER_EXISTING_RECEIPT;SAKER_EXISTING_DIRECTORY;SAKER_OS_BUILD'}
foreach($name in $properties.Keys){Add-MsiAuthorRow $context 'Property' @($name,$properties[$name])}
Add-MsiAuthorRow $context 'Directory' @('TARGETDIR',$null,'SourceDir')
Add-MsiAuthorRow $context 'Directory' @('ProgramFiles64Folder','TARGETDIR','.')
Add-MsiAuthorRow $context 'Directory' @('INSTALLDIR','ProgramFiles64Folder','Saker')
Add-MsiAuthorRow $context 'Directory' @('ProgramMenuFolder','TARGETDIR','.')
Add-MsiAuthorRow $context 'Directory' @('SakerProgramMenu','ProgramMenuFolder','Saker')
Add-MsiAuthorRow $context 'Directory' @('DesktopFolder','TARGETDIR','.')
Add-MsiAuthorRow $context 'Feature' @('Main',$null,'Saker',($product+' browser'),1,1,'INSTALLDIR',0)
$componentGroups=[pscustomobject]@{Count=0;Names=[Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)}
function LinkComponent([string]$Component){
 $group='Payload'+([int][Math]::Floor($componentGroups.Count/1000)+1).ToString('D3')
 if($componentGroups.Names.Add($group)){Add-MsiAuthorRow $context 'Feature' @($group,'Main',$null,$null,0,1,$null,0)}
 Add-MsiAuthorRow $context 'FeatureComponents' @($group,$Component);$componentGroups.Count++
}
$directoryIds=@{''='INSTALLDIR'}
$directoryNames=[Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase);[void]$directoryNames.Add('')
foreach($file in $orderedFiles){$directory=[IO.Path]::GetDirectoryName($file.Path.Replace('/','\')).Replace('\','/');while($directory){[void]$directoryNames.Add($directory);$directory=[IO.Path]::GetDirectoryName($directory.Replace('/','\')).Replace('\','/')}}
$directoryIndex=0
foreach($directory in @($directoryNames|Where-Object {$_-ne''}|Sort-Object {($_.Split('/')).Count}, {$_})){
 ++$directoryIndex;$id='D'+$directoryIndex.ToString('D6');$directoryIds[$directory]=$id
 $parent=if($directory.Contains('/')){$directory.Substring(0,$directory.LastIndexOf('/'))}else{''}
 $name=$directory.Substring($directory.LastIndexOf('/')+1)
 Add-MsiAuthorRow $context 'Directory' @($id,$directoryIds[$parent],('D'+$directoryIndex.ToString('D7')+'|'+$name))
}
foreach($directory in @($directoryIds.Keys|Sort-Object)){
 $id=$directoryIds[$directory];$component='C_D_'+$id
 Add-MsiAuthorRow $context 'Component' @($component,(GuidFor ('directory/'+$directory)),$id,256,$null,$null)
 LinkComponent $component
 Add-MsiAuthorRow $context 'CreateFolder' @($id,$component)
 Add-MsiAuthorRow $context 'MsiLockPermissionsEx' @(('P_D_'+$id),$id,'CreateFolder',(Get-SakerProtectedObjectSecurityDescriptor $directory $true $true),$null)
}
$ddf=New-Object Collections.Generic.List[string]
foreach($line in @('.OPTION EXPLICIT','.Set Cabinet=ON','.Set Compress=ON','.Set CompressionType=LZX','.Set CompressionMemory=21','.Set CabinetNameTemplate=payload.cab',('.Set DiskDirectoryTemplate="'+$OutputDirectory+'"'),('.Set RptFileName="'+(Join-Path $OutputDirectory 'cabinet.rpt')+'"'),('.Set InfFileName="'+(Join-Path $OutputDirectory 'cabinet.inf')+'"'),'.Set MaxDiskSize=0','.Set MaxCabinetSize=0')){$ddf.Add($line)}
$index=0;$wrapperId=$null;$fileRows=[Collections.Generic.List[object]]::new()
foreach($file in $orderedFiles){
 ++$index;$fileId='F'+$index.ToString('D6');$component='C_'+$fileId
 $directory=[IO.Path]::GetDirectoryName($file.Path.Replace('/','\')).Replace('\','/');$name=[IO.Path]::GetFileName($file.Path)
 Add-MsiAuthorRow $context 'Component' @($component,(GuidFor ('file/'+$file.Path)),$directoryIds[$directory],256,$null,$fileId)
 LinkComponent $component
 # Use actual PE versions when present and MSI hashes for unversioned files.
 # Major upgrades remove the old product inside the install transaction.
 # Ask for every file: .mui files have versions too. If the table leaves one out, Windows Installer
 # takes the installed file for a newer one, skips it and then removes it with the old product.
 $fileVersion=$context.Installer.FileVersion($file.Source,0);$fileLanguage=$context.Installer.FileVersion($file.Source,1)
 if([string]::IsNullOrEmpty($fileVersion)){$fileVersion=$null};if([string]::IsNullOrEmpty($fileLanguage)){$fileLanguage=$null}
 Add-MsiAuthorRow $context 'File' @($fileId,$component,('F'+$index.ToString('D7')+'|'+$name),[int]$file.Bytes,$fileVersion,$fileLanguage,512,$index)
 Add-MsiAuthorRow $context 'MsiLockPermissionsEx' @(('P_'+$fileId),$fileId,'File',(Get-SakerProtectedObjectSecurityDescriptor $file.Path $false $true),$null)
 if($null-eq$fileVersion){
  $hashRecord=$context.Installer.FileHash($file.Source,0)
  Add-MsiAuthorRow $context 'MsiFileHash' @($fileId,0,[int]$hashRecord.IntegerData(1),[int]$hashRecord.IntegerData(2),[int]$hashRecord.IntegerData(3),[int]$hashRecord.IntegerData(4))
  [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($hashRecord)
 }
 $ddf.Add('"'+$file.Source+'" '+$fileId)
 $fileRows.Add([ordered]@{FileId=$fileId;Path=$file.Path;SHA256=$file.SHA256;Bytes=$file.Bytes})
 if($file.Path-ceq'Saker.exe'){$wrapperId=$fileId}
}
if($null-eq$wrapperId){throw 'Native wrapper is absent'}
Add-MsiAuthorRow $context 'Media' @(1,$index,$null,'#payload.cab',$null,$null)
# Registry owner/shortcut resources stay at their original locations, so this
# component retains its original GUID. The new root marker is a separate component.
Add-MsiAuthorRow $context 'Component' @('C_Shortcuts',(GuidFor 'shortcuts' -LegacyLayout),'SakerProgramMenu',260,$null,'R_UpgradeCode')
LinkComponent 'C_Shortcuts'
Add-MsiAuthorRow $context 'Registry' @('R_UpgradeCode',2,'Software\Saker\Installer\x64','UpgradeCode',$upgrade,'C_Shortcuts')
Add-MsiAuthorRow $context 'Component' @('C_InstallDirectory',(GuidFor 'installer-root-registry'),'INSTALLDIR',260,$null,'R_InstallDirectory')
LinkComponent 'C_InstallDirectory'
Add-MsiAuthorRow $context 'Registry' @('R_InstallDirectory',2,'Software\Saker\Installer\x64','InstallDirectory',$target,'C_InstallDirectory')
Add-MsiAuthorRow $context 'RemoveFile' @('RemoveSakerMenu','C_Shortcuts',$null,'SakerProgramMenu',2)
foreach($location in @('SakerProgramMenu','DesktopFolder')){Add-MsiAuthorRow $context 'Shortcut' @(('Shortcut_'+$location),$location,'Saker','C_Shortcuts',('[#'+$wrapperId+']'),('--launch-current '+$identity),$product,$null,'SakerIcon',0,1,'INSTALLDIR',$null,$null,$null,$null)}
Add-MsiAuthorRow $context 'Upgrade' @($upgrade,$null,$version,$null,513,$null,'SAKER_OLDER_PRODUCTS')
# Native MSI authoring uses the conventional WiX detection property name.
# OnlyDetect never removes a product. The separate newer removal range is
# reachable only after the strict consent LaunchCondition and action condition.
# No executable/custom action or pre-transaction uninstall implements reversion.
Add-MsiAuthorRow $context 'Upgrade' @($upgrade,$version,$null,$null,2,$null,'WIX_DOWNGRADE_DETECTED')
Add-MsiAuthorRow $context 'Upgrade' @($upgrade,$version,$null,$null,1,$null,'SAKER_NEWER_PRODUCTS')
Add-MsiAuthorRow $context 'RegLocator' @('MsiOwner',2,'Software\Saker\Installer\x64','UpgradeCode',18)
Add-MsiAuthorRow $context 'AppSearch' @('SAKER_MSI_OWNED','MsiOwner')
Add-MsiAuthorRow $context 'RegLocator' @('MsiRoot',2,'Software\Saker\Installer\x64','InstallDirectory',18)
Add-MsiAuthorRow $context 'AppSearch' @('SAKER_MSI_ROOT','MsiRoot')
Add-MsiAuthorRow $context 'DrLocator' @('ReceiptSearch',$null,($target+'\_development'),0)
Add-MsiAuthorRow $context 'Signature' @('ReceiptSearch','install-receipt.json',$null,$null,$null,$null,$null,$null,$null)
Add-MsiAuthorRow $context 'AppSearch' @('SAKER_EXISTING_RECEIPT','ReceiptSearch')
Add-MsiAuthorRow $context 'DrLocator' @('DirectorySearch',$null,$target,0)
Add-MsiAuthorRow $context 'AppSearch' @('SAKER_EXISTING_DIRECTORY','DirectorySearch')
# Real msiexec deliberately exposes compatibility-shimmed VersionNT/WindowsBuild
# (603/9600 on this actual Win11 host). Native 64-bit AppSearch reads the actual
# installed OS build without a custom action or reducing the Win11 requirement.
Add-MsiAuthorRow $context 'RegLocator' @('WindowsBuildNumber64',2,'SOFTWARE\Microsoft\Windows NT\CurrentVersion','CurrentBuildNumber',18)
Add-MsiAuthorRow $context 'AppSearch' @('SAKER_OS_BUILD','WindowsBuildNumber64')
Add-MsiAuthorRow $context 'LaunchCondition' @('VersionNT64 AND SAKER_OS_BUILD >= 22000','Saker requires Windows 11. Windows 11 on ARM runs this x64 alpha through emulation.')
Add-MsiAuthorRow $context 'LaunchCondition' @(('INSTALLDIR ~= "'+$target+'\"'),'The protected alpha installation directory cannot be changed.')
$revertLaunchCondition='NOT WIX_DOWNGRADE_DETECTED OR SAKER_EXPLICIT_RELEASE_REVERT = "1"'
Add-MsiAuthorRow $context 'LaunchCondition' @($revertLaunchCondition,'A newer Saker version is installed. Use Saker''s explicit Return to Release workflow to back up and select a compatible profile before returning.')
# The old alpha registry owner could refer to a DIFFERENT physical root. Require
# the branded root marker too, so that unrelated Saker contents are preserved.
Add-MsiAuthorRow $context 'LaunchCondition' @(('Installed OR NOT SAKER_EXISTING_DIRECTORY OR (SAKER_MSI_OWNED = "'+$upgrade+'" AND SAKER_MSI_ROOT ~= "'+$target+'")'),'The Saker directory already exists and is not owned by this MSI. It was preserved. Use the existing installation updater.')
$revertRemovalCondition='SAKER_OLDER_PRODUCTS OR (SAKER_EXPLICIT_RELEASE_REVERT = "1" AND WIX_DOWNGRADE_DETECTED AND SAKER_NEWER_PRODUCTS)'
$sequence=@(@('FindRelatedProducts',$null,25),@('AppSearch',$null,50),@('ValidateProductID',$null,700),@('CostInitialize',$null,800),@('FileCost',$null,900),@('CostFinalize',$null,1000),@('LaunchConditions',$null,1100),@('MigrateFeatureStates',$null,1200),@('InstallValidate',$null,1400),@('InstallInitialize',$null,1500),@('RemoveExistingProducts',$revertRemovalCondition,1501),@('ProcessComponents',$null,1600),@('UnpublishFeatures',$null,1800),@('RemoveRegistryValues',$null,2600),@('RemoveShortcuts',$null,3200),@('RemoveFiles',$null,3500),@('RemoveFolders',$null,3600),@('CreateFolders',$null,3700),@('InstallFiles',$null,4000),@('CreateShortcuts',$null,4500),@('WriteRegistryValues',$null,5000),@('RegisterUser',$null,6000),@('RegisterProduct',$null,6100),@('PublishFeatures',$null,6300),@('PublishProduct',$null,6400),@('InstallFinalize',$null,6600))
foreach($row in $sequence){Add-MsiAuthorRow $context 'InstallExecuteSequence' $row}
Add-MsiAuthorUI $context
Invoke-MsiAuthorSql $context 'UPDATE `InstallUISequence` SET `Sequence`=1100 WHERE `Action`=''LaunchConditions'''
Add-MsiAuthorStream $context 'Icon' 'SakerIcon' $IconPath
Set-MsiAuthorSummary $context $packageCode $product
$context.Database.Commit()
$ddfPath=Join-Path $OutputDirectory 'payload.ddf';[IO.File]::WriteAllLines($ddfPath,$ddf,[Text.Encoding]::ASCII)
$cabProcess=Start-Process -FilePath (Join-Path $env:SystemRoot 'System32/makecab.exe') -ArgumentList @('/F',('"'+$ddfPath+'"')) -WindowStyle Hidden -PassThru -RedirectStandardOutput (Join-Path $OutputDirectory 'cab.stdout.log') -RedirectStandardError (Join-Path $OutputDirectory 'cab.stderr.log')
$cabProcess.PriorityClass='BelowNormal';$cabProcess.WaitForExit()
if($cabProcess.ExitCode-ne0){throw 'CAB build failed; partial artifacts retained'}
if((Get-PSDrive C).Free-lt2GB){throw 'Post-CAB resource floor failed; partial artifacts retained'}
Add-MsiAuthorStream $context '_Streams' 'payload.cab' (Join-Path $OutputDirectory 'payload.cab')
$context.Database.Commit()
[void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($context.Database)
[void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($context.Installer)
Json (Join-Path $OutputDirectory 'cabinet-members.json') $fileRows
Json (Join-Path $OutputDirectory 'build-result.json') ([ordered]@{Kind='built-genuine-MSI-owned-Saker-x64-alpha';ProductName=$product;ProductVersion=$version;ProductCode=$productCode;PackageCode=$packageCode;UpgradeCode=$upgrade;InstallDirectoryIdentity=$identity;ProfileManifestSHA256=$identity;TargetDirectory=$target;MSI=$msi;MSISHA256=Hash $msi;MSIBytes=(Get-Item $msi).Length;Template='x64;1033';DatabaseSchema=500;StageSHA256=$ReviewedStageManifestSHA256;SourceManifestSHA256=$manifest.SourceManifestSHA256;SourceCopies=$manifest.SourceCopies;EntryPoint=$browserHost.EntryPoint;HostAssembly=$browserHost.AssemblyFile;EntryPointSHA256=$files[$browserHost.EntryPoint].SHA256;ManagedHostSHA256=$manifest.HostSHA256;LauncherSHA256=$ReviewedNativeToolSHA256;IconSHA256=Hash $IconPath;IconBytes=(Get-Item -LiteralPath $IconPath).Length;PackagingSourceManifestSHA256=Hash (Join-Path $OutputDirectory 'packaging-source-inputs.json');ReceiptVersion=4;RendererRuntimeAccessPolicy=$rendererRuntimePolicy;ReceiptSHA256=Hash $receiptPath;FileComponents=$orderedFiles.Count;ProtectedDirectories=$directoryIds.Count;NativeMSILockPermissionsEx=$true;InstallerCustomActions=0;EmbeddedCAB=$true;ProfileDataPackagedOrRemoved=$false;ActualInstalled=$false;ActualIDEOrRuntimeClaimCreated=$false;NativeARM64Claim=$false;RecordedUTC=[DateTime]::UtcNow.ToString('o')})
Get-Content -LiteralPath (Join-Path $OutputDirectory 'build-result.json')
