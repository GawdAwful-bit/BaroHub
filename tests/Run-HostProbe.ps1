[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $BarotraumaDir,
    [Parameter(Mandatory)] [string] $ReleaseDirectory,
    [Parameter(Mandatory)] [string] $RunDirectory,
    [ValidateRange(1024, 65530)] [int] $BasePort = 28630
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$repo = Split-Path $PSScriptRoot
Import-Module (Join-Path $repo 'scripts/BaroHub.Server.psm1') -Force
$packageDirectory = (Resolve-Path -LiteralPath $ReleaseDirectory).Path
$game = (Resolve-Path -LiteralPath $BarotraumaDir).Path
$run = [IO.Path]::GetFullPath($RunDirectory)
if (Test-Path -LiteralPath $run) { throw 'The host probe needs an unused run directory.' }
$null = New-Item -ItemType Directory -Path $run
$hostPackage = (Get-ChildItem -LiteralPath $packageDirectory -Filter '*-windows-host.zip').FullName
$clientPackage = (Get-ChildItem -LiteralPath $packageDirectory -Filter '*-steam-localmods.zip').FullName
$hostRoot = Join-Path $run 'host-package'
$clientRoot = Join-Path $run 'client-package'
[IO.Compression.ZipFile]::ExtractToDirectory($hostPackage, $hostRoot)
[IO.Compression.ZipFile]::ExtractToDirectory($clientPackage, $clientRoot)
$manifest = Read-BaroHubJson (Join-Path $hostRoot 'release.json')
foreach ($name in $manifest.Files.Keys) {
    $hash = $manifest.Files[$name]
    if ((Get-FileHash -LiteralPath (Join-Path $hostRoot "build/$name")).Hash -ne $hash -or
        (Get-FileHash -LiteralPath (Join-Path $clientRoot "LocalMods/BaroHub/$name")).Hash -ne $hash) {
        throw "Release packages disagree on $name."
    }
}
foreach ($relative in 'Barotrauma.exe','DedicatedServer.exe','DLC','Content','LocalMods/BaroHub/barohub.client.json') {
    if ((Test-Path -LiteralPath (Join-Path $hostRoot $relative)) -or (Test-Path -LiteralPath (Join-Path $clientRoot $relative))) {
        throw "The release package unexpectedly includes $relative."
    }
}
$clientPluginInfo = [IO.File]::ReadAllText((Join-Path $clientRoot 'LocalMods/BaroHub/PluginInfo.xml'))
$stream = [IO.MemoryStream]::new()
$reader = [IO.StreamReader]::new($stream)
try {
    [Xml.Linq.XDocument]::Parse($clientPluginInfo).Save($stream)
    $stream.Position = 0
    # Barotrauma hashes the XML text including its declaration, with whitespace removed.
    $workshopPluginInfo = $reader.ReadToEnd()
    if (($clientPluginInfo -creplace '\s', '') -cne ($workshopPluginInfo -creplace '\s', '')) {
        throw 'Serializing PluginInfo.xml for Workshop changes its native package hash.'
    }
} finally { $reader.Dispose() }
$launcher = Join-Path $hostRoot 'scripts/Start-BaroHubHost.ps1'
$campaign = Join-Path $run 'campaign'
$restored = Join-Path $run 'restored'
$save = Join-Path $run 'campaign.zip'
$supervisor = $null

function Start-TestHost([string] $Data) {
    $info = [Diagnostics.ProcessStartInfo]::new((Get-Process -Id $PID).Path)
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    foreach ($arg in '-NoProfile','-File',$launcher,'-DataDirectory',$Data,'-BarotraumaDir',$game,'-BasePort',"$BasePort",'-WorkerSlots','2','-ShiftSeconds','420') {
        $info.ArgumentList.Add($arg)
    }
    [Diagnostics.Process]::Start($info)
}

function Wait-HostWorker([string] $Data, [Diagnostics.Process] $Process, [long] $AfterGeneration = -1) {
    $deadline = [DateTime]::UtcNow.AddSeconds(120)
    $statusFile = Join-Path $Data 'runtime/status.json'
    while ([DateTime]::UtcNow -lt $deadline -and !$Process.HasExited) {
        if (Test-Path -LiteralPath $statusFile) {
            $status = Read-BaroHubJson $statusFile
            if ($status.State -eq 'Ready' -and $status.SupervisorPid -eq $Process.Id) {
                $world = Join-Path $Data 'world'
                $state = Read-BaroHubJson (Join-Path $world 'campaign.json')
                $worker = $state.Workers[$status.Worker]
                $reportPath = Join-Path $world ('workers/' + ([guid]$worker.Id).ToString('N') + '.json')
                if ($worker.Status -eq 1 -and $worker.BootGeneration -gt $AfterGeneration -and (Test-Path -LiteralPath $reportPath)) {
                    $report = Read-BaroHubJson $reportPath
                    if ($report.BootGeneration -eq $worker.BootGeneration -and $report.Port -eq $BasePort -and $report.RoundId -gt 0) {
                        $profile = Read-BaroHubJson (Join-Path $Data 'barohub.client.json')
                        $authorityPath = Join-Path $Data 'instances/authority'
                        $authority = Read-BaroHubJson (Join-Path $authorityPath 'barohub.server.json')
                        $settings = [xml](Get-Content -LiteralPath (Join-Path $authorityPath 'serversettings.xml') -Raw)
                        $workerSettings = [xml](Get-Content -LiteralPath (Join-Path $Data "instances/worker-$BasePort/serversettings.xml") -Raw)
                        if (!$profile.LoginGateway -or !$authority.LoginGateway -or $status.Port -ne ($BasePort + 4) -or
                            $authority.AdvertiseHost -ne $profile.Host -or
                            ($authority.GatewayWorkerPorts -join ',') -ne ("$BasePort," + ($BasePort + 2)) -or
                            $profile.SourcePort -ne $status.Port -or $status.Port -notin $profile.WorkerPorts -or
                            $report.Port -notin $profile.WorkerPorts -or [int]$settings.serversettings.port -ne $status.Port -or
                            [int]$settings.serversettings.queryport -ne $status.QueryPort -or
                            $settings.serversettings.IsPublic -ne 'false' -or $workerSettings.serversettings.IsPublic -ne 'false') {
                            throw 'The packaged host did not provide the configured private gateway and worker.'
                        }
                        return @{ Worker=$worker; Report=$report; State=$state }
                    }
                }
            }
        }
        Start-Sleep -Milliseconds 400
    }
    throw "The packaged host did not open the station. See $Data."
}

function Stop-TestHost([string] $Data, [Diagnostics.Process] $Process) {
    if ($Process.HasExited) { throw "The host stopped unexpectedly. See $Data." }
    & $launcher -DataDirectory $Data -Action Stop
    if (!$Process.WaitForExit(10000) -or $Process.ExitCode -ne 0) { throw "The host did not exit cleanly. See $Data." }
    $Process.Dispose()
}

try {
    $supervisor = Start-TestHost $campaign
    $first = Wait-HostWorker $campaign $supervisor
    foreach ($instance in 'authority',"worker-$BasePort") {
        $serverPluginInfo = [IO.File]::ReadAllText((Join-Path $campaign "instances/$instance/LocalMods/BaroHub/PluginInfo.xml"))
        if ($serverPluginInfo -cne $clientPluginInfo) { throw "The $instance mod manifest differs from the client package." }
    }
    if ([TimeSpan]::Parse($first.State.ShiftInterval).TotalSeconds -ne 420) { throw 'The initial shift duration was ignored.' }
    $settingsPath = Join-Path $campaign 'world/barohub.settings.json'
    $campaignPath = Join-Path $campaign 'world/campaign.json'
    $settings = Read-BaroHubJson $settingsPath
    $settings['shiftSeconds'] = 0
    $settings | ConvertTo-Json | Set-Content -LiteralPath "$settingsPath.tmp" -Encoding utf8NoBOM
    [IO.File]::Move("$settingsPath.tmp", $settingsPath, $true)
    $errorLog = Join-Path $campaign 'instances/authority/stderr.log'
    $limit = [DateTime]::UtcNow.AddSeconds(15)
    while (!(Select-String -LiteralPath $errorLog -Pattern 'shiftSeconds must be' -SimpleMatch -Quiet -ErrorAction SilentlyContinue)) {
        if ($supervisor.HasExited -or [DateTime]::UtcNow -ge $limit) { throw 'The authority did not reject the invalid duration.' }
        Start-Sleep -Milliseconds 250
    }
    if ([TimeSpan]::Parse((Read-BaroHubJson $campaignPath).ShiftInterval).TotalSeconds -ne 420) {
        throw 'The invalid edit altered the saved clock.'
    }
    $settings['shiftSeconds'] = 120
    $settings | ConvertTo-Json | Set-Content -LiteralPath "$settingsPath.tmp" -Encoding utf8NoBOM
    [IO.File]::Move("$settingsPath.tmp", $settingsPath, $true)
    $limit = [DateTime]::UtcNow.AddSeconds(15)
    do {
        $updated = Read-BaroHubJson $campaignPath
        if ($supervisor.HasExited -or [DateTime]::UtcNow -ge $limit) { throw 'The valid duration was not applied live.' }
        if ([TimeSpan]::Parse($updated.ShiftInterval).TotalSeconds -eq 120) { break }
        Start-Sleep -Milliseconds 250
    } while ($true)
    if ($updated.Shift -ne $first.State.Shift -or [TimeSpan]::Parse($updated.PausedShiftRemaining).TotalSeconds -ne 120) {
        throw 'The edit advanced the empty campaign or changed its paused progress.'
    }
    $instance = Join-Path $campaign "instances/worker-$BasePort/DedicatedServer.exe"
    $child = @(Get-Process -Name DedicatedServer | Where-Object Path -eq $instance)
    if ($child.Count -ne 1) { throw 'The test worker process could not be identified.' }
    $child | Stop-Process
    $recovered = Wait-HostWorker $campaign $supervisor $first.Worker.BootGeneration
    if ($recovered.Worker.Id -ne $first.Worker.Id -or $recovered.Worker.CityId -ne $first.Worker.CityId) {
        throw 'Worker crash recovery changed the station assignment.'
    }
    Stop-TestHost $campaign $supervisor
    $supervisor = $null
    & $launcher -DataDirectory $campaign -Action Backup -Archive $save
    & $launcher -DataDirectory $restored -Action Restore -Archive $save
    $statePath = 'world/campaign.json'
    if ((Get-FileHash -LiteralPath (Join-Path $campaign $statePath)).Hash -ne
        (Get-FileHash -LiteralPath (Join-Path $restored $statePath)).Hash) {
        throw 'Backup and restore altered the committed campaign.'
    }
    $supervisor = Start-TestHost $restored
    $reopened = Wait-HostWorker $restored $supervisor $recovered.Worker.BootGeneration
    if ($reopened.Worker.Id -ne $first.Worker.Id -or $reopened.State.Shift -ne $first.State.Shift) {
        throw 'The restored host changed the worker identity or advanced the empty world.'
    }
    if ([TimeSpan]::Parse($reopened.State.ShiftInterval).TotalSeconds -ne 120) { throw 'The restored host lost the edited duration.' }
    Stop-TestHost $restored $supervisor
    $supervisor = $null
    @{ Passed=$true; Worker=$first.Worker.Id; Port=$BasePort; BootGenerations=@(
        $first.Worker.BootGeneration,$recovered.Worker.BootGeneration,$reopened.Worker.BootGeneration)
        Version=$manifest.Version; ShiftSeconds=120; CampaignHash=(Get-FileHash -LiteralPath (Join-Path $campaign $statePath)).Hash } |
        ConvertTo-Json | Set-Content -LiteralPath (Join-Path $run 'result.json')
    Write-Host "Packaged startup, live shift settings, worker crash recovery, shutdown, backup and restored startup passed. Reports are in $run."
} finally {
    if ($supervisor -and !$supervisor.HasExited) {
        foreach ($data in $campaign,$restored) {
            $statusPath = Join-Path $data 'runtime/status.json'
            if ((Test-Path -LiteralPath $statusPath) -and (Read-BaroHubJson $statusPath).SupervisorPid -eq $supervisor.Id) {
                & $launcher -DataDirectory $data -Action Stop
            }
        }
    }
}
