#requires -Version 7.4
# For trusted full Windows ZIPs produced by this repository only.
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $Archive,
    [string] $ResultsDirectory = (Join-Path $PSScriptRoot '..\TestResults\Interactive')
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if (-not $IsWindows -or -not [Environment]::Is64BitProcess) { throw 'Use x64 PowerShell on Windows.' }
$dotnet = (Get-Command dotnet -CommandType Application | Select-Object -First 1).Source
$sdk = & $dotnet --list-sdks | ForEach-Object {
    if ($_ -match '^(1[01]\.\d+\.\d+) \[(.+)\]$') {
        [pscustomobject]@{ Version = [version]$Matches[1]; Path = Join-Path $Matches[2] $Matches[1] }
    }
} | Sort-Object Version -Descending | Select-Object -First 1
if (-not $sdk) { throw 'A .NET 10 or 11 SDK is required to compile the package checks.' }

$results = [IO.Directory]::CreateDirectory($ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($ResultsDirectory)).FullName
$rows = [Collections.Generic.List[object]]::new()
$issues = [Collections.Generic.List[string]]::new()
$workbench = @('I', 9), @('T', 22), @('C', 10), @('D', 19), @('S', 13) | ForEach-Object {
    $prefix, $count = $_
    foreach ($n in 1..$count) { '{0}{1:D2}' -f $prefix, $n }
}
$windows = 'W01', 'W02', 'W03', 'W04'

function Invoke-HostChecks([string] $Worker, [string[]] $ExpectedIds, [int] $TimeoutSeconds) {
    $start = [Diagnostics.ProcessStartInfo]::new($dotnet)
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.WorkingDirectory = $bin
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $start.StandardOutputEncoding = [Text.Encoding]::UTF8
    $start.StandardErrorEncoding = [Text.Encoding]::UTF8
    $start.Environment['PSModulePath'] = Join-Path $bin 'runtimes\win\lib\net10.0\Modules'
    $start.Environment['PSModuleAnalysisCachePath'] = Join-Path $temp.FullName 'module-cache'
    $start.Environment['POWERSHELL_TELEMETRY_OPTOUT'] = '1'
    foreach ($arg in 'exec','--runtimeconfig','Iseberg.runtimeconfig.json','--depsfile','Iseberg.deps.json','IsebergCases.dll') {
        $start.ArgumentList.Add($arg)
    }
    if ($Worker -ne 'Workbench') { $start.ArgumentList.Add($Worker) }

    $seen = [Collections.Generic.HashSet[string]]::new()
    Write-Host "Starting $Worker with $($ExpectedIds.Count) checks"
    $process = [Diagnostics.Process]::Start($start)
    try {
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        if (-not $process.WaitForExit($TimeoutSeconds * 1000)) {
            $process.Kill($true)
            if (-not $process.WaitForExit(5000)) { throw "Could not stop test worker $Worker." }
            $issues.Add("$Worker exceeded its deadline of $TimeoutSeconds seconds.")
        }
        $diagnostic = $stderr.GetAwaiter().GetResult()
        if ($diagnostic) { Write-Host $diagnostic.Trim() }
        if ($process.ExitCode -ne 0) { $issues.Add("$Worker exited with code $($process.ExitCode).") }
        foreach ($line in $stdout.GetAwaiter().GetResult() -split '\r?\n') {
            if (-not $line.StartsWith('CASE ')) { continue }
            $row = $line.Substring(5) | ConvertFrom-Json
            if ($row.id -cnotin $ExpectedIds -or -not $seen.Add($row.id)) {
                $issues.Add("$Worker reported an unexpected or duplicate check ID $($row.id).")
                continue
            }
            $rows.Add($row)
            Write-Host ('{0} {1,-5} {2}' -f $row.id, $row.status, $row.name)
            if ($row.status -cne 'PASS') { $issues.Add("$($row.id) $($row.name) - $($row.evidence)") }
        }
        foreach ($id in $ExpectedIds) {
            if ($seen.Contains($id)) { continue }
            $reason = "$Worker did not report $id. Exit code $($process.ExitCode)."
            $issues.Add($reason)
            $rows.Add([pscustomobject]@{
                id = $id; group = $Worker; name = 'Missing result'; status = 'ERROR'; evidence = $reason
            })
        }
    }
    finally { $process.Dispose() }
}

$temp = [IO.Directory]::CreateTempSubdirectory('Iseberg host checks ')
try {
    $bin = Join-Path $temp.FullName 'app'
    [IO.Compression.ZipFile]::ExtractToDirectory((Get-Item -LiteralPath $Archive).FullName, $bin)
    # Reference the exact shipping assemblies. A response file avoids Windows command-line limits.
    $compiler = Join-Path $sdk.Path 'Roslyn\bincore\csc.dll'
    $response = Join-Path $temp.FullName 'compiler.rsp'
    $referenceFiles = @(Get-ChildItem -LiteralPath (Join-Path $bin 'ref') -Filter '*.dll')
    $referenceFiles += Get-ChildItem -LiteralPath $bin -Filter '*.dll' |
        Where-Object Name -Match '^(Avalonia|Iseberg|System\.Management\.Automation|Microsoft\.PowerShell\.Security)'
    $sourceFiles = Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot 'InteractiveChecks') -Filter '*.cs'
    @(
        '/nologo /langversion:latest /nullable:enable /target:exe /nostdlib+'
        '/out:"{0}"' -f (Join-Path $bin 'IsebergCases.dll')
        foreach ($file in $referenceFiles) { '/reference:"{0}"' -f $file.FullName }
        foreach ($file in $sourceFiles) { '"{0}"' -f $file.FullName }
    ) | Set-Content -LiteralPath $response -Encoding utf8BOM
    & $dotnet $compiler /noconfig "@$response"
    if ($LASTEXITCODE -ne 0) { throw "Compatibility suite compilation failed with exit code $LASTEXITCODE." }

    Invoke-HostChecks -Worker 'Workbench' -ExpectedIds $workbench -TimeoutSeconds 230
    foreach ($id in $windows) { Invoke-HostChecks -Worker $id -ExpectedIds @($id) -TimeoutSeconds 50 }
}
catch {
    $issues.Add($_.Exception.Message)
    throw
}
finally {
    # Only the returned, newly created scratch directory is removed. Keep failure diagnostics.
    $temp.Delete($true)
    if ($rows.Count) { $rows | Export-Csv -LiteralPath (Join-Path $results 'Compatibility.csv') -Encoding utf8BOM }
    Set-Content -LiteralPath (Join-Path $results 'Failures.txt') -Value $issues
}
if ($issues.Count) { throw ("Interactive compatibility check failed." + [Environment]::NewLine + ($issues -join [Environment]::NewLine)) }
Write-Host "Passed $($rows.Count) interactive compatibility checks against $([IO.Path]::GetFileName($Archive))."
