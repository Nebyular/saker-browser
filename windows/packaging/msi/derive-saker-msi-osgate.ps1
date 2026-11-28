<# Bounded metadata correction of an immutable, already CAB-verified candidate.
   Never installs, extracts or recompresses payloads. Normal authoring remains in
   build-saker-msi.ps1; this preserves the failed candidate and its actual proof. #>
[CmdletBinding()]
param([Parameter(Mandatory)][string]$SourceDirectory,
      [Parameter(Mandatory)][string]$SourceVerification,
      [Parameter(Mandatory)][string]$OutputDirectory)
$ErrorActionPreference='Stop';Set-StrictMode -Version Latest
Import-Module (Join-Path $PSScriptRoot 'MsiAuthor.psm1') -Force
Add-Type -Path (Join-Path $PSScriptRoot 'MsiSnapshot.cs')
function Hash([string]$p){(Get-FileHash -LiteralPath $p -Algorithm SHA256).Hash.ToLowerInvariant()}
function Json([string]$p,$v){$v|ConvertTo-Json -Depth 45|Set-Content -LiteralPath $p -Encoding utf8NoBOM}
function Read([string]$p){Get-Content -LiteralPath $p -Raw|ConvertFrom-Json -AsHashtable -Depth 45 -DateKind String}
function Plain([string]$p){$c=[IO.Path]::GetFullPath($p);while($c){if((Test-Path -LiteralPath $c)-and((Get-Item -LiteralPath $c -Force).Attributes-band[IO.FileAttributes]::ReparsePoint)){throw 'Reparse packaging path refused'};$parent=[IO.Directory]::GetParent($c);$c=if($parent){$parent.FullName}else{$null}}}
function Guard([long]$floor){$ram=(Get-CimInstance Win32_OperatingSystem).FreePhysicalMemory*1KB;$free=(Get-PSDrive C).Free;if($free-lt$floor-or$ram-lt8GB){throw 'Metadata-only resource floor failed'};[ordered]@{FreeBytes=$free;FreeRAMBytes=$ram;RecordedUTC=[DateTime]::UtcNow}}
function Equal($a,$b,[string]$label){if(($a|ConvertTo-Json -Depth 45 -Compress)-cne($b|ConvertTo-Json -Depth 45 -Compress)){throw ('MSI equality failed: '+$label)}}
function Summary($db){$s=$db.SummaryInformation(0);try{$r=[ordered]@{};foreach($n in 1..19){$v=$s.GetType().InvokeMember('Property','GetProperty',$null,$s,@([int]$n));$r[[string]$n]=if($v-is[datetime]){$v.ToUniversalTime().ToString('O')}else{$v}};$r}finally{[void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($s)}}
function OpenSummary([string]$p){$i=New-Object -ComObject WindowsInstaller.Installer;$d=$i.OpenDatabase($p,0);try{Summary $d}finally{[void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($d);[void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($i)}}
function Sorted($rows){[string[]]$r=@($rows);[Array]::Sort($r,[StringComparer]::Ordinal);,$r}
$SourceDirectory=[IO.Path]::GetFullPath($SourceDirectory);$SourceVerification=[IO.Path]::GetFullPath($SourceVerification);$OutputDirectory=[IO.Path]::GetFullPath($OutputDirectory)
foreach($p in @($SourceDirectory,$SourceVerification,$OutputDirectory)){Plain $p}
if(Test-Path -LiteralPath $OutputDirectory){throw 'Preserve prior outputs: new directory required'}
$source=Join-Path $SourceDirectory 'Saker-0.1.0-Alpha-x64.msi'
$reviewed='6d482e8455fddce58cacf38ea09c04eaf818193541633e873186dbbca00bec86'
$cab='2fe84760c00307cc065383a41c41f1f65c4cb4cd0ce51a30562a7eaf62af3bb5'
$facts=Read (Join-Path $SourceDirectory 'build-result.json');$prior=Read $SourceVerification
if((Hash $source)-cne$reviewed-or$facts.MSISHA256-cne$reviewed-or$prior.MSISHA256-cne$reviewed-or$prior.FileCount-ne2383-or-not$prior.AllExtractedMembersHashVerified-or$prior.EmbeddedCABSHA256-cne$cab){throw 'Reviewed R3 and its actual 2383-member proof required'}
$dispatch=Guard 2GB
[void][IO.Directory]::CreateDirectory($OutputDirectory)
$inputs=@('build-saker-msi.ps1','MsiAuthor.psm1','verify-saker-msi.ps1','MsiSnapshot.cs','derive-saker-msi-osgate.ps1')|ForEach-Object {$p=Join-Path $PSScriptRoot $_;[ordered]@{Path=('packaging/msi/'+$_);Bytes=(Get-Item -LiteralPath $p).Length;SHA256=Hash $p}}
Json (Join-Path $OutputDirectory 'packaging-source-inputs.json') @($inputs)
$recipe=Hash (Join-Path $OutputDirectory 'packaging-source-inputs.json')
$digest=[Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes('Saker.MSI.metadata-osgate-v1:'+$reviewed+':'+$recipe));$b=[byte[]]$digest[0..15];$b[7]=($b[7]-band15)-bor80;$b[8]=($b[8]-band63)-bor128
$newCode='{'+([guid]::new($b)).ToString('D').ToUpperInvariant()+'}'
$destination=Join-Path $OutputDirectory 'Saker-0.1.0-Alpha-x64.msi'
Copy-Item -LiteralPath $source -Destination $destination
$beforeText=[SakerMsiSnapshot]::Read($source);$before=$beforeText|ConvertFrom-Json -AsHashtable -Depth 45;$oldSummary=OpenSummary $source
$installer=New-Object -ComObject WindowsInstaller.Installer;$database=$installer.OpenDatabase($destination,1)
$context=[pscustomobject]@{Installer=$installer;Database=$database;Columns=@{RegLocator=@('Signature_','Root','Key','Name','Type');AppSearch=@('Property','Signature_');LaunchCondition=@('Condition','Description')}}
try{
 Add-MsiAuthorRow $context RegLocator @('WindowsBuildNumber64',2,'SOFTWARE\Microsoft\Windows NT\CurrentVersion','CurrentBuildNumber',18)
 Add-MsiAuthorRow $context AppSearch @('SAKER_OS_BUILD','WindowsBuildNumber64')
 # MSI cannot UPDATE a primary-key column. Delete/insert only this exact row.
 $originalOS=@($before.LaunchCondition.Rows|Where-Object {($_|ConvertFrom-Json)[0]-ceq'VersionNT64 AND WindowsBuild >= 22000'})
 if($originalOS.Count-ne1){throw 'One original OS condition required'}
 $osDescription=($originalOS[0]|ConvertFrom-Json)[1]
 Invoke-MsiAuthorSql $context 'DELETE FROM `LaunchCondition` WHERE `Condition` = ''VersionNT64 AND WindowsBuild >= 22000'''
 Add-MsiAuthorRow $context LaunchCondition @('VersionNT64 AND SAKER_OS_BUILD >= 22000',$osDescription)
 $secureRow=@($before.Property.Rows|ForEach-Object {,$($_|ConvertFrom-Json)}|Where-Object {$_[0]-ceq'SecureCustomProperties'})[0]
 $secure=[string]$secureRow[1]+';SAKER_OS_BUILD'
 if($secure-cnotmatch '^[A-Z_;]+$'){throw 'Fixed secure-property list required'}
 Invoke-MsiAuthorSql $context ('UPDATE `Property` SET `Value` = '''+$secure+''' WHERE `Property` = ''SecureCustomProperties''')
 $s=$database.SummaryInformation(1);try{[void]$s.GetType().InvokeMember('Property','SetProperty',$null,$s,@(9,$newCode));[void]$s.Persist()}finally{[void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($s)}
 [void]$database.Commit()
}finally{[void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($database);[void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($installer)}
$live=Guard 1GB
$afterText=[SakerMsiSnapshot]::Read($destination);$after=$afterText|ConvertFrom-Json -AsHashtable -Depth 45;$newSummary=OpenSummary $destination
Equal @($before.Keys|Sort-Object) @($after.Keys|Sort-Object) 'table names'
foreach($key in @($before.Keys)){
 Equal $before[$key].Columns $after[$key].Columns ($key+' columns');Equal $before[$key].Types $after[$key].Types ($key+' types')
 $expected=@($before[$key].Rows)
 switch -CaseSensitive ($key){
  'RegLocator' {$expected+=[SakerMsiSnapshot]::Row([string[]]@('WindowsBuildNumber64','2','SOFTWARE\Microsoft\Windows NT\CurrentVersion','CurrentBuildNumber','18'))}
  'AppSearch' {$expected+=[SakerMsiSnapshot]::Row([string[]]@('SAKER_OS_BUILD','WindowsBuildNumber64'))}
  'LaunchCondition' {$old=@($expected|Where-Object {($_|ConvertFrom-Json)[0]-ceq'VersionNT64 AND WindowsBuild >= 22000'});if($old.Count-ne1){throw 'One original OS condition required'};$r=$old[0]|ConvertFrom-Json;$expected=@($expected|Where-Object {$_-cne$old[0]});$expected+=[SakerMsiSnapshot]::Row([string[]]@('VersionNT64 AND SAKER_OS_BUILD >= 22000',$r[1]))}
  'Property' {$expected=@($expected|Where-Object {($_|ConvertFrom-Json)[0]-cne'SecureCustomProperties'});$expected+=[SakerMsiSnapshot]::Row([string[]]@('SecureCustomProperties',$secure))}
  '_Streams' {
   # The summary OLE stream necessarily changes with PackageCode. Every one of
   # its logical properties is compared separately below, allowing only PID9.
   $expected=@($expected|Where-Object {($_|ConvertFrom-Json)[0]-cne([char]5+'SummaryInformation')})
   $after[$key].Rows=@($after[$key].Rows|Where-Object {($_|ConvertFrom-Json)[0]-cne([char]5+'SummaryInformation')})
  }
 }
 Equal (Sorted $expected) (Sorted $after[$key].Rows) ($key+' exact permitted rows')
}
foreach($n in 1..19){if($n-eq9){Equal $facts.PackageCode $oldSummary['9'] 'source PackageCode';Equal $newCode $newSummary['9'] 'new PackageCode'}else{Equal $oldSummary[[string]$n] $newSummary[[string]$n] ('summary '+$n)}}
if((Hash $source)-cne$reviewed){throw 'Source candidate changed'}
$beforeText|Set-Content -LiteralPath (Join-Path $OutputDirectory 'source-tables.json') -Encoding utf8NoBOM
$afterText|Set-Content -LiteralPath (Join-Path $OutputDirectory 'derived-tables.json') -Encoding utf8NoBOM
foreach($name in @('packaged-files.json','cabinet-members.json')){Copy-Item -LiteralPath (Join-Path $SourceDirectory $name) -Destination (Join-Path $OutputDirectory $name)}
$facts.PackageCode=$newCode;$facts.MSI=$destination;$facts.MSISHA256=Hash $destination;$facts.MSIBytes=(Get-Item -LiteralPath $destination).Length;$facts.PackagingSourceManifestSHA256=$recipe;$facts.RecordedUTC=[DateTime]::UtcNow
$facts['DerivedMetadataOnly']=$true;$facts['SourceMSISHA256']=$reviewed;$facts['SourcePayloadVerification']=$SourceVerification;$facts['SourcePayloadVerificationSHA256']=Hash $SourceVerification
Json (Join-Path $OutputDirectory 'build-result.json') $facts
$reg=[Microsoft.Win32.RegistryKey]::OpenBaseKey([Microsoft.Win32.RegistryHive]::LocalMachine,[Microsoft.Win32.RegistryView]::Registry64);try{$key=$reg.OpenSubKey('SOFTWARE\Microsoft\Windows NT\CurrentVersion');try{$build=[string]$key.GetValue('CurrentBuildNumber')}finally{$key.Dispose()}}finally{$reg.Dispose()}
if($build-cnotmatch '^[0-9]+$'-or[int]$build-lt22000){throw 'Actual native registry Win11 build gate failed'}
$allocated=(Get-ChildItem -LiteralPath $OutputDirectory -File -Recurse|Measure-Object Length -Sum).Sum;if($allocated-gt256MB){throw 'Metadata output cap exceeded'}
$proof=[ordered]@{Kind='actual-metadata-only-MSI-derivation-exact-table-stream-summary-proof';MSISHA256=$facts.MSISHA256;SourceMSISHA256=$reviewed;ProductCode=$facts.ProductCode;PackageCode=$newCode;StageSHA256=$facts.StageSHA256;SourceManifestSHA256=$facts.SourceManifestSHA256;TableCount=$before.Count;ExactTableSchemasVerified=$true;OnlyAllowlistedRowsChanged=$true;EverySummaryPropertyExcept9Unchanged=$true;EmbeddedCABSHA256=$cab;AllOtherEmbeddedStreamsUnchanged=$true;ReusedActualPayloadMemberProof=$SourceVerification;ReusedProofSHA256=Hash $SourceVerification;ActualPreviouslyExtractedMembers=2383;NoCABRecompression=$true;NoDuplicateExtraction=$true;NativeRegistryOSBuild=$build;OSBuildAppSearchType=18;ResourcePlan='D083 metadata-only: 2GiB dispatch/1GiB live/8GiB RAM/256MiB output';Dispatch=$dispatch;PostCommit=$live;OutputLogicalBytes=$allocated;ActualInstalled=$false;RecordedUTC=[DateTime]::UtcNow}
Json (Join-Path $OutputDirectory 'metadata-verification.json') $proof
$proof|ConvertTo-Json -Depth 10
