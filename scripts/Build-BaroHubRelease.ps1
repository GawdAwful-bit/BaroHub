[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $BarotraumaDir,
    [Parameter(Mandatory)] [string] $OutputDirectory,
    [ValidatePattern('^\d+\.\d+\.\d+$')] [string] $Version = '0.1.0'
)
$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot
Import-Module (Join-Path $PSScriptRoot 'BaroHub.Server.psm1') -Force
$game = (Resolve-Path -LiteralPath $BarotraumaDir).Path
Assert-BaroHubBuild $game
Assert-BaroHubBuild $game -Client
$destination = [IO.Path]::GetFullPath($OutputDirectory)
if (Test-Path -LiteralPath $destination) { throw 'Choose an unused release directory.' }
$parent = New-Item -ItemType Directory -Path ([IO.Path]::GetDirectoryName($destination)) -Force
$scratch = New-Item -ItemType Directory -Path (Join-Path $parent.FullName ('barohub-release-' + [guid]::NewGuid().ToString('N')))
try {
    $compiled = Join-Path $scratch.FullName 'compiled'
    foreach ($project in 'BaroHub.LiveServer','BaroHub.Client') {
        dotnet build (Join-Path $repo "src/$project") -c Release -o $compiled "-p:BarotraumaDir=$game" --nologo | Out-Host
        if ($LASTEXITCODE -ne 0) { throw "Could not build $project." }
    }
    $hostRoot = Join-Path $scratch.FullName 'host'
    $build = (New-Item -ItemType Directory -Path (Join-Path $hostRoot 'build')).FullName
    $scripts = (New-Item -ItemType Directory -Path (Join-Path $hostRoot 'scripts')).FullName
    $clientRoot = Join-Path $scratch.FullName 'client'
    $docs = (New-Item -ItemType Directory -Path (Join-Path $scratch.FullName 'out')).FullName
    $files = [ordered]@{}
    foreach ($name in 'BaroHub.Core.dll','BaroHub.GameIntegration.dll','BaroHub.LiveServer.dll','BaroHub.Client.dll') {
        Copy-Item -LiteralPath (Join-Path $compiled $name) -Destination $build
        $files[$name] = (Get-FileHash -LiteralPath (Join-Path $build $name)).Hash
    }
    foreach ($name in 'Start-BaroHubHost.ps1','BaroHub.Server.psm1','Enable-BaroHubLan.ps1') {
        Copy-Item -LiteralPath (Join-Path $PSScriptRoot $name) -Destination $scripts
    }
    Copy-Item -LiteralPath (Join-Path $repo 'barohub.settings.json') -Destination $hostRoot
    Copy-Item -LiteralPath (Join-Path $repo 'docs/hosting.md') -Destination (Join-Path $hostRoot 'README.md')
    $commit = git -C $repo rev-parse HEAD
    if ($LASTEXITCODE -ne 0) { throw 'Could not identify the source commit.' }
    $changes = @(git -C $repo status --porcelain)
    if ($LASTEXITCODE -ne 0) { throw 'Could not verify source state.' }
    $manifest = [ordered]@{
        Version=$Version; SourceCommit=$commit; UncommittedSource=($changes.Count -gt 0)
        Barotrauma='1.15.38.1'; HomeAndHarbor='1.29.3.1'; Platform='Windows'; Files=$files
    }
    $manifest | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $hostRoot 'release.json') -Encoding utf8NoBOM
    Set-BaroHubMod $build $clientRoot -AutomaticHandoff -PackageVersion $Version
    [IO.File]::Delete((Join-Path $clientRoot 'config_player.xml'))
    [IO.Directory]::Delete((Join-Path $clientRoot 'Saves'))
    Copy-Item -LiteralPath (Join-Path $repo 'docs/hosting.md') -Destination (Join-Path $clientRoot 'README.md')
    Copy-Item -LiteralPath (Join-Path $hostRoot 'release.json') -Destination $clientRoot
    [IO.Compression.ZipFile]::CreateFromDirectory($hostRoot, (Join-Path $docs "BaroHub-$Version-windows-host.zip"))
    [IO.Compression.ZipFile]::CreateFromDirectory($clientRoot, (Join-Path $docs "BaroHub-$Version-steam-localmods.zip"))
    Get-ChildItem -LiteralPath $docs -Filter '*.zip' | Sort-Object Name | ForEach-Object {
        "$((Get-FileHash -LiteralPath $_.FullName).Hash)  $($_.Name)"
    } | Set-Content -LiteralPath (Join-Path $docs 'SHA256SUMS.txt') -Encoding utf8NoBOM
    Move-Item -LiteralPath $docs -Destination $destination
    Get-ChildItem -LiteralPath $destination
} finally { $scratch.Delete($true) }
