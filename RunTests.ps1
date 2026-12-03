
 param(
        [string] $Mode = 'Developer',
        [switch] $Build = $false,
        # Runs only part of the desktop and browser suite (a dotnet test --filter expression), for a quick check before the
        # full run, e.g. -Filter "FullyQualifiedName~SharedControl|Name=Test1Client". The quick suites still run in full.
        [string] $Filter = '',
        # Skips the desktop and tutorial Playwright tests (Category=Slow) and the tutorial publish.
        # Still builds NoAuthorization and runs Shop Identity, the relay suites, and FileSync headless tests.
        [switch] $Fast = $false,
        # Tests only: skips the clean, the script bundle and every publish, and uses what the last run built. For a rerun
        # after changing test code only. A change to the product (C#, the page script, the tutorial apps) needs a run without it.
        [switch] $NoBuild = $false,
		# Builds and runs rust/remote-webview-server instead of RemoteWebViewService.
		[switch] $Rust = $false
    )

# Big PASSED / FAILED banner at the end of every run. Every early "exit" in this script still runs the finally
# block below, so a failure anywhere shows FAILED; only reaching the very end shows PASSED.
function Show-RunTestsResult {
    param([bool] $Passed)
    $what = if ($Build) { 'BUILD' } elseif ($NoBuild) { 'TESTS (no build)' } else { 'BUILD + TESTS' }
    if ($Passed) {
        # Success: clear the build/test noise so the result is all that's on screen (failures keep the output to read).
        try { Clear-Host } catch { }
        $color = 'Green'
        $art = @(
            '  ######     ###     ######   ######  ########  ######  ',
            '  ##   ##   ## ##   ##       ##       ##        ##   ## ',
            '  ######   ##   ##   #####    #####   ######    ##   ## ',
            '  ##       #######       ##       ##  ##        ##   ## ',
            '  ##       ##   ##  ######   ######   ########  ######  ')
    } else {
        $color = 'Red'
        $art = @(
            '  #######    ###    ##  ##       ########  ######  ',
            '  ##        ## ##   ##  ##       ##        ##   ## ',
            '  #####    ##   ##  ##  ##       ######    ##   ## ',
            '  ##       #######  ##  ##       ##        ##   ## ',
            '  ##       ##   ##  ##  #######  ########  ######  ')
    }
    Write-Host ''
    $art | ForEach-Object { Write-Host $_ -ForegroundColor $color }
    Write-Host ''
    Write-Host ("  {0} {1}" -f $what, $(if ($Passed) { 'PASSED' } else { 'FAILED - scroll up for the first red error' })) -ForegroundColor $color
    Write-Host ''
}

function Invoke-RunTestsFast {
    $root = $PSScriptRoot
    Write-Host -ForegroundColor Cyan "Fast path: filter '$Filter'. Desktop and tutorial Playwright tests are Category=Slow and are not run."
    Push-Location $root
    try {
        if (-not $Rust) {
            & dotnet build src/RemoteWebViewService/RemoteWebViewService.csproj -c NoAuthorization -p:Platform=x64 -p:EnableWindowsTargeting=true -p:PackAsTool=false -p:GeneratePackageOnBuild=false
            if ($LASTEXITCODE -ne 0) { Write-Error "NoAuthorization build failed ($LASTEXITCODE)."; exit $LASTEXITCODE }
            $deps = Get-ChildItem -Path src/RemoteWebViewService/bin -Recurse -Filter RemoteWebViewService.deps.json |
                Where-Object { $_.FullName -match 'NoAuthorization' } |
                Select-Object -First 1
            if (-not $deps) { Write-Error "NoAuthorization deps file was not produced."; exit 1 }
            $depsText = Get-Content -Raw -LiteralPath $deps.FullName
            if ($depsText -match 'ShopIdentity' -or $depsText -match 'Sqlite' -or $depsText -match 'RemoteTicket') {
                Write-Error "NoAuthorization deps reference Shop Identity, SQLite, or RemoteTicket: $($deps.FullName)"
                exit 1
            }
        }
        $projects = @(
            'test/StaticContentCache.Tests/StaticContentCache.Tests.csproj',
            'test/StaticContentCache.ServiceTests/StaticContentCache.ServiceTests.csproj',
            'test/RemoteWebView.Lifecycle.Tests/RemoteWebView.Lifecycle.Tests.csproj',
            'test/RemoteWebView.RemoteTicket.Tests/RemoteWebView.RemoteTicket.Tests.csproj',
            'test/RemoteBlazorWebView.SourceGenerators.Tests/RemoteBlazorWebView.SourceGenerators.Tests.csproj',
            'test/RemoteBlazorWebView.RemoteComponents.Tests/RemoteBlazorWebView.RemoteComponents.Tests.csproj',
            'test/StaticContentCache.EndToEnd.Tests/StaticContentCache.EndToEnd.Tests.csproj',
            'test/FileSyncServer.Tests/FileSyncServer.Tests.csproj'
        )
        foreach ($project in $projects) {
            Write-Host -ForegroundColor Cyan "Fast testing $project"
            & dotnet test $project -c Release -p:Platform=x64 -p:EnableWindowsTargeting=true -p:PackAsTool=false -p:GeneratePackageOnBuild=false --filter $Filter
            if ($LASTEXITCODE -ne 0) { Write-Error "dotnet test failed for $project ($LASTEXITCODE)."; exit $LASTEXITCODE }
        }
    } finally {
        Pop-Location
    }
}

$script:RunTestsSucceeded = $false
try {

# .\RunTests.ps1  -Build:$true
# .\RunTests.ps1  -Mode Release

# Set the build env to use project references instead of packages
$env:EnvBuildMode = $Mode # Developer or Release
. (Join-Path $PSScriptRoot 'eng/NativeToolchain.ps1')

Write-Host -ForegroundColor GREEN ("Build:",$Build)
Write-Host -ForegroundColor GREEN ("NoBuild:",$NoBuild)

if ($Build -and $NoBuild) {
    Write-Error "-Build (build only) and -NoBuild (tests only) cannot be used together."
    exit 1
}
if ($Fast -and $Build) {
    Write-Error "-Fast runs tests. It cannot be combined with -Build."
    exit 1
}
if ($Rust) {
    $env:Rust = 'true'
    $env:DOTNET_SYSTEM_NET_HTTP_SOCKETSHTTPHANDLER_HTTP2UNENCRYPTEDSUPPORT = '1'
    $localCargoHome = Join-Path $PSScriptRoot '.toolchains/cargo'
    if (Test-Path (Join-Path $localCargoHome 'bin/cargo.exe')) {
        $env:CARGO_HOME = $localCargoHome
        $env:RUSTUP_HOME = Join-Path $PSScriptRoot '.toolchains/rustup'
        $env:Path = (Join-Path $localCargoHome 'bin') + [IO.Path]::PathSeparator + $env:Path
    }
} else {
    Remove-Item Env:Rust -ErrorAction SilentlyContinue
}
if ($Fast) {
    if ($Filter) { $Filter = "($Filter)&Category!=Slow" } else { $Filter = 'Category!=Slow' }
    if ($Rust) {
        $rustProcess = Get-Process -Name 'remote-webview-server' -ErrorAction SilentlyContinue
        if ($rustProcess) {
            Write-Host -ForegroundColor YELLOW "Stopping remote-webview-server"
            Stop-Process -Name 'remote-webview-server' -Force
        }
        Push-Location $PSScriptRoot
        try {
            & cargo build --manifest-path rust/remote-webview-server/Cargo.toml --release
            if ($LASTEXITCODE -ne 0) { Write-Error "Rust relay build failed ($LASTEXITCODE)."; exit $LASTEXITCODE }
        } finally { Pop-Location }
    }
    Invoke-RunTestsFast
    $script:RunTestsSucceeded = $true
    return
}
Write-Host -ForegroundColor GREEN ("Rust:",$Rust)
Write-Host -ForegroundColor GREEN ("EnvBuildMode:",$env:EnvBuildMode)

# Check if the server processes are running
foreach ($serverProc in @('RemoteWebViewService', 'remote-webview-server')) {
    $process = Get-Process -Name $serverProc -ErrorAction SilentlyContinue
    if ($process) {
        Write-Host -ForegroundColor YELLOW "Stopping $serverProc"
        Stop-Process -Name $serverProc -Force
    } else {
        Write-Host -ForegroundColor GREEN "$serverProc is not running"
    }
}

# Check if visual studio is running. It will prevent remote.blazor.desktop.js from building in production mode
$process = Get-Process -Name devenv -ErrorAction SilentlyContinue
if ($process) {
    Write-Host  -ForegroundColor RED "Cannot run tests with Visual Studio running"
    exit 1
}
# Check if the process is running
$process = Get-Process -Name Client -ErrorAction SilentlyContinue

if ($process) {
    Write-Host  -ForegroundColor YELLOW "Stopping Client"
    Stop-Process -Name Client -Force
} else {
    Write-Host -ForegroundColor GREEN "Client is not running"
}

# Node 22.3.0 via nvm-windows, the manager documented in src/RemoteWebView.Blazor.JS/Build.md.
# An existing nvm.exe is kept. A missing one is the official 1.2.2 no-install zip
# (https://github.com/coreybutler/nvm-windows/releases/download/1.2.2/nvm-noinstall.zip),
# checked against that release's SHA-256. settings.txt matches install.cmd.
# The symlink stays under LocalAppData so an existing Program Files Node.js install is left alone.
$script:RunTestsNodeVersion = '22.3.0'
$script:RunTestsNvmVersion = '1.2.2'
$script:RunTestsNvmZipSha256 = '74232EA51C060ECD44ECF2CEBEE314ED9E3F6DA56E1F9484D8D46C4E8BB6AE0E'

function Get-RunTestsNodeVersion {
    $node = Get-Command node -ErrorAction SilentlyContinue
    if (-not $node) { return $null }
    return (& node -v 2>$null)
}

function Get-RunTestsNvmExecutable {
    $candidates = @()
    $command = Get-Command nvm -ErrorAction SilentlyContinue
    if ($command -and $command.Source) { $candidates += $command.Source }
    $directories = @()
    if ($env:NVM_HOME) { $directories += $env:NVM_HOME }
    foreach ($root in @($env:ProgramFiles, ${env:ProgramFiles(x86)}, $env:APPDATA, $env:LOCALAPPDATA)) {
        if ($root) { $directories += (Join-Path $root 'nvm') }
    }
    foreach ($directory in $directories) {
        $candidates += (Join-Path $directory 'nvm.exe')
    }
    foreach ($candidate in $candidates) {
        if ($candidate -and (Test-Path -LiteralPath $candidate)) {
            return (Resolve-Path -LiteralPath $candidate).Path
        }
    }
    return $null
}

function Get-RunTestsNvmSymlink {
    param([string] $NvmExecutable)
    if ($env:NVM_SYMLINK) { return $env:NVM_SYMLINK }
    $settings = Join-Path (Split-Path -Parent $NvmExecutable) 'settings.txt'
    if (Test-Path -LiteralPath $settings) {
        foreach ($line in Get-Content -LiteralPath $settings) {
            if ($line -match '^\s*path:\s*(.+)\s*$') { return $Matches[1].Trim() }
        }
    }
    return $null
}

function Update-RunTestsSessionPath {
    param([string[]] $Prepend)
    $combined = New-Object System.Collections.Generic.List[string]
    foreach ($entry in @($Prepend)) {
        if ($entry -and -not $combined.Contains($entry)) { $combined.Add($entry) }
    }
    foreach ($scope in @('User', 'Machine')) {
        $value = [Environment]::GetEnvironmentVariable('Path', $scope)
        if (-not $value) { continue }
        foreach ($entry in ($value -split ';')) {
            if ($entry -and -not $combined.Contains($entry)) { $combined.Add($entry) }
        }
    }
    $env:Path = ($combined -join ';')
}

function Add-RunTestsUserPathEntry {
    param([string] $Entry)
    if (-not $Entry) { return }
    $userPath = [Environment]::GetEnvironmentVariable('Path', 'User')
    $items = @()
    if ($userPath) { $items = @($userPath -split ';' | Where-Object { $_ }) }
    if ($items -contains $Entry) { return }
    $updated = ((@($items) + $Entry) -join ';')
    [Environment]::SetEnvironmentVariable('Path', $updated, 'User')
}

function Assert-RunTestsNvmPackage {
    param([string] $Path)
    $hash = (Get-FileHash -Algorithm SHA256 -Path $Path).Hash
    if ($hash -ne $script:RunTestsNvmZipSha256) {
        throw "checksum mismatch for nvm-noinstall.zip (expected SHA-256 $($script:RunTestsNvmZipSha256), got $hash)."
    }
}

function Install-RunTestsNvmIfMissing {
    $existing = Get-RunTestsNvmExecutable
    if ($existing) {
        Write-Host "Using existing nvm: $existing"
        $nvmHome = Split-Path -Parent $existing
        if (-not $env:NVM_HOME) { $env:NVM_HOME = $nvmHome }
        $symlink = Get-RunTestsNvmSymlink -NvmExecutable $existing
        Update-RunTestsSessionPath -Prepend @($nvmHome, $symlink)
        return $existing
    }

    if ($env:NVM_HOME) {
        Write-Error "nvm bootstrap failed: NVM_HOME is '$env:NVM_HOME' but nvm.exe is not there. Existing nvm settings were not replaced."
        exit 1
    }

    $nvmHome = Join-Path $env:LOCALAPPDATA 'nvm'
    $symlink = Join-Path $env:LOCALAPPDATA 'nvm-windows-nodejs'
    if (Test-Path -LiteralPath $nvmHome) {
        Write-Error "nvm bootstrap failed: '$nvmHome' already exists and does not contain nvm.exe. It was not overwritten."
        exit 1
    }
    if (Test-Path -LiteralPath $symlink) {
        Write-Error "nvm bootstrap failed: symlink path '$symlink' already exists. It was not overwritten."
        exit 1
    }

    $zip = Join-Path $env:TEMP ("nvm-noinstall-{0}.zip" -f $script:RunTestsNvmVersion)
    $url = "https://github.com/coreybutler/nvm-windows/releases/download/$($script:RunTestsNvmVersion)/nvm-noinstall.zip"
    try {
        [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
        Invoke-WebRequest -Uri $url -OutFile $zip -UseBasicParsing
        Assert-RunTestsNvmPackage -Path $zip
    } catch {
        Write-Error "nvm bootstrap failed downloading ${url}: $($_.Exception.Message)"
        exit 1
    }

    New-Item -ItemType Directory -Path $nvmHome | Out-Null
    try {
        Expand-Archive -LiteralPath $zip -DestinationPath $nvmHome -Force
    } catch {
        Write-Error "nvm bootstrap failed extracting ${zip}: $($_.Exception.Message)"
        exit 1
    }

    $installed = Join-Path $nvmHome 'nvm.exe'
    if (-not (Test-Path -LiteralPath $installed)) {
        Write-Error "nvm bootstrap failed: nvm.exe was not in the official $($script:RunTestsNvmVersion) package after extraction."
        exit 1
    }

    $arch = '32'
    if ([Environment]::Is64BitOperatingSystem) { $arch = '64' }
    $settings = @(
        "root: $nvmHome",
        "path: $symlink",
        "arch: $arch",
        "proxy: none"
    )
    Set-Content -LiteralPath (Join-Path $nvmHome 'settings.txt') -Value $settings -Encoding ASCII

    [Environment]::SetEnvironmentVariable('NVM_HOME', $nvmHome, 'User')
    [Environment]::SetEnvironmentVariable('NVM_SYMLINK', $symlink, 'User')
    $env:NVM_HOME = $nvmHome
    $env:NVM_SYMLINK = $symlink
    Add-RunTestsUserPathEntry -Entry $nvmHome
    Add-RunTestsUserPathEntry -Entry $symlink
    Update-RunTestsSessionPath -Prepend @($nvmHome, $symlink)

    Write-Host "Installed nvm-windows $($script:RunTestsNvmVersion) at $nvmHome"
    return (Resolve-Path -LiteralPath $installed).Path
}

function Switch-RunTestsNodeVersion {
    $currentVersion = Get-RunTestsNodeVersion
    if ($currentVersion -eq "v$($script:RunTestsNodeVersion)") {
        Write-Output "Already using Node.js version $($script:RunTestsNodeVersion)"
        return
    }

    $nvm = Install-RunTestsNvmIfMissing
    $listed = (& $nvm list 2>&1 | Out-String)
    if ($listed -notmatch "(^|[^\d.])$([regex]::Escape($script:RunTestsNodeVersion))([^\d.]|$)") {
        & $nvm install $script:RunTestsNodeVersion
        if ($LASTEXITCODE -ne 0) {
            Write-Error "nvm install $($script:RunTestsNodeVersion) failed with exit code $LASTEXITCODE."
            exit 1
        }
    }

    & $nvm use $script:RunTestsNodeVersion
    if ($LASTEXITCODE -ne 0) {
        Write-Error "nvm use $($script:RunTestsNodeVersion) failed with exit code $LASTEXITCODE. nvm-windows recreates the Node.js symlink and may need an elevated session."
        exit 1
    }

    $symlink = Get-RunTestsNvmSymlink -NvmExecutable $nvm
    Update-RunTestsSessionPath -Prepend @((Split-Path -Parent $nvm), $symlink)
    $currentVersion = Get-RunTestsNodeVersion
    if ($currentVersion -ne "v$($script:RunTestsNodeVersion)") {
        Write-Error "Node.js is '$currentVersion' after nvm use $($script:RunTestsNodeVersion)."
        exit 1
    }
    Write-Output "Successfully switched to Node.js version $($script:RunTestsNodeVersion)"
}

function ConvertTo-RunTestsSdkVersion {
    param([string] $Text)
    if ($Text -notmatch '^(\d+)\.(\d+)\.(\d+)') { return $null }
    [pscustomobject]@{
        Major = [int]$Matches[1]
        Minor = [int]$Matches[2]
        Patch = [int]$Matches[3]
        Raw = $Matches[0]
    }
}

function Test-RunTestsSdkSatisfies {
    param([string] $Requested, [string] $Installed, [string] $RollForward)
    # A prerelease pin such as 11.0.100-rc.3.26522.148 is one SDK build.
    # Numeric roll-forward would treat every 11.0.100 build as that pin.
    if ($Requested -match '[-+]') { return $Installed -eq $Requested }
    $want = ConvertTo-RunTestsSdkVersion $Requested
    $have = ConvertTo-RunTestsSdkVersion $Installed
    if (-not $want -or -not $have) { return $false }
    $policy = if ($RollForward) { $RollForward } else { 'latestPatch' }
    if ($policy -eq 'disable') { return $have.Raw -eq $want.Raw }
    if ($have.Major -ne $want.Major) {
        return ($policy -in @('major', 'latestMajor') -and $have.Major -gt $want.Major)
    }
    if ($policy -in @('patch', 'latestPatch')) {
        $wantBand = [math]::Floor($want.Patch / 100)
        $haveBand = [math]::Floor($have.Patch / 100)
        return ($have.Minor -eq $want.Minor -and $haveBand -eq $wantBand -and $have.Patch -ge $want.Patch)
    }
    if ($policy -in @('feature', 'latestFeature')) {
        return ($have.Minor -eq $want.Minor -and $have.Patch -ge $want.Patch)
    }
    if ($have.Minor -gt $want.Minor) { return $true }
    if ($have.Minor -lt $want.Minor) { return $false }
    return $have.Patch -ge $want.Patch
}

function Get-RunTestsInstalledSdkVersions {
    $list = & dotnet --list-sdks 2>&1
    if ($LASTEXITCODE -ne 0) { return @() }
    $versions = @()
    foreach ($line in @($list)) {
        if ($line -match '^(\d+\.\d+\.\d+(?:[-+][0-9A-Za-z.-]+)?)') { $versions += $Matches[1] }
    }
    return $versions
}

function Install-RunTestsSdkIfMissing {
    $globalJson = Join-Path (Get-Location) 'global.json'
    if (-not (Test-Path -LiteralPath $globalJson)) {
        Write-Error "global.json was not found in $(Get-Location). The SDK pin was not changed."
        exit 1
    }
    $sdk = (Get-Content -Raw -LiteralPath $globalJson | ConvertFrom-Json).sdk
    $requested = [string]$sdk.version
    $rollForward = [string]$sdk.rollForward
    foreach ($installed in @(Get-RunTestsInstalledSdkVersions)) {
        if (Test-RunTestsSdkSatisfies -Requested $requested -Installed $installed -RollForward $rollForward) {
            Write-Host "Using installed .NET SDK $installed (global.json requests $requested, rollForward $rollForward)."
            return
        }
    }

    if (-not $env:LOCALAPPDATA) {
        Write-Error ".NET SDK $requested is not installed and LOCALAPPDATA is unset, so a user-local SDK cannot be bootstrapped."
        exit 1
    }
    $installDir = Join-Path $env:LOCALAPPDATA 'Microsoft\dotnet'
    $sdkMarker = Join-Path $installDir "sdk\$requested"
    if (-not (Test-Path -LiteralPath $sdkMarker)) {
        $installer = Join-Path $env:TEMP 'dotnet-install.ps1'
        $installerUrl = 'https://dot.net/v1/dotnet-install.ps1'
        try {
            [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
            Invoke-WebRequest -Uri $installerUrl -OutFile $installer -UseBasicParsing
        } catch {
            Write-Error "Could not download the official .NET install script from ${installerUrl}: $($_.Exception.Message)"
            exit 1
        }
        Write-Host "Installing .NET SDK $requested for this user under $installDir. Program Files is not changed."
        & $installer -Version $requested -InstallDir $installDir -NoPath
        if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $sdkMarker)) {
            Write-Error ".NET SDK $requested was not installed under $installDir. global.json was not changed. Install that SDK, then run this script again."
            exit 1
        }
    }

    $env:DOTNET_ROOT = $installDir
    Update-RunTestsSessionPath -Prepend @($installDir)
    $visible = $false
    foreach ($installed in @(Get-RunTestsInstalledSdkVersions)) {
        if (Test-RunTestsSdkSatisfies -Requested $requested -Installed $installed -RollForward $rollForward) { $visible = $true }
    }
    if (-not $visible) {
        Write-Error ".NET SDK $requested is on disk at $installDir but 'dotnet --list-sdks' still cannot use it."
        exit 1
    }
    Write-Host "Using user-local .NET SDK $requested."
}

function Invoke-RunTestsNative {
    $file = [string]$args[0]
    $rest = @()
    if ($args.Count -gt 1) { $rest = @($args[1..($args.Count - 1)]) }
    & $file @rest
    if ($LASTEXITCODE -ne 0) {
        Write-Host -ForegroundColor Red "$file $($rest -join ' ') failed with exit code $LASTEXITCODE."
        exit $LASTEXITCODE
    }
}

Switch-RunTestsNodeVersion
Install-RunTestsSdkIfMissing
if (-not $Rust) {
    Ensure-RunTestsAotPrerequisites
}

# Get the path of the script's directory
$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Definition

# Append the relative path to the script's directory
$relativePath = "src\RemoteWebView.Blazor.JS\protoc\bin"
$newPath = Join-Path -Path $scriptDir -ChildPath $relativePath

# Check if the newPath is already in the Path environment variable
$paths = [System.Environment]::GetEnvironmentVariable("Path", [System.EnvironmentVariableTarget]::User) -split ";"
$alreadyExists = $paths.Contains($newPath)

if (-not $alreadyExists) {
    # Add newPath to the Path environment variable
    $newPathVariable = [System.Environment]::GetEnvironmentVariable("Path", [System.EnvironmentVariableTarget]::User) + ";$newPath"
    [System.Environment]::SetEnvironmentVariable("Path", $newPathVariable, [System.EnvironmentVariableTarget]::User)
    Write-Host "Path added: $newPath"
} else {
    Write-Host "Path already exists: $newPath"
}


$currentDirectory = Get-Location

if ($NoBuild) {
    # Everything the desktop and browser tests start must already be there from an earlier run.
    $needed = @(
        'src\RemoteWebView.Blazor.JS\dist\remote.blazor.desktop.js',
        '..\RemoteBlazorWebViewTutorial\RemoteBlazorWebViewTutorial.WpfApp\bin\publish',
        '..\RemoteBlazorWebViewTutorial\RemoteBlazorWebViewTutorial.WinFormsApp\bin\publish',
        '..\RemoteBlazorWebViewTutorial\RemoteBlazorWebViewTutorial\bin\publish'
    )
    if ($Rust) {
        $rustBinary = if ($env:OS -eq 'Windows_NT') { 'remote-webview-server.exe' } else { 'remote-webview-server' }
        $needed += "rust/remote-webview-server/target/release/$rustBinary"
    } else {
        $needed += 'src\RemoteWebViewService\bin\publishNoAuth\RemoteWebViewService.exe'
    }
    $missing = @($needed | Where-Object { -not (Test-Path -LiteralPath $_) })
    if ($missing.Count -gt 0) {
        Write-Error ("-NoBuild needs the output of an earlier run, and these are missing: " + ($missing -join ', ') + ". Run without -NoBuild first.")
        exit 1
    }
    Write-Host -ForegroundColor Yellow "No build: testing what the last run built. Only changes to test code are picked up."
} else {

Write-Host -ForegroundColor GREEN "Clean artifacts"
# Missing output folders are not a failure. A later command that needs them still stops the script.
Get-ChildItem .\src\RemoteWebView.Blazor.JS -Include node_modules,dist -Recurse -ErrorAction SilentlyContinue | ForEach-Object { Remove-Item $_.FullName -Force -Recurse -ErrorAction SilentlyContinue }
Get-ChildItem .\src -Exclude RemoteWebView.Blazor.JS -Directory -ErrorAction SilentlyContinue | ForEach-Object { Get-ChildItem $_.FullName -Include bin,obj,publish,publishNoAuth,publishAuth,artifacts -Recurse -ErrorAction SilentlyContinue } | ForEach-Object { Remove-Item $_.FullName -Force -Recurse -ErrorAction SilentlyContinue }
Get-ChildItem .\test -Directory -ErrorAction SilentlyContinue | ForEach-Object { Get-ChildItem $_.FullName -Include bin,obj -Recurse -ErrorAction SilentlyContinue } | ForEach-Object { Remove-Item $_.FullName -Force -Recurse -ErrorAction SilentlyContinue }
Get-ChildItem ..\RemoteBlazorWebViewTutorial\ -Include bin,obj,publish,publishEmbedded, embedded -Exclude EBWebView -Recurse -Force -ErrorAction SilentlyContinue | ForEach-Object { Remove-Item $_.FullName -Force -Recurse -ErrorAction SilentlyContinue }
Get-ChildItem ${env:HOMEPATH}\.nuget\packages\Peak* -ErrorAction SilentlyContinue | Remove-Item -Force -Recurse -ErrorAction SilentlyContinue

Write-Host -ForegroundColor GREEN "Install node_modules"

$currentDirectory = Get-Location
Set-Location .\src\RemoteWebView.Blazor.JS
# package.json pins yarn 4.3.1. Web.JS is not a Yarn workspace: Yarn 4 refuses
# `yarn install` there. npm installs that package's own dependencies, including
# @microsoft/dotnet-js-interop, @microsoft/signalr, and the file: dotnet-runtime.
Invoke-RunTestsNative corepack enable
Invoke-RunTestsNative corepack prepare yarn@4.3.1 --activate
Invoke-RunTestsNative yarn install --immutable
Set-Location .\Web.JS
Invoke-RunTestsNative npm install --no-audit --no-fund --include=dev
foreach ($module in @('@microsoft/dotnet-js-interop', '@microsoft/signalr', '@microsoft/dotnet-runtime/package.json')) {
    if (-not (Test-Path -LiteralPath (Join-Path 'node_modules' $module))) {
        Write-Error "Web.JS is missing $module after npm install."
        exit 1
    }
}
Set-Location ..

Write-Host -ForegroundColor GREEN "Build remote.blazor.desktop.js"
if ($env:EnvBuildMode -eq 'Debug') {
	Invoke-RunTestsNative npm run build:debug
}
else {
	Invoke-RunTestsNative npm run build:production
}
$bundle = Join-Path (Get-Location) 'dist\remote.blazor.desktop.js'
if (-not (Test-Path -LiteralPath $bundle) -or (Get-Item -LiteralPath $bundle).Length -le 0) {
    Write-Error "remote.blazor.desktop.js was not produced."
    exit 1
}
Write-Host "remote.blazor.desktop.js is $((Get-Item -LiteralPath $bundle).Length) bytes"
Write-Host -ForegroundColor Cyan "Testing RemoteWebView.Blazor.JS"
Invoke-RunTestsNative npm test

Set-Location $currentDirectory

Write-Host -ForegroundColor GREEN "Publish TestClient"
Invoke-RunTestsNative dotnet publish -c Release --self-contained true -r win-x64 '-p:PublishSingleFile=true' .\src\Benchmarks\FilePOC\Client\Client.csproj -o .\src\Benchmarks\FilePOC\Client\publish


if ($Rust -eq $true)
{
	Write-Host -ForegroundColor GREEN "Build Release RemoteBlazorWebView Rust relay"
	Invoke-RunTestsNative cargo build --manifest-path rust/remote-webview-server/Cargo.toml --release
	if ($LASTEXITCODE -ne 0) {
		Write-Error "Rust relay build failed ($LASTEXITCODE)."
		exit $LASTEXITCODE
	}
} else
{
    Write-Host -ForegroundColor GREEN "Publish RemoteWebViewService"
	# Publish the web site server
	# NoAuthorization is PublishAot. findvcvarsall.bat folds vcvarsall's stderr into the
	# link.exe path, so locate the linker and Windows SDK here and skip that script.
	$toolchain = Resolve-RunTestsNativeToolchain
	if (-not $toolchain.Ok) {
		Write-Error $toolchain.Message
		exit 1
	}
	$savedPath = $env:Path
	$savedLib = $env:LIB
	$env:Path = "$($toolchain.LinkerDirectory);$env:Path"
	$env:LIB = ($toolchain.LibPaths -join ';')
	try {
		Invoke-RunTestsNative dotnet publish -c NoAuthorization --self-contained true -r win-x64 '-p:IlcUseEnvironmentalTools=true' .\src\RemoteWebViewService -o src\RemoteWebViewService\bin\publishNoAuth
	} finally {
		$env:Path = $savedPath
		if ($null -eq $savedLib) { Remove-Item Env:LIB -ErrorAction SilentlyContinue } else { $env:LIB = $savedLib }
	}
    New-Item -Path "src\RemoteWebViewService\bin\publishNoAuth\wwwroot" -ItemType Directory -Force | Out-Null
	Invoke-RunTestsNative dotnet publish -c Authorization --self-contained true -r linux-x64 .\src\RemoteWebViewService -o src\RemoteWebViewService\bin\publishAuth

	Invoke-RunTestsNative dotnet build -c Release .\src\RemoteWebViewService
}




Write-Host -ForegroundColor GREEN "Publish WinFormsApp"
# Publish WinFormsApp
Invoke-RunTestsNative dotnet publish -c Release --self-contained true -r win-x64 ..\RemoteBlazorWebViewTutorial\RemoteBlazorWebViewTutorial.WinFormsApp -o ..\RemoteBlazorWebViewTutorial\RemoteBlazorWebViewTutorial.WinFormsApp\bin\publish

# Delete all files except the executable and wwwroot
Remove-Item ..\RemoteBlazorWebViewTutorial\RemoteBlazorWebViewTutorial.WinFormsApp\bin\publish\* -Exclude *.exe, wwwroot

# created the embedded files
Copy-Item ..\RemoteBlazorWebViewTutorial\RemoteBlazorWebViewTutorial.WinFormsApp\bin\publish\wwwroot -Recurse ..\RemoteBlazorWebViewTutorial\RemoteBlazorWebViewTutorial.WinFormsApp\embedded\wwwroot


# Publish using the embedded files generated from the previous publish step
Invoke-RunTestsNative dotnet publish -c Embedded --self-contained true -r win-x64 ..\RemoteBlazorWebViewTutorial\RemoteBlazorWebViewTutorial.WinFormsApp -o ..\RemoteBlazorWebViewTutorial\RemoteBlazorWebViewTutorial.WinFormsApp\bin\publishEmbedded

# Delete all files except the executable
Remove-Item ..\RemoteBlazorWebViewTutorial\RemoteBlazorWebViewTutorial.WinFormsApp\bin\publishEmbedded\* -Exclude *.exe -Recurse

# Build the Debug version of both wpf and winforms
Invoke-RunTestsNative dotnet build -c Debug ..\RemoteBlazorWebViewTutorial\RemoteBlazorWebViewTutorial.sln

## Same for the wpf app

Write-Host -ForegroundColor GREEN "Publish WpfApp"
# Non-embedded WPF is multi-file. wwwroot and the mixed-mode assemblies stay
# beside the exe. PublishSingleFile is only used for the Embedded configuration below.
Invoke-RunTestsNative dotnet publish -c Release --self-contained true -r win-x64 '-p:PublishSingleFile=false' ..\RemoteBlazorWebViewTutorial\RemoteBlazorWebViewTutorial.WpfApp -o ..\RemoteBlazorWebViewTutorial\RemoteBlazorWebViewTutorial.WpfApp\bin\publish

# created the embedded files
Copy-Item ..\RemoteBlazorWebViewTutorial\RemoteBlazorWebViewTutorial.WpfApp\bin\publish\wwwroot -Recurse ..\RemoteBlazorWebViewTutorial\RemoteBlazorWebViewTutorial.WpfApp\embedded\wwwroot

# Publish using the embedded files generated from the previous publish step
Invoke-RunTestsNative dotnet publish -c Embedded --self-contained true -r win-x64 ..\RemoteBlazorWebViewTutorial\RemoteBlazorWebViewTutorial.WpfApp -o ..\RemoteBlazorWebViewTutorial\RemoteBlazorWebViewTutorial.WpfApp\bin\publishEmbedded

# Delete all files except the executable
Remove-Item ..\RemoteBlazorWebViewTutorial\RemoteBlazorWebViewTutorial.WpfApp\bin\publishEmbedded\* -Exclude *.exe -Recurse

# Same for WebView app
Write-Host -ForegroundColor GREEN "Publish WebView App"
Invoke-RunTestsNative dotnet publish -c Release --self-contained true -r win-x64 ..\RemoteBlazorWebViewTutorial\RemoteBlazorWebViewTutorial -o ..\RemoteBlazorWebViewTutorial\RemoteBlazorWebViewTutorial\bin\publish
# Delete all files except the executable and wwwroot
Remove-Item ..\RemoteBlazorWebViewTutorial\RemoteBlazorWebViewTutorial\bin\publish\* -Exclude *.exe, wwwroot 
# created the embedded files
Copy-Item ..\RemoteBlazorWebViewTutorial\RemoteBlazorWebViewTutorial\bin\publish\wwwroot -Recurse ..\RemoteBlazorWebViewTutorial\RemoteBlazorWebViewTutorial\embedded\wwwroot
# Publish using the embedded files generated from the previous publish step
Invoke-RunTestsNative dotnet publish -c Embedded --self-contained true -r win-x64 ..\RemoteBlazorWebViewTutorial\RemoteBlazorWebViewTutorial -o ..\RemoteBlazorWebViewTutorial\RemoteBlazorWebViewTutorial\bin\publishEmbedded
# Delete all files except the executable
Remove-Item ..\RemoteBlazorWebViewTutorial\RemoteBlazorWebViewTutorial\bin\publishEmbedded\* -Exclude *.exe -Recurse

} # end of the build (skipped with -NoBuild)

if ($Build -ne $true) {
    Write-Host -ForegroundColor Cyan "Testing NativeToolchain"
    & "$PSScriptRoot\test\RunTests.ToolchainTests.ps1"
    if (-not $?) { exit 1 }

    if ($NoBuild -and (Test-Path -LiteralPath 'src\RemoteWebView.Blazor.JS\node_modules')) {
        Write-Host -ForegroundColor Cyan "Testing RemoteWebView.Blazor.JS"
        Push-Location 'src\RemoteWebView.Blazor.JS'
        try {
            Invoke-RunTestsNative npm test
        } finally {
            Pop-Location
        }
    }

    # The Microsoft.Playwright package writes playwright.ps1 into the FileSyncServer.Tests output during build.
    # Build FileSyncServer.Tests and install Playwright browsers before the quick suites so StaticContentCache.EndToEnd.Tests
    # also has Chromium available when Chrome/Edge are absent. There is no global `playwright` command.
    $targetPath = Resolve-Path "test\FileSyncServer.Tests"
    Push-Location $targetPath
    try {
        Invoke-RunTestsNative dotnet build FileSyncServer.Tests.csproj -c Release '-p:GeneratePackageOnBuild=false' '-p:PackAsTool=false'
        $playwright = Get-ChildItem -Path (Join-Path (Get-Location) 'bin') -Recurse -Filter playwright.ps1 -ErrorAction SilentlyContinue | Select-Object -First 1
        if (-not $playwright) {
            Write-Error "playwright.ps1 was not produced by the FileSyncServer.Tests build."
            exit 1
        }
        Write-Host "Installing Playwright browsers with $($playwright.FullName)"
        Invoke-RunTestsNative $playwright.FullName install
    } finally {
        Pop-Location
    }

    # The quick suites first: they need no app windows, so a failure stops the run before the slow desktop and browser tests start.
    # Every test project is part of the release gate; before this only FileSyncServer.Tests ran here.
    $quickSuites = @(
        'test\StaticContentCache.Tests\StaticContentCache.Tests.csproj',                                     # static content cache
        'test\StaticContentCache.ServiceTests\StaticContentCache.ServiceTests.csproj',                       # the relay
        'test\RemoteWebView.Lifecycle.Tests\RemoteWebView.Lifecycle.Tests.csproj',                           # the app-side library
        'test\RemoteBlazorWebView.SourceGenerators.Tests\RemoteBlazorWebView.SourceGenerators.Tests.csproj',  # [RemoteBlazor]
        'test\RemoteBlazorWebView.RemoteComponents.Tests\RemoteBlazorWebView.RemoteComponents.Tests.csproj',  # remote components
        'test\StaticContentCache.EndToEnd.Tests\StaticContentCache.EndToEnd.Tests.csproj'                    # file cache, needs Chrome or Edge installed
    )
    foreach ($suite in $quickSuites) {
        Write-Host -ForegroundColor Cyan "Testing $(Split-Path -Leaf (Split-Path -Parent $suite))"
        # GeneratePackageOnBuild=false: testing must not repack the NuGet packages that were just built for release.
        # Quoted: unquoted, PowerShell splits -p:Name=value into "-p:" and "Name=value" when passing it through a function.
        Invoke-RunTestsNative dotnet test $suite -c Release '-p:GeneratePackageOnBuild=false' '-p:PackAsTool=false'
    }

    # Navigate to the first test directory
    Set-Location $targetPath

    # Generate a timestamp
    $timestamp = Get-Date -Format "yyyy-MM-dd_HHmmss"

    # Run the first test
    $logfile1 = "FileSyncServerTestLog_$timestamp.html"
    if ($Filter) {
        Write-Host -ForegroundColor Yellow "Partial run: only tests matching '$Filter'. Run again without -Filter before a release."
        & dotnet test FileSyncServer.Tests.csproj -c Release --no-build --logger:"html;LogFileName=$logfile1" --filter $Filter
    } else {
        & dotnet test FileSyncServer.Tests.csproj -c Release --no-build --logger:"html;LogFileName=$logfile1"
    }
    $testExit = $LASTEXITCODE
    if ($testExit -ne 0) {
        Write-Error "dotnet test failed with exit code $testExit. The HTML log was not opened."
        exit $testExit
    }

    $logfilePath1 = Join-Path (Get-Location) "TestResults\$logfile1"
    if (Test-Path -LiteralPath $logfilePath1) {
        Start-Process $logfilePath1
    } else {
        Write-Host "Test log was not produced at $logfilePath1"
    }

    # Return to the original directory
    Set-Location $currentDirectory
}

# zip up files for github
$compress = @{
  Path = "src\RemoteWebViewService\bin\publishNoAuth\RemoteWebViewService.exe", "..\RemoteBlazorWebViewTutorial\RemoteBlazorWebViewTutorial.WinFormsApp\bin\publishEmbedded\RemoteBlazorWebViewTutorial.WinFormsApp.exe","..\RemoteBlazorWebViewTutorial\RemoteBlazorWebViewTutorial.WpfApp\bin\publishEmbedded\RemoteBlazorWebViewTutorial.WpfApp.exe", "README.txt"
  CompressionLevel = "Fastest"
  DestinationPath = "artifacts\Release.Zip"
}

if ($env:EnvBuildMode -eq 'Release' -and -not $NoBuild -and -not $Rust) {
	Compress-Archive @compress -Force
}

$script:RunTestsSucceeded = $true
}
finally {
    Show-RunTestsResult -Passed $script:RunTestsSucceeded
}
