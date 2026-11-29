$name = 'PicoHeadlessDisplay'
$programFiles = [Environment]::GetFolderPath([Environment+SpecialFolder]::ProgramFiles)
$folder = Join-Path $programFiles $name
$managedVdd = Join-Path $folder 'vdd'
$regKey = 'SOFTWARE\MikeTheTech\VirtualDisplayDriver'
$regValue = 'VDDPATH'
$marker = 'PicoHeadlessDisplay adaptive mode package format 1'
$admins = [Security.Principal.SecurityIdentifier]::new('S-1-5-32-544')

function Assert-NativeAdmin {
    if (![Environment]::Is64BitProcess -or $env:PROCESSOR_ARCHITECTURE -ne 'AMD64') { throw 'Run x64 Windows PowerShell in the local desktop session.' }
    $me = [Security.Principal.WindowsIdentity]::GetCurrent()
    if (!([Security.Principal.WindowsPrincipal]::new($me)).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        throw 'Open PowerShell as administrator using your own Windows account.'
    }
    if ((Get-Item -LiteralPath $programFiles).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Program Files is a reparse point.' }
    return $me
}

function Protect-Folder([string]$Path) {
    $acl = [Security.AccessControl.DirectorySecurity]::new()
    $acl.SetAccessRuleProtection($true, $false)
    $acl.SetOwner($admins)
    $inherit = [Security.AccessControl.InheritanceFlags]'ContainerInherit, ObjectInherit'
    $propagation = [Security.AccessControl.PropagationFlags]::None
    $access = [Security.AccessControl.AccessControlType]::Allow
    foreach ($id in @('S-1-5-32-544','S-1-5-18','S-1-5-32-545','S-1-5-19','S-1-5-20')) {
        $rights = if ($id -in @('S-1-5-32-544','S-1-5-18')) { 'FullControl' } else { 'ReadAndExecute' }
        $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new([Security.Principal.SecurityIdentifier]::new($id),
            [Security.AccessControl.FileSystemRights]$rights,$inherit,$propagation,$access))
    }
    Set-Acl -LiteralPath $Path -AclObject $acl
}

function Set-AdminOwner([string]$Path) {
    $acl = Get-Acl -LiteralPath $Path
    $acl.SetOwner($admins)
    Set-Acl -LiteralPath $Path -AclObject $acl
    if ((Get-Acl -LiteralPath $Path).GetOwner([Security.Principal.SecurityIdentifier]).Value -ne $admins.Value) {
        throw 'Could not verify the protected file owner.'
    }
}

function Read-VddPath {
    $machine = [Microsoft.Win32.RegistryKey]::OpenBaseKey('LocalMachine','Registry64')
    try {
        $key = $machine.OpenSubKey($regKey)
        if (!$key) { return [pscustomobject]@{ Present=$false; Path=$null } }
        try {
            if ($key.GetValueNames() -notcontains $regValue) { return [pscustomobject]@{ Present=$false; Path=$null } }
            if ($key.GetValueKind($regValue) -ne [Microsoft.Win32.RegistryValueKind]::String) { throw 'Unexpected upstream VDDPATH registry type.' }
            return [pscustomobject]@{ Present=$true; Path=[string]$key.GetValue($regValue) }
        } finally { $key.Dispose() }
    } finally { $machine.Dispose() }
}

function Write-VddPath($State) {
    $machine = [Microsoft.Win32.RegistryKey]::OpenBaseKey('LocalMachine','Registry64')
    try {
        $key = $machine.CreateSubKey($regKey)
        try {
            if ($State.Present) { $key.SetValue($regValue,[string]$State.Path,[Microsoft.Win32.RegistryValueKind]::String) }
            else { $key.DeleteValue($regValue,$false) }
        } finally { $key.Dispose() }
    } finally { $machine.Dispose() }
}
