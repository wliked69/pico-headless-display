$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'Install.Common.ps1')
$null = Assert-NativeAdmin
if (!(Test-Path -LiteralPath $folder -PathType Container) -or
    ((Get-Item -LiteralPath $folder).Attributes -band [IO.FileAttributes]::ReparsePoint) -or
    (Get-Acl -LiteralPath $folder).GetOwner([Security.Principal.SecurityIdentifier]).Value -ne $admins.Value) {
    throw 'The protected adaptive package was not found.'
}
$markerPath = Join-Path $folder 'package.txt'
if (!(Test-Path -LiteralPath $markerPath -PathType Leaf) -or (Get-Content -LiteralPath $markerPath -Raw).Trim() -ne $marker) {
    throw 'This is not an installation of this package; nothing was removed.'
}
$service = New-Object -ComObject 'Schedule.Service'
$service.Connect()
$root = $service.GetFolder('\')
$task = $root.GetTasks(1) | Where-Object Name -eq $name
$current = Read-VddPath
if (!$current.Present -or $current.Path -ne $managedVdd) { throw 'VDDPATH was changed externally. Resolve that configuration before uninstalling.' }
$old = Get-Content -LiteralPath (Join-Path $folder 'vdd-path-before.json') -Raw | ConvertFrom-Json
if ($old.Present -isnot [bool] -or ($old.Present -and $old.Path -isnot [string])) { throw 'Invalid driver-path backup.' }
$exe = Join-Path $folder 'PicoHeadlessDisplay.exe'
$diag = Join-Path $folder 'PicoHeadlessStatus.exe'
$status = @(& $diag --status)
if ($LASTEXITCODE -ne 0 -or $status[0] -notmatch '^physical=[1-9][0-9]* .* picoSession=Idle .* virtual=0 node=Disabled ready=True\b') {
    throw 'Turn the physical monitor on, disconnect PICO and let the virtual display turn off before uninstalling.'
}
if ($task) {
    if ($task.Definition.Actions.Count -ne 1 -or $task.Definition.Actions.Item(1).Path -ne $exe -or
        $task.Definition.Actions.Item(1).Arguments -ne '--guard') { throw 'The scheduled task is not the expected guard.' }
    $task.Stop(0)
    for ($i=0; $i -lt 20; $i++) {
        if (!(@(Get-Process -Name PicoHeadlessDisplay -ErrorAction SilentlyContinue | Where-Object Path -eq $exe).Count)) { break }
        Start-Sleep -Milliseconds 400
    }
    if ($i -ge 20) { throw 'The guard did not exit; no package files were removed.' }
    $root.DeleteTask($name,0)
}
Write-VddPath $old
if ((Test-Path -LiteralPath $managedVdd -PathType Container) -and
    !((Get-Item -LiteralPath $managedVdd).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
    $xml = Join-Path $managedVdd 'vdd_settings.xml'
    if ((Test-Path -LiteralPath $xml -PathType Leaf) -and !((Get-Item -LiteralPath $xml).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        Remove-Item -LiteralPath $xml
    }
    if (!(Get-ChildItem -LiteralPath $managedVdd -Force | Select-Object -First 1)) { Remove-Item -LiteralPath $managedVdd }
}
foreach ($file in @('PicoHeadlessDisplay.exe','PicoHeadlessStatus.exe','guard-profile.txt','guard.log','package.txt','vdd-path-before.json','last-primary-mode.txt','pending-setup-edition.txt','VirtualDisplayDriver.LICENSE.txt','Prepare.cmd')) {
    $path = Join-Path $folder $file
    if ((Test-Path -LiteralPath $path -PathType Leaf) -and !((Get-Item -LiteralPath $path).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        Remove-Item -LiteralPath $path
    }
}
if (!(Get-ChildItem -LiteralPath $folder -Force | Select-Object -First 1)) { Remove-Item -LiteralPath $folder }
'Uninstalled. The original MttVDD configuration path was restored. The driver itself was not removed.'
