# Dot-source before building or testing. Set SDK roots and PATH for your installed tools.
# Set MIMIWIRE_CACHE_ROOT to use a cache outside the repository.

$repoRoot = Split-Path -Parent $PSScriptRoot
$cacheRoot = if ($env:MIMIWIRE_CACHE_ROOT) { $env:MIMIWIRE_CACHE_ROOT } else { Join-Path $repoRoot '.cache' }
$cacheRoot = [System.IO.Path]::GetFullPath($cacheRoot)

$subDirs = @('nuget','nuget-http','nuget-plugins','gradle','android-user','dotnet-cli','zig-global','zig-local','tmp')
foreach ($sd in $subDirs) {
    New-Item -ItemType Directory -Force -Path (Join-Path $cacheRoot $sd) | Out-Null
}

$env:DOTNET_CLI_HOME = Join-Path $cacheRoot 'dotnet-cli'
$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'
$env:DOTNET_NOLOGO = '1'

$env:NUGET_PACKAGES = Join-Path $cacheRoot 'nuget'
$env:NUGET_HTTP_CACHE_PATH = Join-Path $cacheRoot 'nuget-http'
$env:NUGET_PLUGINS_CACHE_PATH = Join-Path $cacheRoot 'nuget-plugins'

if (-not $env:ANDROID_HOME) {
    if ($env:ANDROID_SDK_ROOT) {
        $env:ANDROID_HOME = $env:ANDROID_SDK_ROOT
    } elseif ($env:LOCALAPPDATA) {
        $defaultAndroidSdk = Join-Path $env:LOCALAPPDATA 'Android\Sdk'
        if (Test-Path -LiteralPath $defaultAndroidSdk -PathType Container) { $env:ANDROID_HOME = $defaultAndroidSdk }
    }
}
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
    if ($env:DOTNET_ROOT) { $env:DOTNET_ROOT }
    if ($env:ANDROID_HOME) {
        Join-Path $env:ANDROID_HOME 'cmdline-tools\latest\bin'
        Join-Path $env:ANDROID_HOME 'platform-tools'
    }
    if ($env:JAVA_HOME) { Join-Path $env:JAVA_HOME 'bin' }
)
$currentParts = ($env:PATH -split ';') | Where-Object { $_ -and ($prepend -notcontains $_) }
$env:PATH = (($prepend + $currentParts) -join ';')
