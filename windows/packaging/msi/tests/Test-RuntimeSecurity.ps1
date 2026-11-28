param([Parameter(Mandatory)][string]$OutputDirectory)
$ErrorActionPreference='Stop';Set-StrictMode -Version Latest
Import-Module (Join-Path $PSScriptRoot '../MsiAuthor.psm1') -Force
if(Test-Path -LiteralPath $OutputDirectory){throw 'Preserve earlier test output'}
[void][IO.Directory]::CreateDirectory([IO.Path]::GetFullPath($OutputDirectory))
$checks=[Collections.Generic.List[string]]::new()
function Pass([string]$name,[scriptblock]$action){&$action;$checks.Add($name)}
function Deny([string]$name,[scriptblock]$action){$denied=$false;try{&$action}catch{$denied=$true};if(-not$denied){throw ('Expected denial: '+$name)};$checks.Add($name)}
function Fixture([bool]$Runtime){
 $members=@([pscustomobject]@{FileId='F1';Path='engine/WebKit2.dll'},[pscustomobject]@{FileId='F2';Path='engine/WebKit.resources/audio/tone.wav'},[pscustomobject]@{FileId='F3';Path='FluentExtensionAdapter.dll'},[pscustomobject]@{FileId='F4';Path='FluentWebKit.dll'})
 $files=@(@('F1','C1','SHORT.DLL|WebKit2.dll','1','1'),@('F2','C2','SHORT.WAV|tone.wav','1','2'),@('F3','C3','SHORT.DLL|FluentExtensionAdapter.dll','1','3'),@('F4','C4','SHORT.DLL|FluentWebKit.dll','1','4'))
 $components=@(@('C1','ENGINE','256','F1'),@('C2','AUDIO','256','F2'),@('C3','INSTALLDIR','256','F3'),@('C4','INSTALLDIR','256','F4'),@('CD0','INSTALLDIR','256',''),@('CD1','ENGINE','256',''),@('CD2','RESOURCES','256',''),@('CD3','AUDIO','256',''))
 $directories=@(@('INSTALLDIR','ProgramFiles64Folder','Saker'),@('ENGINE','INSTALLDIR','engine'),@('RESOURCES','ENGINE','WebKit.resources'),@('AUDIO','RESOURCES','audio'))
 $folders=@(@('INSTALLDIR','CD0'),@('ENGINE','CD1'),@('RESOURCES','CD2'),@('AUDIO','CD3'))
 $permissions=@(@('F1','File',(Get-SakerProtectedObjectSecurityDescriptor 'engine/WebKit2.dll' $false $Runtime)),@('F2','File',(Get-SakerProtectedObjectSecurityDescriptor 'engine/WebKit.resources/audio/tone.wav' $false $Runtime)),@('F3','File',(Get-SakerProtectedObjectSecurityDescriptor 'FluentExtensionAdapter.dll' $false $Runtime)),@('F4','File',(Get-SakerProtectedObjectSecurityDescriptor 'FluentWebKit.dll' $false $Runtime)),@('INSTALLDIR','CreateFolder',(Get-SakerProtectedObjectSecurityDescriptor '' $true $Runtime)),@('ENGINE','CreateFolder',(Get-SakerProtectedObjectSecurityDescriptor 'engine' $true $Runtime)),@('RESOURCES','CreateFolder',(Get-SakerProtectedObjectSecurityDescriptor 'engine/WebKit.resources' $true $Runtime)),@('AUDIO','CreateFolder',(Get-SakerProtectedObjectSecurityDescriptor 'engine/WebKit.resources/audio' $true $Runtime)))
 [pscustomobject]@{Members=$members;Files=$files;Components=$components;Directories=$directories;Folders=$folders;Permissions=$permissions;Runtime=$Runtime}
}
function Validate($fixture){Assert-SakerMsiPayloadSecurity $fixture.Members $fixture.Files $fixture.Components $fixture.Directories $fixture.Folders $fixture.Permissions $fixture.Runtime}
Pass 'legacy actual MSI object/path policy' {Validate (Fixture $false)}
Pass 'new finite renderer MSI object/path policy' {Validate (Fixture $true)}
foreach($alias in @('/engine/private','engine/../Profile/private','engine//private','engine/a:stream','engine\private','engine/NUL.txt','engine/a.','engine/a ')){
 Deny ('MSI canonical path alias: '+$alias) {$null=Get-SakerProtectedObjectSecurityDescriptor $alias $false $true}
}
Deny 'renderer grant at installation root' {$f=Fixture $true;$f.Permissions[4][2]=$f.Permissions[5][2];Validate $f}
Deny 'renderer grant at managed host' {$f=Fixture $true;$f.Permissions[3][2]=$f.Permissions[0][2];Validate $f}
Deny 'new runtime missing renderer grant' {$f=Fixture $true;$f.Permissions[0][2]=Get-SakerProtectedObjectSecurityDescriptor 'engine/WebKit2.dll' $false $false;Validate $f}
Deny 'legacy runtime extra renderer grant' {$f=Fixture $false;$f.Permissions[0][2]=Get-SakerProtectedObjectSecurityDescriptor 'engine/WebKit2.dll' $false $true;Validate $f}
Deny 'missing one permission and duplicated other object same count' {$f=Fixture $true;$f.Permissions[0]=$f.Permissions[1].Clone();Validate $f}
Deny 'unrecognized permission table' {$f=Fixture $true;$f.Permissions[0][1]='Registry';Validate $f}
Deny 'runtime write grant' {$f=Fixture $true;$f.Permissions[0][2]=$f.Permissions[0][2].Replace('(A;;FRFX;;;S-1-15-2-','(A;;FA;;;S-1-15-2-');Validate $f}
Deny 'runtime inherited grant' {$f=Fixture $true;$f.Permissions[0][2]=$f.Permissions[0][2].Replace('(A;;FRFX;;;S-1-15-2-','(A;CI;FRFX;;;S-1-15-2-');Validate $f}
Deny 'CAB claims engine while File table targets host root' {$f=Fixture $true;$f.Components[0][1]='INSTALLDIR';Validate $f}
Deny 'CAB claims engine while File table changes basename' {$f=Fixture $true;$f.Files[0][2]='private.txt';Validate $f}
Deny 'MSI ancestor path differs from CAB' {$f=Fixture $true;$f.Directories[1][2]='engine-other';Validate $f}
Deny 'MSI directory cycle' {$f=Fixture $true;$f.Directories[1][1]='RESOURCES';Validate $f}
Deny 'MSI unknown directory parent' {$f=Fixture $true;$f.Directories[1][1]='unknown';Validate $f}
Deny 'MSI unprotected ancestor directory' {$f=Fixture $true;$f.Folders=$f.Folders|Where-Object {$_[0]-ne'RESOURCES'};$f.Permissions=$f.Permissions|Where-Object {$_[0]-ne'RESOURCES'};Validate $f}
Deny 'MSI unrelated component keypath' {$f=Fixture $true;$f.Components[0][3]='F4';Validate $f}
Deny 'MSI duplicate Windows CAB path' {$f=Fixture $true;$f.Members[3].Path='ENGINE/WebKit2.DLL';Validate $f}
$result=[ordered]@{Passed=$checks.Count;Checks=$checks;ActualModule=(Get-FileHash -LiteralPath (Join-Path $PSScriptRoot '../MsiAuthor.psm1')).Hash.ToLowerInvariant();Installed=$false;MSIDatabaseOpened=$false;Limits='Actual shared author/verifier source over inert table rows; no CAB/package/install/runtime acceptance.'}
$result|ConvertTo-Json -Depth 6|Set-Content -LiteralPath (Join-Path $OutputDirectory 'result.json') -Encoding utf8NoBOM
$result|ConvertTo-Json -Depth 6
