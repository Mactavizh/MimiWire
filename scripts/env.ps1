# MimiWire Isolated E-Drive Developer Environment (Host + Codex Sandbox Safe)
# Dot-source before any build/test command: `. E:\Others\Workplace\Codex\MimiWire\scripts\env.ps1`

$repoRoot = Split-Path -Parent $PSScriptRoot
$cacheRoot = 'E:\DevCache'
try {
    $probeFile = Join-Path $cacheRoot ".write_probe_$PID"
    New-Item -ItemType Directory -Force -Path $cacheRoot | Out-Null
    [System.IO.File]::WriteAllText($probeFile, 'ok')
    Remove-Item -Force $probeFile -ErrorAction SilentlyContinue
} catch {
    # Fallback inside workspace (still on E: drive!) when running under Codex workspace-write sandbox
    $cacheRoot = Join-Path $repoRoot '.cache'
}

$subDirs = @('nuget','nuget-http','nuget-plugins','gradle','android-user','dotnet-cli','zig-global','zig-local','tmp')
foreach ($sd in $subDirs) {
    New-Item -ItemType Directory -Force -Path (Join-Path $cacheRoot $sd) | Out-Null
}

$env:DOTNET_ROOT = 'E:\DevTools\dotnet'
$env:DOTNET_CLI_HOME = Join-Path $cacheRoot 'dotnet-cli'
$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'
$env:DOTNET_NOLOGO = '1'

$env:NUGET_PACKAGES = Join-Path $cacheRoot 'nuget'
$env:NUGET_HTTP_CACHE_PATH = Join-Path $cacheRoot 'nuget-http'
$env:NUGET_PLUGINS_CACHE_PATH = Join-Path $cacheRoot 'nuget-plugins'

$env:JAVA_HOME = 'C:\Program Files\Microsoft\jdk-21.0.8.9-hotspot'
$env:ANDROID_HOME = 'E:\DevTools\AndroidSDK'
$env:ANDROID_SDK_ROOT = 'E:\DevTools\AndroidSDK'
$env:ANDROID_USER_HOME = Join-Path $cacheRoot 'android-user'
$env:GRADLE_USER_HOME = Join-Path $cacheRoot 'gradle'

$env:ZIG_GLOBAL_CACHE_DIR = Join-Path $cacheRoot 'zig-global'
$env:ZIG_LOCAL_CACHE_DIR = Join-Path $cacheRoot 'zig-local'

$env:TEMP = Join-Path $cacheRoot 'tmp'
$env:TMP = Join-Path $cacheRoot 'tmp'

# Auto-propagate Windows WinINET HTTP proxy to Gradle/JVM if active
$inet = Get-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Internet Settings' -ErrorAction SilentlyContinue
if ($inet -and $inet.ProxyEnable -eq 1 -and $inet.ProxyServer) {
    $raw = $inet.ProxyServer
    if ($raw -match 'http=([^;]+)') { $raw = $Matches[1] }
    $raw = $raw -replace '^https?://',''
    if ($raw -match '^([^:]+):(\d+)$') {
        $pHost = $Matches[1]; $pPort = $Matches[2]
        $env:GRADLE_OPTS = "-Dhttp.proxyHost=$pHost -Dhttp.proxyPort=$pPort -Dhttps.proxyHost=$pHost -Dhttps.proxyPort=$pPort -Dorg.gradle.daemon=false"
    }
}

$prepend = @(
    'E:\DevTools\dotnet',
    'E:\DevTools\zig',
    'E:\DevTools\AndroidSDK\cmdline-tools\latest\bin',
    'E:\DevTools\AndroidSDK\platform-tools',
    'C:\Program Files\Microsoft\jdk-21.0.8.9-hotspot\bin'
)
$currentParts = ($env:PATH -split ';') | Where-Object { $_ -and ($prepend -notcontains $_) }
$env:PATH = (($prepend + $currentParts) -join ';')
