param(
    [string]$Version = "0.3.0",
    [string]$OutDir = "",
    [switch]$SkipCoreRebuild,
    [switch]$SkipAndroid
)

$ErrorActionPreference = "Stop"
if ($Version -notmatch '^[A-Za-z0-9][A-Za-z0-9._-]{0,31}$') {
    throw "Invalid Version '$Version'. Allowed pattern: ^[A-Za-z0-9][A-Za-z0-9._-]{0,31}$"
}

$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
if ([string]::IsNullOrWhiteSpace($OutDir)) {
    $OutDir = Join-Path $RepoRoot "dist"
}
$OutDirFull = [System.IO.Path]::GetFullPath($OutDir)

function Resolve-ChildPath([string]$parentFull, [string]$leafName) {
    $candidate = [System.IO.Path]::GetFullPath((Join-Path $parentFull $leafName))
    $actualParent = [System.IO.Path]::GetDirectoryName($candidate)
    if (-not [string]::Equals($actualParent, $parentFull.TrimEnd('\', '/'), [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "Refusing path outside OutDir: $candidate"
    }
    return $candidate
}

. (Join-Path $PSScriptRoot "env.ps1")

Write-Host "=== MimiWire v$Version Portable & Release Packager ===" -ForegroundColor Cyan
New-Item -ItemType Directory -Force $OutDirFull | Out-Null
$ProducedArtifacts = [System.Collections.Generic.List[string]]::new()

# 1. Native C core (mimiwire_core.dll)
if (-not $SkipCoreRebuild) {
    Write-Host "[1/4] Building native Windows core (mimiwire_core.dll)..."
    & (Join-Path $RepoRoot "core\build_win.ps1")
    if ($LASTEXITCODE -ne 0) { throw "core\build_win.ps1 failed ($LASTEXITCODE)" }
}

# 2. Windows Unpackaged Self-Contained WinUI 3 Portable Package
Write-Host "[2/4] Publishing Windows 11 x64 self-contained WinUI 3 app..."
$AppProj = Join-Path $RepoRoot "windows\MimiWire.App\MimiWire.App.csproj"
$StageDir = Resolve-ChildPath $OutDirFull "MimiWire-v$Version-win-x64-portable"
$ZipPath = Resolve-ChildPath $OutDirFull "MimiWire-v$Version-win-x64-portable.zip"
if (Test-Path -LiteralPath $StageDir) { Remove-Item -LiteralPath $StageDir -Recurse -Force }
if (Test-Path -LiteralPath $ZipPath) { Remove-Item -LiteralPath $ZipPath -Force }

dotnet publish $AppProj -c Release -p:Platform=x64 -o $StageDir
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed ($LASTEXITCODE)" }

Get-ChildItem -LiteralPath $StageDir -Filter *.pdb -Recurse | ForEach-Object { Remove-Item -LiteralPath $_.FullName -Force -ErrorAction SilentlyContinue }
foreach ($tmpSmoke in @("smoke_result.json", "smoke_tray_result.json")) {
    $p = Join-Path $StageDir $tmpSmoke
    if (Test-Path -LiteralPath $p) { Remove-Item -LiteralPath $p -Force }
}

$ReadmePortable = @"
MimiWire v$Version (Windows 11 x64 Portable)
============================================

Quick Start:
1. Run MimiWire.App.exe directly (no Visual Studio or .NET install required).
2. Supported transports:
   - USB (ADB): Connect Android phone with USB debugging enabled and click "Refresh Devices".
   - LAN (Wi-Fi): Click "Scan LAN" or enter your phone's IP address (port 49160).
   - USB RNDIS: Enable USB tethering on Android, click "Detect USB Tethering", and note any default-route warning.
3. Virtual Microphone (Stream 3):
   - Install WHQL-signed VB-Cable (https://vb-audio.com/Cable/) and select "CABLE Input" in MimiWire,
     then pick "CABLE Output" as your microphone in Discord / WeChat / OBS.
   - MimiWire NEVER falls back to speakers if no virtual mic is selected or if the cable disconnects.
4. Tray Mode:
   - Closing the main window with "Minimize to Tray" enabled destroys the UI window to save RAM
     while audio streaming stays active in the background.

Data & Logs:
- Identity, settings, and JSONL diagnostics are stored under %LOCALAPPDATA%\MimiWire\.
"@
Set-Content -LiteralPath (Join-Path $StageDir "README-PORTABLE.txt") -Value $ReadmePortable -Encoding UTF8

Add-Type -AssemblyName System.IO.Compression.FileSystem
[System.IO.Compression.ZipFile]::CreateFromDirectory($StageDir, $ZipPath, [System.IO.Compression.CompressionLevel]::Optimal, $true)
$zipSizeMb = [Math]::Round((Get-Item -LiteralPath $ZipPath).Length / 1MB, 2)
Write-Host "  -> Created $ZipPath ($zipSizeMb MB)"
$ProducedArtifacts.Add($ZipPath)

# 3. Android Signed Release APK
if (-not $SkipAndroid) {
    Write-Host "[3/4] Building Android arm64-v8a Signed Release APK (R8 + 16 KB aligned)..."
    $sigVars = @($env:MIMIWIRE_KEYSTORE_PATH, $env:MIMIWIRE_KEYSTORE_PASS, $env:MIMIWIRE_KEY_ALIAS, $env:MIMIWIRE_KEY_PASS)
    $setCount = ($sigVars | Where-Object { -not [string]::IsNullOrWhiteSpace($_) }).Count
    if ($setCount -gt 0 -and $setCount -lt 4) {
        throw "Incomplete signing environment variables: provide all four of MIMIWIRE_KEYSTORE_PATH, MIMIWIRE_KEYSTORE_PASS, MIMIWIRE_KEY_ALIAS, MIMIWIRE_KEY_PASS (or leave all four unset for local dev-release keystore)."
    }
    if ($setCount -eq 0) {
        $DevKeystoreDir = "E:\DevCache\signing"
        New-Item -ItemType Directory -Force $DevKeystoreDir | Out-Null
        $DevKeystore = Join-Path $DevKeystoreDir "mimiwire-local-release.jks"
        if (-not (Test-Path -LiteralPath $DevKeystore)) {
            Write-Host "  -> Generating isolated local release keystore at $DevKeystore (never committed to Git)"
            & keytool -genkeypair -v -keystore $DevKeystore -storetype PKCS12 -alias mimiwire -keyalg RSA -keysize 2048 -validity 3650 `
                -storepass mimiwire-local-release -keypass mimiwire-local-release `
                -dname "CN=MimiWire Local Release, OU=MimiWire, O=MimiWire, L=Local, S=Local, C=CN" | Out-Null
            if ($LASTEXITCODE -ne 0) { throw "keytool failed ($LASTEXITCODE)" }
        }
        $env:MIMIWIRE_KEYSTORE_PATH = $DevKeystore
        $env:MIMIWIRE_KEYSTORE_PASS = "mimiwire-local-release"
        $env:MIMIWIRE_KEY_ALIAS = "mimiwire"
        $env:MIMIWIRE_KEY_PASS = "mimiwire-local-release"
    }

    Push-Location (Join-Path $RepoRoot "android")
    try {
        & .\gradlew.bat assembleRelease --no-daemon
        if ($LASTEXITCODE -ne 0) { throw "gradlew assembleRelease failed ($LASTEXITCODE)" }
    }
    finally { Pop-Location }

    $BuiltApk = Join-Path $RepoRoot "android\app\build\outputs\apk\release\app-release.apk"
    if (-not (Test-Path -LiteralPath $BuiltApk)) {
        throw "Signed Release APK not found at $BuiltApk (unsigned fallback is forbidden)."
    }

    # Verify APK signature BEFORE publishing
    $Apksigner = "E:\DevTools\AndroidSDK\build-tools\36.1.0\apksigner.bat"
    & $Apksigner verify --print-certs $BuiltApk | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "apksigner verify failed ($LASTEXITCODE) on $BuiltApk" }

    # Verify 16 KB (0x4000) ELF PT_LOAD alignment on every .so inside BuiltApk BEFORE publishing
    $TmpSo = Join-Path "E:\DevCache" ("so_release_check_" + [Guid]::NewGuid().ToString("N"))
    New-Item -ItemType Directory -Force $TmpSo | Out-Null
    try {
        $zip = [System.IO.Compression.ZipFile]::OpenRead($BuiltApk)
        try {
            foreach ($entry in $zip.Entries) {
                if ($entry.FullName -like "lib/arm64-v8a/*.so") {
                    [System.IO.Compression.ZipFileExtensions]::ExtractToFile($entry, (Join-Path $TmpSo $entry.Name), $true)
                }
            }
        }
        finally { $zip.Dispose() }

        $Readelf = "E:\DevTools\AndroidSDK\ndk\28.2.13676358\toolchains\llvm\prebuilt\windows-x86_64\bin\llvm-readelf.exe"
        $SoFiles = @(Get-ChildItem -LiteralPath $TmpSo -Filter *.so)
        foreach ($requiredSo in @("libmimiwire_core.so", "libmimiwire_jni.so")) {
            if (-not ($SoFiles.Name -contains $requiredSo)) {
                throw "Required native library missing from Release APK: $requiredSo"
            }
        }
        foreach ($so in $SoFiles) {
            $rawOut = & $Readelf -l $so.FullName
            if ($LASTEXITCODE -ne 0) { throw "llvm-readelf failed ($LASTEXITCODE) on $($so.Name)" }
            $loads = @($rawOut | Where-Object { $_ -match '^\s*LOAD\s+' })
            if ($loads.Count -lt 1) { throw "No ELF PT_LOAD segments found in $($so.Name)" }
            foreach ($line in $loads) {
                if ($line -notmatch '0x([0-9a-fA-F]+)\s*$') {
                    throw "Could not parse alignment in $($so.Name): $line"
                }
                $align = [Convert]::ToUInt64($Matches[1], 16)
                if ($align -lt 0x4000 -or ($align % 0x4000) -ne 0) {
                    throw "ELF 16 KB alignment violation in $($so.Name): align=0x$($Matches[1]) ($line)"
                }
            }
        }
        Write-Host "  -> Verified signature and >=16 KB ELF PT_LOAD alignment on $($SoFiles.Count) Release .so libraries."
    }
    finally {
        if (Test-Path -LiteralPath $TmpSo) { Remove-Item -LiteralPath $TmpSo -Recurse -Force -ErrorAction SilentlyContinue }
    }

    $ApkOut = Resolve-ChildPath $OutDirFull "MimiWire-v$Version-android-arm64.apk"
    Copy-Item -LiteralPath $BuiltApk -Destination $ApkOut -Force
    $apkSizeMb = [Math]::Round((Get-Item -LiteralPath $ApkOut).Length / 1MB, 2)
    Write-Host "  -> Created $ApkOut ($apkSizeMb MB)"
    $ProducedArtifacts.Add($ApkOut)
}

# 4. SHA-256 Checksums (strictly for artifacts built & verified in this invocation)
Write-Host "[4/4] Writing SHA256SUMS.txt..."
$Sums = foreach ($item in $ProducedArtifacts) {
    $hash = (Get-FileHash -Algorithm SHA256 -LiteralPath $item).Hash.ToLowerInvariant()
    "$hash  $(Split-Path -Leaf $item)"
}
$SumFile = Resolve-ChildPath $OutDirFull "SHA256SUMS.txt"
Set-Content -LiteralPath $SumFile -Value $Sums -Encoding ASCII
$Sums | ForEach-Object { Write-Host "  $_" }
Write-Host "=== Packaging complete ===" -ForegroundColor Green
