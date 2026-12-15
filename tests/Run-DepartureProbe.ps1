param(
    [Parameter(Mandatory)] [string] $BarotraumaDir,
    [Parameter(Mandatory)] [string] $NativeProbeRun
)
$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot
Import-Module (Join-Path $repo 'scripts\BaroHub.Server.psm1') -Force
$game = (Resolve-Path -LiteralPath $BarotraumaDir).Path
$fixture = (Resolve-Path -LiteralPath $NativeProbeRun).Path
$initial = Join-Path $fixture 'probe.save'
$nativeDeparture = (Read-BaroHubJson (Join-Path $fixture 'worker.json')).departure
$launcher = Join-Path $repo 'scripts\Start-BaroHubPlaytest.ps1'
$run = Join-Path $repo ('.barohub\departure-' + [guid]::NewGuid().ToString('N'))
$world = Join-Path $run 'world'
$campaignPath = Join-Path $world 'campaign.json'
$job = Start-Job -ArgumentList $launcher, $game, $initial, $run -ScriptBlock {
    param($Launcher, $Game, $Initial, $Run)
    & $Launcher -BarotraumaDir $Game -InitialSave $Initial -RunDirectory $Run -StationDeparture
}

function Wait-For([string] $Description, [scriptblock] $Condition) {
    $limit = [Diagnostics.Stopwatch]::StartNew()
    while ($limit.Elapsed.TotalSeconds -lt 150) {
        if ($job.State -ne 'Running') {
            Receive-Job $job -Keep
            throw "Launcher stopped while waiting for $Description. Logs are in $run."
        }
        $value = & $Condition
        if ($value) { return $value }
        Start-Sleep -Milliseconds 250
    }
    throw "Timed out waiting for $Description. Logs are in $run."
}

try {
    $station = Wait-For 'the origin station' {
        if (Test-Path -LiteralPath $campaignPath) {
            (Read-BaroHubJson $campaignPath).Workers.Values | Where-Object { $_.CityId -and $_.Status -eq 1 }
        }
    }
    $state = Read-BaroHubJson $campaignPath
    if ($state.Workers.Count -ne 1) { throw 'A voyage started before it was requested.' }
    $route = $state.Routes.Values | Where-Object From -eq $station.CityId | Sort-Object Id | Select-Object -First 1
    if ($route.Id -ne $nativeDeparture.route) { throw 'The native mission fixture belongs to another route.' }
    $stationReportPath = Join-Path $world ('workers\' + ([guid]$station.Id).ToString('N') + '.json')
    $before = Read-BaroHubJson $stationReportPath
    $operation = [guid]::NewGuid()
    $token = $operation.ToString('N')
    $vesselDir = New-Item -ItemType Directory -Path (Join-Path $world 'vessels')
    $stationDir = New-Item -ItemType Directory -Path (Join-Path $world 'stations')
    Copy-Item -LiteralPath (Join-Path $fixture 'departing.sub') -Destination (Join-Path $vesselDir.FullName "$token.sub")
    Copy-Item -LiteralPath (Join-Path $fixture 'vacated-station.save') -Destination (Join-Path $stationDir.FullName "$token.save")

    # The native probe made both artifacts. Synthetic trusted worker messages replace
    # just the authenticated boarding interaction, which requires real game clients.
    $prepare = @{
        Action = 9; WorkerId = $station.Id; Location = $route.Id; TransferId = "$operation"
        VesselId = 'probe-hull'; VesselCheckpoint = "$token.sub"; VesselOwner = 'probe-pilot'
        Pilot = 'probe-pilot'; ProvisionVessel = $true; CharacterCheckpoints = @{ 'probe-pilot' = 'probe-character' }
        MissionIds = @($nativeDeparture.selectedMission); MissionCheckpoint = $nativeDeparture.missionCheckpoint
    }
    for ($attempt = 0; ; $attempt++) {
        $state = Read-BaroHubJson $campaignPath
        $null = Send-BaroHubCommand $world @{
            Action = 2; WorkerId = $station.Id; WorldRevision = $state.WorldRevision; Players = @('probe-pilot', 'probe-resident')
        }
        try {
            $null = Send-BaroHubCommand $world $prepare
            break
        } catch {
            if ($attempt -ge 19 -or $_.Exception.Message -notlike '*Only the loaded crew leader can depart*') { throw }
        }
    }
    $voyageReportPath = Join-Path $world "workers\$token.json"
    $voyage = Wait-For 'the on-demand voyage' {
        $state = Read-BaroHubJson $campaignPath
        if ($state.Workers["$operation"].Status -eq 1 -and (Test-Path -LiteralPath $voyageReportPath)) {
            Read-BaroHubJson $voyageReportPath
        }
    }
    if ($voyage.Location -ne [int]$route.From -or $voyage.Destination -ne [int]$route.To -or $voyage.Port -eq $before.Port -or
        $nativeDeparture.selectedMission -notin $voyage.ActiveMissions) {
        throw 'The voyage did not initialize its requested route and mission in a separate server.'
    }
    $null = Send-BaroHubCommand $world @{
        Action = 4; WorkerId = $station.Id; TransferId = "$operation"; StationCheckpoint = "$token.save"
        StationCharacters = @{ 'probe-resident' = 'station-character' }
    }
    $stationBoots = Join-Path $run "worker-$($station.Id)"
    $oldExecutable = (Get-ChildItem -LiteralPath $stationBoots -Filter DedicatedServer.exe -Recurse -File).FullName
    $oldProcess = Get-Process -Name DedicatedServer | Where-Object Path -eq $oldExecutable
    if (!$oldProcess) { throw 'Could not identify the isolated station process.' }
    Stop-Process -InputObject $oldProcess
    $reopened = Wait-For 'the reopened station' {
        $newBoots = @(Get-ChildItem -LiteralPath $stationBoots -Directory)
        if ($newBoots.Count -ne 2) { return }
        $newOutput = $newBoots | Where-Object { $_.FullName -ne (Split-Path $oldExecutable) } |
            ForEach-Object { Join-Path $_.FullName 'stdout.log' }
        if (!(Test-Path -LiteralPath $newOutput) -or !(Select-String -LiteralPath $newOutput -SimpleMatch 'Submarine: BaroHub Empty Berth' -Quiet)) {
            return
        }
        $state = Read-BaroHubJson $campaignPath
        if ($state.Workers[$station.Id].Status -eq 1) { Read-BaroHubJson $stationReportPath }
    }
    $state = Read-BaroHubJson $campaignPath
    if ($reopened.Location -ne $before.Location -or $reopened.LevelSeed -ne $before.LevelSeed -or
        $reopened.Port -ne $before.Port -or $state.Players['probe-resident'].WorkerId -ne $station.Id -or
        $state.Players['probe-resident'].Checkpoint -ne 'station-character' -or !$state.Transfers["$operation"].SourceReleased) {
        throw 'Restart changed the station identity or lost the resident checkpoint.'
    }

    $null = Send-BaroHubCommand $world @{ Action = 5; WorkerId = "$operation"; TransferId = "$operation"; Players = @('probe-pilot') }
    $city = Send-BaroHubCommand $world @{ Action = 17; WorkerId = "$operation" }
    $cityToken = ([guid]$city.WorkerId).ToString('N')
    $cityReportPath = Join-Path $world "workers\$cityToken.json"
    $destination = Wait-For 'the newly opened destination' {
        $state = Read-BaroHubJson $campaignPath
        if ($state.Workers[$city.WorkerId].Status -eq 1 -and (Test-Path -LiteralPath $cityReportPath)) {
            Read-BaroHubJson $cityReportPath
        }
    }
    $state = Read-BaroHubJson $campaignPath
    $cityBoot = Join-Path $run "worker-$($city.WorkerId)"
    $cityOutput = (Get-ChildItem -LiteralPath $cityBoot -Recurse -Filter 'stdout.log').FullName
    if ($destination.Location -ne [int]$route.To -or $destination.Port -in $before.Port,$voyage.Port -or
        !$state.Workers[$city.WorkerId].StartWithEmptyBerth -or
        !(Select-String -LiteralPath $cityOutput -SimpleMatch 'Submarine: BaroHub Empty Berth' -Quiet)) {
        throw 'The on-demand destination did not initialize an empty berth on a separate port.'
    }
    $arrival = @{
        Action = 3; WorkerId = "$operation"; TransferId = "$([guid]::NewGuid())"; DestinationId = $city.WorkerId
        VesselId = 'probe-hull'; VesselCheckpoint = "$token.sub"; VesselOwner = 'probe-pilot'
        CharacterCheckpoints = @{ 'probe-pilot' = 'arrived-character' }
    }
    for ($attempt = 0; ; $attempt++) {
        $state = Read-BaroHubJson $campaignPath
        $null = Send-BaroHubCommand $world @{
            Action = 2; WorkerId = "$operation"; WorldRevision = $state.WorldRevision; Players = @('probe-pilot')
        }
        try {
            $null = Send-BaroHubCommand $world $arrival
            break
        } catch {
            if ($attempt -ge 19 -or $_.Exception.Message -notlike '*arriving player is not loaded*') { throw }
        }
    }
    $null = Send-BaroHubCommand $world @{ Action = 4; WorkerId = "$operation"; TransferId = $arrival.TransferId }
    $null = Send-BaroHubCommand $world @{
        Action = 5; WorkerId = $city.WorkerId; TransferId = $arrival.TransferId; Players = @('probe-pilot')
    }
    $finished = Wait-For 'the emptied voyage to stop' {
        $state = Read-BaroHubJson $campaignPath
        if ($state.Workers["$operation"].Status -eq 3) { $state }
    }
    if ($finished.Players['probe-pilot'].WorkerId -ne $city.WorkerId -or
        $finished.Players['probe-pilot'].Checkpoint -ne 'arrived-character' -or
        $finished.Vessels['probe-hull'].Berth -ne $route.To -or $finished.Vessels['probe-hull'].WorkerId) {
        throw 'Arrival did not attach the pilot and park the submarine at the new outpost.'
    }
    [ordered]@{ Passed = $true; Before = $before; Voyage = $voyage; Reopened = $reopened; Destination = $destination } |
        ConvertTo-Json -Depth 12 | Set-Content -LiteralPath (Join-Path $run 'result.json')
    Write-Host "On-demand voyage, station restart, destination boot, and arrival cleanup passed. Reports are in $run."
} finally {
    if (Test-Path -LiteralPath $run) { $null = New-Item -ItemType File -Path (Join-Path $run 'stop.request') -Force }
    $null = Wait-Job $job -Timeout 55
    if ($job.State -eq 'Running') { Stop-Job $job }
    Receive-Job $job
    Remove-Job $job
}
