$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '..\scripts\env.ps1')

$zig = (Get-Command zig.exe -CommandType Application -ErrorAction Stop).Source
$output = Join-Path $PSScriptRoot 'build\win-x64'
$opus = Join-Path $PSScriptRoot 'third_party\opus'
$speex = Join-Path $PSScriptRoot 'third_party\speexdsp'
$src = Join-Path $PSScriptRoot 'src'
$include = Join-Path $PSScriptRoot 'include'
$common = @('-target', 'x86_64-windows-gnu', '-O3', '-std=c11')
[IO.Directory]::CreateDirectory($output) | Out-Null

# Keep native build scratch files with the other native outputs.
$env:ZIG_GLOBAL_CACHE_DIR = Join-Path $output 'zig-global-cache'
$env:ZIG_LOCAL_CACHE_DIR = Join-Path $output 'zig-local-cache'
$env:TEMP = Join-Path $output 'tmp'
$env:TMP = $env:TEMP
$env:TMPDIR = $env:TEMP
[IO.Directory]::CreateDirectory($env:TEMP) | Out-Null

function Invoke-Zig([string[]] $Arguments) {
    & $zig @Arguments
    if ($LASTEXITCODE -ne 0) { throw "Zig $($Arguments[0]) failed with exit code $LASTEXITCODE" }
}

function Read-OpusSources([string] $Manifest, [string] $Name) {
    $manifestText = (Get-Content -LiteralPath (Join-Path $opus $Manifest) -Raw) -replace '\\\r?\n', ' '
    $section = [regex]::Match($manifestText, "(?m)^$Name\s*=([^\r\n]+)")
    if (!$section.Success) { throw "Source list $Name is missing from $Manifest" }
    $section.Groups[1].Value.Trim() -split '\s+' | ForEach-Object { Join-Path $opus $_ }
}

function Build-Objects([string] $Name, [string[]] $Flags, [string[]] $Sources) {
    $objectDir = Join-Path $output $Name
    [IO.Directory]::CreateDirectory($objectDir) | Out-Null
    $updated = (Get-Item -LiteralPath $PSCommandPath).LastWriteTimeUtc
    foreach ($folder in @($opus, $speex, $src, $include)) {
        foreach ($header in Get-ChildItem -LiteralPath $folder -Filter '*.h' -File -Recurse) {
            if ($header.LastWriteTimeUtc -gt $updated) { $updated = $header.LastWriteTimeUtc }
        }
    }
    foreach ($sourceFile in $Sources) {
        $objPath = Join-Path $objectDir ([IO.Path]::GetFileNameWithoutExtension($sourceFile) + '.o')
        $objectFile = Get-Item -LiteralPath $objPath -ErrorAction SilentlyContinue
        if (!$objectFile -or $objectFile.LastWriteTimeUtc -le $updated -or
            $objectFile.LastWriteTimeUtc -le (Get-Item -LiteralPath $sourceFile).LastWriteTimeUtc) {
            Invoke-Zig (@('cc') + $common + $Flags + @('-c', $sourceFile, '-o', $objPath))
        }
        $objPath
    }
}

$opusFlags = @('-w', '-DOPUS_BUILD', '-DVAR_ARRAYS', '-DENABLE_HARDENING', '-DOPUS_HAVE_RTCD',
    '-DCPU_INFO_BY_ASM', '-DOPUS_X86_MAY_HAVE_SSE', '-DOPUS_X86_PRESUME_SSE',
    '-DOPUS_X86_MAY_HAVE_SSE2', '-DOPUS_X86_PRESUME_SSE2', '-DOPUS_X86_MAY_HAVE_SSE4_1',
    '-DOPUS_X86_MAY_HAVE_AVX2', '-DPACKAGE_VERSION="1.5.2"', '-DHAVE_LRINTF', '-DHAVE_LRINT',
    "-I$opus", "-I$opus/include", "-I$opus/celt", "-I$opus/silk", "-I$opus/silk/float")
$scalar = @(Read-OpusSources opus_sources.mk OPUS_SOURCES) +
          @(Read-OpusSources opus_sources.mk OPUS_SOURCES_FLOAT) +
          @(Read-OpusSources celt_sources.mk CELT_SOURCES) +
          @(Read-OpusSources celt_sources.mk CELT_SOURCES_X86_RTCD) +
          @(Read-OpusSources silk_sources.mk SILK_SOURCES) +
          @(Read-OpusSources silk_sources.mk SILK_SOURCES_FLOAT) +
          @(Read-OpusSources silk_sources.mk SILK_SOURCES_X86_RTCD)
$sse2 = @(Read-OpusSources celt_sources.mk CELT_SOURCES_SSE) +
        @(Read-OpusSources celt_sources.mk CELT_SOURCES_SSE2)
$sse41 = @(Read-OpusSources celt_sources.mk CELT_SOURCES_SSE4_1) +
         @(Read-OpusSources silk_sources.mk SILK_SOURCES_SSE4_1)
$avx = @(Read-OpusSources celt_sources.mk CELT_SOURCES_AVX2) +
       @(Read-OpusSources silk_sources.mk SILK_SOURCES_AVX2) +
       @(Read-OpusSources silk_sources.mk SILK_SOURCES_FLOAT_AVX2)

Write-Host 'Building pinned Opus 1.5.2 and SpeexDSP 1.2.1'
$opusObjects = @(Build-Objects opus $opusFlags $scalar) +
               @(Build-Objects opus-sse2 ($opusFlags + @('-msse2')) $sse2) +
               @(Build-Objects opus-sse41 ($opusFlags + @('-msse4.1')) $sse41) +
               @(Build-Objects opus-avx ($opusFlags + @('-mavx2', '-mfma')) $avx)
$opusLib = Join-Path $output 'libopus.a'
Invoke-Zig (@('ar', 'rcs', $opusLib) + $opusObjects)

$speexFlags = @('-DOUTSIDE_SPEEX', '-DRANDOM_PREFIX=mimiwire_speex', "-I$speex/include")
$resampler = @(Build-Objects speex ($speexFlags + @('-w', '-DFLOATING_POINT', '-DUSE_SSE',
              "-I$speex/include/speex")) @((Join-Path $speex 'libspeexdsp\resample.c')))
$speexLib = Join-Path $output 'libmimiwire_speex.a'
Invoke-Zig (@('ar', 'rcs', $speexLib) + $resampler)

Write-Host 'Building mimiwire_core.dll and test_core.exe'
$warnings = @('-Wall', '-Wextra', '-Werror', "-I$include", "-I$src")
$coreSources = @('mw_header.c', 'mw_encoder.c', 'mw_receiver.c', 'mw_drift.c') |
    ForEach-Object { Join-Path $src $_ }
$coreObjects = @(Build-Objects core ($warnings + $speexFlags + @('-DMW_BUILDING_CORE',
                 "-I$opus/include")) $coreSources)
$dll = Join-Path $output 'mimiwire_core.dll'
$importLib = Join-Path $output 'mimiwire_core.lib'
Invoke-Zig (@('cc') + $common + @('-shared', '-o', $dll, "-Wl,--out-implib,$importLib") +
            $coreObjects + @($opusLib, $speexLib))

$test = Join-Path $output 'test_core.exe'
Invoke-Zig (@('cc') + $common + $warnings + @('-o', $test,
            (Join-Path $PSScriptRoot 'tests\test_core.c'), (Join-Path $src 'mw_chaos_link.c'), $importLib))
