param(
    [ValidatePattern('^[0-9]+\.[0-9]+\.[0-9]+$')][string]$Version = '0.2.0',
    [string]$DriverArchive
)
$ErrorActionPreference = 'Stop'
$csc = Join-Path $env:SystemRoot 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (!(Test-Path -LiteralPath $csc -PathType Leaf)) { throw 'The x64 .NET Framework compiler was not found.' }
$source = @(Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot 'src') -Filter '*.cs' -File | Sort-Object Name | ForEach-Object FullName)
if (!$source.Count) { throw 'No application source files were found.' }
$out = Join-Path $PSScriptRoot 'dist'
New-Item -ItemType Directory -Path $out -Force | Out-Null
$name = 'PicoHeadlessDisplay-v' + $Version + '-win-x64'
$zip = Join-Path $out ($name + '.zip')
$setupExe = Join-Path $out ('PicoHeadlessSetup-v' + $Version + '-win-x64.exe')
if ((Test-Path -LiteralPath $zip) -or (Test-Path -LiteralPath $setupExe)) { throw 'This version is already built. Use a new version or move the existing artifacts aside.' }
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
$upstream = 'https://github.com/VirtualDrivers/Virtual-Display-Driver/releases/download/25.7.23/VirtualDisplayDriver-x86.Driver.Only.zip'
$driverDigest = 'E24210692B442B39AF763536330CE78B423F19342B7A7792C26DE3944E418B3A'
if (!$DriverArchive) {
    $DriverArchive = Join-Path (Join-Path $PSScriptRoot 'artifacts') 'MttVDD-25.7.23.zip'
    if (!(Test-Path -LiteralPath $DriverArchive)) { Invoke-WebRequest -Uri $upstream -OutFile $DriverArchive -UseBasicParsing }
}
$DriverArchive = (Resolve-Path -LiteralPath $DriverArchive).Path
if ((Get-FileHash -LiteralPath $DriverArchive -Algorithm SHA256).Hash -ne $driverDigest) { throw 'Upstream driver ZIP checksum mismatch.' }
$setupStage = Join-Path (Join-Path $PSScriptRoot 'artifacts') ('setup-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $setupStage | Out-Null
Add-Type -AssemblyName System.IO.Compression.FileSystem
$driverZip = [IO.Compression.ZipFile]::OpenRead($DriverArchive)
try {
    $catalog = Join-Path $setupStage 'mttvdd.cat'
    $entry = $driverZip.GetEntry('VirtualDisplayDriver/mttvdd.cat')
    if (!$entry) { throw 'The driver package did not contain its signed catalog.' }
    [IO.Compression.ZipFileExtensions]::ExtractToFile($entry,$catalog)
    $signature = Get-AuthenticodeSignature -LiteralPath $catalog
    if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Subject -notlike 'CN=SignPath Foundation,*') {
        throw 'The embedded driver catalog does not have the expected valid signature.'
    }
} finally { $driverZip.Dispose() }
$setupSource = @(Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot 'setup') -Filter '*.cs' -File | Sort-Object Name | ForEach-Object FullName)
$license = Join-Path $PSScriptRoot 'third-party\VirtualDisplayDriver.LICENSE.txt'
$resources = @("/resource:$guard,embedded.guard", "/resource:$status,embedded.status", "/resource:$DriverArchive,embedded.mttvdd.zip", "/resource:$license,embedded.driver-license")
$refs = @('/reference:System.Windows.Forms.dll','/reference:System.Drawing.dll','/reference:System.IO.Compression.dll','/reference:System.Web.Extensions.dll','/reference:Microsoft.CSharp.dll')
$inspector = Join-Path $setupStage 'PicoHeadlessSetupInspect.exe'
& $csc @flags @refs @resources /main:PicoSetup /target:exe ("/out:" + $inspector) @source @setupSource
if ($LASTEXITCODE) { throw "Setup inspection build failed: $LASTEXITCODE" }
& $inspector --verify-payload
if ($LASTEXITCODE) { throw 'Setup payload verification failed.' }
$manifestPath = Join-Path $PSScriptRoot 'setup\Setup.manifest'
& $csc @flags @refs @resources /main:PicoSetup /target:winexe ("/out:" + $setupExe) ("/win32manifest:" + $manifestPath) @source @setupSource
if ($LASTEXITCODE) { throw "Setup build failed: $LASTEXITCODE" }
foreach ($path in @('README.md','THIRD_PARTY_NOTICES.md','scripts\Install.ps1','scripts\Install.Common.ps1','scripts\Uninstall.ps1','scripts\Prepare.cmd','scripts\Status.cmd')) {
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot $path) -Destination $stage
}
$manifest = @($guard,$status) | ForEach-Object { (Get-FileHash -LiteralPath $_ -Algorithm SHA256).Hash + '  ' + [IO.Path]::GetFileName($_) }
[IO.File]::WriteAllLines((Join-Path $stage 'payload.sha256'),[string[]]$manifest,[Text.Encoding]::ASCII)
$files = @(Get-ChildItem -LiteralPath $stage -File | Sort-Object Name | ForEach-Object FullName)
Compress-Archive -LiteralPath $files -DestinationPath $zip -CompressionLevel Optimal
$sha = (Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash.ToLowerInvariant()
[IO.File]::WriteAllText($zip + '.sha256', $sha + '  ' + [IO.Path]::GetFileName($zip) + [Environment]::NewLine,[Text.Encoding]::ASCII)
$manifestLines = @($setupExe,$zip) | ForEach-Object { (Get-FileHash -LiteralPath $_ -Algorithm SHA256).Hash.ToLowerInvariant() + '  ' + [IO.Path]::GetFileName($_) }
[IO.File]::WriteAllLines((Join-Path $out ('SHA256SUMS-v' + $Version + '.txt')),[string[]]$manifestLines,[Text.Encoding]::ASCII)
Write-Output "Setup: $setupExe"
Write-Output "ZIP: $zip"
Write-Output "SHA256: $sha"
