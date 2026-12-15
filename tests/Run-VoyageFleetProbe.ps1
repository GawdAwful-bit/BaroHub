param(
    [Parameter(Mandatory)] [string] $BarotraumaDir,
    [Parameter(Mandatory)] [string] $NativeProbeRun
)
$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot
Import-Module (Join-Path $repo 'scripts\BaroHub.Server.psm1') -Force
$game = (Resolve-Path -LiteralPath $BarotraumaDir).Path
Assert-BaroHubBuild $game
$fixture = (Resolve-Path -LiteralPath $NativeProbeRun).Path
$run = Join-Path $repo ('.barohub\fleet-boot-' + [guid]::NewGuid().ToString('N'))
$world = Join-Path $run 'world'
$build = Join-Path $run 'build'
$checkpoints = New-Item -ItemType Directory -Path (Join-Path $world 'checkpoints') -Force
$archives = New-Item -ItemType Directory -Path (Join-Path $world 'vessels')
$state = Read-BaroHubJson (Join-Path $fixture 'worker-world.json')
$state.RunWhileEmpty = $false
$state.PausedShiftRemaining = '00:10:00'
$state.ClockObservedAt = $null
Copy-Item -LiteralPath (Join-Path $fixture "native-checkpoints/$($state.NativeCheckpoint)") -Destination $checkpoints.FullName
$path = (Read-BaroHubJson (Join-Path $fixture 'worker.json')).sameWorker
$from = "$($path.origin)"
$to = "$($path.destination)"
$route = "$from>$to"
$state.Routes[$route] = @{ Id = $route; From = $from; To = $to }
$state.Cities[$from] = @{ Id = $from }
$state.Cities[$to] = @{ Id = $to }
$voyage = [guid]::NewGuid()
$station = [guid]::NewGuid()
$fleet = @(
    foreach ($file in 'departing.sub', 'resident-station.sub') {
        $name = [guid]::NewGuid().ToString('N') + '.sub'
        Copy-Item -LiteralPath (Join-Path $fixture $file) -Destination (Join-Path $archives.FullName $name)
        $id = "$([IO.Path]::GetFileNameWithoutExtension($file))-hull"
        $owner = "$id-owner"
        $crew = [guid]::NewGuid()
        $state.Crews["$crew"] = @{ Id = "$crew"; Leader = $owner }
        $state.Players[$owner] = @{ Id = $owner; CrewId = "$crew"; WorkerId = "$voyage"; Checkpoint = ''; VesselId = $id }
        $state.Vessels[$id] = @{ Id = $id; OwnerId = $owner; WorkerId = "$voyage"; Checkpoint = $name; Revision = 0 }
        # Invalid saved positions exercise the native clearance fallback in the regenerated level.
        @{ VesselId = $id; Archive = $name; VesselRevision = 0; X = -100; Y = 0; Flipped = $false }
    }
)
$state.Workers["$voyage"] = @{
    Id = "$voyage"; RouteId = $route; Status = 0; AppliedWorldRevision = -1; BootGeneration = 2
    BootstrapVessel = $fleet[0].Archive; RecoveringFleet = $true; VoyageFleet = $fleet
}
$state.Workers["$station"] = @{
    Id = "$station"; CityId = $to; Status = 0; AppliedWorldRevision = -1; BootstrapVessel = $fleet[1].Archive
}
$state.Transfers["$station"] = @{
    Id = "$station"; Source = "$voyage"; Destination = "$station"; Players = @("$($fleet[1].VesselId)-owner")
    Kind = 0; VesselId = $fleet[1].VesselId; VesselCheckpoint = $fleet[1].Archive; Status = 0
    LandingCity = $to; DockAtDestination = $true
}
$state | ConvertTo-Json -Depth 30 | Set-Content -LiteralPath (Join-Path $world 'campaign.json')

foreach ($project in 'BaroHub.LiveServer', 'BaroHub.Client') {
    dotnet build (Join-Path $repo "src/$project") -c Release -o $build "-p:BarotraumaDir=$game" --nologo
    if ($LASTEXITCODE -ne 0) { throw "Could not build $project." }
}

$servers = [Collections.Generic.List[object]]::new()
$password = [guid]::NewGuid().ToString('N')
try {
    $servers.Add((New-BaroHubServer $game $build (Join-Path $run 'authority') 'BaroHub fleet authority' $password @{
        WorldDirectory = $world; Role = 'master'
    }))
    foreach ($worker in $voyage, $station) {
        $servers.Add((New-BaroHubServer $game $build (Join-Path $run "$worker") 'BaroHub fleet boot probe' $password @{
            WorldDirectory = $world; Role = 'worker'; WorkerId = "$worker"; CrewSessions = $true; AutomaticHandoff = $true
        }))
    }

    $deadline = [DateTime]::UtcNow.AddSeconds(120)
    $reports = @(
        foreach ($worker in $voyage, $station) {
            $reportPath = Join-Path $world "workers/$($worker.ToString('N')).json"
            while (!(Test-Path -LiteralPath $reportPath)) {
                if ([DateTime]::UtcNow -gt $deadline -or $servers.Where({ $_.Process.HasExited }).Count) {
                    throw "An isolated fleet worker could not boot. See $run."
                }
                Start-Sleep -Milliseconds 400
            }
            $report = Read-BaroHubJson $reportPath
            if (!$report.LevelSeed -or $report.RoundId -lt 1 -or $report.Shift -ne $state.Shift) {
                throw "A worker did not open its expected round. See $run."
            }
            $report
        }
    )
    $voyageOutput = Join-Path $servers[1].Instance 'stdout.log'
    if (!(Select-String -LiteralPath $voyageOutput -SimpleMatch 'Recovered 2 hulls' -Quiet) -or
        $reports[0].Location -ne [int]$from -or $reports[0].Destination -ne [int]$to) {
        throw "The fleet did not recover both hulls on its assigned route. See $run."
    }
    # The station worker publishes a report only after its split-arrival hull has physically docked.
    if ($reports[1].Location -ne [int]$to -or $reports[1].Destination -ne -1) {
        throw "The landing worker did not open its assigned station. See $run."
    }
    @{ Passed = $true; Voyage = $reports[0]; Station = $reports[1] } |
        ConvertTo-Json -Depth 12 | Set-Content -LiteralPath (Join-Path $run 'result.json')
    Write-Host "Recovered both native hulls and booted the landing station with a docked hull. Reports are in $run."
} finally {
    foreach ($server in $servers) { Stop-BaroHubServer $server }
}
