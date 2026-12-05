#requires -Version 5.1
<#
.SYNOPSIS
    Кладёт статический фид обновлений Velopack в папку, которую раздаёт веб-сервер.

.DESCRIPTION
    Берёт готовые файлы из releases\ (RELEASES, releases.win.json, assets.win.json, последний full
    и все delta), копирует их в TargetPath и печатает строку для launcher.json.
    Старые MineLauncher-*.nupkg в целевой папке удаляются: они не нужны и только раздувают деплой.

    HTTPS обязателен: Velopack отказывается обновляться по http.

.PARAMETER TargetPath
    Папка, которую раздаёт веб-сервер (локальная или сетевая).

.PARAMETER BaseUrl
    Публичный URL этой папки, например https://example.com/feed/.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$TargetPath,

    [string]$BaseUrl = ''
)

$ErrorActionPreference = 'Stop'

$root = $PSScriptRoot
$releases = Join-Path $root 'releases'

if (-not (Test-Path -LiteralPath $releases)) {
    throw "Нет папки releases: сначала соберите установщик через build_release.ps1"
}

$props = [xml](Get-Content -LiteralPath (Join-Path $root 'Directory.Build.props') -Raw)
$version = @($props.Project.PropertyGroup.Version) | Where-Object { $_ } | Select-Object -First 1

$required = @('RELEASES', 'releases.win.json', 'assets.win.json')
$missing = $required | Where-Object { -not (Test-Path -LiteralPath (Join-Path $releases $_)) }
if ($missing) {
    throw "В releases нет файлов фида: $($missing -join ', '). Пересоберите установщик."
}

New-Item -ItemType Directory -Path $TargetPath -Force | Out-Null

# Старые пакеты в папке фида не нужны; чужие файлы не трогаем.
Get-ChildItem -LiteralPath $TargetPath -File -ErrorAction SilentlyContinue |
    Where-Object {
        $_.Name -in @('RELEASES', 'releases.win.json', 'assets.win.json') -or
        $_.Name -like 'MineLauncher-*.nupkg'
    } |
    Remove-Item -Force

$files = @()
$files += $required | ForEach-Object { Join-Path $releases $_ }

# Delta нужны для обновления старых установок; full — только последней версии.
$files += Get-ChildItem -LiteralPath $releases -Filter '*-delta.nupkg' -File | Select-Object -ExpandProperty FullName

$latestFull = Join-Path $releases "MineLauncher-$version-full.nupkg"
if (-not (Test-Path -LiteralPath $latestFull)) {
    throw "В releases нет MineLauncher-$version-full.nupkg. Пересоберите установщик."
}
$files += $latestFull

foreach ($file in $files) {
    $name = Split-Path -Leaf $file
    Copy-Item -LiteralPath $file -Destination (Join-Path $TargetPath $name) -Force
    Write-Host "  + $name"
}

Write-Host ""
Write-Host "Фид версии $version выложен в $TargetPath" -ForegroundColor Green

if ([string]::IsNullOrWhiteSpace($BaseUrl)) {
    Write-Host ""
    Write-Host "Публичный URL папки укажите в launcher.json:" -ForegroundColor Yellow
    Write-Host '  "updateFeedUrl": "https://ваш-домен/путь-к-feed/"'
} else {
    $url = $BaseUrl.TrimEnd('/') + '/'
    Write-Host ""
    Write-Host "Пропишите в %APPDATA%\MineLauncher\launcher.json:" -ForegroundColor Yellow
    Write-Host ('  "updateFeedUrl": "' + $url + '"')
    Write-Host ""
    Write-Host "Проверка после раздачи: $($url)RELEASES должен открываться как текст." -ForegroundColor DarkGray
}
