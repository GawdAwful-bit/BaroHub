[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $DataDirectory,
    [ValidateSet('Start', 'Stop', 'Backup', 'Restore')] [string] $Action = 'Start',
    [string] $BarotraumaDir,
    [string] $InitialSave,
    [string] $Archive,
    [string] $BindAddress = '127.0.0.1',
    [string] $AdvertiseHost,
    [switch] $InstallFirewall,
    [switch] $InternetGuests,
    [switch] $ListPublicly,
    [ValidateNotNullOrEmpty()] [string] $ServerName = 'BaroHub',
    [ValidateRange(1024, 65534)] [int] $BasePort = 28200,
    [ValidateRange(2, 32)] [int] $WorkerSlots = 3,
    [ValidateRange(1, 86400)] [int] $ShiftSeconds = 600
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
Import-Module (Join-Path $PSScriptRoot 'BaroHub.Server.psm1') -Force

$root = [IO.Path]::GetFullPath($DataDirectory)
$world = Join-Path $root 'world'
$stateFile = Join-Path $world 'campaign.json'
$configFile = Join-Path $root 'host.json'
$runtime = Join-Path $root 'runtime'
$stopSignal = Join-Path $runtime 'stop.request'
$statusFile = Join-Path $runtime 'status.json'
$lockFile = Join-Path $root 'host.lock'

function Write-HostJson([string] $Path, $Value) {
    if ($Path -eq $statusFile) { $Value.SupervisorPid = $PID }
    $temp = "$Path.tmp"
    $Value | ConvertTo-Json -Depth 12 | Set-Content -LiteralPath $temp -Encoding utf8NoBOM
    [IO.File]::Move($temp, $Path, $true)
}

function Get-HostLease {
    try { return [IO.FileStream]::new($lockFile, [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None) }
    catch [IO.IOException] {
        if (($_.Exception.HResult -band 0xffff) -notin 32,33) { throw }
        return $null
    }
}

function Get-HostProcesses {
    $instances = (Join-Path $root 'instances').TrimEnd('\') + '\'
    Get-Process -Name DedicatedServer -ErrorAction SilentlyContinue | Where-Object {
        $_.Path -and $_.Path.StartsWith($instances, [StringComparison]::OrdinalIgnoreCase) -and
        $_.Path -match '\\instances\\(authority|worker-\d+)\\DedicatedServer\.exe$'
    }
}

function Assert-CampaignFiles([string] $Path) {
    $campaign = Read-BaroHubJson (Join-Path $Path 'campaign.json')
    $required = @{
        checkpoints = @($campaign.NativeCheckpoint)
        stations = @(
            foreach ($city in $campaign.Cities.Values) { $city['StationProgressCheckpoint'] }
            foreach ($worker in $campaign.Workers.Values) {
                $worker['StationCheckpoint']
                $worker['HostedStationCheckpoint']
            }
        )
        vessels = @(
            foreach ($vessel in $campaign.Vessels.Values) { $vessel['Checkpoint'] }
            foreach ($worker in $campaign.Workers.Values) {
                $worker['BootstrapVessel']
                foreach ($hull in $worker['VoyageFleet']) { $hull.Archive }
            }
        )
    }
    if (!$campaign.NativeCheckpoint) { throw 'The campaign has no saved world checkpoint.' }
    foreach ($directory in $required.Keys) {
        foreach ($file in $required[$directory] | Where-Object { $_ } | Select-Object -Unique) {
            if ($file -ne [IO.Path]::GetFileName($file) -or !(Test-Path -LiteralPath (Join-Path $Path "$directory/$file") -PathType Leaf)) {
                throw "The campaign references a missing or invalid $directory archive $file."
            }
        }
    }
}

if ($Action -eq 'Stop') {
    if (!(Test-Path -LiteralPath $runtime)) { throw 'This host has not started.' }
    $lease = Get-HostLease
    if ($lease) { $lease.Dispose(); throw 'The host is not running.' }
    [IO.File]::WriteAllText($stopSignal, 'stop')
    $deadline = [DateTime]::UtcNow.AddMinutes(3)
    while ([DateTime]::UtcNow -lt $deadline) {
        $lease = Get-HostLease
        if ($lease) {
            try {
                $status = Read-BaroHubJson $statusFile
                if ($status.State -ne 'Stopped') { throw "The host did not shut down cleanly. See $statusFile." }
                Write-Host 'The host stopped after committing its worker checkpoints.'
                return
            } finally { $lease.Dispose() }
        }
        Start-Sleep -Milliseconds 500
    }
    throw "The host is still draining. See $statusFile and the instance logs."
}

$null = New-Item -ItemType Directory -Path $root -Force
$lease = Get-HostLease
if (!$lease) { throw 'Another host operation is already using this directory.' }
$authority = $null
$workers = @{}
try {
    if ($Action -in 'Backup','Restore') {
        if (!$Archive) { throw 'Specify -Archive for backup or restore.' }
        $archivePath = [IO.Path]::GetFullPath($Archive)
        if ($archivePath.StartsWith($root.TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase)) {
            throw 'Use an archive outside the host data directory.'
        }
        if (@(Get-HostProcesses).Count) { throw 'Stop the host processes before copying campaign data.' }
        if ($Action -eq 'Backup') {
            if (!(Test-Path -LiteralPath $stateFile) -or !(Test-Path -LiteralPath $configFile)) { throw 'Host campaign data is missing.' }
            if (Test-Path -LiteralPath $archivePath) { throw 'Choose an unused backup path.' }
            Assert-CampaignFiles $world
            # Archives exclude process reports, request mailboxes, Steam files and generated client settings.
            $stage = New-Item -ItemType Directory -Path (Join-Path ([IO.Path]::GetDirectoryName($archivePath)) ('BaroHub-backup-' + [guid]::NewGuid().ToString('N')))
            try {
                $snapshot = New-Item -ItemType Directory -Path (Join-Path $stage.FullName 'world')
                Copy-Item -LiteralPath $configFile -Destination $stage.FullName
                foreach ($name in 'campaign.json','barohub.settings.json','generator-ids.txt','checkpoints','stations','vessels') {
                    $source = Join-Path $world $name
                    if (Test-Path -LiteralPath $source) { Copy-Item -LiteralPath $source -Destination $snapshot.FullName -Recurse }
                }
                $pendingArchive = "$archivePath.$([guid]::NewGuid().ToString('N')).tmp"
                try {
                    [IO.Compression.ZipFile]::CreateFromDirectory($stage.FullName, $pendingArchive)
                    [IO.File]::Move($pendingArchive, $archivePath)
                } finally { [IO.File]::Delete($pendingArchive) }
            } finally { $stage.Delete($true) }
            Write-Host "Created campaign backup at $archivePath"
        } else {
            if ((Test-Path -LiteralPath $configFile) -or (Test-Path -LiteralPath $world)) {
                throw 'Restore to a new data directory.'
            }
            $stage = New-Item -ItemType Directory -Path (Join-Path $root ('restore-' + [guid]::NewGuid().ToString('N')))
            try {
                [IO.Compression.ZipFile]::ExtractToDirectory((Resolve-Path -LiteralPath $archivePath).Path, $stage.FullName)
                $restoreWorld = Join-Path $stage.FullName 'world'
                $restoreConfig = Join-Path $stage.FullName 'host.json'
                $null = Read-BaroHubJson $restoreConfig
                Assert-CampaignFiles $restoreWorld
                Move-Item -LiteralPath $restoreConfig -Destination $configFile
                Move-Item -LiteralPath $restoreWorld -Destination $world
            } finally { $stage.Delete($true) }
            Write-Host "Restored campaign into $root"
        }
        return
    }
    if (!$BarotraumaDir) { throw 'Specify -BarotraumaDir to start this host.' }
    $game = (Resolve-Path -LiteralPath $BarotraumaDir).Path
    Assert-BaroHubBuild $game
    $null = New-Item -ItemType Directory -Path $world,$runtime -Force
    if (Test-Path -LiteralPath $configFile) {
        $config = Read-BaroHubJson $configFile
        foreach ($name in 'BindAddress','AdvertiseHost','BasePort','WorkerSlots','ShiftSeconds') {
            if ($PSBoundParameters.ContainsKey($name) -and $PSBoundParameters[$name] -ne $config[$name]) {
                if ($name -eq 'ShiftSeconds') { throw 'Edit shiftSeconds in world/barohub.settings.json to change an existing campaign.' }
                throw "The saved host uses $name $($config[$name]). Edit host.json with the host stopped to change it."
            }
        }
    } else {
        if (!$AdvertiseHost) { $AdvertiseHost = $BindAddress }
        $config = @{
            Schema=1; BindAddress=$BindAddress; AdvertiseHost=$AdvertiseHost; BasePort=$BasePort
            WorkerSlots=$WorkerSlots; ShiftSeconds=$ShiftSeconds; Password=[guid]::NewGuid().ToString('N')
            WorkerPorts=@{}; EntryWorker=$null
        }
        Write-HostJson $configFile $config
    }
    if (!$config.Contains('ListPublicly') -or $PSBoundParameters.ContainsKey('ListPublicly')) {
        $config['ListPublicly'] = $ListPublicly.IsPresent
    }
    if (!$config.Contains('ServerName') -or $PSBoundParameters.ContainsKey('ServerName')) { $config['ServerName'] = $ServerName }
    if ($config.Schema -ne 1 -or $config.WorkerSlots -notin 2..32 -or $config.BasePort -lt 1024 -or
        $config.BasePort + 2 * $config.WorkerSlots + 2 -gt 65536 -or $config.ShiftSeconds -notin 1..86400 -or
        $config.ListPublicly -isnot [bool] -or [string]::IsNullOrWhiteSpace($config.ServerName)) {
        throw 'Invalid host configuration.'
    }
    $entryPort = $config.BasePort + 2 * $config.WorkerSlots
    $bind = [Net.IPAddress]::Parse($config.BindAddress)
    $advertised = [Net.IPAddress]::Parse($config.AdvertiseHost)
    if ($bind.AddressFamily -ne 'InterNetwork' -or $advertised.AddressFamily -ne 'InterNetwork' -or $advertised.Equals([Net.IPAddress]::Any)) {
        throw 'Use IPv4 addresses and a reachable advertised address.'
    }
    if ($config.ListPublicly -and ([Net.IPAddress]::IsLoopback($bind) -or [Net.IPAddress]::IsLoopback($advertised))) {
        throw 'A public listing requires a network bind and a reachable advertised address.'
    }
    Write-HostJson $configFile $config
    if ($InstallFirewall -and ![Net.IPAddress]::IsLoopback($bind)) {
        & (Join-Path $PSScriptRoot 'Enable-BaroHubLan.ps1') -DataDirectory $root -InternetGuests:$InternetGuests
    }
    if ($InitialSave -and (Test-Path -LiteralPath $stateFile)) { throw 'This campaign already exists. Start it without -InitialSave.' }
    if ($InitialSave) { $InitialSave = (Resolve-Path -LiteralPath $InitialSave).Path }

    # A dead supervisor may have left children running. Each path is exclusive to this host.
    $orphans = @(Get-HostProcesses)
    if ($orphans.Count) { $orphans | Stop-Process; $orphans | Wait-Process -Timeout 15 -ErrorAction SilentlyContinue }
    if (@(Get-HostProcesses).Count) { throw 'A previous host instance is still running.' }
    $boot = (New-Item -ItemType Directory -Path (Join-Path $runtime ([guid]::NewGuid().ToString('N')))).FullName
    foreach ($name in 'requests','replies','workers') {
        $path = Join-Path $world $name
        if (Test-Path -LiteralPath $path) { Move-Item -LiteralPath $path -Destination (Join-Path $boot "previous-$name") }
    }
    if (Test-Path -LiteralPath $stopSignal) { Remove-Item -LiteralPath $stopSignal }
    $worldSettingsPath = Join-Path $world 'barohub.settings.json'
    if (!(Test-Path -LiteralPath $worldSettingsPath)) {
        $settings = Read-BaroHubJson (Join-Path (Split-Path $PSScriptRoot) 'barohub.settings.json')
        if (Test-Path -LiteralPath $stateFile) {
            $null = $settings.Remove('shiftSeconds')
        } elseif ($PSBoundParameters.ContainsKey('ShiftSeconds') -or $config.ShiftSeconds -ne 600) {
            $settings['shiftSeconds'] = $config.ShiftSeconds
        }
        Write-HostJson $worldSettingsPath $settings
    }
    $build = Join-Path (Split-Path $PSScriptRoot) 'build'
    $packageVersion = '0.1.0'
    $manifestPath = Join-Path (Split-Path $PSScriptRoot) 'release.json'
    if (Test-Path -LiteralPath $manifestPath) {
        $manifest = Read-BaroHubJson $manifestPath
        $packageVersion = $manifest.Version
        if ($packageVersion -notmatch '^\d+\.\d+\.\d+$' -or $manifest.Files.Count -ne 4) { throw 'Invalid host release manifest.' }
        foreach ($name in 'BaroHub.Core.dll','BaroHub.GameIntegration.dll','BaroHub.LiveServer.dll','BaroHub.Client.dll') {
            if ((Get-FileHash -LiteralPath (Join-Path $build $name)).Hash -ne $manifest.Files[$name]) {
                throw "Host package integrity check failed for $name."
            }
        }
    } else {
        $build = Join-Path $runtime 'build'
        foreach ($project in 'BaroHub.LiveServer','BaroHub.Client') {
            dotnet build (Join-Path (Split-Path $PSScriptRoot) "src/$project") -c Release -o $build "-p:BarotraumaDir=$game" --nologo
            if ($LASTEXITCODE -ne 0) { throw "Could not build $project." }
        }
    }
    Write-HostJson $statusFile @{ State = 'Starting' }
    $authorityStop = Join-Path $boot 'authority.stop'
    $slots = @(for ($i=0; $i -lt $config.WorkerSlots; ++$i) { $config.BasePort + 2 * $i })
    $options = @{
        WorldDirectory=$world; Role='master'; HostStopFile=$authorityStop; ShiftSeconds=$config.ShiftSeconds
        AutomaticHandoff=$true; LoginGateway=$true; GatewayStopFile=$stopSignal
        AdvertiseHost=$config.AdvertiseHost; GatewayWorkerPorts=$slots
    }
    if ($InitialSave) { $options.InitialSave = $InitialSave }
    $authority = New-BaroHubServer $game $build (Join-Path $root 'instances/authority') $config.ServerName $config.Password $options `
        -BindAddress $bind -BindPort $entryPort -BindQueryPort ($entryPort + 1) -ListPublicly:$config.ListPublicly -LinkAssets -PackageVersion $packageVersion
    $deadline = [DateTime]::UtcNow.AddSeconds(90)
    while (!(Test-Path -LiteralPath "$authorityStop.ready")) {
        if ($authority.Process.HasExited -or [DateTime]::UtcNow -gt $deadline) { throw "Authority did not start. See $($authority.Instance)." }
        Start-Sleep -Milliseconds 250
    }

    $state = Read-BaroHubJson $stateFile
    foreach ($worker in @($state.Workers.Values | Where-Object Status -in 0,1,2)) {
        $null = Send-BaroHubCommand $world @{ Action='RecoverHostedWorker'; WorkerId=$worker.Id }
    }
    $state = Read-BaroHubJson $stateFile
    if (!$config.EntryWorker -or !$state.Workers.ContainsKey($config.EntryWorker) -or $state.Workers[$config.EntryWorker].Status -eq 3) {
        $entry = Send-BaroHubCommand $world @{ Action='OpenCity'; Location=$state.StartCityId }
        $config.EntryWorker = $entry.WorkerId
    }
    $failures = @{}
    $started = $false
    $stopping = $false
    while (!$authority.Process.HasExited) {
        if (!$stopping -and (Test-Path -LiteralPath $stopSignal)) {
            $stopping = $true
            Write-HostJson $statusFile @{ State = 'Draining' }
        }
        $state = Read-BaroHubJson $stateFile
        foreach ($id in @($workers.Keys)) {
            $record = $workers[$id]
            $worker = $state.Workers[$id]
            if (!$record.Server.Process.HasExited -and $worker.Status -notin 2,3) {
                if ($stopping -and !(Test-Path -LiteralPath $record.StopFile)) { [IO.File]::WriteAllText($record.StopFile, 'stop') }
                if (!$stopping -and $worker.Status -eq 0 -and [DateTime]::UtcNow -gt $record.Deadline) {
                    throw "Worker $id did not start. See $($record.Server.Instance)."
                }
                continue
            }
            $exited = $record.Server.Process.HasExited
            $clean = (Test-Path -LiteralPath ($record.StopFile + '.ack'))
            Stop-BaroHubServer $record.Server
            $workers.Remove($id)
            if ($stopping -and ($clean -or $worker.Status -in 2,3)) { continue }
            if ($stopping) { throw "Worker $id exited before acknowledging its shutdown checkpoint." }
            $restart = $false
            if ($exited -and $worker.Status -eq 1 -and $worker.CityId -and $worker.StationCheckpoint -and
                $worker.StationCheckpoint -ne $record.StationCheckpoint) {
                $departureId = [guid]::Empty
                if ([guid]::TryParseExact([IO.Path]::GetFileNameWithoutExtension($worker.StationCheckpoint), 'N', [ref]$departureId)) {
                    $departure = $state.Transfers[$departureId.ToString()]
                    $restart = $departure.Kind -eq 1 -and $departure.Source -eq $id -and $departure.SourceReleased
                }
            }
            if ($exited -and !$restart -and ($worker.Status -eq 0 -or $failures[$id])) {
                if ($stopping -or !$started) { throw "Worker $id could not recover. See $($record.Server.Instance)." }
                $failures[$id] = 'Blocked'
                Write-Warning "Worker $id could not recover. Its saved data and logs are in $root."
                continue
            }
            $failures[$id] = $exited -and !$restart
            $null = Send-BaroHubCommand $world @{ Action='RecoverHostedWorker'; WorkerId=$id; UnexpectedExit=($exited -and !$restart) }
        }
        if ($stopping -and !$workers.Count) {
            [IO.File]::WriteAllText($authorityStop, 'stop')
            if (!$authority.Process.WaitForExit(15000) -or $authority.Process.ExitCode -ne 0) {
                throw 'The authority did not finish its final save.'
            }
            Write-HostJson $statusFile @{ State = 'Stopped' }
            return
        }
        if (!$stopping) {
            $state = Read-BaroHubJson $stateFile
            foreach ($id in @($config.WorkerPorts.Keys)) {
                if ($state.Workers[$id].Status -eq 3) { $config.WorkerPorts.Remove($id) }
            }
            $queue = @($state.Workers.Values | Where-Object Status -eq 0 | Sort-Object @{Expression={$_.Id -ne $config.EntryWorker}}, Id)
            foreach ($worker in $queue) {
                if ($workers.ContainsKey($worker.Id) -or 'Blocked' -eq $failures[$worker.Id]) { continue }
                if (!$config.WorkerPorts.ContainsKey($worker.Id)) {
                    $free = @($slots | Where-Object { $_ -notin $config.WorkerPorts.Values })
                    if (!$free.Count) { continue }
                    $config.WorkerPorts[$worker.Id] = $free[0]
                    Write-HostJson $configFile $config
                }
                $port = $config.WorkerPorts[$worker.Id]
                $workerStop = Join-Path $boot ("$($worker.Id)-$($worker.BootGeneration).stop")
                try {
                    $server = New-BaroHubServer $game $build (Join-Path $root "instances/worker-$port") "BaroHub $port" $config.Password @{
                        WorldDirectory=$world; Role='worker'; WorkerId=$worker.Id; AdvertiseHost=$config.AdvertiseHost
                        HostStopFile=$workerStop; CrewSessions=$true; AutomaticHandoff=$true
                        AllowStarterHull=($worker.CityId -eq $state.StartCityId)
                    } -BindAddress $bind -BindPort $port -BindQueryPort ($port + 1) -LinkAssets -PackageVersion $packageVersion
                } catch {
                    if (!$started) { throw }
                    $failures[$worker.Id] = 'Blocked'
                    Write-Warning "Worker $($worker.Id) could not start on $port. $($_.Exception.Message)"
                    continue
                }
                $workers[$worker.Id] = @{
                    Server=$server; StopFile=$workerStop; StationCheckpoint=$worker.StationCheckpoint
                    Deadline=[DateTime]::UtcNow.AddSeconds(90)
                }
            }
            if (!$started -and $state.Workers[$config.EntryWorker].Status -eq 1) {
                $port = $config.WorkerPorts[$config.EntryWorker]
                Write-HostJson $statusFile @{
                    State='Ready'; Worker=$config.EntryWorker; Host=$config.AdvertiseHost; Port=$entryPort
                    QueryPort=($entryPort + 1); InitialWorkerPort=$port
                }
                $profilePath = Join-Path $root 'barohub.client.json'
                $profile = @{
                    Host=$config.AdvertiseHost; SourcePort=$entryPort; WorkerPorts=@($slots + $entryPort); Password=$config.Password
                    DestinationPort=$port; ManualJoin=$true; LoginGateway=$true; CrewDepartures=$true
                }
                if (!$bind.Equals([Net.IPAddress]::Any) -and !$bind.Equals($advertised)) { $profile.AlternateHost = $bind.ToString() }
                Write-HostJson $profilePath $profile
                Write-Host "BaroHub is ready at $($config.AdvertiseHost):$entryPort. Connection settings are in $profilePath."
                $started = $true
            }
        }
        Start-Sleep -Milliseconds 350
    }
    throw "The authority exited. See $($authority.Instance)."
} catch {
    if ($Action -eq 'Start' -and (Test-Path -LiteralPath $runtime)) {
        Write-HostJson $statusFile @{ State='Failed'; Error=$_.Exception.Message }
    }
    throw
} finally {
    try {
        foreach ($record in $workers.Values) { Stop-BaroHubServer $record.Server }
        if ($authority) { Stop-BaroHubServer $authority }
    } finally { $lease.Dispose() }
}
