# SPDX-FileCopyrightText: 2026 Jack Ford
# SPDX-License-Identifier: GPL-3.0-or-later
Set-StrictMode -Version Latest

function Get-SakerMsiBrowserHost([string]$EntryPoint){
 # A known name selects a finite tuple only after the caller authenticates the
 # stage manifest. It never supplies trust or an arbitrary executable path.
 switch -CaseSensitive ($EntryPoint){
  'SakerBrowser.exe' {return [pscustomobject]@{EntryPoint='SakerBrowser.exe';AssemblyFile='SakerBrowser.dll';OtherEntryPoint='FluentWebKit.exe';OtherAssemblyFile='FluentWebKit.dll';StageScript='scripts/stage-sakerbrowser-x64.ps1';LaunchScript='scripts/launch-sakerbrowser.ps1';ProjectFile='fluent/SakerBrowser.csproj';OtherStageScript='scripts/stage-fluent-firefox-dev-x64.ps1';OtherLaunchScript='scripts/launch-fluent-firefox-dev.ps1';OtherProjectFile='fluent/FluentWebKit.csproj'}}
  'FluentWebKit.exe' {return [pscustomobject]@{EntryPoint='FluentWebKit.exe';AssemblyFile='FluentWebKit.dll';OtherEntryPoint='SakerBrowser.exe';OtherAssemblyFile='SakerBrowser.dll';StageScript='scripts/stage-fluent-firefox-dev-x64.ps1';LaunchScript='scripts/launch-fluent-firefox-dev.ps1';ProjectFile='fluent/FluentWebKit.csproj';OtherStageScript='scripts/stage-sakerbrowser-x64.ps1';OtherLaunchScript='scripts/launch-sakerbrowser.ps1';OtherProjectFile='fluent/SakerBrowser.csproj'}}
  default {throw 'Unknown MSI browser host tuple'}
 }
}

function Assert-SakerMsiStageIdentity([Collections.IDictionary]$Manifest){
 # CLI/diagnostic capsules remain useful test evidence, but are not an actual
 # IDE stage. Do not widen this Kind to admit them when the host is renamed.
 if($Manifest.Kind-cne'compiled-firefox-extensions-developer'-or$Manifest.Architecture-cne'x64'-or$Manifest.Configuration-cne'Release'-or$Manifest.ProductionAdmissionCreated-isnot[bool]-or$Manifest.ProductionAdmissionCreated){throw 'Exact actual-IDE x64 alpha stage required'}
 if($Manifest.Contains('ActualGUIIDERebuild')-and($Manifest.ActualGUIIDERebuild-isnot[bool]-or-not$Manifest.ActualGUIIDERebuild)){throw 'An explicitly non-IDE build cannot be packaged as an IDE stage'}
 foreach($name in @('DiagnosticFork','TemporaryDiagnosticHook')){if($Manifest.Contains($name)-and($Manifest[$name]-isnot[bool]-or$Manifest[$name])){throw 'Diagnostic browser stages cannot be packaged'}}
 foreach($name in @('runtimeTested','initialStaticPreparation','nativeGenerationDispatch','retirementBarrier')){if($Manifest.AllRuntimeEvidence[$name]-isnot[bool]-or$Manifest.AllRuntimeEvidence[$name]){throw 'Broad runtime flags must remain false'}}
 Get-SakerMsiBrowserHost $Manifest.EntryPoint
}

function Assert-SakerMsiHostPayload($HostIdentity,[object[]]$Members,[string]$HostSHA256,[string]$AdapterSHA256){
 foreach($digest in @($HostSHA256,$AdapterSHA256)){if($digest-cnotmatch'^[a-f0-9]{64}$'){throw 'Exact managed host/adapter digests required'}}
 foreach($name in @($HostIdentity.EntryPoint,$HostIdentity.AssemblyFile,'FluentExtensionAdapter.dll')){
  $rows=@($Members|Where-Object {$_.Path.Equals($name,[StringComparison]::OrdinalIgnoreCase)})
  if($rows.Count-ne1-or$rows[0].Path-cne$name-or$rows[0].Bytes-le0-or$rows[0].SHA256-cnotmatch'^[a-f0-9]{64}$'){throw 'Exact selected MSI browser tuple member required'}
  if($name-ceq$HostIdentity.AssemblyFile-and$rows[0].SHA256-cne$HostSHA256){throw 'Managed host differs from the authenticated stage'}
  if($name-ceq'FluentExtensionAdapter.dll'-and$rows[0].SHA256-cne$AdapterSHA256){throw 'Native adapter differs from the authenticated stage'}
 }
 if(@($Members|Where-Object {$_.Path.Equals($HostIdentity.OtherEntryPoint,[StringComparison]::OrdinalIgnoreCase)-or$_.Path.Equals($HostIdentity.OtherAssemblyFile,[StringComparison]::OrdinalIgnoreCase)}).Count){throw 'Mixed MSI browser host tuples refused'}
}

function Assert-SakerMsiHostSources($HostIdentity,[object[]]$Sources){
 foreach($name in @($HostIdentity.StageScript,$HostIdentity.LaunchScript,$HostIdentity.ProjectFile)){
  $rows=@($Sources|Where-Object {$_.Path.Equals($name,[StringComparison]::OrdinalIgnoreCase)})
  if($rows.Count-ne1-or$rows[0].Path-cne$name-or$rows[0].Bytes-le0-or$rows[0].SHA256-cnotmatch'^[a-f0-9]{64}$'){throw 'Captured source names differ from selected MSI browser tuple'}
 }
 foreach($name in @($HostIdentity.OtherStageScript,$HostIdentity.OtherLaunchScript,$HostIdentity.OtherProjectFile)){
  if(@($Sources|Where-Object {$_.Path.Equals($name,[StringComparison]::OrdinalIgnoreCase)}).Count){throw 'Mixed captured MSI browser source identities refused'}
 }
}

Export-ModuleMember -Function Get-SakerMsiBrowserHost,Assert-SakerMsiStageIdentity,Assert-SakerMsiHostPayload,Assert-SakerMsiHostSources
