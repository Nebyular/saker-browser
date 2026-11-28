param([Parameter(Mandatory)][string]$Project, [Parameter(Mandatory)][string]$ApprovedHelper, [Parameter(Mandatory)][string]$Work)
# TK7: runs SakerBrowser.csproj's own CheckUpdateHelperTrustSchema target (copied verbatim
# from the project file, with its allow-list) in a scratch project, for each case.
$ErrorActionPreference = 'Stop'
if (Test-Path $Work) { throw 'Use a fresh work directory.' }
[xml]$source = Get-Content $Project -Raw
$ns = $source.Project
$list = $ns.PropertyGroup | Where-Object { $_.SakerSchema3UpdateHelpers } | Select-Object -First 1
$target = $ns.Target | Where-Object { $_.Name -eq 'CheckUpdateHelperTrustSchema' }
if (-not $list -or -not $target) { throw 'Guard not found in the project file.' }
$passed = 0
function Case($name, $schema, $helper, [bool]$expectError) {
  $dir = Join-Path $Work ($script:passed + 1); New-Item -ItemType Directory -Force "$dir\Assets\UpdateHelper" | Out-Null
  Set-Content "$dir\Assets\SakerUpdates.json" "{ `"schemaVersion`": $schema }" -Encoding UTF8
  if ($helper) { Copy-Item $helper "$dir\Assets\UpdateHelper\SakerUpdateHelper.exe" }
  $proj = "<Project>$($list.OuterXml)$($target.OuterXml.Replace('BeforeTargets=""PrepareForBuild""', ''))<Target Name=""Build"" DependsOnTargets=""CheckUpdateHelperTrustSchema"" /></Project>"
  Set-Content "$dir\guard.proj" $proj -Encoding UTF8
  $out = & dotnet msbuild "$dir\guard.proj" -nologo -v:q 2>&1 | Out-String
  $failed = $LASTEXITCODE -ne 0
  if ($failed -ne $expectError) { throw "FAILED: $name`n$out" }
  $script:passed++; "ok  $name"
}
$fake = Join-Path $Work 'not-approved.exe'; New-Item -ItemType Directory -Force $Work | Out-Null; [IO.File]::WriteAllBytes($fake, [byte[]](1..64))
Case 'schema 3 with the approved helper builds (upper-case GetFileHash matched)' 3 $ApprovedHelper $false
Case 'schema 3 with an unlisted helper (stands for R7, R8 or anything else) fails' 3 $fake $true
Case 'schema 3 without a bundled helper fails' 3 $null $true
Case 'schema 2 with any helper builds' 2 $fake $false
"Helper guard passed $passed cases."
