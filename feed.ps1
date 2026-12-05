#requires -Version 5.1
<#
.SYNOPSIS
    Один файл для фида: обновить папку feed и выложить её на Netlify.

.DESCRIPTION
    После build_release.ps1 запустите:

        .\feed.ps1

    Скрипт сам:
      1. копирует RELEASES, releases.win.json, assets.win.json, последний full и все delta в .\feed;
      2. пакует feed в zip и отправляет на Netlify;
      3. ждёт, пока деплой станет ready;
      4. проверяет, что живой releases.win.json отдаёт новую версию.

    Токен и Site ID нужны один раз. Положите их в netlify.local.json рядом со скриптом:

        { "token": "ваш personal access token", "siteId": "id сайта" }

    Токен: app.netlify.com -> User settings -> Applications -> New access token.
    Site ID: Site configuration -> General -> Site ID.

.PARAMETER Build
    Сначала собрать установщик (build_release.ps1), потом обновить фид.

.PARAMETER NoDeploy
    Только пересобрать папку feed, никуда не выкладывать.

.EXAMPLE
    .\feed.ps1 -Build
#>
[CmdletBinding()]
param(
    [switch]$Build,
    [switch]$NoDeploy
)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot

if ($Build) {
    Write-Host 'Сборка установщика...' -ForegroundColor Cyan
    & (Join-Path $root 'build_release.ps1')
    if ($LASTEXITCODE -ne 0) {
        throw "build_release.ps1 завершился с кодом $LASTEXITCODE"
    }
}

Write-Host 'Обновление папки feed...' -ForegroundColor Cyan
& (Join-Path $root 'publish_feed.ps1') -TargetPath (Join-Path $root 'feed')

if ($NoDeploy) {
    Write-Host 'Готово: папка feed обновлена, деплой пропущен (-NoDeploy).' -ForegroundColor Green
    return
}

Write-Host 'Деплой на Netlify...' -ForegroundColor Cyan
& (Join-Path $root 'deploy_feed.ps1')

Write-Host 'Готово: фид обновлён и проверен.' -ForegroundColor Green
