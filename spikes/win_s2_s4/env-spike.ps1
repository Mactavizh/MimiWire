. E:\Others\Workplace\Codex\MimiWire\scripts\env.ps1

# The restricted build account can read E:\DevTools but cannot write E:\DevCache.
$spikeCache = Join-Path $PSScriptRoot 'build\cache'
$env:DOTNET_CLI_HOME = Join-Path $spikeCache 'dotnet-cli'
$env:NUGET_PACKAGES = Join-Path $spikeCache 'nuget'
$env:NUGET_HTTP_CACHE_PATH = Join-Path $spikeCache 'nuget-http'
$env:NUGET_PLUGINS_CACHE_PATH = Join-Path $spikeCache 'nuget-plugins'
$env:ZIG_GLOBAL_CACHE_DIR = Join-Path $spikeCache 'zig-global'
$env:ZIG_LOCAL_CACHE_DIR = Join-Path $spikeCache 'zig-local'
$env:TEMP = Join-Path $spikeCache 'tmp'
$env:TMP = $env:TEMP
$env:APPDATA = Join-Path $spikeCache 'appdata'
$env:LOCALAPPDATA = Join-Path $spikeCache 'localappdata'
$env:USERPROFILE = Join-Path $spikeCache 'profile'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE = 'true'
$env:DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'
$env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH = 'false'
$env:DOTNET_CLI_USE_MSBUILD_SERVER = '0'
$env:MSBuildEnableWorkloadResolver = 'false'
$env:RestoreConfigFile = Join-Path $PSScriptRoot 'NuGet.Config'
New-Item -ItemType Directory -Force -Path $env:TEMP | Out-Null
