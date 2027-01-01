param(
    [string]$Version = "2.0.1",
    [string]$OutDir = "",
    [switch]$SkipCoreRebuild,
    [switch]$SkipCoreTests,
    [switch]$SkipAndroid,
    [switch]$AllowGenerateDevKeystore,
    [string]$ExpectedCertSha256 = ""
)

$ErrorActionPreference = "Stop"
$MaxVersionLength = 32
$SemVerPattern = '^([0-9]+)\.([0-9]+)\.([0-9]+)(?:-[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?(?:\+[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?$'
if ([string]::IsNullOrEmpty($Version) -or $Version.Length -gt $MaxVersionLength) {
    throw "Invalid Version '$Version'. Version length must be between 1 and $MaxVersionLength characters."
}
if ($Version -notmatch $SemVerPattern) {
    throw "Invalid Version '$Version'. Expected semantic version X.Y.Z with optional -prerelease and +build metadata (max $MaxVersionLength chars)."
}

$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path

function Assert-ReleaseManifestParity([string]$RootPath, [string]$ExpectedVersion) {
    if ([string]::IsNullOrEmpty($ExpectedVersion) -or $ExpectedVersion.Length -gt $MaxVersionLength -or $ExpectedVersion -notmatch $SemVerPattern) {
        throw "Invalid semantic version '$ExpectedVersion'. Expected X.Y.Z with optional -prerelease and +build metadata (max $MaxVersionLength chars)."
    }
    $fourPartDot = "$($Matches[1]).$($Matches[2]).$($Matches[3]).0"
    $fourPartComma = "$($Matches[1]),$($Matches[2]),$($Matches[3]),0"
    $errors = [System.Collections.Generic.List[string]]::new()

    foreach ($relProj in @("windows\MimiWire.App\MimiWire.App.csproj", "windows\MimiWire.Launcher\MimiWire.Launcher.csproj")) {
        $projPath = Join-Path $RootPath $relProj
        if (-not (Test-Path -LiteralPath $projPath -PathType Leaf)) {
            $errors.Add("${relProj}: file not found")
            continue
        }
        $content = Get-Content -LiteralPath $projPath -Raw -Encoding UTF8
        $checks = @(
            @{ Tag = "Version"; Expected = $ExpectedVersion },
            @{ Tag = "AssemblyVersion"; Expected = $fourPartDot },
            @{ Tag = "FileVersion"; Expected = $fourPartDot }
        )
        foreach ($chk in $checks) {
            $m = [regex]::Match($content, "<$($chk.Tag)>([^<]+)</$($chk.Tag)>")
            if (-not $m.Success) {
                $errors.Add("${relProj}: missing <$($chk.Tag)> (expected '$($chk.Expected)')")
            } elseif ($m.Groups[1].Value.Trim() -ne $chk.Expected) {
                $errors.Add("${relProj}: <$($chk.Tag)> is '$($m.Groups[1].Value.Trim())', expected '$($chk.Expected)'")
            }
        }
    }

    $rcRel = "windows\MimiWire.Launcher\Launcher.rc"
    $rcPath = Join-Path $RootPath $rcRel
    if (-not (Test-Path -LiteralPath $rcPath -PathType Leaf)) {
        $errors.Add("${rcRel}: file not found")
    } else {
        $rcContent = Get-Content -LiteralPath $rcPath -Raw -Encoding UTF8
        foreach ($field in @("FILEVERSION", "PRODUCTVERSION")) {
            $m = [regex]::Match($rcContent, "(?m)^\s*$field\s+([0-9,\s]+?)\s*$")
            if (-not $m.Success) {
                $errors.Add("${rcRel}: missing $field (expected '$fourPartComma')")
            } else {
                $actual = ($m.Groups[1].Value -replace '\s+', '')
                if ($actual -ne $fourPartComma) {
                    $errors.Add("${rcRel}: $field is '$actual', expected '$fourPartComma'")
                }
            }
        }
        foreach ($pair in @(
            @{ Key = "FileVersion"; Expected = $fourPartDot },
            @{ Key = "ProductVersion"; Expected = $ExpectedVersion }
        )) {
            $m = [regex]::Match($rcContent, "VALUE\s+`"$($pair.Key)`"\s*,\s*`"([^`"]+)`"")
            if (-not $m.Success) {
                $errors.Add("${rcRel}: missing VALUE `"$($pair.Key)`" (expected '$($pair.Expected)')")
            } elseif ($m.Groups[1].Value.Trim() -ne $pair.Expected) {
                $errors.Add("${rcRel}: VALUE `"$($pair.Key)`" is '$($m.Groups[1].Value.Trim())', expected '$($pair.Expected)'")
            }
        }
    }

    $gradleRel = "android\app\build.gradle.kts"
    $gradlePath = Join-Path $RootPath $gradleRel
    if (-not (Test-Path -LiteralPath $gradlePath -PathType Leaf)) {
        $errors.Add("${gradleRel}: file not found")
    } else {
        $gradleContent = Get-Content -LiteralPath $gradlePath -Raw -Encoding UTF8
        $codeMatch = [regex]::Match($gradleContent, '(?m)^\s*versionCode\s*=\s*(\d+)\s*$')
        if (-not $codeMatch.Success) {
            $errors.Add("${gradleRel}: missing integer versionCode")
        } elseif ([int]$codeMatch.Groups[1].Value -lt 1) {
            $errors.Add("${gradleRel}: versionCode must be >= 1, got $($codeMatch.Groups[1].Value)")
        }
        $nameMatch = [regex]::Match($gradleContent, '(?m)^\s*versionName\s*=\s*"([^"]+)"\s*$')
        if (-not $nameMatch.Success) {
            $errors.Add("${gradleRel}: missing versionName (expected '$ExpectedVersion')")
        } elseif ($nameMatch.Groups[1].Value.Trim() -ne $ExpectedVersion) {
            $errors.Add("${gradleRel}: versionName is '$($nameMatch.Groups[1].Value.Trim())', expected '$ExpectedVersion'")
        }
    }

    if ($errors.Count -gt 0) {
        throw ("Version parity check failed for v${ExpectedVersion}:`n  - " + ($errors -join "`n  - "))
    }
}

function Assert-ComplianceFiles([string]$RootPath) {
    foreach ($noticeFile in @("LICENSE", "THIRD_PARTY_NOTICES.txt")) {
        $srcNotice = Join-Path $RootPath $noticeFile
        if (-not (Test-Path -LiteralPath $srcNotice -PathType Leaf)) {
            throw "Required compliance file missing from repository root: $srcNotice"
        }
    }
}

Assert-ReleaseManifestParity -RootPath $RepoRoot -ExpectedVersion $Version
Assert-ComplianceFiles -RootPath $RepoRoot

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

# 1. Native C core (mimiwire_core.dll) & native C core tests (test_core.exe)
if (-not $SkipCoreRebuild) {
    Write-Host "[1/4] Building native Windows core (mimiwire_core.dll) and running native tests..."
    & (Join-Path $RepoRoot "core\build_win.ps1")
    if ($LASTEXITCODE -ne 0) { throw "core\build_win.ps1 failed ($LASTEXITCODE)" }
    $TestCoreExe = Join-Path $RepoRoot "core\build\win-x64\test_core.exe"
    if (-not (Test-Path -LiteralPath $TestCoreExe -PathType Leaf)) {
        throw "Expected compiled native core test executable not found: $TestCoreExe"
    }
    & $TestCoreExe
    if ($LASTEXITCODE -ne 0) { throw "Native C core test suite ($TestCoreExe) failed ($LASTEXITCODE)" }
}

# 2. Windows Core Unit Tests & Unpackaged Self-Contained WinUI 3 Portable Package
if (-not $SkipCoreTests) {
    Write-Host "[2/4] Running Windows Core tests and publishing Windows 11 x64 self-contained WinUI 3 app..."
    $CoreTestsProj = Join-Path $RepoRoot "windows\MimiWire.Core.Tests\MimiWire.Core.Tests.csproj"
    dotnet run --project $CoreTestsProj -c Release -p:Platform=x64
    if ($LASTEXITCODE -ne 0) { throw "MimiWire.Core.Tests failed ($LASTEXITCODE)" }
} else {
    Write-Host "[2/4] Publishing Windows 11 x64 self-contained WinUI 3 app (Core tests skipped via -SkipCoreTests)..."
}

$AppProj = Join-Path $RepoRoot "windows\MimiWire.App\MimiWire.App.csproj"
$LauncherProj = Join-Path $RepoRoot "windows\MimiWire.Launcher\MimiWire.Launcher.csproj"
$StageDir = Resolve-ChildPath $OutDirFull "MimiWire-v$Version-win-x64-portable"
$ZipPath = Resolve-ChildPath $OutDirFull "MimiWire-v$Version-win-x64-portable.zip"
if (Test-Path -LiteralPath $StageDir) { Remove-Item -LiteralPath $StageDir -Recurse -Force }
if (Test-Path -LiteralPath $ZipPath) { Remove-Item -LiteralPath $ZipPath -Force }

$AppDir = Join-Path $StageDir "app"
$LauncherPath = Join-Path $StageDir "MimiWire.exe"
New-Item -ItemType Directory -Path $StageDir | Out-Null
dotnet build $LauncherProj -c Release -r win-x64 "-p:NativeLauncherPath=$LauncherPath"
if ($LASTEXITCODE -ne 0) { throw "Launcher build failed ($LASTEXITCODE)" }

dotnet publish $AppProj -c Release -p:Platform=x64 -o $AppDir
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed ($LASTEXITCODE)" }

foreach ($pattern in @("*.pdb", "smoke*.json")) {
    Get-ChildItem -LiteralPath $AppDir -Filter $pattern -File -Recurse | ForEach-Object {
        Remove-Item -LiteralPath $_.FullName -Force
    }
}

$ReadmePortable = @"
MimiWire v$Version (Windows 11 x64 Portable)
============================================

1. 完整解压 ZIP，双击 MimiWire.exe。app 文件夹需与启动器放在一起，无需另装 .NET。
2. 在手机端安装 MimiWire 并开启监听，再用电脑端扫码配对或从设备列表连接。
3. 使用手机麦克风时，在「设置与关于」安装虚拟声卡。通话或录音应用选择 CABLE Output。
4. 设置和日志在 %LOCALAPPDATA%\MimiWire\。启用最小化到托盘后，关闭窗口仍可继续传输音频。

Extract the entire ZIP and double-click MimiWire.exe. Keep the app folder beside it.
Enable listening on the phone, then use QR pairing or choose a device in MimiWire for Windows.
For the phone microphone, install VB-Cable in Settings and select CABLE Output in your call or recording app.
"@
Set-Content -LiteralPath (Join-Path $StageDir "README.txt") -Value $ReadmePortable -Encoding UTF8
foreach ($noticeFile in @("LICENSE", "THIRD_PARTY_NOTICES.txt")) {
    $srcNotice = Join-Path $RepoRoot $noticeFile
    if (-not (Test-Path -LiteralPath $srcNotice -PathType Leaf)) {
        throw "Required compliance file missing from repository root: $srcNotice"
    }
    $destNotice = Join-Path $StageDir $noticeFile
    Copy-Item -LiteralPath $srcNotice -Destination $destNotice -Force
    if (-not (Test-Path -LiteralPath $destNotice -PathType Leaf)) {
        throw "Required compliance file missing from staged portable directory: $destNotice"
    }
}

Add-Type -AssemblyName System.IO.Compression.FileSystem
[System.IO.Compression.ZipFile]::CreateFromDirectory($StageDir, $ZipPath, [System.IO.Compression.CompressionLevel]::Optimal, $false)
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
        if (-not $AllowGenerateDevKeystore) {
            throw "Release signing requires explicit MIMIWIRE_KEYSTORE_PATH, MIMIWIRE_KEYSTORE_PASS, MIMIWIRE_KEY_ALIAS, and MIMIWIRE_KEY_PASS (plus -ExpectedCertSha256 or MIMIWIRE_EXPECTED_CERT_SHA256). Pass -AllowGenerateDevKeystore explicitly only for local dev testing."
        }
        $DevKeystoreDir = Join-Path $cacheRoot "signing"
        $DevKeystore = Join-Path $DevKeystoreDir "mimiwire-local-release.jks"
        if (-not (Test-Path -LiteralPath $DevKeystore)) {
            New-Item -ItemType Directory -Force $DevKeystoreDir | Out-Null
            Write-Host "  -> Generating isolated local dev keystore at $DevKeystore (never committed to Git)"
            & keytool -genkeypair -v -keystore $DevKeystore -storetype PKCS12 -alias mimiwire -keyalg RSA -keysize 2048 -validity 3650 `
                -storepass mimiwire-local-release -keypass mimiwire-local-release `
                -dname "CN=MimiWire Local Release, OU=MimiWire, O=MimiWire, L=Local, S=Local, C=CN" | Out-Null
            if ($LASTEXITCODE -ne 0) { throw "keytool failed ($LASTEXITCODE)" }
        }
        Write-Host "  -> Using explicit local dev keystore at $DevKeystore (-AllowGenerateDevKeystore)"
        $env:MIMIWIRE_KEYSTORE_PATH = $DevKeystore
        $env:MIMIWIRE_KEYSTORE_PASS = "mimiwire-local-release"
        $env:MIMIWIRE_KEY_ALIAS = "mimiwire"
        $env:MIMIWIRE_KEY_PASS = "mimiwire-local-release"
    }

    $expectedSha = if (-not [string]::IsNullOrWhiteSpace($ExpectedCertSha256)) { $ExpectedCertSha256.Trim().ToLowerInvariant() }
        elseif (-not [string]::IsNullOrWhiteSpace($env:MIMIWIRE_EXPECTED_CERT_SHA256)) { $env:MIMIWIRE_EXPECTED_CERT_SHA256.Trim().ToLowerInvariant() }
        else { "" }
    if (-not $AllowGenerateDevKeystore) {
        if ($expectedSha -notmatch '^[0-9a-f]{64}$') {
            throw "Release mode requires a 64-hex -ExpectedCertSha256 (or MIMIWIRE_EXPECTED_CERT_SHA256) to verify upgrade certificate continuity. Pass -AllowGenerateDevKeystore explicitly only for local dev testing."
        }
    }

    Push-Location (Join-Path $RepoRoot "android")
    try {
        & .\gradlew.bat :app:testDebugUnitTest :app:lintVitalRelease :app:assembleRelease --no-daemon
        if ($LASTEXITCODE -ne 0) { throw "gradlew :app:testDebugUnitTest :app:lintVitalRelease :app:assembleRelease failed ($LASTEXITCODE)" }
    }
    finally { Pop-Location }

    $BuiltApk = Join-Path $RepoRoot "android\app\build\outputs\apk\release\app-release.apk"
    if (-not (Test-Path -LiteralPath $BuiltApk)) {
        throw "Signed Release APK not found at $BuiltApk (unsigned fallback is forbidden)."
    }

    # Verify APK signature BEFORE publishing
    $Apksigner = if ($env:ANDROID_HOME) { Join-Path $env:ANDROID_HOME "build-tools\36.1.0\apksigner.bat" }
    if (-not $Apksigner -or -not (Test-Path -LiteralPath $Apksigner -PathType Leaf)) {
        $Apksigner = (Get-Command apksigner.bat -CommandType Application -ErrorAction Stop).Source
    }
    $verifyOut = & $Apksigner verify --print-certs $BuiltApk 2>&1
    if ($LASTEXITCODE -ne 0) { throw "apksigner verify failed ($LASTEXITCODE) on $BuiltApk" }
    if ($expectedSha.Length -gt 0) {
        $shaLine = ($verifyOut | Where-Object { $_ -match 'Signer #1 certificate SHA-256 digest:\s*([0-9a-fA-F]{64})' } | Select-Object -First 1)
        if (-not $shaLine -or ($shaLine -notmatch '([0-9a-fA-F]{64})$') -or $Matches[1].ToLowerInvariant() -ne $expectedSha) {
            throw "APK certificate SHA-256 mismatch! Expected '$expectedSha', got '$shaLine'."
        }
        Write-Host "  -> Verified APK certificate SHA-256 matches expected release key"
    }

    # Verify 16 KB (0x4000) ELF PT_LOAD alignment on every .so inside BuiltApk BEFORE publishing
    $TmpSo = Resolve-ChildPath ([System.IO.Path]::GetFullPath([System.IO.Path]::GetTempPath())) `
        ("mimiwire_so_release_check_" + [Guid]::NewGuid().ToString("N"))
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

        $NdkRoot = if ($env:ANDROID_NDK_HOME) { $env:ANDROID_NDK_HOME }
            elseif ($env:ANDROID_HOME) { Join-Path $env:ANDROID_HOME "ndk\28.2.13676358" }
        $Readelf = if ($NdkRoot) { Join-Path $NdkRoot "toolchains\llvm\prebuilt\windows-x86_64\bin\llvm-readelf.exe" }
        if (-not $Readelf -or -not (Test-Path -LiteralPath $Readelf -PathType Leaf)) {
            $Readelf = (Get-Command llvm-readelf.exe -CommandType Application -ErrorAction Stop).Source
        }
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
