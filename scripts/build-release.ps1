[CmdletBinding()]
param(
    [string]$Plugin = "all",
    [string]$Configuration = "Release",
    [string]$DalamudHome = ""
)

$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent $PSScriptRoot
$pluginsConfigPath = Join-Path $repoRoot "plugins.json"
$plugins = Get-Content $pluginsConfigPath -Raw -Encoding UTF8 | ConvertFrom-Json

# 项目级隔离工具与缓存
$localDotnet = Join-Path $repoRoot ".tools\dotnet\dotnet.exe"
if (Test-Path $localDotnet) {
    $dotnet = $localDotnet
} else {
    $dotnet = "dotnet"
}

$cacheRoot = Join-Path $repoRoot ".cache"
$env:DOTNET_CLI_HOME = Join-Path $cacheRoot "dotnet-cli"
$env:NUGET_PACKAGES = Join-Path $cacheRoot "nuget"
$env:NUGET_HTTP_CACHE_PATH = Join-Path $cacheRoot "nuget-http"
$env:NUGET_SCRATCH = Join-Path $cacheRoot "nuget-scratch"
$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = "1"
$env:DOTNET_CLI_TELEMETRY_OPTOUT = "1"
$tmpDir = Join-Path $cacheRoot "tmp"
New-Item -ItemType Directory -Force -Path $env:DOTNET_CLI_HOME, $env:NUGET_PACKAGES, $env:NUGET_HTTP_CACHE_PATH, $env:NUGET_SCRATCH, $tmpDir | Out-Null
$env:TEMP = $tmpDir
$env:TMP = $tmpDir

# 自动解析 Dalamud 开发钩子路径
if (-not $DalamudHome) {
    if ($env:DALAMUD_HOME -and (Test-Path $env:DALAMUD_HOME)) {
        $DalamudHome = $env:DALAMUD_HOME
    } else {
        $candidates = @(
            (Join-Path $env:APPDATA "XIVLauncherCN\addon\Hooks\dev"),
            (Join-Path $env:APPDATA "XIVLauncher\addon\Hooks\dev")
        )
        foreach ($cand in $candidates) {
            if (Test-Path $cand) {
                $DalamudHome = $cand
                break
            }
        }
    }
}

if (-not $DalamudHome -or -not (Test-Path $DalamudHome)) {
    throw "未找到 Dalamud Hooks 目录，请通过 -DalamudHome 或环境变量 DALAMUD_HOME 指定。"
}
$env:DALAMUD_HOME = $DalamudHome
Write-Host "DOTNET: $dotnet"
Write-Host "DALAMUD_HOME: $DalamudHome"

if ($Plugin -eq "all") {
    $targets = $plugins
} else {
    $targets = $plugins | Where-Object { $_.slug -eq $Plugin -or $_.internalName -eq $Plugin }
    if (-not $targets) {
        $valid = ($plugins | ForEach-Object { $_.slug }) -join ", "
        throw "未找到插件 '$Plugin'，可选值: all, $valid"
    }
}

$distRoot = Join-Path $repoRoot "dist"
New-Item -ItemType Directory -Force -Path $distRoot | Out-Null

foreach ($p in $targets) {
    $csprojPath = Join-Path $repoRoot $p.csproj
    $projDir = Split-Path -Parent $csprojPath
    Write-Host "`n=== 构建 $($p.internalName) ($Configuration) ==="
    & $dotnet build $csprojPath -c $Configuration -p:Platform=x64 -v minimal
    if ($LASTEXITCODE -ne 0) {
        throw "构建失败: $($p.internalName)"
    }

    if ($Configuration -eq "Release") {
        $outDir = Join-Path $projDir "bin\x64\$Configuration"
        if (-not (Test-Path $outDir)) {
            $outDir = Join-Path $projDir "bin\$Configuration"
        }
        $latestZip = Join-Path $outDir "$($p.internalName)\latest.zip"
        $manifestJson = Join-Path $outDir "$($p.internalName).json"
        if (-not (Test-Path $latestZip)) {
            throw "未找到打包产物: $latestZip"
        }

        $targetDist = Join-Path $distRoot $p.internalName
        New-Item -ItemType Directory -Force -Path $targetDist | Out-Null
        $destZip = Join-Path $targetDist $p.zipName
        Copy-Item -Force $latestZip $destZip
        if (Test-Path $manifestJson) {
            Copy-Item -Force $manifestJson (Join-Path $targetDist "$($p.internalName).json")
        }
        $sizeKB = [Math]::Round((Get-Item $destZip).Length / 1KB, 1)
        Write-Host "产物: $destZip (${sizeKB} KB)"
    }
}
