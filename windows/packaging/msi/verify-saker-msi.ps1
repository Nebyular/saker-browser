<# Read-only database/stream checks plus extraction of our own CAB into a new
   evidence folder. No installation, registry change, Session.DoAction or GUI. #>
[CmdletBinding()]
param([Parameter(Mandatory)][string]$ArtifactDirectory,[Parameter(Mandatory)][string]$EvidenceDirectory,[switch]$CompressCabinetMembers)
$ErrorActionPreference='Stop';Set-StrictMode -Version Latest
Import-Module (Join-Path $PSScriptRoot 'MsiAuthor.psm1') -Force
Import-Module (Join-Path $PSScriptRoot 'MsiBrowserHost.psm1') -Force
$ArtifactDirectory=[IO.Path]::GetFullPath($ArtifactDirectory);$EvidenceDirectory=[IO.Path]::GetFullPath($EvidenceDirectory)
if(Test-Path -LiteralPath $EvidenceDirectory){throw 'Preserve existing verification evidence'}
$facts=Get-Content -LiteralPath (Join-Path $ArtifactDirectory 'build-result.json') -Raw|ConvertFrom-Json
$runtimePolicy=$false
if($facts.PSObject.Properties.Name-contains'RendererRuntimeAccessPolicy'){
 if($facts.RendererRuntimeAccessPolicy-cne'fixed-sid-runtime-rx-v1'){throw 'Unknown MSI runtime access policy'}
 $runtimePolicy=$true
}
$members=@(Get-Content -LiteralPath (Join-Path $ArtifactDirectory 'cabinet-members.json') -Raw|ConvertFrom-Json)
$msi=Join-Path $ArtifactDirectory ('Saker-'+$facts.ProductVersion+'-Alpha-x64.msi')
function Hash([string]$Path){(Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant()}
if((Hash $msi)-cne$facts.MSISHA256){throw 'MSI bytes differ'}
if((Get-PSDrive C).Free-lt3GB){throw 'CAB verification requires 3GiB free disk'}
[IO.Directory]::CreateDirectory($EvidenceDirectory)|Out-Null
$installer=New-Object -ComObject WindowsInstaller.Installer;$db=$installer.OpenDatabase($msi,0)
function Rows([string]$Sql,[int]$Width){
 $view=$db.OpenView($Sql);[void]$view.Execute();$result=[Collections.Generic.List[object]]::new()
 try{while($record=$view.Fetch()){$values=for($index=1;$index-le$Width;++$index){$record.StringData($index)};$result.Add([object[]]$values);[void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($record)}}
 finally{[void]$view.Close();[void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($view)}
 $result.ToArray()
}
$propertyRows=@(Rows 'SELECT `Property`,`Value` FROM `Property`' 2);$properties=@{};foreach($row in $propertyRows){$properties[$row[0]]=$row[1]}
if($facts.ProductVersion-cnotmatch'^0\.1\.(0|[1-9][0-9]*)$'-or$properties.ProductName-cne('Saker '+$facts.ProductVersion+' Alpha')-or$properties.ProductVersion-cne$facts.ProductVersion-or$properties.ALLUSERS-cne'1'-or$facts.TargetDirectory-cne'C:\Program Files\Saker'){throw 'MSI product identity differs'}
$fileRows=@(Rows 'SELECT `File`,`Component_`,`FileName`,`FileSize`,`Sequence` FROM `File`' 5)
$componentRows=@(Rows 'SELECT `Component`,`Directory_`,`Attributes`,`KeyPath` FROM `Component`' 4)
$links=@(Rows 'SELECT `Feature_`,`Component_` FROM `FeatureComponents`' 2)
$permissions=@(Rows 'SELECT `LockObject`,`Table`,`SDDLText` FROM `MsiLockPermissionsEx`' 3)
$createFolders=@(Rows 'SELECT `Directory_`,`Component_` FROM `CreateFolder`' 2)
$directoryRows=@(Rows 'SELECT `Directory`,`Directory_Parent`,`DefaultDir` FROM `Directory`' 3)
$customActions=@(Rows 'SELECT `Name` FROM `_Tables` WHERE `Name`=''CustomAction''' 1)
if($fileRows.Count-ne$facts.FileComponents-or$members.Count-ne$fileRows.Count-or$componentRows.Count-ne($fileRows.Count+$createFolders.Count+2)-or$customActions.Count-ne0){throw 'MSI-owned closure/component/custom-action count differs'}
$membersById=@{};foreach($member in $members){if($membersById.ContainsKey($member.FileId)){throw 'Duplicate CAB member identifier'};$membersById[$member.FileId]=$member}
$entry=@($members|Where-Object Path -CEQ 'Saker.exe');$compat=@($members|Where-Object Path -CEQ '_development/WebKitDevelopment.exe')
if($entry.Count-ne1-or$compat.Count-ne1-or$entry[0].SHA256-cne$facts.LauncherSHA256-or$compat[0].SHA256-cne$facts.LauncherSHA256){throw 'Canonical Saker entry and compatibility wrapper must match the reviewed native artifact'}
$shortcuts=@(Rows 'SELECT `Target`,`Arguments` FROM `Shortcut`' 2)
if($shortcuts.Count-ne2-or@($shortcuts|Where-Object {$_[0]-cne('[#'+$entry[0].FileId+']')-or$_[1]-cne('--launch-current '+$facts.InstallDirectoryIdentity)}).Count){throw 'Shortcuts must use the canonical root Saker.exe entry'}
foreach($row in $fileRows){if(-not$membersById.ContainsKey($row[0])-or[int64]$row[3]-ne$membersById[$row[0]].Bytes){throw 'CAB/member File-table binding differs'}}
if($permissions.Count-ne($fileRows.Count+$createFolders.Count)){throw 'MSI protected-object permission coverage differs'}
Assert-SakerMsiPayloadSecurity $members $fileRows $componentRows $directoryRows $createFolders $permissions $runtimePolicy
if(@($links|Group-Object {$_.GetValue(0)}|Where-Object Count -gt 1600).Count){throw 'MSI feature exceeds the Windows Installer component limit'}
if(@($componentRows|Where-Object {([int]$_.GetValue(2)-band256)-ne256}).Count){throw 'MSI 64-bit component flag missing'}
$sequence=@(Rows 'SELECT `Action`,`Sequence` FROM `InstallExecuteSequence`' 2);$sequenceMap=@{};foreach($row in $sequence){$sequenceMap[$row[0]]=[int]$row[1]}
if($sequenceMap.RemoveExistingProducts-le$sequenceMap.InstallInitialize-or$sequenceMap.RemoveExistingProducts-ge$sequenceMap.InstallFiles){throw 'Major-upgrade removal is not inside the transaction before files'}
# Verify real table rows independently of the builder. Public consent is an
# explicit administrator choice, not a secret or a substitute for the helper's
# signed channel/profile checks. A default/maintenance path cannot bypass it.
$executePolicyRows=@(Rows 'SELECT `Action`,`Sequence` FROM `InstallExecuteSequence`' 2);$executePolicy=@{};foreach($row in $executePolicyRows){$executePolicy[$row[0]]=[int]$row[1]}
$uiPolicyRows=@(Rows 'SELECT `Action`,`Sequence` FROM `InstallUISequence`' 2);$uiPolicy=@{};foreach($row in $uiPolicyRows){$uiPolicy[$row[0]]=[int]$row[1]}
foreach($map in @($executePolicy,$uiPolicy)){if(-not$map.ContainsKey('FindRelatedProducts')-or-not$map.ContainsKey('LaunchConditions')-or$map.FindRelatedProducts-ge$map.LaunchConditions){throw 'Newer-product detection must precede consent LaunchConditions in UI and execute sequences'}}
if($executePolicy.LaunchConditions-ge$executePolicy.InstallInitialize){throw 'Downgrade consent must be checked before the installation transaction'}
$revertLaunchCondition='NOT WIX_DOWNGRADE_DETECTED OR SAKER_EXPLICIT_RELEASE_REVERT = "1"'
$revertRemovalCondition='SAKER_OLDER_PRODUCTS OR (SAKER_EXPLICIT_RELEASE_REVERT = "1" AND WIX_DOWNGRADE_DETECTED AND SAKER_NEWER_PRODUCTS)'
if(-not$properties.ContainsKey('SAKER_EXPLICIT_RELEASE_REVERT')-or$properties.SAKER_EXPLICIT_RELEASE_REVERT-cne'0'){throw 'MSI explicit Release return must default to zero'}
$secure=@($properties.SecureCustomProperties.Split(';'))
foreach($name in @('SAKER_OLDER_PRODUCTS','WIX_DOWNGRADE_DETECTED','SAKER_NEWER_PRODUCTS','SAKER_EXPLICIT_RELEASE_REVERT')){if(@($secure|Where-Object {$_-ceq$name}).Count-ne1){throw 'MSI upgrade/consent property must reach the elevated server exactly once'}}
$upgrades=@(Rows 'SELECT `UpgradeCode`,`VersionMin`,`VersionMax`,`Language`,`Attributes`,`Remove`,`ActionProperty` FROM `Upgrade`' 7)
$upgradeByName=@{};foreach($row in $upgrades){if($upgradeByName.ContainsKey($row[6])){throw 'Duplicate upgrade action property'};$upgradeByName[$row[6]]=$row}
if($upgrades.Count-ne3){throw 'Exact older/newer detect/newer removal ranges required'}
foreach($name in @('SAKER_OLDER_PRODUCTS','WIX_DOWNGRADE_DETECTED','SAKER_NEWER_PRODUCTS')){
 if(-not$upgradeByName.ContainsKey($name)){throw 'MSI upgrade range missing'};$row=$upgradeByName[$name];$older=$name-ceq'SAKER_OLDER_PRODUCTS'
 $flags=if($older){513}elseif($name-ceq'WIX_DOWNGRADE_DETECTED'){2}else{1}
 if($row[0]-cne$facts.UpgradeCode-or$row[1]-cne$(if($older){''}else{$facts.ProductVersion})-or$row[2]-cne$(if($older){$facts.ProductVersion}else{''})-or$row[3]-cne''-or[int]$row[4]-ne$flags-or$row[5]-cne''){throw 'MSI downgrade range, detect-only flag or removal semantics differ'}
}
$revertConditions=@(Rows 'SELECT `Condition` FROM `LaunchCondition` WHERE `Condition`=''NOT WIX_DOWNGRADE_DETECTED OR SAKER_EXPLICIT_RELEASE_REVERT = "1"''' 1)
$revertAction=@(Rows 'SELECT `Condition` FROM `InstallExecuteSequence` WHERE `Action`=''RemoveExistingProducts''' 1)
if($revertConditions.Count-ne1-or$revertAction.Count-ne1-or$revertAction[0][0]-cne$revertRemovalCondition){throw 'Strict explicit Release return gate differs'}
$osSearch=@(Rows 'SELECT `Property`,`Signature_` FROM `AppSearch` WHERE `Property`=''SAKER_OS_BUILD''' 2)
$osRegistry=@(Rows 'SELECT `Root`,`Key`,`Name`,`Type` FROM `RegLocator` WHERE `Signature_`=''WindowsBuildNumber64''' 4)
$osCondition=@(Rows 'SELECT `Condition` FROM `LaunchCondition` WHERE `Condition`=''VersionNT64 AND SAKER_OS_BUILD >= 22000''' 1)
if($osSearch.Count-ne1-or$osSearch[0][1]-cne'WindowsBuildNumber64'-or$osRegistry.Count-ne1-or$osRegistry[0][0]-ne'2'-or$osRegistry[0][1]-cne'SOFTWARE\Microsoft\Windows NT\CurrentVersion'-or$osRegistry[0][2]-cne'CurrentBuildNumber'-or$osRegistry[0][3]-ne'18'-or$osCondition.Count-ne1){throw 'Native 64-bit OS-build AppSearch/condition differs'}
$summary=$db.SummaryInformation(0);$template=$summary.Property(7);$schema=$summary.Property(14)
if($template-cne'x64;1033'-or$schema-ne500){throw 'MSI architecture/schema differs'}
[void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($summary);[void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($db)

# Windows Installer's own safe session option ignores machine state and prevents
# changes. We read properties/evaluate one expression and execute no actions.
$safeSession=$installer.OpenPackage($msi,1)
$windowsBuild=$safeSession.Property('WindowsBuild');$versionNT64=$safeSession.Property('VersionNT64')
$osBase=[Microsoft.Win32.RegistryKey]::OpenBaseKey([Microsoft.Win32.RegistryHive]::LocalMachine,[Microsoft.Win32.RegistryView]::Registry64)
$osKey=$osBase.OpenSubKey('SOFTWARE\Microsoft\Windows NT\CurrentVersion')
try{$actualOSBuild=[string]$osKey.GetValue('CurrentBuildNumber')}finally{$osKey.Dispose();$osBase.Dispose()}
if($actualOSBuild-cnotmatch'^[0-9]+$'){throw 'Native OS-build registry value differs'}
[void]$safeSession.GetType().InvokeMember('Property','SetProperty',$null,$safeSession,@('SAKER_OS_BUILD',$actualOSBuild))
$win11Condition=$safeSession.EvaluateCondition('VersionNT64 AND SAKER_OS_BUILD >= 22000')
$downgradeTruth=[Collections.Generic.List[object]]::new()
$cases=@(
 @('ordinary-fresh','','','0','',$true,$false),
 @('ordinary-upgrade','','','0','',$true,$true),
 @('newer-default','newer','newer','0','',$false,$false),
 @('explicit-return','newer','newer','1','',$true,$true),
 @('consent-without-newer','','','1','',$true,$false)
)
foreach($mode in @('','2','true','01',' 1','1 ')){$cases+=,@(('invalid-consent-'+$mode),'newer','newer',$mode,'',$false,$false)}
foreach($installed in @('','1')){
 foreach($case in $cases){
  foreach($pair in @(@('WIX_DOWNGRADE_DETECTED',$case[1]),@('SAKER_NEWER_PRODUCTS',$case[2]),@('SAKER_OLDER_PRODUCTS',$(if($case[0]-ceq'ordinary-upgrade'){'older'}else{''})),@('SAKER_EXPLICIT_RELEASE_REVERT',$case[3]),@('Installed',$installed))){[void]$safeSession.GetType().InvokeMember('Property','SetProperty',$null,$safeSession,@($pair[0],$pair[1]))}
  $launch=$safeSession.EvaluateCondition($revertLaunchCondition);$remove=$safeSession.EvaluateCondition($revertRemovalCondition)
  if($launch-ne$(if($case[5]){1}else{0})-or$remove-ne$(if($case[6]){1}else{0})){throw 'Windows Installer explicit downgrade truth table differs'}
  $downgradeTruth.Add([ordered]@{Case=$case[0];Installed=$installed;Consent=$case[3];LaunchResult=$launch;RemovalResult=$remove})
 }
}
[void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($safeSession)

if(-not('SakerMsiStreamIntegrity' -as[type])){Add-Type -TypeDefinition @'
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
public static class SakerMsiStreamIntegrity {
 [StructLayout(LayoutKind.Sequential)]struct FileInformation {public uint Attributes;public System.Runtime.InteropServices.ComTypes.FILETIME Created,Accessed,Written;public uint Volume,SizeHigh,SizeLow,Links,IndexHigh,IndexLow;}
 [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)]static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFileW(string path,uint access,uint share,IntPtr security,uint disposition,uint flags,IntPtr template);
 [DllImport("kernel32.dll",SetLastError=true)]static extern bool GetFileInformationByHandle(Microsoft.Win32.SafeHandles.SafeFileHandle file,out FileInformation information);
 [DllImport("kernel32.dll",SetLastError=true)]static extern bool DeviceIoControl(Microsoft.Win32.SafeHandles.SafeFileHandle file,uint code,IntPtr input,uint inputSize,out ushort output,uint outputSize,out uint returned,IntPtr overlapped);
 [DllImport("msi.dll",CharSet=CharSet.Unicode)]static extern uint MsiOpenDatabaseW(string path,IntPtr mode,out uint database);
 [DllImport("msi.dll",CharSet=CharSet.Unicode)]static extern uint MsiDatabaseOpenViewW(uint database,string sql,out uint view);
 [DllImport("msi.dll")]static extern uint MsiViewExecute(uint view,uint record);
 [DllImport("msi.dll")]static extern uint MsiViewFetch(uint view,out uint record);
 [DllImport("msi.dll")]static extern uint MsiRecordReadStream(uint record,uint field,byte[] buffer,ref uint count);
 [DllImport("msi.dll")]static extern uint MsiCloseHandle(uint handle);
 static void Need(uint result){if(result!=0)throw new IOException("Read-only MSI stream operation failed: "+result);}
 public static void RequireOrdinaryCompression(string path,bool directory){
  using(var file=CreateFileW(path,0x80,7,IntPtr.Zero,3,0x02200000,IntPtr.Zero)){
   if(file.IsInvalid||!GetFileInformationByHandle(file,out var information))throw new IOException("Compressed verification object could not be inspected");
   if((information.Attributes&0x400)!=0||((information.Attributes&0x10)!=0)!=directory||(information.Attributes&0x800)==0||(!directory&&information.Links!=1))throw new IOException("Only regular single-link compressed verification members are permitted");
   if(!DeviceIoControl(file,0x9003c,IntPtr.Zero,0,out ushort format,2,out uint returned,IntPtr.Zero)||returned!=2||format!=2)throw new IOException("Verification members require ordinary NTFS LZNT1 compression");
  }
 }
 public static string Digest(string path,long maximumBytes) => DigestStream(path,"SELECT `Data` FROM `_Streams` WHERE `Name`='payload.cab'",maximumBytes,maximumBytes);
 public static string IconDigest(string path,long expectedBytes) {
  if(expectedBytes!= -1&&(expectedBytes<=0||expectedBytes>16777216))throw new IOException("Invalid reviewed MSI icon length");
  return DigestStream(path,"SELECT `Data` FROM `Icon` WHERE `Name`='SakerIcon'",16777216,expectedBytes);
 }
 static string DigestStream(string path,string sql,long maximumBytes,long expectedBytes) {
  uint database=0,view=0,record=0;
  try{Need(MsiOpenDatabaseW(path,IntPtr.Zero,out database));Need(MsiDatabaseOpenViewW(database,sql,out view));Need(MsiViewExecute(view,0));Need(MsiViewFetch(view,out record));
   using(var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256)){byte[] buffer=new byte[65536];long total=0;while(true){uint count=(uint)buffer.Length;Need(MsiRecordReadStream(record,1,buffer,ref count));if(count==0)break;total+=count;if(total>maximumBytes)throw new IOException("MSI stream exceeds its reviewed bound");hash.AppendData(buffer,0,(int)count);}if(total<=0||(expectedBytes>=0&&total!=expectedBytes))throw new IOException("MSI stream length differs");return Convert.ToHexStringLower(hash.GetHashAndReset());}
  }finally{if(record!=0)MsiCloseHandle(record);if(view!=0)MsiCloseHandle(view);if(database!=0)MsiCloseHandle(database);}
 }
}
'@}
$cab=Join-Path $ArtifactDirectory 'payload.cab';$cabInfo=Get-Item -LiteralPath $cab
$embedded=[SakerMsiStreamIntegrity]::Digest($msi,$cabInfo.Length)
if($embedded-cne(Hash $cab)){throw 'Embedded CAB differs from reviewed CAB'}
# The shortcut/ARP image lives outside the payload CAB. Read that actual Icon
# table stream too, so selecting a new logo cannot silently retain an old one.
$iconBytes=if($facts.PSObject.Properties.Name-contains'IconBytes'){[long]$facts.IconBytes}else{-1L}
$embeddedIcon=[SakerMsiStreamIntegrity]::IconDigest($msi,$iconBytes)
if($facts.IconSHA256-cnotmatch'^[a-f0-9]{64}$'-or$embeddedIcon-cne$facts.IconSHA256){throw 'MSI embedded icon differs from the selected artwork'}
$extract=Join-Path $EvidenceDirectory 'cabinet-members';[IO.Directory]::CreateDirectory($extract)|Out-Null
if($CompressCabinetMembers){
 # D082 applies only to this newly created empty extraction directory. Marking
 # it before Expand lets inert CAB members inherit ordinary NTFS compression;
 # it never compresses an existing payload, installer or historical evidence.
 if([IO.Path]::GetFullPath($extract)-cne(Join-Path $EvidenceDirectory 'cabinet-members')-or@(Get-ChildItem -LiteralPath $extract -Force).Count){throw 'Compression requires the exact fresh empty cabinet-members directory'}
 $ancestor=$extract
 while($ancestor){if((Get-Item -LiteralPath $ancestor -Force).Attributes-band[IO.FileAttributes]::ReparsePoint){throw 'Compressed verification directory ancestry must be plain'};$parent=[IO.Directory]::GetParent($ancestor);$ancestor=if($parent){$parent.FullName}else{$null}}
 if([IO.DriveInfo]::new([IO.Path]::GetPathRoot($extract)).DriveFormat-cne'NTFS'){throw 'Compressed verification requires NTFS'}
 $mark=Start-Process -FilePath (Join-Path $env:SystemRoot 'System32/compact.exe') -ArgumentList @('/C','/Q',('"'+$extract+'"')) -WorkingDirectory $EvidenceDirectory -WindowStyle Hidden -Wait -PassThru -RedirectStandardOutput (Join-Path $EvidenceDirectory 'compress-directory.stdout.log') -RedirectStandardError (Join-Path $EvidenceDirectory 'compress-directory.stderr.log')
 if($mark.ExitCode-ne0-or@(Get-ChildItem -LiteralPath $extract -Force).Count){throw 'Fresh extraction-directory compression failed'}
 [SakerMsiStreamIntegrity]::RequireOrdinaryCompression($extract,$true)
}
$process=Start-Process -FilePath (Join-Path $env:SystemRoot 'System32/expand.exe') -ArgumentList @('-F:*',('"'+$cab+'"'),('"'+$extract+'"')) -WindowStyle Hidden -Wait -PassThru -RedirectStandardOutput (Join-Path $EvidenceDirectory 'expand.stdout.log') -RedirectStandardError (Join-Path $EvidenceDirectory 'expand.stderr.log')
if($process.ExitCode-ne0){throw 'Owned CAB extraction failed'}
$actual=@(Get-ChildItem -LiteralPath $extract -File)
if($actual.Count-ne$members.Count){throw 'Extracted cabinet member set differs'}
foreach($member in $members){$path=Join-Path $extract $member.FileId;if((Get-Item -LiteralPath $path).Length-ne$member.Bytes-or(Hash $path)-cne$member.SHA256){throw ('CAB file differs: '+$member.FileId)};if($CompressCabinetMembers){[SakerMsiStreamIntegrity]::RequireOrdinaryCompression($path,$false)}}
$receiptMembers=@($members|Where-Object Path -CEQ '_development/install-receipt.json')
if($receiptMembers.Count-ne1){throw 'Exact MSI installation receipt member required'}
$installedReceipt=Get-Content -LiteralPath (Join-Path $extract $receiptMembers[0].FileId) -Raw|ConvertFrom-Json -AsHashtable
# Join the extracted, byte-verified manifest back to the reviewed stage before
# accepting either finite host tuple. Historical result files lack host-name
# fields and are accepted only for the original tuple, never a new-name alias.
$stageMembers=@($members|Where-Object Path -CEQ '_evidence/manifest.json')
if($stageMembers.Count-ne1-or$stageMembers[0].SHA256-cne$facts.StageSHA256){throw 'MSI embedded stage manifest differs from its reviewed pin'}
$stageManifest=Get-Content -LiteralPath (Join-Path $extract $stageMembers[0].FileId) -Raw|ConvertFrom-Json -AsHashtable -Depth 40
$browserHost=Assert-SakerMsiStageIdentity $stageManifest
Assert-SakerMsiHostPayload $browserHost $members $stageManifest.HostSHA256 $stageManifest.AdapterSHA256
$hostEntry=@($members|Where-Object Path -CEQ $browserHost.EntryPoint)
if($hostEntry[0].SHA256-cne$facts.EntryPointSHA256){throw 'MSI apphost differs from its build result'}
$namedFacts=@('EntryPoint','HostAssembly','ManagedHostSHA256')
$namedCount=@($namedFacts|Where-Object {$facts.PSObject.Properties.Name-contains$_}).Count
if($namedCount-ne0-and$namedCount-ne$namedFacts.Count){throw 'Incomplete MSI browser host build facts'}
if($namedCount){if($facts.EntryPoint-cne$browserHost.EntryPoint-or$facts.HostAssembly-cne$browserHost.AssemblyFile-or$facts.ManagedHostSHA256-cne$stageManifest.HostSHA256){throw 'MSI browser tuple differs from its authenticated stage'}}
elseif($browserHost.EntryPoint-cne'FluentWebKit.exe'){throw 'Renamed browser requires explicit matching build facts'}
$sourceMembers=@($members|Where-Object Path -CEQ '_evidence/prebuild-source.json')
if($sourceMembers.Count-ne1-or$sourceMembers[0].SHA256-cne$stageManifest.SourceManifestSHA256-or$stageManifest.SourceManifestSHA256-cne$facts.SourceManifestSHA256){throw 'MSI captured host source manifest differs'}
$hostSources=Get-Content -LiteralPath (Join-Path $extract $sourceMembers[0].FileId) -Raw|ConvertFrom-Json -AsHashtable -Depth 40
Assert-SakerMsiHostSources $browserHost @($hostSources.Files)
$receiptRuntime=$installedReceipt.ContainsKey('RendererRuntimeAccessPolicy')
if($receiptRuntime-ne$runtimePolicy-or($receiptRuntime-and$installedReceipt.RendererRuntimeAccessPolicy-cne'fixed-sid-runtime-rx-v1')){throw 'MSI embedded receipt runtime policy differs from its permission rows'}
$result=[ordered]@{Kind='actual-readonly-Saker-MSI-table-and-embedded-CAB-verification';MSISHA256=$facts.MSISHA256;FileCount=$fileRows.Count;ComponentCount=$componentRows.Count;ProtectedDirectoryCount=$createFolders.Count;ExactPermissionRows=$permissions.Count;NoInstallerCustomActions=$true;AllComponent64BitFlags=$true;FeatureComponentLimitSatisfied=$true;MajorUpgradeInsideTransaction=$true;Template=$template;Schema=$schema;SafeSessionOptions=1;CompatibilityWindowsBuild=$windowsBuild;VersionNT64=$versionNT64;NativeRegistryOSBuild=$actualOSBuild;OSBuildAppSearchVerified=$true;Windows11ConditionResult=$win11Condition;EmbeddedCABSHA256=$embedded;AllExtractedMembersHashVerified=$true;CompressCabinetMembersRequested=[bool]$CompressCabinetMembers;FreshEmptyDirectoryCompressedBeforeExpand=[bool]$CompressCabinetMembers;ExtractedMembersRegularSingleLinkLZNT1Verified=[bool]$CompressCabinetMembers;Installed=$false;InstallActionsInvoked=$false;ProfileOpened=$false;RecordedUTC=[DateTime]::UtcNow.ToString('o')}
$result.ExplicitReleaseReturnDefaultOff=$true;$result.ExplicitReleaseReturnProperty='SAKER_EXPLICIT_RELEASE_REVERT=1';$result.NewerProductOnlyDetectAndRemovalRangesVerified=$true;$result.DowngradeTruthCases=$downgradeTruth.Count
$result.EntryPoint=$browserHost.EntryPoint;$result.HostAssembly=$browserHost.AssemblyFile;$result.AuthenticatedHostTupleVerified=$true;$result.EmbeddedIconSHA256=$embeddedIcon
$downgradeTruth|ConvertTo-Json -Depth 6|Set-Content (Join-Path $EvidenceDirectory 'downgrade-truth-table.json') -Encoding utf8NoBOM
$result|ConvertTo-Json -Depth 6|Set-Content (Join-Path $EvidenceDirectory 'verification.json') -Encoding utf8NoBOM
$result|ConvertTo-Json -Depth 6
