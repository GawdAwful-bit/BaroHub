[CmdletBinding(DefaultParameterSetName = 'Staged')]
param(
    [Parameter(Mandatory, ParameterSetName = 'Staged')] [string] $PlaytestRun,
    [Parameter(Mandatory, ParameterSetName = 'Bundle')] [string] $BarotraumaDir,
    [Parameter(ParameterSetName = 'Bundle')] [switch] $PrepareOnly
)
$ErrorActionPreference = 'Stop'
$client = if ($PlaytestRun) { Join-Path (Resolve-Path -LiteralPath $PlaytestRun).Path 'client' }
          else { Join-Path $PSScriptRoot 'client' }
if (Get-Process -Name Barotrauma -ErrorAction SilentlyContinue) {
    throw 'Close the current Barotrauma client before starting the staged playtest client.'
}
if ($BarotraumaDir) {
    Import-Module (Join-Path $PSScriptRoot 'BaroHub.Server.psm1') -Force
    $game = (Resolve-Path -LiteralPath $BarotraumaDir).Path
    Assert-BaroHubBuild $game
    Copy-BaroHubGameFiles $game $client
    Set-BaroHubMod (Join-Path $PSScriptRoot 'build') $client -AutomaticHandoff
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'barohub.client.json') -Destination $client
    if ($PrepareOnly) { return }
}
$options = Join-Path $client 'barohub.client.json'
if (!(Test-Path -LiteralPath $options)) { throw "The playtest has no staged client settings at $options." }
$start = [Diagnostics.ProcessStartInfo]::new((Join-Path $client 'Barotrauma.exe'))
$start.WorkingDirectory = $client
$start.UseShellExecute = $false
$start.Environment['BAROHUB_CLIENT_OPTIONS'] = $options
$start.ArgumentList.Add('-skipintro')
$stdout = [IO.FileStream]::new((Join-Path $client 'stdout.log'), 'Create', 'Write', 'Read', 1)
$stderr = [IO.FileStream]::new((Join-Path $client 'stderr.log'), 'Create', 'Write', 'Read', 1)
$start.RedirectStandardOutput = $true
$start.RedirectStandardError = $true
try {
    $process = [Diagnostics.Process]::Start($start)
    $stdoutCopy = $process.StandardOutput.BaseStream.CopyToAsync($stdout)
    $stderrCopy = $process.StandardError.BaseStream.CopyToAsync($stderr)
    $process.WaitForExit()
    $stdoutCopy.GetAwaiter().GetResult()
    $stderrCopy.GetAwaiter().GetResult()
    exit $process.ExitCode
} finally {
    $stdout.Dispose()
    $stderr.Dispose()
}
