<#
.SYNOPSIS
    Packs and installs the local HostMcp tools, then publishes hostmcp-fast.
.DESCRIPTION
    Stops HostMcp daemons before replacing the managed tool binaries, installs the CLI and MCP
    server from this checkout, and places the NativeAOT launcher beside hostmcp.exe.
.EXAMPLE
    .\scripts\install-local.ps1 -Version 0.1.0-local.1
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string] $Version
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
$packDirectory = Join-Path $repoRoot 'artifacts\hostmcp-local-pack'
$nativePublishDirectory = Join-Path $repoRoot 'artifacts\hostmcp-fast-publish'

$managedCommand = Get-Command hostmcp -ErrorAction SilentlyContinue
$managedCliPath = if ($managedCommand) {
    $managedCommand.Source
}
else {
    Join-Path $env:USERPROFILE '.dotnet\tools\hostmcp.exe'
}

if (Test-Path $managedCliPath) {
    $providers = @('auto', 'pcomm', 'ehllapi', 'fake')
    if (-not [string]::IsNullOrWhiteSpace($env:HOSTMCP_PROVIDER)) {
        $providers += $env:HOSTMCP_PROVIDER.Trim()
    }

    foreach ($provider in $providers | Select-Object -Unique) {
        & $managedCliPath daemon --stop --provider $provider
        if ($LASTEXITCODE -ne 0) {
            throw "Could not stop the HostMcp daemon for provider '$provider'."
        }
    }
}

if (Test-Path $packDirectory) { Remove-Item $packDirectory -Recurse -Force }
if (Test-Path $nativePublishDirectory) { Remove-Item $nativePublishDirectory -Recurse -Force }
New-Item -ItemType Directory -Path $packDirectory -Force | Out-Null

try {
    foreach ($project in 'src\HostMcp.CLI\HostMcp.CLI.csproj', 'src\HostMcp.McpServer\HostMcp.McpServer.csproj') {
        & dotnet pack (Join-Path $repoRoot $project) -c Release -o $packDirectory "-p:Version=$Version" -nr:false -nologo -v q
        if ($LASTEXITCODE -ne 0) { throw "Packing $project failed." }
    }

    foreach ($id in 'HostMcp.CLI', 'HostMcp.McpServer') {
        $installed = (& dotnet tool list --global) -match "^\s*$([regex]::Escape($id.ToLowerInvariant()))\s"
        $verb = if ($installed) { 'update' } else { 'install' }
        & dotnet tool $verb --global $id --add-source $packDirectory --version $Version
        if ($LASTEXITCODE -ne 0) { throw "Installing $id failed." }
    }

    $nativeRuntime = if ([Runtime.InteropServices.RuntimeInformation]::OSArchitecture -eq 'Arm64') {
        'win-arm64'
    }
    else {
        'win-x64'
    }

    Push-Location (Join-Path $repoRoot 'src\HostMcp.CLI.Native')
    try {
        & dotnet publish 'HostMcp.CLI.Native.csproj' -c Release -r $nativeRuntime -o $nativePublishDirectory -nr:false -nologo -v q
        if ($LASTEXITCODE -ne 0) { throw 'Publishing hostmcp-fast failed.' }
    }
    finally {
        Pop-Location
    }

    $managedCommand = Get-Command hostmcp -ErrorAction SilentlyContinue
    $managedCliPath = if ($managedCommand) { $managedCommand.Source } else { Join-Path $env:USERPROFILE '.dotnet\tools\hostmcp.exe' }
    if (-not (Test-Path $managedCliPath)) {
        throw "The managed hostmcp executable was not found at '$managedCliPath'."
    }

    $managedDirectory = Split-Path -Parent $managedCliPath
    Copy-Item (Join-Path $nativePublishDirectory 'hostmcp-fast.exe') (Join-Path $managedDirectory 'hostmcp-fast.exe') -Force

    $configurationDirectory = Join-Path $env:LOCALAPPDATA 'hostmcp'
    New-Item -ItemType Directory -Path $configurationDirectory -Force | Out-Null
    [IO.File]::WriteAllLines(
        (Join-Path $configurationDirectory 'native-client.txt'),
        @($managedCliPath),
        [Text.UTF8Encoding]::new($false))
}
finally {
    if (Test-Path $packDirectory) { Remove-Item $packDirectory -Recurse -Force }
    if (Test-Path $nativePublishDirectory) { Remove-Item $nativePublishDirectory -Recurse -Force }
}

Write-Host "Installed HostMcp $Version and hostmcp-fast beside $managedCliPath."
