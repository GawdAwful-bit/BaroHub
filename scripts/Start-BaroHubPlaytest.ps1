param(
    [Parameter(Mandatory)]
    [string] $BarotraumaDir,
    [string] $InitialSave,
    [string] $ResumeRun,
    [string] $RunDirectory,
    [string] $AdvertiseHost = '127.0.0.1',
    [string] $LocalClientHost,
    [switch] $Lan,
    [switch] $Solo,
    [ValidateRange(1, 86400)] [int] $ShiftSeconds = 600,
    [ValidateRange(1024, 65530)] [int] $SoloPortBase = 28400,
    [ValidatePattern('^STEAM_\d+:[01]:\d+$')] [string] $SoloCheatsAccount,
    [ValidateRange(0, 2)] [int] $StationSlot = 0,
    [ValidateRange(0, 2)] [int] $VoyageSlot = 1,
    [switch] $WaitForDockSignal,
    [switch] $AutomaticHandoff,
    [switch] $StationDeparture,
    [switch] $ReadyOnly
)
$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'BaroHub.Server.psm1') -Force
$repo = Split-Path $PSScriptRoot
$game = (Resolve-Path -LiteralPath $BarotraumaDir).Path
Assert-BaroHubBuild $game
if ($InitialSave) { $InitialSave = (Resolve-Path -LiteralPath $InitialSave).Path }
if ($Solo) {
    if ($Lan -or $LocalClientHost) { throw 'The solo playtest binds to one local interface.' }
    if (!$PSBoundParameters.ContainsKey('AdvertiseHost')) {
        $AdvertiseHost = Get-NetIPConfiguration | Where-Object { $_.IPv4DefaultGateway -and $_.IPv4Address } |
            Select-Object -First 1 -ExpandProperty IPv4Address | Select-Object -First 1 -ExpandProperty IPAddress
    }
    if (!$AdvertiseHost -or !(Get-NetIPAddress -AddressFamily IPv4 -IPAddress $AdvertiseHost -ErrorAction SilentlyContinue)) {
        throw 'The solo playtest needs an IPv4 address assigned to this computer.'
    }
    if (!$ResumeRun) { $StationDeparture = [switch]::Present }
    $AutomaticHandoff = [switch]::Present
}
if ($ResumeRun -and ($StationDeparture -or $RunDirectory)) { throw 'Resume uses the previous arrival playtest path.' }
if ($SoloCheatsAccount -and (!$Solo -or $ResumeRun)) { throw 'Console permissions require a fresh solo playtest.' }
if ($LocalClientHost) {
    if (!$Lan -or !$AutomaticHandoff) { throw 'A separate local client address requires -Lan and -AutomaticHandoff.' }
    foreach ($address in $AdvertiseHost, $LocalClientHost) {
        if ($address -notmatch '^\d{1,3}(\.\d{1,3}){3}$' -or ![Net.IPAddress]::TryParse($address, [ref]$null)) {
            throw 'Use IPv4 addresses for the advertised and local client addresses.'
        }
    }
}
if ($Lan) {
    if (!$ResumeRun -and $StationSlot -eq $VoyageSlot) { throw 'Choose different station and voyage LAN slots.' }
    # The two reusable player-server slots share the one-time Windows setup.
    $haveRules = $true
    $slots = if ($ResumeRun) { $StationSlot } elseif ($StationDeparture) { 0..2 } else { $StationSlot, $VoyageSlot }
    foreach ($i in $slots) {
        $slot = Get-BaroHubLanSlot $i
        & netsh advfirewall firewall show rule "name=BaroHub LAN $($slot.Port)" dir=in | Out-Null
        if ($LASTEXITCODE -ne 0) { $haveRules = $false }
    }
    if (!$haveRules) { & (Join-Path $PSScriptRoot 'Enable-BaroHubLan.ps1') -Slots 3 }
}
$run = if ($ResumeRun) { (Resolve-Path -LiteralPath $ResumeRun).Path }
       elseif ($RunDirectory) {
           if (Test-Path -LiteralPath $RunDirectory) { throw 'The new playtest needs an unused run directory.' }
           [IO.Path]::GetFullPath($RunDirectory)
       }
       else { Join-Path $repo ('.barohub\playtest-' + [guid]::NewGuid().ToString('N')) }
$world = Join-Path $run 'world'
$statePath = Join-Path $world 'campaign.json'
$boot = $run
if ($ResumeRun) {
    $saved = Read-BaroHubJson $statePath
    $arrivals = @($saved.Transfers.Values | Where-Object { $_.Kind -eq 0 -and $_.Status -in 0, 1 -and $_.SourceReleased })
    if ($arrivals.Count -ne 1) { throw 'Resume requires one saved arrival whose voyage has released the character.' }
    $arrival = $arrivals[0]
    $boot = Join-Path $run ('resume-' + [guid]::NewGuid().ToString('N'))
} else {
    $null = New-Item -ItemType Directory -Force -Path $world
    $settings = Read-BaroHubJson (Join-Path $repo 'barohub.settings.json')
    if ($PSBoundParameters.ContainsKey('ShiftSeconds')) { $settings['shiftSeconds'] = $ShiftSeconds }
    $settings | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $world 'barohub.settings.json') -Encoding utf8NoBOM
}
$build = Join-Path $boot 'build'
dotnet build (Join-Path $repo 'src\BaroHub.LiveServer') -c Release -o $build "-p:BarotraumaDir=$game" --nologo
if ($LASTEXITCODE -ne 0) { throw 'Live server build failed.' }
if ($AutomaticHandoff) {
    dotnet build (Join-Path $repo 'src\BaroHub.Client') -c Release -o $build "-p:BarotraumaDir=$game" --nologo
    if ($LASTEXITCODE -ne 0) { throw 'Client build failed.' }
}
$servers = [Collections.Generic.List[object]]::new()
$password = [guid]::NewGuid().ToString('N').Substring(0, 12)

function Wait-ForWorld([scriptblock] $Condition) {
    for ($attempt = 0; $attempt -lt 240; $attempt++) {
        $value = & $Condition
        if ($value) { return $value }
        foreach ($server in $servers) {
            if ($server.Process.HasExited) { throw "A server exited during setup. See $($server.Instance)." }
        }
        Start-Sleep -Milliseconds 250
    }
    throw "The playtest did not become ready. Logs are in $run."
}

function Publish-PlaytestClient([int] $SourcePort, [int] $DestinationPort, [int[]] $WorkerPorts) {
    if (!$AutomaticHandoff) { return }
    $client = Join-Path $run 'client'
    Copy-BaroHubGameFiles $game $client
    $language = 'English'
    $playerConfig = Join-Path $game 'config_player.xml'
    if (Test-Path -LiteralPath $playerConfig) {
        [xml] $preferences = Get-Content -LiteralPath $playerConfig -Raw
        $configuredLanguage = $preferences.DocumentElement.GetAttribute('language')
        if ($configuredLanguage) { $language = $configuredLanguage }
    }
    Set-BaroHubMod $build $client -AutomaticHandoff -Language $language
    $settings = @{ Host = $AdvertiseHost; SourcePort = $SourcePort; DestinationPort = $DestinationPort; Password = $password }
    if ($LocalClientHost) {
        $settings.Host = $LocalClientHost
        $settings.AdvertisedHost = $AdvertiseHost
    }
    if ($WorkerPorts) { $settings.WorkerPorts = $WorkerPorts }
    if ($StationDeparture) { $settings.CrewDepartures = $true }
    if ($Solo) { $settings.AutoJoinInitial = $true }
    $settings | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $client 'barohub.client.json') -Encoding utf8
    Write-Host "Client staged in $client. Launch with scripts/Start-BaroHubClient.ps1 -PlaytestRun '$run'."
    if ($Solo) {
        $hostMod = Export-BaroHubClientMod $run $client -Name host
        Write-Host "Steam LocalMods bundle: $hostMod"
    } elseif ($StationDeparture -and $Lan) {
        $archive = Export-BaroHubGuestClient $run $build $client -GuestHost $AdvertiseHost
        Write-Host "Guest bundle for the second player's Barotrauma installation: $archive"
        $hostMod = Export-BaroHubClientMod $run $client -Name host
        $guestMod = Export-BaroHubClientMod $run $client -Name guest -ConnectHost $AdvertiseHost
        Write-Host "Steam LocalMods bundles: $hostMod and $guestMod"
    }
}

function Watch-StationDeparture($Route) {
    $origin = Send-BaroHubCommand $world @{ Action = 0; Location = $Route.From }
    $workerProcesses = @{}
    $assignedSlots = @{}
    $assignedPorts = @{}
    $retried = @{}
    $slots = @()
    if ($Lan -or $Solo) {
        $slots = @(0..2)
        if ($Lan) {
            $runningPrograms = @(Get-Process -Name DedicatedServer -ErrorAction SilentlyContinue | ForEach-Object Path)
            $slots = @($slots | Where-Object { (Get-BaroHubLanSlot $_).Program -notin $runningPrograms })
        }
        if ($slots.Count -lt 2 -or $StationSlot -notin $slots) { throw 'The departure test needs the station slot and at least one free voyage slot.' }
        $assignedSlots[$origin.WorkerId] = $StationSlot
    }
    $stationShown = $false
    while (!$servers[0].Process.HasExited) {
        if (Test-Path -LiteralPath (Join-Path $run 'stop.request')) { return }
        $state = Read-BaroHubJson $statePath
        foreach ($id in @($workerProcesses.Keys)) {
            $entry = $workerProcesses[$id]
            $worker = $state.Workers[$id]
            if (!$entry.Server.Process.HasExited -and $worker.Status -notin 2, 3) { continue }
            Stop-BaroHubServer $entry.Server
            $null = $servers.Remove($entry.Server)
            $workerProcesses.Remove($id)
            if ($worker.CityId -and $worker.StationCheckpoint -and
                ($worker.StationCheckpoint -ne $entry.StationCheckpoint -or !$retried[$id])) {
                $null = Send-BaroHubCommand $world @{ Action = 10; WorkerId = $id }
                $retried[$id] = $worker.StationCheckpoint -eq $entry.StationCheckpoint
                Write-Host "Reopening station $($worker.CityId) from its checkpoint."
                continue
            }
            $released = $state.Transfers[$id]
            $releasedVoyage = $released -and $released.Status -eq 0 -and $released.SourceReleased
            if ($releasedVoyage) {
                if ($retried[$id]) { throw "The released voyage $id failed to reopen. Its checkpoints are in $world." }
                $retried[$id] = $true
            }
            $null = Send-BaroHubCommand $world @{ Action = 11; WorkerId = $id }
            $reboot = (Read-BaroHubJson $statePath).Workers[$id]
            if (!$releasedVoyage -and $reboot.Status -eq 0 -and $reboot.BootstrapVessel) {
                if ($retried[$id]) { throw "The worker could not reopen its saved hull. Logs are in $run." }
                $retried[$id] = $true
                Write-Host "Reopening worker $id from its saved hull."
                continue
            }
            if ($id -eq $origin.WorkerId) { throw "The station exited. Logs are in $run." }
            if (!$retried[$id]) { $assignedSlots.Remove($id) }
            Write-Host "Worker $id stopped."
        }

        $state = Read-BaroHubJson $statePath
        foreach ($worker in $state.Workers.Values | Where-Object Status -eq 2) {
            if (!$workerProcesses.ContainsKey($worker.Id)) {
                $null = Send-BaroHubCommand $world @{ Action = 7; WorkerId = $worker.Id }
                $assignedSlots.Remove($worker.Id)
            }
        }
        foreach ($worker in $state.Workers.Values | Where-Object Status -eq 0) {
            if ($workerProcesses.ContainsKey($worker.Id)) { continue }
            $workerSlot = @{}
            if ($Lan -or $Solo) {
                if (!$assignedSlots.ContainsKey($worker.Id)) {
                    $free = @($slots | Where-Object { $_ -notin $assignedSlots.Values })
                    if (!$free.Count) { continue }
                    $assignedSlots[$worker.Id] = $free[0]
                }
                if ($Solo) {
                    $workerSlot.BindPort = $soloPortBase + 2 * $assignedSlots[$worker.Id]
                    $workerSlot.BindAddress = [Net.IPAddress]::Parse($AdvertiseHost)
                    if ($SoloCheatsAccount) { $workerSlot.SoloCheatsAccount = $SoloCheatsAccount }
                }
                else { $workerSlot.LanSlot = $assignedSlots[$worker.Id] }
            } elseif ($assignedPorts.ContainsKey($worker.Id)) {
                $workerSlot.BindPort = $assignedPorts[$worker.Id]
            }
            $name = if ($worker.CityId) { 'BaroHub station' } else { 'BaroHub voyage' }
            $instance = Join-Path $run "worker-$($worker.Id)"
            $bootId = [guid]::NewGuid().ToString('N')
            try {
                $server = New-BaroHubServer $game $build (Join-Path $instance $bootId) $name $password @{
                    WorldDirectory = $world; Role = 'worker'; WorkerId = $worker.Id; AdvertiseHost = $AdvertiseHost
                    AutomaticHandoff = $AutomaticHandoff.IsPresent; StationDeparturePlaytest = $worker.Id -eq $origin.WorkerId
                    CrewSessions = $true
                    DockSinglePilotPlaytest = [bool]($Solo -and $WaitForDockSignal)
                    WaitForDockSignal = $WaitForDockSignal.IsPresent
                } @workerSlot
            } catch {
                if ($worker.Id -eq $origin.WorkerId -or $retried[$worker.Id]) { throw }
                $null = Send-BaroHubCommand $world @{ Action = 11; WorkerId = $worker.Id }
                $assignedSlots.Remove($worker.Id)
                Write-Warning "Could not start voyage $($worker.Id). $($_.Exception.Message)"
                continue
            }
            $servers.Add($server)
            $assignedPorts[$worker.Id] = $server.Port
            $workerProcesses[$worker.Id] = @{ Server = $server; StationCheckpoint = $worker.StationCheckpoint }
            Write-Host "$name starting on $($AdvertiseHost):$($server.Port)."
        }
        if (!$stationShown -and $state.Workers[$origin.WorkerId].Status -eq 1) {
            $stationShown = $true
            $stationServer = $workerProcesses[$origin.WorkerId].Server
            if ($Solo) {
                Publish-PlaytestClient $stationServer.Port 0 @($slots | ForEach-Object { $soloPortBase + 2 * $_ })
            } elseif ($AutomaticHandoff -and $Lan) {
                Publish-PlaytestClient $stationServer.Port 0 @($slots | ForEach-Object { (Get-BaroHubLanSlot $_).Port })
            }
            Write-Host "Station $($AdvertiseHost):$($stationServer.Port)"
            Write-Host "Password $password"
            Write-Host "Departure route $($Route.Id). Submit depart.json in $world with the pilot name and route."
            Write-Host "Playtest logs: $run"
            if ($Solo -and $WaitForDockSignal) {
                Write-Host "Docking test signal: $(Join-Path $world 'dock-playtest.ready')"
            }
            if ($ReadyOnly) { return }
        }
        Start-Sleep -Milliseconds 500
    }
    throw "The managed authority exited. Logs are in $run."
}

try {
    $options = @{ WorldDirectory = $world; Role = 'master'; ShiftSeconds = $ShiftSeconds }
    if ($InitialSave) { $options.InitialSave = $InitialSave }
    $servers.Add((New-BaroHubServer $game $build (Join-Path $boot 'authority') 'BaroHub authority' $password $options))
    $slotArgs = @{}
    if ($Lan) { $slotArgs.LanSlot = $StationSlot }
    if ($ResumeRun) {
        $report = Join-Path $world ('workers\' + ([guid]$arrival.Destination).ToString('N') + '.json')
        if ($Solo) {
            $port = (Read-BaroHubJson $report).Port
            if ($port -notin $soloPortBase,($soloPortBase + 2),($soloPortBase + 4)) {
                throw 'The previous arrival did not use a solo worker port.'
            }
            $slotArgs.BindAddress = [Net.IPAddress]::Parse($AdvertiseHost)
            $slotArgs.BindPort = $port
        }
        $bootTime = Get-Date
        $station = New-BaroHubServer $game $build (Join-Path $boot 'station') 'BaroHub station' $password @{
            WorldDirectory = $world; Role = 'worker'; WorkerId = $arrival.Destination; AdvertiseHost = $AdvertiseHost
            AutomaticHandoff = $AutomaticHandoff.IsPresent
        } @slotArgs
        $servers.Add($station)
        $null = Wait-ForWorld {
            (Test-Path -LiteralPath $report) -and (Get-Item -LiteralPath $report -ErrorAction SilentlyContinue).LastWriteTime -ge $bootTime -and
                (Read-BaroHubJson $statePath).Revision -gt $saved.Revision
        }
        if ($ReadyOnly) { return }
        if ($Solo) {
            Publish-PlaytestClient $station.Port 0 @(0..2 | ForEach-Object { $soloPortBase + 2 * $_ })
        }
        Write-Host "Station $($AdvertiseHost):$($station.Port)"
        Write-Host "Password $password"
        Write-Host "Recovery logs: $boot"
        $committed = $arrival.Status -eq 1
        while (!$servers[0].Process.HasExited -and !$station.Process.HasExited) {
            if (Test-Path -LiteralPath (Join-Path $boot 'stop.request')) { return }
            if (!$committed) {
                $status = (Read-BaroHubJson $statePath).Transfers[$arrival.Id].Status
                if ($status -eq 2) { throw "The saved arrival was rejected. Logs are in $boot." }
                if ($status -eq 1) {
                    $null = Send-BaroHubCommand $world @{ Action = 7; WorkerId = $arrival.Source }
                    $committed = $true
                    Write-Host 'Saved arrival committed. The station is still running.'
                }
            }
            Start-Sleep -Seconds 1
        }
        throw "Master or station exited. Logs are in $boot."
    }
    $start = Wait-ForWorld { if (Test-Path $statePath) { Read-BaroHubJson $statePath } }
    $route = $start.Routes.Values | Sort-Object @{ Expression = { $_.From -ne $start.StartCityId } }, Id |
        Select-Object -First 1
    if (!$route) { throw 'The campaign has no open outpost-to-outpost route.' }
    if ($StationDeparture) {
        Watch-StationDeparture $route
        return
    }
    $city = Send-BaroHubCommand $world @{ Action = 0; Location = $route.To }
    $voyage = Send-BaroHubCommand $world @{ Action = 1; Location = $route.Id }
    $cityServer = New-BaroHubServer $game $build (Join-Path $run 'station') 'BaroHub station' $password @{
        WorldDirectory = $world; Role = 'worker'; WorkerId = $city.WorkerId; AdvertiseHost = $AdvertiseHost
        AutomaticHandoff = $AutomaticHandoff.IsPresent
    } @slotArgs
    $servers.Add($cityServer)
    if ($Lan) { $slotArgs.LanSlot = $VoyageSlot }
    $voyageServer = New-BaroHubServer $game $build (Join-Path $run 'voyage') 'BaroHub voyage' $password @{
        WorldDirectory = $world; Role = 'worker'; WorkerId = $voyage.WorkerId; AdvertiseHost = $AdvertiseHost
        DockSinglePilotPlaytest = $true; WaitForDockSignal = $WaitForDockSignal.IsPresent
        AutomaticHandoff = $AutomaticHandoff.IsPresent
    } @slotArgs
    $servers.Add($voyageServer)
    $null = Wait-ForWorld {
        $state = Read-BaroHubJson $statePath
        $state.Workers[$city.WorkerId].Status -eq 1 -and $state.Workers[$voyage.WorkerId].Status -eq 1
    }
    Publish-PlaytestClient $voyageServer.Port $cityServer.Port
    if ($ReadyOnly) {
        Write-Host "Both private campaign rounds are ready. Logs are in $run."
        return
    }
    Write-Host "Station $($AdvertiseHost):$($cityServer.Port)"
    Write-Host "Voyage $($AdvertiseHost):$($voyageServer.Port)"
    Write-Host "Password $password"
    Write-Host "Playtest logs: $run"
    if ($WaitForDockSignal) { Write-Host "Waiting for docking signal at $(Join-Path $world 'dock-playtest.ready')." }
    while (!$servers[0].Process.HasExited -and !$cityServer.Process.HasExited) {
        if ($voyageServer.Process.HasExited) {
            $state = Read-BaroHubJson $statePath
            if ($state.Workers[$voyage.WorkerId].Status -eq 2) {
                $null = Send-BaroHubCommand $world @{ Action = 7; WorkerId = $voyage.WorkerId }
                $null = $servers.Remove($voyageServer)
                Stop-BaroHubServer $voyageServer
                Write-Host 'Arrival committed and empty voyage closed. The station is still running.'
                break
            }
            throw "The voyage exited before its arrival committed. Logs are in $($voyageServer.Instance)."
        }
        Start-Sleep -Milliseconds 500
    }
    if ($servers[0].Process.HasExited -or $cityServer.Process.HasExited) { throw "Master or station exited. Logs are in $run." }
    Write-Host 'Press Ctrl+C after checking the arriving character in the station.'
    while (!$servers[0].Process.HasExited -and !$cityServer.Process.HasExited) { Start-Sleep -Seconds 1 }
} finally {
    foreach ($server in $servers) { Stop-BaroHubServer $server }
}
