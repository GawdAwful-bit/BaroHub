param(
    [Parameter(Mandatory)]
    [string] $BarotraumaDir,
    [Parameter(Mandatory)]
    [string] $InitialSave,
    [switch] $BindingOnly,
    [switch] $CheckIdleJoin,
    [switch] $CheckStationTakeover,
    [switch] $CheckNpcInterception,
    [switch] $CheckStationJoinLayout
)
$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot
Import-Module (Join-Path $repo 'scripts\BaroHub.Server.psm1') -Force
$game = (Resolve-Path -LiteralPath $BarotraumaDir).Path
Assert-BaroHubBuild $game
$initial = (Resolve-Path -LiteralPath $InitialSave).Path
$run = Join-Path $repo ('.barohub\live-' + [guid]::NewGuid().ToString('N'))
$world = Join-Path $run 'world'
$build = Join-Path $run 'build'
$null = New-Item -ItemType Directory -Force -Path $world
dotnet build (Join-Path $repo 'src\BaroHub.LiveServer') -c Release -o $build "-p:BarotraumaDir=$game" --nologo
if ($LASTEXITCODE -ne 0) { throw 'Live server build failed.' }

$servers = [Collections.Generic.List[object]]::new()
$password = [guid]::NewGuid().ToString('N')
$settings = Join-Path $world 'barohub.settings.json'
$stateFile = Join-Path $world 'campaign.json'
'{"runWhileEmpty":false,"pvpEnabled":false,"permadeath":true}' | Set-Content -LiteralPath $settings -Encoding utf8

function Wait-For([string] $Description, [scriptblock] $Test) {
    for ($attempt = 0; $attempt -lt 200; $attempt++) {
        $result = & $Test
        if ($result) { return $result }
        foreach ($server in $servers) {
            if ($server.Process.HasExited) { throw "A server exited during $Description. See $($server.Instance)." }
        }
        Start-Sleep -Milliseconds 200
    }
    throw "Timed out waiting for $Description. Logs are in $run."
}

function Assert-Loopback($Server) {
    $binding = @(Get-NetUDPEndpoint -OwningProcess $Server.Process.Id -LocalPort $Server.Port -ErrorAction Stop)
    if (!$binding.Count -or @($binding | Where-Object LocalAddress -ne '127.0.0.1').Count) {
        throw "Test server listened outside loopback. See $($Server.Instance)."
    }
    return $binding.LocalAddress
}

function Assert-IdleJoin($Server) {
    $config = [Lidgren.Network.NetPeerConfiguration]::new('barotrauma')
    $config.LocalAddress = [Net.IPAddress]::Loopback
    $client = [Lidgren.Network.NetClient]::new($config)
    $client.Start()
    try {
        $connection = $client.Connect('127.0.0.1', $Server.Port)
        $timer = [Diagnostics.Stopwatch]::StartNew()
        while ($timer.Elapsed.TotalSeconds -lt 5) {
            $message = $client.ReadMessage()
            if ($message) { $client.Recycle($message) }
            if ($connection.Status -eq [Lidgren.Network.NetConnectionStatus]::Connected) { return }
            Start-Sleep -Milliseconds 50
        }
        throw "Idle worker stopped processing connections. See $($Server.Instance)."
    } finally {
        $client.Shutdown('BaroHub idle join probe complete')
    }
}

function Read-CampaignMap([string] $Archive) {
    $file = [IO.File]::OpenRead($Archive)
    $zip = [IO.Compression.GZipStream]::new($file, [IO.Compression.CompressionMode]::Decompress)
    $reader = [IO.BinaryReader]::new($zip, [Text.Encoding]::Unicode)
    try {
        do {
            $name = [Text.Encoding]::Unicode.GetString($reader.ReadBytes(2 * $reader.ReadInt32()))
            $size = $reader.ReadInt32()
            $entry = $reader.ReadBytes($size)
        } until ($name -eq 'gamesession.xml')
    } finally { $reader.Dispose() }
    $data = [IO.MemoryStream]::new($entry)
    try {
        $campaign = [Xml.Linq.XDocument]::Load($data)
    } finally { $data.Dispose() }
    return ,$campaign.Root.Element('MultiPlayerCampaign').Element('map')
}

function Publish-Abandonment($Station, [string] $City) {
    $state = Read-BaroHubJson $stateFile
    $map = Read-CampaignMap (Join-Path (Join-Path $world 'checkpoints') $state.NativeCheckpoint)
    $baseline = $map.Elements('location') | Where-Object { $_.Attribute('i').Value -eq $City }
    $snapshot = [Xml.Linq.XElement]::new($baseline)
    $snapshot.SetAttributeValue('type', 'Abandoned')
    $snapshot.SetAttributeValue('Faction', $null)
    $snapshot.SetAttributeValue('BasePopulation', '0')
    $update = [Xml.Linq.XElement]::Parse('<stationProgress discovered="true"><baseline /></stationProgress>')
    $update.SetAttributeValue('seed', $map.Attribute('seed').Value)
    $update.SetAttributeValue('shift', "$($state.Shift)")
    $update.Element('baseline').Add($baseline)
    $update.Add($snapshot)
    $name = [guid]::NewGuid().ToString('N') + '.xml'
    $snapshots = New-Item -ItemType Directory -Path (Join-Path $world 'stations') -Force
    $update.Save((Join-Path $snapshots.FullName $name))
    $null = Send-BaroHubCommand $world @{
        Action = 18; WorkerId = $Station; Location = $City; WorldRevision = $state.WorldRevision; StationCheckpoint = $name
    }
}

try {
    $servers.Add((New-BaroHubServer $game $build (Join-Path $run 'authority') 'BaroHub authority' $password @{
        WorldDirectory = $world; Role = 'master'; InitialSave = $initial; ShiftSeconds = 5
    }))
    $startingWorld = Wait-For 'the native authority' {
        if (Test-Path -LiteralPath $stateFile) { Read-BaroHubJson $stateFile }
    }
    $masterAddress = Assert-Loopback $servers[0]
    if ($BindingOnly) {
        Write-Host "The authority's game socket is bound to $masterAddress. Logs are in $run."
        return
    }
    if ($CheckStationJoinLayout) {
        $city = $startingWorld.StartCityId
        $map = Read-CampaignMap (Join-Path (Join-Path $world 'checkpoints') $startingWorld.NativeCheckpoint)
        $source = ($map.Elements('location') | Where-Object { $_.Attribute('i').Value -eq $city }).Element('PersistentOutpostData')
        if (!$source -or !$source.Element('Outpost') -or $source.Attribute('IsPlayerOwned').Value -ne 'true') {
            throw 'This check needs an initial campaign with a saved player-owned station at its current location.'
        }
        $station = Send-BaroHubCommand $world @{ Action = 0; Location = $city }
        $workerId = [guid]$station.WorkerId
        $report = Join-Path $world ('workers\' + $workerId.ToString('N') + '.json')
        $servers.Add((New-BaroHubServer $game $build (Join-Path $run 'station') 'BaroHub station' $password @{
            WorldDirectory = $world; Role = 'worker'; WorkerId = $workerId; CrewSessions = $true
        }))
        $null = Wait-For 'the owned station round' {
            if (Test-Path -LiteralPath $report) {
                $round = Read-BaroHubJson $report
                if ($round.RoundId -gt 0 -and $round.Location -eq [int]$city) { $round }
            }
        }
        $save = Get-ChildItem (Join-Path $servers[1].Instance 'Saves\Multiplayer') -Filter '*.save' | Select-Object -First 1
        $joinMap = Read-CampaignMap $save.FullName
        $joinStation = ($joinMap.Elements('location') | Where-Object { $_.Attribute('i').Value -eq $city }).Element('PersistentOutpostData')
        foreach ($name in 'Outpost', 'PendingOutpostModule', 'OutpostDwellerManager', 'OutpostCreatureManager') {
            $expected = [Xml.Linq.XElement]::new('layout', $source.Elements($name))
            $actual = [Xml.Linq.XElement]::new('layout', $joinStation.Elements($name))
            if (![Xml.Linq.XNode]::DeepEquals($expected, $actual)) {
                throw "The worker changed $name in the client join archive."
            }
        }
        foreach ($name in 'IsPlayerOwned', 'OriginalLocationType', 'pendingModuleRemovals') {
            if ($source.Attribute($name)?.Value -ne $joinStation.Attribute($name)?.Value) {
                throw "The worker changed $name in the client join archive."
            }
        }
        Write-Host "The owned station startup preserved the client join layout. Reports are in $run."
        return
    }
    if ($CheckNpcInterception) {
        $ship = $startingWorld.NpcTraffic.Ships | Where-Object {
            $leg = $_
            $leg.Automatic -and $leg.From -ne $leg.To -and $startingWorld.Routes.ContainsKey("$($leg.From)>$($leg.To)") -and
            @($startingWorld.NpcTraffic.Ships | Where-Object {
                $_.Automatic -and (($_.From -eq $leg.From -and $_.To -eq $leg.To) -or
                    ($_.From -eq $leg.To -and $_.To -eq $leg.From))
            }).Count -eq 1
        } | Select-Object -First 1
        if (!$ship) { throw 'The fixture needs a visible automatic NPC voyage on an otherwise clear worker route.' }
        $routeId = "$($ship.From)>$($ship.To)"
        $workers = @(1..2 | ForEach-Object {
            $opened = Send-BaroHubCommand $world @{ Action = 1; Location = $routeId }
            $servers.Add((New-BaroHubServer $game $build (Join-Path $run "npc-$_") "BaroHub NPC probe $_" $password @{
                WorldDirectory = $world; Role = 'worker'; WorkerId = $opened.WorkerId
            }))
            [guid]$opened.WorkerId
        })
        $rounds = @(
            foreach ($worker in $workers) {
                $reportPath = Join-Path $world "workers/$($worker.ToString('N')).json"
                Wait-For "worker $worker to load the route" {
                    if (Test-Path -LiteralPath $reportPath) { Read-BaroHubJson $reportPath }
                }
            }
        )
        $withShip = @($rounds | Where-Object { $_.NpcHulls.EncounterId -contains $ship.EncounterId })
        if ($withShip.Count -ne 1 -or @($withShip[0].NpcHulls | Where-Object EncounterId -eq $ship.EncounterId).Count -ne 1) {
            throw 'The two live workers did not spawn exactly one physical hull for the same NPC encounter.'
        }
        $owner = [guid]$withShip[0].WorkerId
        '{"runWhileEmpty":true}' | Set-Content -LiteralPath "$settings.tmp" -Encoding utf8
        [IO.File]::Move("$settings.tmp", $settings, $true)
        $held = Wait-For 'the master clock to step while the NPC is present' {
            $current = Read-BaroHubJson $stateFile
            if ($current.Shift -gt $startingWorld.Shift) { $current }
        }
        $heldShip = $held.NpcTraffic.Ships | Where-Object EncounterId -eq $ship.EncounterId
        if (!$heldShip -or $heldShip.Age -ne $ship.Age -or $held.NpcEncounterClaims[$ship.EncounterId].WorkerId -ne "$owner") {
            throw 'The master changed the ship age while it was active in the voyage.'
        }
        $ownerServer = $servers[1 + [Array]::IndexOf($workers, $owner)]
        Stop-BaroHubServer $ownerServer
        $null = $servers.Remove($ownerServer)
        $null = Send-BaroHubCommand $world @{ Action = 7; WorkerId = "$owner" }
        $removed = Read-BaroHubJson $stateFile
        if ($removed.NpcEncounterClaims.ContainsKey($ship.EncounterId)) { throw 'The NPC encounter survived its worker shutdown.' }
        @{ Passed = $true; Encounter = $ship; Worker = $owner; Rounds = $rounds; HeldShift = $held.Shift } |
            ConvertTo-Json -Depth 12 | Set-Content -LiteralPath (Join-Path $run 'result.json')
        Write-Host "One physical NPC hull spawned across two workers. The master held the ship and released it after worker shutdown. Reports are in $run."
        return
    }
    $route = $startingWorld.Routes.Values | Sort-Object Id | Select-Object -First 1
    if (!$route) { throw 'No eligible outpost-to-outpost route in the fixture.' }
    $station = Send-BaroHubCommand $world @{ Action = 0; Location = $route.To }
    $voyage = Send-BaroHubCommand $world @{ Action = 1; Location = $route.Id }
    $stationId = [guid]$station.WorkerId
    $voyageId = [guid]$voyage.WorkerId
    $stationFile = Join-Path $world "workers\$($stationId.ToString('N')).json"
    $voyageFile = Join-Path $world "workers\$($voyageId.ToString('N')).json"
    $servers.Add((New-BaroHubServer $game $build (Join-Path $run 'station') 'BaroHub station' $password @{
        WorldDirectory = $world; Role = 'worker'; WorkerId = $station.WorkerId; CrewSessions = $CheckStationTakeover.IsPresent
    }))
    $servers.Add((New-BaroHubServer $game $build (Join-Path $run 'voyage') 'BaroHub voyage' $password @{
        WorldDirectory = $world; Role = 'worker'; WorkerId = $voyage.WorkerId
    }))
    $before = Wait-For 'two live rounds at the same revision' {
        if ((Test-Path -LiteralPath $stationFile) -and (Test-Path -LiteralPath $voyageFile)) {
            $a = Read-BaroHubJson $stationFile
            $b = Read-BaroHubJson $voyageFile
            if ($a.LevelSeed -and $b.LevelSeed -and $a.WorldRevision -eq $b.WorldRevision) {
                return @{ Station = $a; Voyage = $b }
            }
        }
    }
    $null = Assert-Loopback $servers[1]
    $null = Assert-Loopback $servers[2]
    if ($before.Station.Location -ne [int]$route.To -or $before.Voyage.Location -ne [int]$route.From -or
        $before.Voyage.Destination -ne [int]$route.To -or $before.Station.Shift -ne $startingWorld.Shift) {
        throw 'Workers disagreed on their local route or the default empty-world pause.'
    }
    if ($before.Station.PvpEnabled -ne $false -or $before.Voyage.PvpEnabled -ne $false -or
        !$before.Station.Permadeath -or !$before.Voyage.Permadeath) {
        throw 'Workers did not start with PvP disabled and permadeath enabled.'
    }
    $configTmp = Join-Path $world 'settings.tmp'
    '{"runWhileEmpty":true,"pvpEnabled":true,"permadeath":false}' | Set-Content -LiteralPath $configTmp -Encoding utf8
    [IO.File]::Move($configTmp, $settings, $true)
    $after = Wait-For 'both active rounds to apply a new world revision' {
        $a = Read-BaroHubJson $stationFile
        $b = Read-BaroHubJson $voyageFile
        $master = Read-BaroHubJson $stateFile
        if ($a.WorldRevision -gt $before.Station.WorldRevision -and $a.WorldRevision -eq $b.WorldRevision -and
            $a.WorldRevision -eq $master.WorldRevision) {
            return @{ Station = $a; Voyage = $b; Traffic = $master.NpcTraffic }
        }
    }
    foreach ($role in 'Station', 'Voyage') {
        foreach ($key in 'Location', 'Destination', 'RoundId', 'LevelSeed') {
            if ($after[$role][$key] -ne $before[$role][$key]) { throw "$role changed its own round while refreshing the map." }
        }
        if (!$after[$role].PvpEnabled -or !$after[$role].Permadeath) {
            throw "$role did not enable PvP live while retaining the current round's permadeath mode."
        }
    }
    if (($after.Station.Ships | ConvertTo-Json -Depth 8 -Compress) -ne
        ($after.Voyage.Ships | ConvertTo-Json -Depth 8 -Compress)) {
        throw 'Workers disagree on the master NPC ship routes and progress.'
    }
    if (!$after.Traffic.Seed -or $after.Traffic.LocationCount -lt 2) {
        throw 'The master did not publish a native NPC traffic catalog.'
    }
    foreach ($ship in $after.Traffic.Ships) {
        if (!($after.Station.Ships | Where-Object {
            $_.Id -eq $ship.Prefab -and $_.From -eq $ship.From -and $_.To -eq $ship.To -and $_.Age -eq $ship.Age
        })) {
            throw "The committed NPC traffic and replicated map disagree on $($ship.Prefab)."
        }
    }
    if ($CheckIdleJoin) {
        Add-Type -Path (Join-Path $game 'Lidgren.NetStandard.dll')
        Write-Host 'Waiting for the stock 120-second empty-round timeout.'
        Start-Sleep -Seconds 125
        Assert-IdleJoin $servers[1]
        Assert-IdleJoin $servers[2]
        Write-Host 'Both idle workers still accept network handshakes.'
    }
    if ($CheckStationTakeover) {
        Publish-Abandonment $station.WorkerId $route.To
        $roleLog = Join-Path $servers[1].Instance 'stdout.log'
        $takeover = Wait-For 'the empty station to reload its published status' {
            $latest = Read-BaroHubJson $stationFile
            if ($latest.RoundId -ne $after.Station.RoundId -and
                (Select-String -LiteralPath $roleLog -SimpleMatch "Reloaded empty station $($route.To) as Abandoned" -Quiet)) { $latest }
        }
        if ($takeover.WorkerId -ne $station.WorkerId -or $takeover.Port -ne $after.Station.Port -or $takeover.Location -ne [int]$route.To) {
            throw 'The station status update changed the address or worker.'
        }
        Write-Host 'The vacant station loaded its published abandonment on the same process and port.'
    }
    [ordered]@{ Passed = $true; Route = $route; Before = $before; After = $after; IdleJoinChecked = $CheckIdleJoin.IsPresent; Takeover = $takeover } |
        ConvertTo-Json -Depth 12 | Set-Content -LiteralPath (Join-Path $run 'result.json')
    Write-Host "Live authority and two active workers passed. Reports are in $run."
} finally {
    foreach ($server in $servers) { Stop-BaroHubServer $server }
}
