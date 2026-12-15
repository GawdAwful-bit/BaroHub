param(
    [Parameter(Mandatory)]
    [string] $BarotraumaDir,
    [switch] $KeepServerFiles,
    [string] $RunDirectory
)
$ErrorActionPreference = 'Stop'
$game = (Resolve-Path -LiteralPath $BarotraumaDir).Path
$exe = Get-Item -LiteralPath (Join-Path $game 'DedicatedServer.exe')
$dlc = Get-Item -LiteralPath (Join-Path $game 'DLC\Home & Harbor\Windows\net8.0\HomeAndHarborServer.dll')
$gameVersion = $exe.VersionInfo.ProductVersion
$dlcVersion = $dlc.VersionInfo.ProductVersion
if (($gameVersion -split '\+')[0] -ne '1.15.38.1' -or ($dlcVersion -split '\+')[0] -ne '1.29.3.1') {
    throw "The probe requires Barotrauma 1.15.38.1 and Home & Harbor 1.29.3.1. Found $gameVersion and $dlcVersion."
}
$project = Join-Path $PSScriptRoot 'BaroHub.GameProbe'
$run = if ($RunDirectory) {
    if (Test-Path -LiteralPath $RunDirectory) { throw 'The game probe needs an unused run directory.' }
    [IO.Path]::GetFullPath($RunDirectory)
} else { Join-Path (Split-Path $PSScriptRoot) ('.barohub\probe-' + [guid]::NewGuid().ToString('N')) }
$build = Join-Path $run 'build'
dotnet build $project -c Release -o $build "-p:BarotraumaDir=$game" --nologo
if ($LASTEXITCODE -ne 0) { throw 'Game probe build failed.' }

$instance = Join-Path $run 'server'
$mod = Join-Path $instance 'LocalMods\BaroHub.GameProbe'
$null = New-Item -ItemType Directory -Path $mod -Force
[ordered]@{
    game = $gameVersion
    dlc = $dlcVersion
    gameSha256 = (Get-FileHash -LiteralPath (Join-Path $game 'DedicatedServer.dll')).Hash
    dlcSha256 = (Get-FileHash -LiteralPath $dlc.FullName).Hash
} | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $run 'versions.json')
& robocopy $game $instance '*.dll' '*.exe' '*.json' 'steam_appid.txt' /R:1 /W:1 /NJH /NJS /NFL /NDL /NP
if ($LASTEXITCODE -ge 8) { throw 'Could not stage the server binaries.' }
foreach ($directory in 'Content', 'DLC', 'Submarines', 'x64') {
    $source = Join-Path $game $directory
    if (Test-Path -LiteralPath $source) {
        & robocopy $source (Join-Path $instance $directory) /E /R:1 /W:1 /NJH /NJS /NFL /NDL /NP
        if ($LASTEXITCODE -ge 8) { throw "Could not stage $directory." }
    }
}
$data = New-Item -ItemType Directory -Path (Join-Path $instance 'Data') -Force
foreach ($name in 'campaignsettings.xml', 'dlc_catalog.xml', 'PublicKey.dat',
    'karmasettings.xml', 'languageoptions.xml', 'forbiddenwordlist.txt', 'permissionpresets.xml') {
    $source = Join-Path $game "Data\$name"
    if (Test-Path -LiteralPath $source) { Copy-Item -LiteralPath $source -Destination $data.FullName }
}
foreach ($assembly in 'BaroHub.GameProbe.dll', 'BaroHub.Core.dll', 'BaroHub.GameIntegration.dll') {
    Copy-Item -LiteralPath (Join-Path $build $assembly) -Destination $mod
}
@'
<ContentPackage name="BaroHub Game Probe" modversion="0.1.0" corepackage="false">
  <PluginInfo file="%ModDir%/PluginInfo.xml" />
</ContentPackage>
'@ | Set-Content -LiteralPath (Join-Path $mod 'filelist.xml') -Encoding utf8
@'
<PluginInfo notsyncedinmultiplayer="true">
  <MainAssemblyInfo assemblypath="%ModDir%/BaroHub.GameProbe.dll" platforms="Windows" targets="Server" />
</PluginInfo>
'@ | Set-Content -LiteralPath (Join-Path $mod 'PluginInfo.xml') -Encoding utf8
function Invoke-Probe([string] $Role, [string] $MasterState) {
    $save = Join-Path $instance "ProbeSaves-$Role"
    $null = New-Item -ItemType Directory -Path $save
    $saveAttribute = [Security.SecurityElement]::Escape($save)
    @"
<config savepath="$saveAttribute" senduserstatistics="false">
  <contentpackages>
    <corepackage path="Content/ContentPackages/Vanilla.xml" />
    <regularpackages>
      <package path="DLC/Home &amp; Harbor/filelist.xml" />
      <package path="LocalMods/BaroHub.GameProbe/filelist.xml" />
    </regularpackages>
  </contentpackages>
</config>
"@ | Set-Content -LiteralPath (Join-Path $instance 'config_player.xml') -Encoding utf8

    # Acquire distinct ephemeral ports from the OS and release them immediately before starting.
    $gameSocket = [Net.Sockets.UdpClient]::new([Net.IPEndPoint]::new([Net.IPAddress]::Loopback, 0))
    $querySocket = [Net.Sockets.UdpClient]::new([Net.IPEndPoint]::new([Net.IPAddress]::Loopback, 0))
    try {
        $port = $gameSocket.Client.LocalEndPoint.Port
        $queryPort = $querySocket.Client.LocalEndPoint.Port
        $password = [guid]::NewGuid().ToString('N')
        "<serversettings name=`"BaroHub probe $Role`" IsPublic=`"false`" enableupnp=`"false`" AllowModDownloads=`"false`" password=`"$password`" port=`"$port`" queryport=`"$queryPort`" />" |
            Set-Content -LiteralPath (Join-Path $instance 'serversettings.xml') -Encoding utf8
    } finally {
        $gameSocket.Dispose()
        $querySocket.Dispose()
    }

    $result = Join-Path $run "$Role.json"
    $start = [Diagnostics.ProcessStartInfo]::new((Join-Path $instance 'DedicatedServer.exe'))
    $start.WorkingDirectory = $instance
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardInput = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $start.Environment['BAROHUB_PROBE_RESULT'] = $result
    $start.Environment['BAROHUB_PROBE_SAVE_ROOT'] = $save
    $start.Environment['BAROHUB_LOOPBACK_ONLY'] = '1'
    if ($Role -eq 'station-progress') { $start.Environment['BAROHUB_PROBE_STATION_PROGRESS'] = '1' }
    if ($Role -eq 'station-reload') { $start.Environment['BAROHUB_PROBE_STATION_RELOAD'] = '1' }
    if ($MasterState) {
        $start.Environment['BAROHUB_PROBE_MASTER_STATE'] = $MasterState
    } else {
        $null = $start.Environment.Remove('BAROHUB_PROBE_MASTER_STATE')
    }
    $process = [Diagnostics.Process]::Start($start)
    try {
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        $timeout = if ($Role -eq 'authority') { 90000 } elseif ($Role -eq 'worker') { 60000 } else { 45000 }
        $finished = $process.WaitForExit($timeout)
        if (!$finished) { $process.Kill($true); $process.WaitForExit() }
        $stdout.GetAwaiter().GetResult() | Set-Content -LiteralPath (Join-Path $run "$Role-stdout.log")
        $stderr.GetAwaiter().GetResult() | Set-Content -LiteralPath (Join-Path $run "$Role-stderr.log")
        if (!$finished -or !(Test-Path -LiteralPath $result)) {
            throw "Dedicated server $Role probe did not complete. Logs are in $run."
        }
        $report = Get-Content -Raw -LiteralPath $result | ConvertFrom-Json
        if (!$report.passed) { throw "Dedicated server $Role probe failed. $($report.error) Logs are in $run." }
        if ($process.ExitCode -ne 0) { throw "Dedicated server $Role shutdown failed. Logs are in $run." }
        return $report
    } finally {
        if (!$process.HasExited) { $process.Kill($true); $process.WaitForExit() }
        $process.Dispose()
    }
}

try {
    $authority = Invoke-Probe -Role 'authority'
    $published = Join-Path $run 'worker-world.json'
    $world = Get-Content -LiteralPath $published -Raw | ConvertFrom-Json
    $checkpoint = Join-Path (Join-Path $run 'native-checkpoints') $world.NativeCheckpoint
    $checkpointHash = (Get-FileHash -LiteralPath $checkpoint).Hash
    $worker = Invoke-Probe -Role 'worker' -MasterState $published
    $stationProgress = Invoke-Probe -Role 'station-progress' -MasterState $published
    $stationReload = Invoke-Probe -Role 'station-reload' -MasterState (Join-Path $run 'station-reload-world.json')
    if ((Get-FileHash -LiteralPath $checkpoint).Hash -ne $checkpointHash) {
        throw "The worker changed the authority's checkpoint. Logs are in $run."
    }
    if ($worker.worldRevision -ne $authority.checkpointRevision -or
        $worker.workerShift -ne $authority.checkpointShift -or $worker.shipAge -ne $authority.midShipAge -or
        $worker.mapLocations -ne $authority.mapLocations -or ($worker.route -join ',') -ne ($authority.route -join ',')) {
        throw "The worker world view disagrees with the authority checkpoint. Logs are in $run."
    }
    $authority | Format-List
    $worker | Format-List
    $stationProgress | Format-List
    $stationReload | Format-List
    Write-Host "Dedicated server artifacts: $run"
} finally {
    if (!$KeepServerFiles) {
        $resolvedRun = (Resolve-Path -LiteralPath $run).Path
        $resolvedServer = (Resolve-Path -LiteralPath $instance).Path
        if ($resolvedServer -ne (Join-Path $resolvedRun 'server')) {
            throw "Unexpected staged server location: $resolvedServer."
        }
        $crash = Join-Path $resolvedServer 'servercrashreport.log'
        if (Test-Path -LiteralPath $crash) { Copy-Item -LiteralPath $crash -Destination $resolvedRun }
        Remove-Item -LiteralPath $resolvedServer -Recurse -Force
    }
}
