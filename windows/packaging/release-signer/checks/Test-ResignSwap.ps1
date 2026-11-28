param([string]$Workflow, [string]$Signer, [string]$Old, [string]$New, [string]$Bad, [string]$Diff, [string]$Work, [string]$Tag = "v0.1.2")
# Runs the re-sign workflow's own Complete-Swap helper against a fake GitHub (in-memory
# assets) and the fixture signer's keyless verify, for every interrupted state.
$ErrorActionPreference = 'Stop'
$text = Get-Content $Workflow -Raw
$start = $text.IndexOf("@'"); $end = $text.IndexOf("'@", $start)
$lines = $text.Substring($start + 2, $end - $start - 2) -split "`r?`n" | Where-Object { $_.Trim() -ne '' }
$indent = ($lines | ForEach-Object { $_.Length - $_.TrimStart().Length } | Measure-Object -Minimum).Minimum
$helper = ($text.Substring($start + 2, $end - $start - 2) -split "`r?`n" | ForEach-Object { if ($_.Length -ge $indent) { $_.Substring($indent) } else { $_.TrimStart() } }) -join "`n"
New-Item -ItemType Directory -Force "$Work\signer" | Out-Null
Copy-Item "$Signer\*" "$Work\signer" -Recurse -Force
$env:RUNNER_TEMP = $Work; $env:GITHUB_REPOSITORY = 'Nebyular/saker-browser'
$script:assets = [ordered]@{}; $script:nextId = 1; $script:zeroRun = 0; $script:maxZero = 0
function Set-Assets($map) { $script:assets = [ordered]@{}; foreach ($k in $map.Keys) { $script:assets[[string]$script:nextId] = @{ name = $k; file = $map[$k] }; $script:nextId++ } }
function Get-Names { @($script:assets.Values | ForEach-Object { $_.name } | Sort-Object) -join ',' }
function Note-State { if (@($script:assets.Values | Where-Object { $_.name -ceq 'Saker-update-x64.json' }).Count -eq 0) { $script:zeroRun++ } else { $script:zeroRun = 0 }; if ($script:zeroRun -gt $script:maxZero) { $script:maxZero = $script:zeroRun } }
function gh {
  $method = 'GET'; $out = $null; $inFile = $null; $fields = @{}; $path = $null
  for ($i = 0; $i -lt $args.Count; $i++) {
    switch -casesensitive ($args[$i]) { 'api' {} '-X' { $method = $args[++$i] } '-H' { $i++ } '--output' { $out = $args[++$i] } '--input' { $inFile = $args[++$i] } '-f' { $kv = $args[++$i] -split '=', 2; $fields[$kv[0]] = $kv[1] } default { $path = $args[$i] } }
  }
  $global:LASTEXITCODE = 0
  if ($path -match 'releases/tags/') { return (@{ id = 1; assets = @($script:assets.Keys | ForEach-Object { @{ id = $_; name = $script:assets[$_].name } }) } | ConvertTo-Json -Depth 4) }
  if ($path -match 'assets\?name=(.+)$') { if (@($script:assets.Values | Where-Object { $_.name -ceq $Matches[1] }).Count) { $global:LASTEXITCODE = 1; return }; $script:assets[[string]$script:nextId] = @{ name = $Matches[1]; file = $inFile }; $script:nextId++; Note-State; return '{}' }
  if ($path -match 'releases/assets/(\d+)$') {
    $id = $Matches[1]
    if ($method -eq 'GET') { Copy-Item $script:assets[$id].file $out -Force; return }
    if ($method -eq 'PATCH') { if (@($script:assets.Values | Where-Object { $_.name -ceq $fields.name }).Count) { $global:LASTEXITCODE = 1; return }; $script:assets[$id].name = $fields.name; Note-State; return '{}' }
    if ($method -eq 'DELETE') { $script:assets.Remove($id); Note-State; return '' }
  }
  throw "fake gh: unexpected call $($args -join ' ')"
}
Invoke-Expression $helper

$passed = 0
# expectFile: the copy left under the real name ($null: none). On a refusal nothing may change.
function Case($name, $start, $expectNames, $expectFile, [bool]$expectThrow = $false) {
  Set-Assets $start; $before = Get-Names; $script:maxZero = 0; $script:zeroRun = 0; $threw = $false
  try { Complete-Swap $Tag } catch { $threw = $true }
  $current = @($script:assets.Values | Where-Object { $_.name -ceq 'Saker-update-x64.json' })
  $kept = if ($current.Count -eq 1) { $current[0].file } else { $null }
  $ok = ($threw -eq $expectThrow) -and ((Get-Names) -ceq $expectNames) -and ($current.Count -le 1) -and ($kept -eq $expectFile) -and (-not $expectThrow -or (Get-Names) -ceq $before)
  if (-not $expectThrow -and $before -match '(^|,)Saker-update-x64\.json(,|$)') { $ok = $ok -and $script:maxZero -le 1 }
  if (-not $ok) { throw "FAILED: $name (names $(Get-Names), threw $threw, longest zero-manifest run $($script:maxZero))" }
  $script:passed++; "ok  $name"
}
$m = 'Saker-update-x64.json'
Case 'fresh upload (.new beside the manifest) completes' ([ordered]@{ $m = $Old; "$m.new" = $New }) $m $New
Case 'interrupted between the renames (.old + .new) completes' ([ordered]@{ "$m.old" = $Old; "$m.new" = $New }) $m $New
Case 'interrupted before the delete (manifest + .old) cleans up' ([ordered]@{ $m = $New; "$m.old" = $Old }) $m $New
Case 'only .old left is restored' ([ordered]@{ "$m.old" = $Old }) $m $Old
Case 'a .new that is not authentic for the tag is removed, manifest kept' ([ordered]@{ $m = $Old; "$m.new" = $Bad }) $m $Old
Case 'a bad .new beside .old: old restored' ([ordered]@{ "$m.old" = $Old; "$m.new" = $Bad }) $m $Old
Case 'an older .new beside a newer manifest is removed' ([ordered]@{ $m = $New; "$m.new" = $Old }) $m $New
Case 'nothing pending: untouched' ([ordered]@{ $m = $Old }) $m $Old
Case 'GS16: manifest, .old and .new all present, .new newest' ([ordered]@{ $m = $Old; "$m.old" = $Old; "$m.new" = $New }) $m $New
Case 'GS16: manifest, .old and .new all present, manifest newest' ([ordered]@{ $m = $New; "$m.old" = $Old; "$m.new" = $Old }) $m $New
Case 'GS16: manifest, .old and .new all present, .old newest' ([ordered]@{ $m = $Old; "$m.old" = $New; "$m.new" = $Old }) $m $New
Case 'GS17: a lone fresh .new is promoted' ([ordered]@{ "$m.new" = $New }) $m $New
Case 'GS17: a lone stale .new is not promoted (manual check)' ([ordered]@{ "$m.new" = $Old }) "$m.new" $null $true
Case 'copies of different releases: manual check, nothing changed' ([ordered]@{ $m = $Old; "$m.new" = $Diff }) "$m,$m.new" $Old $true
Case 'no authentic copy: manual check, nothing changed' ([ordered]@{ "$m.old" = $Bad; "$m.new" = $Bad }) "$m.new,$m.old" $null $true
"Swap harness passed $passed cases (with a manifest present, never more than one operation without one)."
