param(
    [ValidateRange(1, 32)]
    [int] $Slots = 3,
    [string] $DataDirectory,
    [string] $GuestAddress,
    [switch] $InternetGuests,
    [switch] $Preview
)
$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'BaroHub.Server.psm1') -Force
if ($GuestAddress -and $InternetGuests) { throw 'Choose either one guest IPv4 address or internet guest access.' }
if ($GuestAddress -and ($GuestAddress -notmatch '^\d{1,3}(\.\d{1,3}){3}$' -or
        ![Net.IPAddress]::TryParse($GuestAddress, [ref]$null))) {
    throw 'Enter the guest public IPv4 address.'
}
$remote = if ($GuestAddress) { $GuestAddress } elseif ($InternetGuests) { 'Any' } else { 'LocalSubnet' }
$scope = if ($GuestAddress -or $InternetGuests) { 'Guest' } else { 'LAN' }
$targets = if ($DataDirectory) {
    $root = (Resolve-Path -LiteralPath $DataDirectory).Path
    $hostConfig = Read-BaroHubJson (Join-Path $root 'host.json')
    @(
        for ($i = 0; $i -lt $hostConfig.WorkerSlots; ++$i) {
            $port = $hostConfig.BasePort + 2 * $i
            [pscustomobject]@{
                Program = Join-Path $root "instances\worker-$port\DedicatedServer.exe"
                Port = $port
                QueryPort = $port + 1
            }
        }
        $entryPort = $hostConfig.BasePort + 2 * $hostConfig.WorkerSlots
        [pscustomobject]@{
            Program = Join-Path $root 'instances\authority\DedicatedServer.exe'
            Port = $entryPort
            QueryPort = $entryPort + 1
        }
    )
} else { @(0..($Slots - 1) | ForEach-Object { Get-BaroHubLanSlot $_ }) }
if ($Preview) {
    $targets | Select-Object Program, Port, QueryPort, @{Name='RemoteAddress';Expression={$remote}}
    return
}

$principal = [Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())
if (!$principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    $shell = (Get-Process -Id $PID).Path
    $arguments = '-NoProfile -File "{0}" -Slots {1}' -f $PSCommandPath, $Slots
    if ($DataDirectory) { $arguments += ' -DataDirectory "{0}"' -f $root }
    if ($GuestAddress) { $arguments += " -GuestAddress $GuestAddress" }
    if ($InternetGuests) { $arguments += ' -InternetGuests' }
    $installer = Start-Process -FilePath $shell -ArgumentList $arguments -Verb RunAs -WindowStyle Hidden -Wait -PassThru
    if ($installer.ExitCode -ne 0) { throw "Windows did not install the BaroHub $scope rules." }
    Write-Host "Installed BaroHub $scope rules for $($targets.Count) server slots."
    return
}

foreach ($target in $targets) {
    $bytes = [Text.Encoding]::UTF8.GetBytes($target.Program.ToUpperInvariant())
    $sha = [Security.Cryptography.SHA256]::Create()
    try { $key = [BitConverter]::ToString($sha.ComputeHash($bytes)).Replace('-', '').Substring(0, 16) }
    finally { $sha.Dispose() }
    $name = "BaroHub-$scope-$key"
    $rule = @{
        Name = $name; DisplayName = "BaroHub $scope $($target.Port)"
        Program = $target.Program; Direction = 'Inbound'; Action = 'Allow'
        Enabled = 'True'; Profile = 'Any'; Protocol = 'UDP'
        LocalPort = @("$($target.Port)", "$($target.QueryPort)")
        RemoteAddress = $remote; EdgeTraversalPolicy = 'Block'
    }
    if (Get-NetFirewallRule -Name $name -PolicyStore PersistentStore -ErrorAction SilentlyContinue) {
        $display = $rule.DisplayName
        $rule.Remove('DisplayName')
        Set-NetFirewallRule @rule -NewDisplayName $display -PolicyStore PersistentStore | Out-Null
    } else {
        New-NetFirewallRule @rule -PolicyStore PersistentStore -Group "BaroHub $scope" | Out-Null
    }
}
Write-Host "Installed BaroHub $scope rules for $($targets.Count) server slots."
