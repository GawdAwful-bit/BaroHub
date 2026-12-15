Set-StrictMode -Version Latest

function Assert-BaroHubBuild([string] $Game, [switch] $Client) {
    $executable = if ($Client) { 'Barotrauma.exe' } else { 'DedicatedServer.exe' }
    $library = if ($Client) { 'HomeAndHarborClient.dll' } else { 'HomeAndHarborServer.dll' }
    $version = (Get-Item -LiteralPath (Join-Path $Game $executable)).VersionInfo.ProductVersion
    $dlc = (Get-Item -LiteralPath (Join-Path $Game "DLC\Home & Harbor\Windows\net8.0\$library")).VersionInfo.ProductVersion
    if (($version -split '\+')[0] -ne '1.15.38.1' -or ($dlc -split '\+')[0] -ne '1.29.3.1') {
        throw "BaroHub targets Barotrauma 1.15.38.1 and Home & Harbor 1.29.3.1. Found $version and $dlc."
    }
}

function Get-BaroHubLanSlot([ValidateRange(0, 31)][int] $Slot) {
    $repo = Split-Path $PSScriptRoot
    $directory = Join-Path $repo ".barohub\lan\server-$Slot"
    $port = 28200 + 2 * $Slot
    [pscustomobject]@{
        Directory = $directory
        Program = Join-Path $directory 'DedicatedServer.exe'
        Port = $port
        QueryPort = $port + 1
    }
}

function Copy-BaroHubGameFiles([string] $Game, [string] $Instance, [switch] $LinkAssets) {
    $null = New-Item -ItemType Directory -Force -Path $Instance
    & robocopy $Game $Instance '*.dll' '*.exe' '*.json' 'steam_appid.txt' 'hintmanager.xml' 'creature_metrics.xml' /R:1 /W:1 /NJH /NJS /NFL /NDL /NP /MT:8 |
        Out-Null
    if ($LASTEXITCODE -ge 8) { throw "Could not stage the binaries in $Instance." }
    foreach ($directory in 'Content', 'DLC', 'Submarines', 'x64') {
        $source = Join-Path $Game $directory
        if (Test-Path -LiteralPath $source) {
            $target = Join-Path $Instance $directory
            if ($LinkAssets) {
                $existing = Get-Item -LiteralPath $target -ErrorAction SilentlyContinue
                if (!$existing) { $null = New-Item -ItemType Junction -Path $target -Target $source }
                elseif ($existing.LinkType -ne 'Junction' -or $existing.Target -ne $source) {
                    throw "Host asset path $target points to a different installation."
                }
                continue
            }
            & robocopy $source $target /E /R:1 /W:1 /NJH /NJS /NFL /NDL /NP /MT:8 |
                Out-Null
            if ($LASTEXITCODE -ge 8) { throw "Could not stage $directory in $Instance." }
        }
    }
    $data = New-Item -ItemType Directory -Force -Path (Join-Path $Instance 'Data')
    foreach ($file in 'campaignsettings.xml', 'dlc_catalog.xml', 'PublicKey.dat', 'karmasettings.xml',
        'languageoptions.xml', 'forbiddenwordlist.txt', 'permissionpresets.xml', 'permissionpresets_player.xml') {
        $source = Join-Path $Game "Data\$file"
        if (Test-Path -LiteralPath $source) { Copy-Item -LiteralPath $source -Destination $data.FullName }
    }
}

function Set-BaroHubMod([string] $Build, [string] $Instance, [switch] $AutomaticHandoff, [string] $Language,
    [string] $PackageVersion = '0.1.0') {
    $modulePath = Join-Path $Instance 'LocalMods\BaroHub'
    $saves = Join-Path $Instance 'Saves'
    $null = New-Item -ItemType Directory -Force -Path $modulePath, $saves
    $assemblies = @('BaroHub.LiveServer.dll', 'BaroHub.GameIntegration.dll', 'BaroHub.Core.dll')
    if ($AutomaticHandoff) { $assemblies += 'BaroHub.Client.dll' }
    foreach ($assembly in $assemblies) {
        Copy-Item -LiteralPath (Join-Path $Build $assembly) -Destination $modulePath
    }
    @"
<ContentPackage name="BaroHub" modversion="$PackageVersion" corepackage="false">
  <PluginInfo file="%ModDir%/PluginInfo.xml" />
</ContentPackage>
"@ | Set-Content -LiteralPath (Join-Path $modulePath 'filelist.xml') -Encoding utf8
    $noSync = if ($AutomaticHandoff) { 'false' } else { 'true' }
    $clientEntry = if ($AutomaticHandoff) {
        '  <MainAssemblyInfo assemblypath="%ModDir%/BaroHub.Client.dll" platforms="Windows" targets="Client" />'
    } else { '' }
    # Workshop adds this declaration. Barotrauma includes it in the network package hash.
    @"
<?xml version="1.0" encoding="utf-8"?>
<PluginInfo notsyncedinmultiplayer="$noSync">
  <MainAssemblyInfo assemblypath="%ModDir%/BaroHub.LiveServer.dll" platforms="Windows" targets="Server" />
$clientEntry
</PluginInfo>
"@ | Set-Content -LiteralPath (Join-Path $modulePath 'PluginInfo.xml') -Encoding utf8
    $saveAttribute = [Security.SecurityElement]::Escape($saves)
    $languageAttribute = if ($Language) { ' language="' + [Security.SecurityElement]::Escape($Language) + '"' } else { '' }
    @"
<config savepath="$saveAttribute" senduserstatistics="false"$languageAttribute>
  <contentpackages>
    <corepackage path="Content/ContentPackages/Vanilla.xml" />
    <regularpackages>
      <package path="DLC/Home &amp; Harbor/filelist.xml" />
      <package path="LocalMods/BaroHub/filelist.xml" />
    </regularpackages>
  </contentpackages>
</config>
"@ | Set-Content -LiteralPath (Join-Path $Instance 'config_player.xml') -Encoding utf8
}

function Export-BaroHubGuestClient([string] $Run, [string] $Build, [string] $Client, [string] $GuestHost) {
    $bundle = Join-Path $Run 'guest'
    $bundleBuild = New-Item -ItemType Directory -Path (Join-Path $bundle 'build') -Force
    foreach ($assembly in 'BaroHub.Core.dll', 'BaroHub.LiveServer.dll', 'BaroHub.GameIntegration.dll', 'BaroHub.Client.dll') {
        Copy-Item -LiteralPath (Join-Path $Build $assembly) -Destination $bundleBuild.FullName
    }
    Copy-Item -LiteralPath @((Join-Path $PSScriptRoot 'Start-BaroHubClient.ps1'), $PSCommandPath) -Destination $bundle
    $settings = Read-BaroHubJson (Join-Path $Client 'barohub.client.json')
    if ($GuestHost) { $settings.Host = $GuestHost }
    $settings | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $bundle 'barohub.client.json') -Encoding utf8
    $archive = Join-Path $Run 'guest-client.zip'
    Compress-Archive -Path (Join-Path $bundle '*') -DestinationPath $archive -Force
    return $archive
}

function Export-BaroHubClientMod([string] $Run, [string] $Client, [string] $Name, [string] $ConnectHost) {
    $package = Join-Path $Run "$Name-mod"
    $mods = New-Item -ItemType Directory -Path (Join-Path $package 'LocalMods') -Force
    $installed = Join-Path $mods.FullName 'BaroHub'
    $null = New-Item -ItemType Directory -Path $installed -Force
    Copy-Item -Path (Join-Path $Client 'LocalMods\BaroHub\*') -Destination $installed
    $settings = Read-BaroHubJson (Join-Path $Client 'barohub.client.json')
    if ($ConnectHost) { $settings.Host = $ConnectHost }
    $settings.ManualJoin = $true
    $settings | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $installed 'barohub.client.json') -Encoding utf8
    $archive = Join-Path $Run "$Name-client-mod.zip"
    Compress-Archive -LiteralPath $mods.FullName -DestinationPath $archive -Force
    return $archive
}

function New-BaroHubServer {
    param(
        [string] $Game,
        [string] $Build,
        [string] $Instance,
        [string] $Name,
        [string] $Password,
        [hashtable] $Options,
        [ValidateRange(0, 31)][int] $LanSlot,
        [int] $BindPort,
        [int] $BindQueryPort,
        [switch] $LinkAssets,
        [string] $PackageVersion = '0.1.0',
        [Net.IPAddress] $BindAddress,
        [switch] $ListPublicly,
        [ValidatePattern('^STEAM_\d+:[01]:\d+$')] [string] $SoloCheatsAccount
    )
    $useLan = $PSBoundParameters.ContainsKey('LanSlot')
    if ($useLan) {
        $slot = Get-BaroHubLanSlot $LanSlot
        $Instance = $slot.Directory
        if (Get-Process -Name DedicatedServer -ErrorAction SilentlyContinue | Where-Object Path -eq $slot.Program) {
            throw "BaroHub LAN slot $LanSlot is already running."
        }
    }
    Copy-BaroHubGameFiles $Game $Instance -LinkAssets:$LinkAssets
    Set-BaroHubMod $Build $Instance -AutomaticHandoff:($Options['AutomaticHandoff'] -eq $true) -PackageVersion $PackageVersion
    if ($SoloCheatsAccount) {
        if ($useLan -or !$BindAddress -or $Options.Role -ne 'worker') { throw 'Console permissions require a private solo worker.' }
        @"
<ClientPermissions>
  <Client name="Solo playtest pilot" accountid="$SoloCheatsAccount" permissions="ConsoleCommands">
    <command name="enablecheats" />
    <command name="godmode" />
    <command name="give" />
  </Client>
</ClientPermissions>
"@ | Set-Content -LiteralPath (Join-Path $Instance 'Data\clientpermissions.xml') -Encoding utf8
    }

    $port = $BindPort
    $queryPort = $BindQueryPort
    if ($useLan) {
        $slot = Get-BaroHubLanSlot $LanSlot
        $port = $slot.Port
        $queryPort = $slot.QueryPort
    }
    $bindAddress = if ($BindAddress) { $BindAddress }
                   elseif ($useLan) { [Net.IPAddress]::Any }
                   else { [Net.IPAddress]::Loopback }
    $gameSocket = [Net.Sockets.UdpClient]::new([Net.IPEndPoint]::new($bindAddress, $port))
    $querySocket = $null
    try {
        $querySocket = [Net.Sockets.UdpClient]::new([Net.IPEndPoint]::new($bindAddress, $queryPort))
        $port = $gameSocket.Client.LocalEndPoint.Port
        $queryPort = $querySocket.Client.LocalEndPoint.Port
        $nameAttribute = [Security.SecurityElement]::Escape($Name)
        $passwordAttribute = [Security.SecurityElement]::Escape($Password)
        $playtestRespawn = if ($Options['DockSinglePilotPlaytest'] -or $Options['StationDeparturePlaytest']) {
            ' UseRespawnShuttle="false" RespawnInterval="5"'
        } else { '' }
        $isPublic = $ListPublicly.IsPresent.ToString().ToLowerInvariant()
        "<serversettings name=`"$nameAttribute`" IsPublic=`"$isPublic`" RequireAuthentication=`"true`" enableupnp=`"false`" AllowModDownloads=`"false`" password=`"$passwordAttribute`" port=`"$port`" queryport=`"$queryPort`"$playtestRespawn />" |
            Set-Content -LiteralPath (Join-Path $Instance 'serversettings.xml') -Encoding utf8
    } finally {
        $gameSocket.Dispose()
        if ($querySocket) { $querySocket.Dispose() }
    }
    $settings = Join-Path $Instance 'barohub.server.json'
    $Options | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $settings -Encoding utf8
    $start = [Diagnostics.ProcessStartInfo]::new((Join-Path $Instance 'DedicatedServer.exe'))
    $start.WorkingDirectory = $Instance
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardInput = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $start.Environment['BAROHUB_SERVER_OPTIONS'] = $settings
    $null = $start.Environment.Remove('BAROHUB_LOCAL_BIND_ADDRESS')
    if ($BindAddress) {
        $start.Environment['BAROHUB_LOCAL_BIND_ADDRESS'] = $BindAddress.ToString()
    }
    if (!$useLan -and !$BindAddress) {
        $start.Environment['BAROHUB_LOOPBACK_ONLY'] = '1'
    } else {
        $null = $start.Environment.Remove('BAROHUB_LOOPBACK_ONLY')
    }
    $stdout = $stderr = $server = $null
    try {
        $stdout = [IO.FileStream]::new((Join-Path $Instance 'stdout.log'), 'Create', 'Write', 'Read', 1)
        $stderr = [IO.FileStream]::new((Join-Path $Instance 'stderr.log'), 'Create', 'Write', 'Read', 1)
        $server = [Diagnostics.Process]::Start($start)
        [pscustomobject]@{
            Instance = $Instance
            Port = $port
            Process = $server
            LogStreams = @($stdout, $stderr)
            LogCopies = @($server.StandardOutput.BaseStream.CopyToAsync($stdout), $server.StandardError.BaseStream.CopyToAsync($stderr))
        }
    } catch {
        if ($server) {
            if (!$server.HasExited) { $server.Kill($true); $server.WaitForExit() }
            $server.Dispose()
        }
        if ($stderr) { $stderr.Dispose() }
        if ($stdout) { $stdout.Dispose() }
        throw
    }
}

function Stop-BaroHubServer($Server) {
    if (!$Server.Process.HasExited) { $Server.Process.Kill($true); $Server.Process.WaitForExit() }
    foreach ($copy in $Server.LogCopies) { $null = $copy.GetAwaiter().GetResult() }
    foreach ($stream in $Server.LogStreams) { $stream.Dispose() }
    $Server.Process.Dispose()
}

function Read-BaroHubJson([string] $Path) {
    for ($attempt = 0; ; $attempt++) {
        try {
            $stream = [IO.FileStream]::new($Path, [IO.FileMode]::Open, [IO.FileAccess]::Read,
                [IO.FileShare]::ReadWrite -bor [IO.FileShare]::Delete)
            break
        } catch [IO.IOException] {
            $code = $_.Exception.HResult -band 0xffff
            if ($attempt -ge 10 -or $code -notin 2, 32, 33) { throw }
            Start-Sleep -Milliseconds 10
        }
    }
    $reader = [IO.StreamReader]::new($stream)
    try { $reader.ReadToEnd() | ConvertFrom-Json -AsHashtable }
    finally { $reader.Dispose() }
}

function Send-BaroHubCommand([string] $World, [hashtable] $Command) {
    $operation = [guid]::NewGuid()
    $Command.Id = $operation.ToString()
    $name = $operation.ToString('N')
    $inbox = Join-Path $World 'requests'
    $tmp = Join-Path $inbox "$name.tmp"
    $Command | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $tmp -Encoding utf8
    [IO.File]::Move($tmp, (Join-Path $inbox "$name.json"))
    $reply = Join-Path $World "replies\$name.json"
    for ($attempt = 0; $attempt -lt 120; $attempt++) {
        if (Test-Path -LiteralPath $reply) {
            $result = Read-BaroHubJson $reply
            Remove-Item -LiteralPath $reply
            if (!$result.Accepted) { throw "Coordinator rejected command. $($result.Error)" }
            return $result
        }
        Start-Sleep -Milliseconds 100
    }
    throw "The coordinator did not reply to $($Command.Action)."
}

Export-ModuleMember -Function Assert-BaroHubBuild, New-BaroHubServer, Stop-BaroHubServer, Read-BaroHubJson,
    Send-BaroHubCommand, Get-BaroHubLanSlot, Copy-BaroHubGameFiles, Set-BaroHubMod, Export-BaroHubGuestClient,
    Export-BaroHubClientMod
