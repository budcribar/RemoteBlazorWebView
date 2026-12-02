param(
    [ValidateRange(1, 10)]
    [int] $Rounds = 3,
    [string] $RuntimeIdentifier = "win-arm64"
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent $PSScriptRoot
Push-Location $repoRoot
try {
    $localCargoHome = Join-Path $repoRoot ".toolchains\cargo"
    if (Test-Path (Join-Path $localCargoHome "bin\cargo.exe")) {
        $env:CARGO_HOME = $localCargoHome
        $env:RUSTUP_HOME = Join-Path $repoRoot ".toolchains\rustup"
        $env:Path = (Join-Path $localCargoHome "bin") + [IO.Path]::PathSeparator + $env:Path
    }

    cargo build --manifest-path rust\remote-webview-server\Cargo.toml --release
    if ($LASTEXITCODE -ne 0) { throw "Rust server build failed with exit code $LASTEXITCODE." }

    dotnet publish src\Benchmarks\ServerHost\ServerHost.csproj -c NoAuthorization -r $RuntimeIdentifier -p:PublishAot=true -p:SelfContained=true -o artifacts\aot-benchmark-server
    if ($LASTEXITCODE -ne 0) { throw ".NET Native AOT server build failed with exit code $LASTEXITCODE." }

    dotnet build src\Benchmarks\RustCompare\RustCompare.csproj -c NoAuthorization
    if ($LASTEXITCODE -ne 0) { throw "Benchmark client build failed with exit code $LASTEXITCODE." }

    $driver = Join-Path $repoRoot "src\Benchmarks\RustCompare\bin\NoAuthorization\net11.0\RustCompare.dll"
    $aotServer = Join-Path $repoRoot "artifacts\aot-benchmark-server\ServerHost.exe"
    $rustServer = Join-Path $repoRoot "rust\remote-webview-server\target\release\remote-webview-server.exe"
    $runs = [System.Collections.Generic.List[object]]::new()

    for ($round = 1; $round -le $Rounds; $round++) {
        $order = if (($round % 2) -eq 1) { @("rust", "aot") } else { @("aot", "rust") }
        foreach ($kind in $order) {
            $serverPath = if ($kind -eq "aot") { $aotServer } else { $rustServer }
            $output = & dotnet $driver $kind $serverPath 2>&1
            if ($LASTEXITCODE -ne 0) {
                throw "$kind benchmark failed in round ${round}:`n$($output -join [Environment]::NewLine)"
            }
            $jsonLine = $output | Where-Object { $_ -match '^\{' } | Select-Object -Last 1
            if (-not $jsonLine) { throw "$kind benchmark did not produce a JSON result." }
            $runs.Add([pscustomobject]@{ round = $round; server = $kind; result = ($jsonLine | ConvertFrom-Json) })
        }
    }

    $scenarioNames = $runs[0].result.scenarios | ForEach-Object name
    $summary = foreach ($name in $scenarioNames) {
        $rustValues = @($runs | Where-Object server -eq "rust" | ForEach-Object { ($_.result.scenarios | Where-Object name -eq $name).medianElapsedMs } | Sort-Object)
        $aotValues = @($runs | Where-Object server -eq "aot" | ForEach-Object { ($_.result.scenarios | Where-Object name -eq $name).medianElapsedMs } | Sort-Object)
        $rustMedian = $rustValues[[int][Math]::Floor($rustValues.Count / 2)]
        $aotMedian = $aotValues[[int][Math]::Floor($aotValues.Count / 2)]
        [pscustomobject]@{
            scenario = $name
            rustMedianMs = $rustMedian
            dotnetAotMedianMs = $aotMedian
            dotnetAotOverRust = [Math]::Round($aotMedian / $rustMedian, 2)
        }
    }

    $processor = (Get-CimInstance Win32_Processor | Select-Object -First 1 -ExpandProperty Name)
    $os = Get-CimInstance Win32_OperatingSystem
    $commit = (git rev-parse HEAD).Trim()
    $report = [pscustomobject]@{
        capturedAt = [DateTimeOffset]::Now.ToString("o")
        commit = $commit
        runtimeIdentifier = $RuntimeIdentifier
        processor = $processor
        os = $os.Caption
        osVersion = $os.Version
        rounds = $Rounds
        summary = @($summary)
        runs = @($runs)
    }
    $outputDirectory = Join-Path $repoRoot "artifacts\benchmarks"
    New-Item -ItemType Directory -Force -Path $outputDirectory | Out-Null
    $reportPath = Join-Path $outputDirectory "rust-vs-aot.json"
    $report | ConvertTo-Json -Depth 20 | Set-Content -LiteralPath $reportPath -Encoding utf8
    $summary | Format-Table -AutoSize
    Write-Output "Saved benchmark report to $reportPath"
}
finally {
    Pop-Location
}
