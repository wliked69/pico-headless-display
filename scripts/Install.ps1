param(
    [ValidateSet('TMP','Standard')][string]$Edition = 'TMP',
    [switch]$ProbeDisplayPortPower,
    [switch]$CheckOnly
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'Install.Common.ps1')
$osBuild = [int](Get-ItemPropertyValue -LiteralPath 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion' -Name CurrentBuild)
if ($osBuild -lt 22631) { throw 'This preview requires Windows 11 23H2 or later.' }
$guardName = 'PicoHeadlessDisplay.exe'
$diagName = 'PicoHeadlessStatus.exe'
$manifest = @(Get-Content -LiteralPath (Join-Path $PSScriptRoot 'payload.sha256'))
if ($manifest.Count -ne 2) { throw 'Invalid package checksum manifest.' }
$checksums = @{}
foreach ($line in $manifest) {
    if ($line -notmatch '^([0-9A-Fa-f]{64})  (PicoHeadlessDisplay\.exe|PicoHeadlessStatus\.exe)$') { throw 'Invalid package checksum entry.' }
    $checksums[$Matches[2]] = $Matches[1]
}
foreach ($binary in @($guardName,$diagName)) {
    if (!(Test-Path -LiteralPath (Join-Path $PSScriptRoot $binary) -PathType Leaf) -or
        (Get-FileHash -LiteralPath (Join-Path $PSScriptRoot $binary) -Algorithm SHA256).Hash -ne $checksums[$binary]) {
        throw "Binary checksum mismatch: $binary"
    }
}
$diagnostics = Join-Path $PSScriptRoot $diagName
$captureArgs = @('--capture-profile',$Edition)
if ($ProbeDisplayPortPower) { $captureArgs += '--dp-power' }
$profile = @(& $diagnostics @captureArgs)
if ($LASTEXITCODE -ne 0 -or $profile.Count -ne 10) { throw 'Could not capture a physical primary and a single signed MttVDD adapter.' }
if ($CheckOnly) {
    $profile | Where-Object { $_ -match '^(edition|power|initial-mode)=' }
    'Read-only check passed. The mode is width,height,refresh numerator,refresh denominator.'
    return
}

$identity = Assert-NativeAdmin
$service = New-Object -ComObject 'Schedule.Service'
$service.Connect()
$root = $service.GetFolder('\')
if ((Test-Path -LiteralPath $folder) -or ($root.GetTasks(1) | Where-Object Name -eq $name)) {
    throw 'An existing guard is installed. This preview does not overwrite it.'
}
$old = Read-VddPath
$changedPath = $false
$createdTask = $false
$exe = Join-Path $folder $guardName
$log = Join-Path $folder 'guard.log'
$profilePath = Join-Path $folder 'guard-profile.txt'
$backup = Join-Path $folder 'vdd-path-before.json'
$xmlPath = Join-Path $managedVdd 'vdd_settings.xml'

try {
    [void](New-Item -ItemType Directory -Path $folder)
    Protect-Folder $folder
    [void](New-Item -ItemType Directory -Path $managedVdd)
    Set-AdminOwner $managedVdd
    [IO.File]::WriteAllLines($profilePath,[string[]]$profile,[Text.Encoding]::ASCII)
    Set-AdminOwner $profilePath
    $status = @(& $diagnostics --status $profilePath)
    if ($LASTEXITCODE -ne 0 -or $status[0] -notmatch '^physical=[1-9][0-9]* .* picoSession=Idle .* node=(Started|Disabled) ready=True\b') {
        throw 'Keep the physical primary on and disconnect or close PICO Connect before installing.'
    }
    $xml = @(& $diagnostics --initial-xml $profilePath)
    if ($LASTEXITCODE -ne 0 -or !$xml.Count) { throw 'Could not produce the initial driver profile.' }
    [IO.File]::WriteAllLines($xmlPath,[string[]]$xml,[Text.Encoding]::ASCII)
    [IO.File]::WriteAllText((Join-Path $folder 'package.txt'),$marker)
    $old | ConvertTo-Json | Set-Content -LiteralPath $backup -Encoding UTF8
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot $guardName),(Join-Path $PSScriptRoot $diagName) -Destination $folder
    [IO.File]::WriteAllText($log,'')
    foreach ($path in @($exe,(Join-Path $folder $diagName),$backup,$xmlPath,$log,(Join-Path $folder 'package.txt'))) { Set-AdminOwner $path }
    foreach ($binary in @($guardName,$diagName)) {
        if ((Get-FileHash -LiteralPath (Join-Path $folder $binary) -Algorithm SHA256).Hash -ne $checksums[$binary]) { throw 'Installed binary checksum mismatch.' }
    }
    Write-VddPath ([pscustomobject]@{ Present=$true; Path=$managedVdd })
    $changedPath = $true
    if ((Read-VddPath).Path -ne $managedVdd) { throw 'Could not verify the dedicated driver configuration path.' }

    $definition = $service.NewTask(0)
    $definition.RegistrationInfo.Description = 'PICO virtual display with the last physical primary mode'
    $definition.Principal.UserId = $identity.Name
    $definition.Principal.LogonType = 3 # interactive token: stores no password
    $definition.Principal.RunLevel = 1
    $trigger = $definition.Triggers.Create(9)
    $trigger.UserId = $identity.User.Value
    $definition.Settings.ExecutionTimeLimit = 'PT0S'
    $definition.Settings.MultipleInstances = 2
    $definition.Settings.StartWhenAvailable = $true
    $definition.Settings.DisallowStartIfOnBatteries = $false
    $definition.Settings.StopIfGoingOnBatteries = $false
    $action = $definition.Actions.Create(0)
    $action.Path = $exe
    $action.Arguments = '--guard'
    $action.WorkingDirectory = $folder
    [void]$root.RegisterTaskDefinition($name,$definition,1,$identity.Name,$null,3,$null)
    $task = $root.RegisterTaskDefinition($name,$definition,2,$identity.Name,$null,3,$null)
    $createdTask = $true
    [void]$task.Run($null)
    for ($i=0; $i -lt 16; $i++) {
        if ($root.GetTask($name).State -eq 4 -and (Select-String -LiteralPath $log -SimpleMatch 'guard started (adaptive mode); prepareChannel=True' -Quiet)) { break }
        Start-Sleep -Milliseconds 500
    }
    if ($i -ge 16) { throw 'The guard did not report a ready interactive task.' }
    'Installed. The signed MttVDD and PICO application were not replaced.'
} catch {
    if ($createdTask) {
        try { $root.GetTask($name).Stop(0); $root.DeleteTask($name,0) } catch { Write-Warning 'Could not remove the task automatically.' }
    }
    if ($changedPath -and (Read-VddPath).Path -eq $managedVdd) { Write-VddPath $old }
    Write-Warning 'The protected installation directory, if created, was left for inspection. No driver was uninstalled.'
    throw
}
