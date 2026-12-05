#requires -Version 5.1
<#
.SYNOPSIS
    Деплой папки feed на Netlify по файловому API: без zip, без сборки сайта.

.DESCRIPTION
    Использует digest-деплой Netlify: создаёт деплой с SHA-1 всех файлов, загружает только те,
    которых нет у сервера, и ждёт публикации. Не запускает build-команды сайта и не ограничен
    размером zip.

    Токен и Site ID берутся по порядку: параметры -> netlify.local.json -> переменные окружения.
#>
[CmdletBinding()]
param(
    [string]$Token,
    [string]$SiteId,
    [string]$SiteUrl = 'https://minelauncher-feed.netlify.app/',
    [string]$FeedPath,
    [int]$TimeoutSeconds = 900
)

$ErrorActionPreference = 'Stop'
if ([string]::IsNullOrWhiteSpace($FeedPath)) { $FeedPath = Join-Path $PSScriptRoot 'feed' }
$api = 'https://api.netlify.com/api/v1'

$localConfig = Join-Path $PSScriptRoot 'netlify.local.json'
if (Test-Path -LiteralPath $localConfig) {
    $config = Get-Content -LiteralPath $localConfig -Raw | ConvertFrom-Json
    if ([string]::IsNullOrWhiteSpace($Token)) { $Token = $config.token }
    if ([string]::IsNullOrWhiteSpace($SiteId)) { $SiteId = $config.siteId }
}

if ([string]::IsNullOrWhiteSpace($Token)) { $Token = $env:NETLIFY_AUTH_TOKEN }
if ([string]::IsNullOrWhiteSpace($SiteId)) { $SiteId = $env:NETLIFY_SITE_ID }

if ([string]::IsNullOrWhiteSpace($Token) -or [string]::IsNullOrWhiteSpace($SiteId)) {
    throw @"
Нужны токен и Site ID (один раз). Создайте рядом со скриптом netlify.local.json:

  { "token": "personal access token", "siteId": "project id" }

Токен: User settings -> Applications -> Personal access tokens
Site ID: Project configuration -> General -> Project details -> Project ID
"@
}

if (-not (Test-Path -LiteralPath $FeedPath)) {
    throw "Нет папки $FeedPath. Сначала выполните publish_feed.ps1 -TargetPath .\feed"
}

$headers = @{ Authorization = "Bearer $Token" }
$files = @(Get-ChildItem -LiteralPath $FeedPath -File)
if ($files.Count -eq 0) {
    throw "Папка $FeedPath пуста: нечего выкладывать."
}

# SHA-1 содержимого — так Netlify понимает, какие файлы уже есть, и просит только недостающие.
$manifest = @{}
$byHash = @{}
foreach ($file in $files) {
    $hash = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA1).Hash.ToLowerInvariant()
    $manifest['/' + $file.Name] = $hash
    $byHash[$hash] = $file.FullName
}

$body = @{ files = $manifest } | ConvertTo-Json -Depth 6 -Compress

Write-Host "Создание деплоя ($($files.Count) файлов, $([math]::Round((($files | Measure-Object Length -Sum).Sum) / 1MB, 1)) МБ)..."
$deploy = Invoke-RestMethod -Uri "$api/sites/$SiteId/deploys" -Method Post -Headers $headers `
    -ContentType 'application/json' -Body $body -TimeoutSec 120

$deployId = $deploy.id
if ([string]::IsNullOrWhiteSpace($deployId)) {
    throw "Netlify не вернул id деплоя."
}
Write-Host "Деплой $deployId создан."

$required = @($deploy.required)
if ($required.Count -gt 0) {
    Write-Host "Загрузка файлов: $($required.Count) из $($files.Count)"
    $index = 0
    foreach ($hash in $required) {
        $index++
        $path = $byHash[$hash]
        if ([string]::IsNullOrWhiteSpace($path)) {
            throw "Netlify запросил неизвестный файл $hash"
        }

        $size = [math]::Round((Get-Item -LiteralPath $path).Length / 1MB, 1)
        Write-Host "  [$index/$($required.Count)] $(Split-Path -Leaf $path) ($size МБ)"

        Invoke-RestMethod -Uri "$api/deploys/$deployId/files/$hash" -Method Put -Headers $headers `
            -ContentType 'application/octet-stream' -InFile $path -TimeoutSec 600 | Out-Null
    }
} else {
    Write-Host 'Все файлы уже есть на сервере, загрузка не нужна.'
}

Write-Host 'Жду публикацию...'
$deadline = (Get-Date).AddSeconds($TimeoutSeconds)
$state = 'uploaded'
while ((Get-Date) -lt $deadline) {
    $current = Invoke-RestMethod -Uri "$api/deploys/$deployId" -Headers $headers -TimeoutSec 60
    $state = $current.state
    if ($state -eq 'ready') { break }
    if ($state -eq 'error') { throw 'Netlify деплой завершился ошибкой. Смотрите Deploys в панели.' }
    Start-Sleep -Seconds 3
}

if ($state -ne 'ready') {
    throw "Деплой не стал ready за $TimeoutSeconds с (последнее состояние: $state)."
}

Write-Host 'Деплой опубликован, проверяю живой фид...' -ForegroundColor Green
$manifestLive = Invoke-RestMethod -Uri ($SiteUrl.TrimEnd('/') + '/releases.win.json') -TimeoutSec 60
$latest = $manifestLive.Assets | ForEach-Object { [version]$_.Version } | Sort-Object -Descending | Select-Object -First 1
Write-Host "Фид отдаёт версию $latest" -ForegroundColor Green

