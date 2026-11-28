# Offline Windows Installer authoring only. No Session, InstallProduct or other
# target-machine install API is invoked. Windows Installer owns all file work.
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
function Get-SakerProtectedObjectSecurityDescriptor([AllowEmptyString()][string]$RelativePath,[bool]$IsDirectory,[bool]$RendererRuntimeAccess){
    # The caller supplies a canonical relative payload path, never an absolute
    # installation/profile path. Every protected object receives an exact DACL;
    # no inherited renderer grant can spread from the installation root.
    if($RelativePath-eq''){if(-not$IsDirectory){throw 'Empty protected file path'}}else{
        if($RelativePath.Length-gt2048-or$RelativePath-match'[\x00-\x1f\\:*?"<>|]'){throw 'Noncanonical protected payload path'}
        foreach($part in $RelativePath.Split('/')){
            if($part-in@('','.','..')-or$part.EndsWith('.')-or$part.EndsWith(' ')-or$part.Split('.')[0]-in@('CON','PRN','AUX','NUL','COM1','COM2','COM3','COM4','COM5','COM6','COM7','COM8','COM9','LPT1','LPT2','LPT3','LPT4','LPT5','LPT6','LPT7','LPT8','LPT9')){throw 'Noncanonical protected payload component'}
        }
    }
    $sddl='O:BAG:BAD:P(A;;FA;;;SY)(A;;FA;;;BA)(A;;FRFX;;;BU)'
    $renderer=$RendererRuntimeAccess-and(($IsDirectory-and$RelativePath.Equals('engine',[StringComparison]::OrdinalIgnoreCase))-or$RelativePath.StartsWith('engine/',[StringComparison]::OrdinalIgnoreCase)-or(-not$IsDirectory-and$RelativePath.Equals('FluentExtensionAdapter.dll',[StringComparison]::OrdinalIgnoreCase)))
    if($renderer){$sddl+='(A;;FRFX;;;S-1-15-2-799986940-1173925359-3690663651-2958497881-2402205560-4247120935-1940991645)'}
    $sddl
}
function Assert-SakerMsiPayloadSecurity($Members,$FileRows,$ComponentRows,$DirectoryRows,$CreateFolders,$Permissions,[bool]$RendererRuntimeAccess){
    # Resolve the MSI target graph independently of CAB metadata before deciding
    # which objects may carry renderer access. Counts alone cannot prove that
    # every file/directory has exactly one permission row for its actual path.
    $directories=[Collections.Generic.Dictionary[string,object]]::new([StringComparer]::Ordinal)
    foreach($row in $DirectoryRows){if(-not$directories.TryAdd([string]$row[0],$row)){throw 'Duplicate MSI directory identity'}}
    $components=[Collections.Generic.Dictionary[string,object]]::new([StringComparer]::Ordinal)
    foreach($row in $ComponentRows){if(-not$components.TryAdd([string]$row[0],$row)){throw 'Duplicate MSI component identity'}}
    $byFile=[Collections.Generic.Dictionary[string,object]]::new([StringComparer]::Ordinal)
    $memberPaths=[Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach($member in $Members){if(-not$byFile.TryAdd([string]$member.FileId,$member)-or-not$memberPaths.Add([string]$member.Path)){throw 'Duplicate MSI CAB file identity/path'}}
    if($byFile.Count-ne@($FileRows).Count){throw 'MSI/CAB protected-file count differs'}
    function LongName([string]$value){$pieces=$value.Split('|');if($pieces.Count-gt2){throw 'Invalid MSI long name'};$pieces[-1]}
    if(-not$directories.ContainsKey('INSTALLDIR')-or$directories['INSTALLDIR'][1]-cne'ProgramFiles64Folder'-or(LongName $directories['INSTALLDIR'][2])-cne'Saker'){throw 'MSI protected root differs'}
    $resolved=[Collections.Generic.Dictionary[string,string]]::new([StringComparer]::Ordinal);$resolved.Add('INSTALLDIR','')
    $resolving=[Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    function ResolveDirectory([string]$id){
        if($resolved.ContainsKey($id)){return $resolved[$id]}
        if(-not$directories.ContainsKey($id)-or$resolving.Count-ge256-or-not$resolving.Add($id)){throw 'MSI directory graph is missing, cyclic or outside its root'}
        try{
            $row=$directories[$id];$parent=ResolveDirectory ([string]$row[1]);$name=LongName ([string]$row[2])
            if($name.Contains('/')){throw 'MSI directory long name is not one component'}
            $relative=if($parent-eq''){$name}else{$parent+'/'+$name}
            $null=Get-SakerProtectedObjectSecurityDescriptor $relative $true $RendererRuntimeAccess
            $resolved.Add($id,$relative);return $relative
        }finally{$null=$resolving.Remove($id)}
    }
    $expected=[Collections.Generic.Dictionary[string,string]]::new([StringComparer]::Ordinal)
    $expectedDirectories=[Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal);$null=$expectedDirectories.Add('')
    foreach($row in $FileRows){
        if(-not$byFile.ContainsKey([string]$row[0])-or-not$components.ContainsKey([string]$row[1])){throw 'MSI file/component binding is missing'}
        $component=$components[[string]$row[1]];$directory=ResolveDirectory ([string]$component[1]);$name=LongName ([string]$row[2])
        if($component[3]-cne$row[0]){throw 'MSI component key path differs from its file'}
        if($name.Contains('/')){throw 'MSI file long name is not one component'}
        $relative=if($directory-eq''){$name}else{$directory+'/'+$name}
        if($relative-cne$byFile[[string]$row[0]].Path){throw 'MSI target path differs from its CAB member'}
        $descriptor=Get-SakerProtectedObjectSecurityDescriptor $relative $false $RendererRuntimeAccess
        if(-not$expected.TryAdd('File/'+[string]$row[0],$descriptor)){throw 'Duplicate MSI protected file'}
        $parent=$directory
        while($parent-ne''){$null=$expectedDirectories.Add($parent);$cut=$parent.LastIndexOf('/');$parent=if($cut-lt0){''}else{$parent.Substring(0,$cut)}}
    }
    $actualDirectories=[Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach($row in $CreateFolders){
        if(-not$components.ContainsKey([string]$row[1])-or$components[[string]$row[1]][1]-cne$row[0]){throw 'MSI folder component binding differs'}
        $relative=ResolveDirectory ([string]$row[0])
        if(-not$actualDirectories.Add($relative)-or-not$expected.TryAdd('CreateFolder/'+[string]$row[0],(Get-SakerProtectedObjectSecurityDescriptor $relative $true $RendererRuntimeAccess))){throw 'Duplicate MSI protected directory'}
    }
    if(-not$actualDirectories.SetEquals($expectedDirectories)){throw 'MSI protected-directory coverage differs from payload ancestry'}
    $seen=[Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach($row in $Permissions){
        $key=[string]$row[1]+'/'+[string]$row[0]
        if(-not$seen.Add($key)-or-not$expected.ContainsKey($key)-or$row[2]-cne$expected[$key]){throw 'MSI protected object scope/descriptor differs'}
    }
    if(-not$seen.SetEquals($expected.Keys)){throw 'MSI protected-object coverage differs'}
}
function Open-MsiAuthorDatabase([string]$Path){
    $installer=New-Object -ComObject WindowsInstaller.Installer
    $database=$installer.OpenDatabase($Path,3)
    [pscustomobject]@{Installer=$installer;Database=$database;Columns=@{}}
}
function Invoke-MsiAuthorSql($Context,[string]$Sql){
    try{$view=$Context.Database.OpenView($Sql)}catch{throw ('MSI SQL schema refused: '+$Sql+' | '+$_.Exception.Message)}
    try{[void]$view.Execute()}finally{[void]$view.Close();[void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($view)}
}
function Add-MsiAuthorRow($Context,[string]$Table,[object[]]$Values){
    if($Table -cnotmatch '^[A-Za-z_][A-Za-z0-9_]*$'){throw 'Invalid MSI table name'}
    $record=$Context.Installer.CreateRecord($Values.Count)
    $columns=$Context.Columns[$Table];if($null-eq$columns-or$columns.Count-ne$Values.Count){throw ('MSI row width differs: '+$Table)}
    $quoted='`'+$Table+'`';$placeholders=@('?')*$Values.Count;$columnNames=@($columns|ForEach-Object {'`'+$_+'`'})
    $sql='INSERT INTO '+$quoted+' ('+($columnNames -join ',')+') VALUES ('+($placeholders -join ',')+')'
    try{$view=$Context.Database.OpenView($sql)}catch{throw ('MSI SQL insert refused: '+$sql+' | '+$_.Exception.Message)}
    try{
        for($index=0;$index-lt$Values.Count;++$index){
            $value=$Values[$index];if($null-eq$value){continue}
            $property=if($value-is[int]-or$value-is[long]){'IntegerData'}else{'StringData'}
            $typed=if($property-eq'IntegerData'){[int]$value}else{[string]$value}
            [void]$record.GetType().InvokeMember($property,'SetProperty',$null,$record,@(($index+1),$typed))
        }
        [void]$view.Execute($record)
    }finally{[void]$view.Close();[void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($view);[void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($record)}
}
function Add-MsiAuthorStream($Context,[string]$Table,[string]$Name,[string]$Path){
    if($Table-cnotin@('Icon','_Streams')){throw 'Only MSI Icon/CAB streams may be embedded'}
    $record=$Context.Installer.CreateRecord(2)
    [void]$record.GetType().InvokeMember('StringData','SetProperty',$null,$record,@(1,$Name))
    [void]$record.SetStream(2,$Path)
    $view=$Context.Database.OpenView('INSERT INTO `'+$Table+'` (`Name`,`Data`) VALUES (?,?)')
    try{[void]$view.Execute($record)}finally{[void]$view.Close();[void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($view);[void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($record)}
}
function Set-MsiAuthorSummary($Context,[string]$PackageCode,[string]$ProductName='Saker'){
    $summary=$Context.Database.SummaryInformation(20)
    try{
        $properties=@{2=$ProductName;3='Saker Windows x64 browser';4='Saker';5='Saker;browser;WebKit;Alpha;x64';6='Alpha x64 payload. Windows 11 on ARM requires x64 emulation; no native ARM64 claim.';7='x64;1033';8='Saker';9=$PackageCode;12=[DateTime]::UtcNow;13=[DateTime]::UtcNow;14=500;15=2;18='Saker native Windows Installer author';19=2}
        foreach($id in $properties.Keys){[void]$summary.GetType().InvokeMember('Property','SetProperty',$null,$summary,@([int]$id,$properties[$id]))}
        [void]$summary.Persist()
    }finally{[void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($summary)}
}
function Initialize-MsiAuthorSchema($Context){
    $statements=@(
      'CREATE TABLE `Property` (`Property` CHAR(72) NOT NULL, `Value` CHAR(0) NOT NULL LOCALIZABLE PRIMARY KEY `Property`)',
      'CREATE TABLE `Directory` (`Directory` CHAR(72) NOT NULL, `Directory_Parent` CHAR(72), `DefaultDir` CHAR(255) NOT NULL LOCALIZABLE PRIMARY KEY `Directory`)',
      'CREATE TABLE `Component` (`Component` CHAR(72) NOT NULL, `ComponentId` CHAR(38), `Directory_` CHAR(72) NOT NULL, `Attributes` SHORT NOT NULL, `Condition` CHAR(255), `KeyPath` CHAR(72) PRIMARY KEY `Component`)',
      'CREATE TABLE `Feature` (`Feature` CHAR(38) NOT NULL, `Feature_Parent` CHAR(38), `Title` CHAR(64) LOCALIZABLE, `Description` CHAR(255) LOCALIZABLE, `Display` SHORT, `Level` SHORT NOT NULL, `Directory_` CHAR(72), `Attributes` SHORT NOT NULL PRIMARY KEY `Feature`)',
      'CREATE TABLE `FeatureComponents` (`Feature_` CHAR(38) NOT NULL, `Component_` CHAR(72) NOT NULL PRIMARY KEY `Feature_`, `Component_`)',
      'CREATE TABLE `File` (`File` CHAR(72) NOT NULL, `Component_` CHAR(72) NOT NULL, `FileName` CHAR(255) NOT NULL LOCALIZABLE, `FileSize` LONG NOT NULL, `Version` CHAR(72), `Language` CHAR(20), `Attributes` SHORT, `Sequence` SHORT NOT NULL PRIMARY KEY `File`)',
      'CREATE TABLE `Media` (`DiskId` SHORT NOT NULL, `LastSequence` SHORT NOT NULL, `DiskPrompt` CHAR(64) LOCALIZABLE, `Cabinet` CHAR(255), `VolumeLabel` CHAR(32), `Source` CHAR(72) PRIMARY KEY `DiskId`)',
      'CREATE TABLE `CreateFolder` (`Directory_` CHAR(72) NOT NULL, `Component_` CHAR(72) NOT NULL PRIMARY KEY `Directory_`, `Component_`)',
      'CREATE TABLE `MsiLockPermissionsEx` (`MsiLockPermissionsEx` CHAR(72) NOT NULL, `LockObject` CHAR(72) NOT NULL, `Table` CHAR(32) NOT NULL, `SDDLText` CHAR(0) NOT NULL LOCALIZABLE, `Condition` CHAR(255) PRIMARY KEY `MsiLockPermissionsEx`)',
      'CREATE TABLE `MsiFileHash` (`File_` CHAR(72) NOT NULL, `Options` SHORT NOT NULL, `HashPart1` LONG NOT NULL, `HashPart2` LONG NOT NULL, `HashPart3` LONG NOT NULL, `HashPart4` LONG NOT NULL PRIMARY KEY `File_`)',
      'CREATE TABLE `Registry` (`Registry` CHAR(72) NOT NULL, `Root` SHORT NOT NULL, `Key` CHAR(255) NOT NULL LOCALIZABLE, `Name` CHAR(255) LOCALIZABLE, `Value` CHAR(0) LOCALIZABLE, `Component_` CHAR(72) NOT NULL PRIMARY KEY `Registry`)',
      'CREATE TABLE `RemoveFile` (`FileKey` CHAR(72) NOT NULL, `Component_` CHAR(72) NOT NULL, `FileName` CHAR(255) LOCALIZABLE, `DirProperty` CHAR(72) NOT NULL, `InstallMode` SHORT NOT NULL PRIMARY KEY `FileKey`)',
      'CREATE TABLE `Shortcut` (`Shortcut` CHAR(72) NOT NULL, `Directory_` CHAR(72) NOT NULL, `Name` CHAR(128) NOT NULL LOCALIZABLE, `Component_` CHAR(72) NOT NULL, `Target` CHAR(255), `Arguments` CHAR(255), `Description` CHAR(255) LOCALIZABLE, `Hotkey` SHORT, `Icon_` CHAR(72), `IconIndex` SHORT, `ShowCmd` SHORT, `WkDir` CHAR(72), `DisplayResourceDLL` CHAR(255), `DisplayResourceId` LONG, `DescriptionResourceDLL` CHAR(255), `DescriptionResourceId` LONG PRIMARY KEY `Shortcut`)',
      'CREATE TABLE `Upgrade` (`UpgradeCode` CHAR(38) NOT NULL, `VersionMin` CHAR(20), `VersionMax` CHAR(20), `Language` CHAR(255), `Attributes` LONG NOT NULL, `Remove` CHAR(255), `ActionProperty` CHAR(72) NOT NULL PRIMARY KEY `UpgradeCode`, `VersionMin`, `VersionMax`, `Language`, `Attributes`)',
      'CREATE TABLE `LaunchCondition` (`Condition` CHAR(255) NOT NULL, `Description` CHAR(255) NOT NULL LOCALIZABLE PRIMARY KEY `Condition`)',
      'CREATE TABLE `InstallExecuteSequence` (`Action` CHAR(72) NOT NULL, `Condition` CHAR(255), `Sequence` SHORT PRIMARY KEY `Action`)',
      'CREATE TABLE `InstallUISequence` (`Action` CHAR(72) NOT NULL, `Condition` CHAR(255), `Sequence` SHORT PRIMARY KEY `Action`)',
      'CREATE TABLE `Icon` (`Name` CHAR(72) NOT NULL, `Data` OBJECT NOT NULL PRIMARY KEY `Name`)',
      'CREATE TABLE `AppSearch` (`Property` CHAR(72) NOT NULL, `Signature_` CHAR(72) NOT NULL PRIMARY KEY `Property`, `Signature_`)',
      'CREATE TABLE `RegLocator` (`Signature_` CHAR(72) NOT NULL, `Root` SHORT NOT NULL, `Key` CHAR(255) NOT NULL, `Name` CHAR(255), `Type` SHORT PRIMARY KEY `Signature_`)',
      'CREATE TABLE `DrLocator` (`Signature_` CHAR(72) NOT NULL, `Parent` CHAR(72), `Path` CHAR(255), `Depth` SHORT PRIMARY KEY `Signature_`, `Parent`, `Path`)',
      'CREATE TABLE `Signature` (`Signature` CHAR(72) NOT NULL, `FileName` CHAR(255) NOT NULL, `MinVersion` CHAR(20), `MaxVersion` CHAR(20), `MinSize` LONG, `MaxSize` LONG, `MinDate` LONG, `MaxDate` LONG, `Languages` CHAR(255) PRIMARY KEY `Signature`)',
      'CREATE TABLE `Dialog` (`Dialog` CHAR(72) NOT NULL, `HCentering` SHORT NOT NULL, `VCentering` SHORT NOT NULL, `Width` SHORT NOT NULL, `Height` SHORT NOT NULL, `Attributes` LONG, `Title` CHAR(128) LOCALIZABLE, `Control_First` CHAR(50) NOT NULL, `Control_Default` CHAR(50), `Control_Cancel` CHAR(50) PRIMARY KEY `Dialog`)',
      'CREATE TABLE `Control` (`Dialog_` CHAR(72) NOT NULL, `Control` CHAR(50) NOT NULL, `Type` CHAR(20) NOT NULL, `X` SHORT NOT NULL, `Y` SHORT NOT NULL, `Width` SHORT NOT NULL, `Height` SHORT NOT NULL, `Attributes` LONG, `Property` CHAR(50), `Text` CHAR(0) LOCALIZABLE, `Control_Next` CHAR(50), `Help` CHAR(50) LOCALIZABLE PRIMARY KEY `Dialog_`, `Control`)',
      'CREATE TABLE `ControlEvent` (`Dialog_` CHAR(72) NOT NULL, `Control_` CHAR(50) NOT NULL, `Event` CHAR(50) NOT NULL, `Argument` CHAR(0) NOT NULL, `Condition` CHAR(255) NOT NULL, `Ordering` SHORT PRIMARY KEY `Dialog_`, `Control_`, `Event`, `Argument`, `Condition`)',
      'CREATE TABLE `EventMapping` (`Dialog_` CHAR(72) NOT NULL, `Control_` CHAR(50) NOT NULL, `Event` CHAR(50) NOT NULL, `Attribute` CHAR(50) NOT NULL PRIMARY KEY `Dialog_`, `Control_`, `Event`)',
      'CREATE TABLE `TextStyle` (`TextStyle` CHAR(72) NOT NULL, `FaceName` CHAR(32) NOT NULL, `Size` SHORT NOT NULL, `Color` LONG, `StyleBits` SHORT PRIMARY KEY `TextStyle`)'
    )
    foreach($sql in $statements){
        Invoke-MsiAuthorSql $Context $sql
        $table=[regex]::Match($sql,'CREATE TABLE `([^`]+)`').Groups[1].Value
        $Context.Columns[$table]=@([regex]::Matches($sql,'`([^`]+)`\s+(?:CHAR|SHORT|LONG|OBJECT)')|ForEach-Object {$_.Groups[1].Value})
    }
}
function Add-MsiAuthorUI($Context){
    Add-MsiAuthorRow $Context 'TextStyle' @('SakerFont','Segoe UI',10,$null,0)
    Add-MsiAuthorRow $Context 'TextStyle' @('SakerTitle','Segoe UI',18,$null,1)
    Add-MsiAuthorRow $Context 'Property' @('DefaultUIFont','SakerFont')
    Add-MsiAuthorRow $Context 'Dialog' @('WelcomeDlg',50,50,370,270,3,'[ProductName] Setup','Install','Install','Cancel')
    Add-MsiAuthorRow $Context 'Control' @('WelcomeDlg','Title','Text',20,20,330,35,3,$null,'{\SakerTitle}[ProductName]',$null,$null)
    Add-MsiAuthorRow $Context 'Control' @('WelcomeDlg','Description','Text',20,65,330,105,3,$null,'Install Saker in C:\Program Files\Saker. Existing MSI profiles, extensions and downloaded files are kept. Upgrading an older alpha changes the browser path: approve its new path in your password manager if requested. This x64 alpha uses emulation on Windows ARM.',$null,$null)
    Add-MsiAuthorRow $Context 'Control' @('WelcomeDlg','Install','PushButton',230,240,65,18,3,$null,'Continue','Cancel',$null)
    Add-MsiAuthorRow $Context 'Control' @('WelcomeDlg','Cancel','PushButton',300,240,55,18,3,$null,'Cancel','Install',$null)
    Add-MsiAuthorRow $Context 'ControlEvent' @('WelcomeDlg','Install','EndDialog','Return','1',1)
    Add-MsiAuthorRow $Context 'ControlEvent' @('WelcomeDlg','Cancel','EndDialog','Exit','1',1)
    Add-MsiAuthorRow $Context 'Dialog' @('ProgressDlg',50,50,370,200,1,'[ProductName] Setup','Title',$null,$null)
    Add-MsiAuthorRow $Context 'Control' @('ProgressDlg','Title','Text',20,20,330,30,3,$null,'{\SakerTitle}Applying changes',$null,$null)
    Add-MsiAuthorRow $Context 'Control' @('ProgressDlg','Status','Text',20,65,330,45,3,$null,'Windows Installer is updating the application. Your profile data is retained.',$null,$null)
    Add-MsiAuthorRow $Context 'Control' @('ProgressDlg','Progress','ProgressBar',20,125,330,15,65537,$null,$null,$null,$null)
    Add-MsiAuthorRow $Context 'EventMapping' @('ProgressDlg','Progress','SetProgress','Progress')
    Add-MsiAuthorRow $Context 'EventMapping' @('ProgressDlg','Status','ActionText','Text')
    Add-MsiAuthorRow $Context 'Dialog' @('ExitDlg',50,50,370,210,3,'[ProductName] Setup','Finish','Finish','Finish')
    Add-MsiAuthorRow $Context 'Control' @('ExitDlg','Title','Text',20,20,330,35,3,$null,'{\SakerTitle}Setup complete',$null,$null)
    Add-MsiAuthorRow $Context 'Control' @('ExitDlg','Description','Text',20,70,330,65,3,$null,'Windows Installer has completed the requested change. Your browsing profiles have been retained.',$null,$null)
    Add-MsiAuthorRow $Context 'Control' @('ExitDlg','Finish','PushButton',285,175,65,18,3,$null,'Finish','Finish',$null)
    Add-MsiAuthorRow $Context 'ControlEvent' @('ExitDlg','Finish','EndDialog','Return','1',1)
    foreach($row in @(@('FindRelatedProducts',$null,25),@('AppSearch',$null,50),@('LaunchConditions',$null,100),@('CostInitialize',$null,800),@('FileCost',$null,900),@('CostFinalize',$null,1000),@('WelcomeDlg','NOT (REMOVE="ALL")',1230),@('ProgressDlg',$null,1280),@('ExecuteAction',$null,1300),@('ExitDlg',$null,-1))){Add-MsiAuthorRow $Context 'InstallUISequence' $row}
}
Export-ModuleMember -Function Open-MsiAuthorDatabase,Invoke-MsiAuthorSql,Add-MsiAuthorRow,Add-MsiAuthorStream,Set-MsiAuthorSummary,Initialize-MsiAuthorSchema,Add-MsiAuthorUI,Get-SakerProtectedObjectSecurityDescriptor,Assert-SakerMsiPayloadSecurity
