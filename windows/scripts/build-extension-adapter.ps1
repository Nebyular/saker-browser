[CmdletBinding()]
param([string]$OutputDirectory)
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
$root=[IO.Path]::GetFullPath((Split-Path $PSScriptRoot -Parent))
if(-not $OutputDirectory){$OutputDirectory=Join-Path $root 'artifacts\extension-adapter\x64'}
$OutputDirectory=[IO.Path]::GetFullPath($OutputDirectory)
$workspaceNativeOutput=[IO.Path]::GetFullPath((Join-Path $root 'artifacts\extension-adapter\x64'))
if(-not [StringComparer]::OrdinalIgnoreCase.Equals($OutputDirectory.TrimEnd('\'),$workspaceNativeOutput.TrimEnd('\'))){throw 'Build the native adapter in this workspace output directory.'}
$vswhere=Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
if(-not (Test-Path -LiteralPath $vswhere)){throw 'Visual Studio Installer vswhere.exe is required.'}
$installation=& $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if(-not $installation){throw 'Visual Studio C++ x64 build tools were not found.'}
$dev=Join-Path $installation 'Common7\Tools\VsDevCmd.bat'
$source=Join-Path $root 'native\extensions\ExtensionAdapter.cpp'
$formValueHeader=Join-Path $root 'native\extensions\BrowserFormValues.h'
foreach($path in @($dev,$source,$formValueHeader,$OutputDirectory)){if($path.Contains('"') -or $path.Contains('%') -or $path.Contains("`r") -or $path.Contains("`n")){throw 'Unsupported build path characters.'}}
if(-not [IO.File]::Exists($formValueHeader)){throw 'The browser saved-form-value header is required.'}
New-Item -ItemType Directory -Path $OutputDirectory -Force | Out-Null
$binary=Join-Path $OutputDirectory 'FluentExtensionAdapter.dll'
$batch=Join-Path $OutputDirectory 'build.cmd'
$commands=@(
    '@echo off',
    "call `"$dev`" -arch=x64 -host_arch=x64",
    'if errorlevel 1 exit /b %errorlevel%',
    "cl.exe /nologo /std:c++20 /EHsc /W4 /WX /O2 /MT /LD /DUNICODE /D_UNICODE `"$source`" /Fo`"$OutputDirectory\ExtensionAdapter.obj`" /link /OUT:`"$binary`" /IMPLIB:`"$OutputDirectory\FluentExtensionAdapter.lib`" /DYNAMICBASE /NXCOMPAT /GUARD:CF winhttp.lib bcrypt.lib",
    'exit /b %errorlevel%'
)
[IO.File]::WriteAllLines($batch,$commands,[Text.Encoding]::ASCII)
& $env:ComSpec /d /c $batch
if($LASTEXITCODE -ne 0){throw "Native extension adapter build failed: $LASTEXITCODE"}
$record=[ordered]@{Architecture='x64';EngineCommit='94331b54872887052182d8c70db0bfe4ce214d77';Source=$source;SourceSHA256=(Get-FileHash -LiteralPath $source).Hash.ToLowerInvariant();Binary=$binary;BinarySHA256=(Get-FileHash -LiteralPath $binary).Hash.ToLowerInvariant();BuiltUtc=[DateTime]::UtcNow.ToString('o');RuntimeTested=$false}
$record.Inputs=@(@(Get-Item -LiteralPath $source)+@(Get-ChildItem -LiteralPath (Split-Path $source -Parent) -File -Filter '*.h')|Sort-Object FullName|ForEach-Object {[ordered]@{Path=[IO.Path]::GetRelativePath($root,$_.FullName).Replace('\','/');SHA256=(Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant()}})
$record.FormValueHeaderSHA256=(Get-FileHash -LiteralPath $formValueHeader -Algorithm SHA256).Hash.ToLowerInvariant()
$record.NativeExtensionCreationABI=2
$record | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $OutputDirectory 'build.json') -Encoding utf8
$record | ConvertTo-Json
