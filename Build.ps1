param([ValidatePattern('^[0-9]+\.[0-9]+\.[0-9]+$')][string]$Version = '0.1.0')
$ErrorActionPreference = 'Stop'
$csc = Join-Path $env:SystemRoot 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (!(Test-Path -LiteralPath $csc -PathType Leaf)) { throw 'The x64 .NET Framework compiler was not found.' }
$source = @(Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot 'src') -Filter '*.cs' -File | Sort-Object Name | ForEach-Object FullName)
if (!$source.Count) { throw 'No application source files were found.' }
$out = Join-Path $PSScriptRoot 'dist'
New-Item -ItemType Directory -Path $out -Force | Out-Null
$name = 'PicoHeadlessDisplay-v' + $Version + '-win-x64'
$zip = Join-Path $out ($name + '.zip')
if (Test-Path -LiteralPath $zip) { throw 'This versioned ZIP is already built. Use a new version or move the existing artifact aside.' }
$stage = Join-Path (Join-Path $PSScriptRoot 'artifacts') ('stage-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $stage -Force | Out-Null
$guard = Join-Path $stage 'PicoHeadlessDisplay.exe'
$status = Join-Path $stage 'PicoHeadlessStatus.exe'
$flags = @('/nologo','/platform:x64','/optimize+','/warnaserror+','/codepage:65001')
& $csc @flags /target:winexe ("/out:" + $guard) @source
if ($LASTEXITCODE) { throw "Guard build failed: $LASTEXITCODE" }
& $csc @flags /target:exe ("/out:" + $status) @source
if ($LASTEXITCODE) { throw "Console build failed: $LASTEXITCODE" }
& $status --self-test
if ($LASTEXITCODE) { throw 'Self-test failed.' }
foreach ($path in @('README.md','THIRD_PARTY_NOTICES.md','scripts\Install.ps1','scripts\Install.Common.ps1','scripts\Uninstall.ps1','scripts\Prepare.cmd','scripts\Status.cmd')) {
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot $path) -Destination $stage
}
$manifest = @($guard,$status) | ForEach-Object { (Get-FileHash -LiteralPath $_ -Algorithm SHA256).Hash + '  ' + [IO.Path]::GetFileName($_) }
[IO.File]::WriteAllLines((Join-Path $stage 'payload.sha256'),[string[]]$manifest,[Text.Encoding]::ASCII)
$files = @(Get-ChildItem -LiteralPath $stage -File | Sort-Object Name | ForEach-Object FullName)
Compress-Archive -LiteralPath $files -DestinationPath $zip -CompressionLevel Optimal
$sha = (Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash.ToLowerInvariant()
[IO.File]::WriteAllText($zip + '.sha256', $sha + '  ' + [IO.Path]::GetFileName($zip) + [Environment]::NewLine,[Text.Encoding]::ASCII)
Write-Output "ZIP: $zip"
Write-Output "SHA256: $sha"
