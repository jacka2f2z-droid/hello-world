# Candidate comparison: same synthetic fixture and hybrid collector, optional notice-event channel.
# Local preparation only; publication and another cloud run require separate authorization.
# PowerShell 7+ on Windows x64. No network or global input capture.
[CmdletBinding()]
param(
    [string]$BundleDirectory = (Join-Path $PSScriptRoot 'artifacts/windows-x64'),
    [Parameter(Mandatory=$true)][string]$OutputDirectory,
    [ValidateRange(30,120)][int]$SecondsPerMode = 35,
    [ValidateSet('baseline','notice_events')][string[]]$Configurations = @('baseline','notice_events')
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if ($PSVersionTable.PSVersion.Major -lt 7) { throw 'PowerShell 7 or newer is required.' }
if (-not $IsWindows) { throw 'Windows only. Nothing was launched.' }
if (-not [Environment]::Is64BitOperatingSystem) { throw 'The supplied package targets Windows x64.' }
if ($Configurations.Count -ne @($Configurations | Select-Object -Unique).Count) { throw 'Duplicate configurations are refused.' }
if (-not [IO.Path]::IsPathFullyQualified($OutputDirectory)) { throw 'OutputDirectory must be an absolute local path.' }
$bundle = [IO.Path]::GetFullPath($BundleDirectory)
$output = [IO.Path]::GetFullPath($OutputDirectory)
if ($bundle.StartsWith('\\') -or $output.StartsWith('\\')) { throw 'UNC paths are refused.' }
if (Test-Path -LiteralPath $output) { throw 'OutputDirectory must not already exist.' }
$manifestPath = Join-Path $bundle 'bundle-manifest.json'
$manifest = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json
if ($manifest.schema_version -ne 1 -or $manifest.target -ne 'win-x64') { throw 'Unexpected bundle manifest.' }
$bundlePrefix = $bundle.TrimEnd([char[]]'\/') + [IO.Path]::DirectorySeparatorChar
$seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
foreach ($entry in $manifest.files) {
    if ([IO.Path]::IsPathRooted($entry.path) -or $entry.path.Split([char[]]'\/') -contains '..') { throw 'Invalid manifest path.' }
    $file = [IO.Path]::GetFullPath((Join-Path $bundle $entry.path))
    if (-not $file.StartsWith($bundlePrefix, [StringComparison]::OrdinalIgnoreCase)) { throw 'Manifest escaped bundle.' }
    if (-not $seen.Add($file)) { throw 'Duplicate manifest entry.' }
    if (-not (Test-Path -LiteralPath $file -PathType Leaf)) { throw ('Missing bundle file: ' + $entry.path) }
    if ((Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash -ne $entry.sha256) { throw ('Bundle hash mismatch: ' + $entry.path) }
}
$fixture = Join-Path $bundle 'Amber.SyntheticDesk.exe'
$collector = Join-Path $bundle 'Amber.Collector.exe'
foreach ($required in @($fixture,$collector,(Join-Path $bundle 'Amber.SyntheticDesk.dll'),(Join-Path $bundle 'Amber.Collector.dll'))) {
    if (-not $seen.Contains($required)) { throw 'Executable or assembly missing from manifest.' }
}
# This is an integrity check, not a signed trust chain or a hostile-code sandbox.
$fixtureHash = (Get-FileHash -LiteralPath $fixture -Algorithm SHA256).Hash
New-Item -ItemType Directory -Path $output | Out-Null
$rows = [Collections.Generic.List[object]]::new()
$failed = $false
foreach ($configuration in $Configurations) {
    $runDirectory = Join-Path $output $configuration
    $started = [DateTimeOffset]::UtcNow
    $launch = [Diagnostics.ProcessStartInfo]::new($collector)
    $launch.UseShellExecute = $false
    $launch.WorkingDirectory = $bundle
    foreach ($arg in @('--fixture-path',$fixture,'--expected-sha256',$fixtureHash,'--output',$runDirectory,'--seconds',"$SecondsPerMode",'--mode','hybrid','--auto')) {
        $launch.ArgumentList.Add($arg)
    }
    if ($configuration -eq 'notice_events') { $launch.ArgumentList.Add('--notice-events') }
    $process = $null
    $timedOut = $false
    $exitCode = $null
    $failure = $null
    try {
        $process = [Diagnostics.Process]::Start($launch)
        # External bound remains independent of Collector's log lock / UIA worker.
        # No redirected streams: an unread pipe cannot deadlock this launcher.
        if (-not $process.WaitForExit(($SecondsPerMode + 25) * 1000)) {
            $timedOut = $true
            $process.Kill($true)
            if (-not $process.WaitForExit(5000)) { throw 'Owned process tree did not exit after kill.' }
        }
        $exitCode = $process.ExitCode
    } catch {
        $failure = $_.Exception.GetType().FullName + ': ' + $_.Exception.Message
    } finally {
        if ($null -ne $process) {
            try { if (-not $process.HasExited) { $process.Kill($true); [void]$process.WaitForExit(5000) } } catch { $failure = 'Owned process cleanup failed: ' + $_.Exception.Message }
            $process.Dispose()
        }
    }
    $ok = (-not $timedOut -and $exitCode -eq 0 -and $null -eq $failure)
    if (-not $ok) { $failed = $true }
    $rows.Add([pscustomobject]@{
        configuration=$configuration; mode='hybrid'; notice_events=($configuration -eq 'notice_events'); run_directory=$configuration; started_utc=$started.ToString('O'); ended_utc=[DateTimeOffset]::UtcNow.ToString('O');
            process_exit_code=$exitCode; external_timeout=$timedOut; launcher_failure=$failure;
        process_run_completed=$ok; descendant_cleanup_verified=$false; business_success_established=$false
    })
    # WaitForExit confirms only the parent. Any failed run stops this matrix;
    # never start another fixture after an unverified timeout/cleanup.
    if (-not $ok) { break }
}
[pscustomobject]@{
    schema_version=1; source='synthetic_short_state_comparison_launcher'; requested_seconds_per_configuration=$SecondsPerMode; order_policy='fixed_baseline_then_notice_events_descriptive_only';
    scope='newly_launched_synthetic_fixture_only'; runs=$rows.ToArray();
    windows_runtime_validation='See actual per-run evidence; this launcher source alone is not validation.';
    business_success_established=$false
} | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $output 'matrix-summary.json') -Encoding utf8NoBOM
if ($failed) { exit 1 }
exit 0
