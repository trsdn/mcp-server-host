#requires -Version 7.0
$ErrorActionPreference = 'Stop'
$instance = [guid]::NewGuid().ToString('N')
$clients = @{
    Managed = (Resolve-Path "$PSScriptRoot\..\src\HostMcp.CLI\bin\Release\net9.0-windows\publish\hostmcp.exe").Path
    Native = (Resolve-Path "$PSScriptRoot\..\src\HostMcp.CLI.Native\bin\Release\net9.0-windows\win-x64\publish\hostmcp-fast.exe").Path
}
$config = Join-Path (Split-Path $clients.Native) "measure-$instance.txt"
$steps = @'
[
  {"tool":"set_text","session":"A","row":8,"column":21,"text":"HELLO"},
  {"tool":"get_text","session":"A","row":8,"column":21,"length":5},
  {"tool":"set_cursor","session":"A","row":8,"column":21},
  {"tool":"get_cursor","session":"A"},
  {"tool":"search_text","session":"A","text":"HELLO"}
]
'@

function Invoke-Client([string] $exe, [string] $arguments, [string] $payload = '') {
    $start = [Diagnostics.ProcessStartInfo]::new($exe, $arguments)
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardInput = $start.RedirectStandardOutput = $start.RedirectStandardError = $true
    $start.Environment['HOSTMCP_SESSION_MANAGER_INSTANCE'] = $instance
    $start.Environment['HOSTMCP_PROVIDER'] = 'fake'
    $start.Environment['HOSTMCP_DECISIONS'] = 'off'
    $start.Environment['HOSTMCP_FAST_CONFIG'] = $config
    $timer = [Diagnostics.Stopwatch]::StartNew()
    $process = [Diagnostics.Process]::Start($start)
    try {
        $out = $process.StandardOutput.ReadToEndAsync()
        $err = $process.StandardError.ReadToEndAsync()
        $process.StandardInput.Write($payload)
        $process.StandardInput.Close()
        if (!$process.WaitForExit(30000)) { throw "Timed out: $exe $arguments" }
        $timer.Stop()
        if ($process.ExitCode -ne 0 -or $err.Result) { throw "$exe $arguments failed: $($err.Result)$($out.Result)" }
        [pscustomobject]@{ Ms = $timer.Elapsed.TotalMilliseconds; Stdout = $out.Result }
    }
    finally {
        $process.Dispose()
    }
}

try {
    # A fallback must fail rather than silently timing another managed process.
    Set-Content -LiteralPath $config -Value "$config.missing.exe" -Encoding utf8NoBOM
    $null = Invoke-Client $clients.Managed 'connect A --provider fake --persistent'
    $times = @{ Managed = @(); Native = @() }
    for ($round = 0; $round -le 24; $round++) {
        $order = if ($round % 2) { 'Native', 'Managed' } else { 'Managed', 'Native' }
        $first = $null
        foreach ($name in $order) {
            $run = Invoke-Client $clients[$name] 'batch --input - --provider fake --persistent --json' $steps
            $result = $run.Stdout | ConvertFrom-Json
            if (!$result.success -or $result.steps_executed -ne 5) { throw "Invalid $name batch: $($run.Stdout)" }
            if ($first -and !$first.Equals($run.Stdout, [StringComparison]::Ordinal)) { throw "Output mismatch in round $round" }
            $first = $run.Stdout
            if ($round) { $times[$name] += $run.Ms }
        }
    }
    foreach ($name in 'Managed', 'Native') {
        $sorted = $times[$name] | Sort-Object
        '{0}: 24 matching pairs; median {1:F1} ms; p95 {2:F1} ms' -f $name, (($sorted[11] + $sorted[12]) / 2), $sorted[22]
    }
}
finally {
    Remove-Item -LiteralPath $config -ErrorAction SilentlyContinue
    (Invoke-Client $clients.Managed 'daemon --stop --provider fake').Stdout.Trim()
}
