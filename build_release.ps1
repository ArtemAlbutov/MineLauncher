# Builds the self-contained launcher and packs a Velopack installer (win channel).
# MineLauncher.App sets <AssemblyName>MineLauncher</AssemblyName>, so the entry point is MineLauncher.exe.
# Payload goes to ./publish, installers and the release feed to ./releases (both git-ignored).
# Requires the vpk CLI: run `dotnet tool install --global vpk` once (vpk.exe lands in %USERPROFILE%\.dotnet\tools).
#
# Usage: powershell -NoProfile -ExecutionPolicy Bypass -File .\build_release.ps1
#        powershell -NoProfile -ExecutionPolicy Bypass -File .\build_release.ps1 -Version 1.9.0
# The version defaults to <Version> in Directory.Build.props — the same number the app reports and
# puts into its User-Agent. Velopack needs a 3-part semver: -Version 1.6 becomes 1.6.0 automatically.
param(
    [string]$Version = "",
    [string]$Channel = "win",
    [string]$Runtime = "win-x64",
    # Delta packages need the previous .nupkg in ./releases. Off = smaller job, full package only.
    [switch]$NoDelta
)

$ErrorActionPreference = "Stop"

$root = $PSScriptRoot

function Resolve-Tool([string]$name, [string]$fallback, [string]$installHint) {
    # The fallback goes first: a `dotnet` in PATH may be a runtime-only build that cannot resolve global.json.
    if ($fallback -and (Test-Path $fallback)) { return $fallback }
    $command = Get-Command $name -ErrorAction SilentlyContinue
    if (-not $command) { throw "$name не найден. $installHint" }
    return $command.Source
}

# A `dotnet` in PATH can be runtime-only (`dotnet publish` then fails with "application 'publish' does not exist"):
# such a tool is rejected right here and the SDK from .tools is used instead.
function Test-DotnetSdk([string]$exe) {
    if (-not $exe) { return $false }
    $sdks = & $exe --list-sdks 2>$null
    return ($LASTEXITCODE -eq 0) -and ($null -ne $sdks -and @($sdks).Count -gt 0)
}

# Windows PowerShell 5.1 reads a BOM-less .ps1 as ANSI: re-run under pwsh (UTF-8) when it is available.
if ($PSVersionTable.PSEdition -ne 'Core' -and (Get-Command pwsh -ErrorAction SilentlyContinue)) {
    & pwsh -NoProfile -File $PSCommandPath @PSBoundParameters
    exit $LASTEXITCODE
}
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8

function Get-Rid([string]$runtime) {
    # "win-x64" -> "win10-x64": vpk infers the OS from this value (a bare "win-x64" is the packed runtime property).
    if ($runtime -match '^(win|osx|linux)-') { return $runtime -replace '^win-', 'win10-' }
    return $runtime
}

Set-Location $root

# Один источник версии — Directory.Build.props: из него же LauncherVersion берёт номер для UI и User-Agent.
if (-not $Version) {
    $propsPath = Join-Path $root "Directory.Build.props"
    if (-not (Test-Path $propsPath)) { throw "Нет Directory.Build.props: укажите -Version вручную" }

    $propsText = [IO.File]::ReadAllText($propsPath, [Text.Encoding]::UTF8)
    $Version = @(
        ([xml]$propsText).Project.PropertyGroup |
            ForEach-Object { $_.Version } |
            Where-Object { $_ } |
            Select-Object -First 1
    )[0]

    if (-not $Version) { throw "В Directory.Build.props нет <Version>: укажите -Version вручную" }
}

# Vertical versions ("1.6") are rejected by vpk: normalize before anything is built.
if ($Version -notmatch '^\d+\.\d+\.\d+') {
    $parts = $Version.Trim() -split '\.'
    while ($parts.Count -lt 3) { $parts += '0' }
    $Version = $parts[0..2] -join '.'
}

# One toolchain for the whole script: the SDK pinned by global.json sits in .tools and is used first.
$dotnet = Resolve-Tool "dotnet" (Join-Path $root ".tools\dotnet\dotnet.exe") `
    "Установите .NET SDK: https://aka.ms/dotnet/download (или положите SDK в .tools\dotnet)"
if (-not (Test-DotnetSdk $dotnet)) {
    throw "$dotnet не содержит .NET SDK: положите SDK в .tools\dotnet или установите его в систему"
}
$vpk = Resolve-Tool "vpk" (Join-Path $env:USERPROFILE ".dotnet\tools\vpk.exe") `
    "Установите: dotnet tool install --global vpk"
$rid = Get-Rid $Runtime

Write-Host "MineLauncher $Version ($Channel, $Runtime) -> $root\releases" -ForegroundColor Cyan

# A stale payload would pack files of the previous release into the installer.
$publishDir = Join-Path $root "publish"
if (Test-Path $publishDir) { Remove-Item $publishDir -Recurse -Force }
$releasesDir = Join-Path $root "releases"
New-Item -ItemType Directory -Force -Path $releasesDir | Out-Null

# The distributed build carries the Ely.by client secret: as of 2024 Ely.by documents no PKCE/public-client
# flow, so a desktop app has to present client_secret on the token exchange. The value comes from the
# environment; the generated file is git-ignored and removed after publish so it never sits in the checkout.
$releaseSettings = Join-Path $root "src\MineLauncher.App\appsettings.Release.json"
$createdReleaseSettings = $false
if (-not [string]::IsNullOrWhiteSpace($env:ELY_CLIENT_SECRET)) {
    $json = @{ Ely = @{ ClientSecret = $env:ELY_CLIENT_SECRET } } | ConvertTo-Json
    [IO.File]::WriteAllText($releaseSettings, $json, [Text.UTF8Encoding]::new($false))
    $createdReleaseSettings = $true
    Write-Host "Ely.by secret взят из ELY_CLIENT_SECRET." -ForegroundColor DarkGray
}
else {
    Write-Host "ELY_CLIENT_SECRET не задан: вход через Ely.by будет выключен в этом релизе." -ForegroundColor Yellow
}

# Publish has to succeed, otherwise vpk would pack a half-empty folder.
& $dotnet publish "src/MineLauncher.App/MineLauncher.App.csproj" `
    -c Release -r $Runtime --self-contained true `
    -p:Version=$Version -p:FileVersion="$Version.0" -p:AssemblyVersion="$Version.0" `
    -o $publishDir --nologo
if ($LASTEXITCODE -ne 0) { throw "dotnet publish завершился с кодом $LASTEXITCODE" }

if (-not (Test-Path (Join-Path $publishDir "MineLauncher.exe"))) {
    throw "В publish нет MineLauncher.exe: проверьте <AssemblyName> в MineLauncher.App.csproj"
}

# The Ely.by client secret must never reach an installer. Release builds no longer copy
# appsettings.Local.json; this guard catches a stale file and keeps the old risk from coming back.
$localSecret = Join-Path $publishDir "appsettings.Local.json"
if (Test-Path -LiteralPath $localSecret) {
    Remove-Item -LiteralPath $localSecret -Force
    Write-Host "Удалён appsettings.Local.json из publish: секрет Ely.by не должен попадать в пакет." -ForegroundColor Yellow
}

# The distributed secret is expected exactly when the environment supplied it; an empty file would silently
# disable Ely.by login in the installer.
$distributedSecret = Join-Path $publishDir "appsettings.Release.json"
if ($env:ELY_CLIENT_SECRET) {
    if (-not (Test-Path -LiteralPath $distributedSecret)) {
        throw "appsettings.Release.json не попал в publish: вход через Ely.by не будет работать в установщике."
    }

    $distributed = [IO.File]::ReadAllText($distributedSecret, [Text.Encoding]::UTF8) | ConvertFrom-Json
    if ([string]::IsNullOrWhiteSpace($distributed.Ely.ClientSecret)) {
        throw "appsettings.Release.json в publish содержит пустой Ely.by ClientSecret."
    }
}
elseif (Test-Path -LiteralPath $distributedSecret) {
    Write-Host "В publish есть appsettings.Release.json: секрет Ely.by будет в пакете." -ForegroundColor Yellow
}

# Keep the secret out of the working tree after the build (only the copy inside publish is intended).
if ($createdReleaseSettings -and (Test-Path -LiteralPath $releaseSettings)) {
    Remove-Item -LiteralPath $releaseSettings -Force
}

$packArgs = @(
    "pack",
    "--packId", "MineLauncher",
    "--packVersion", $Version,
    "--packDir", $publishDir,
    "--mainExe", "MineLauncher.exe",
    "--packTitle", "MineLauncher",
    "--outputDir", $releasesDir,
    "--channel", $Channel,
    "--runtime", $rid
)
# vpk 1.2 has no --noDelta switch: delta generation is controlled by --delta <MODE>.
if ($NoDelta) { $packArgs += @("--delta", "None") }

& $vpk @packArgs
if ($LASTEXITCODE -ne 0) { throw "vpk pack завершился с кодом $LASTEXITCODE" }

Write-Host ""
Write-Host "Готово: MineLauncher $Version." -ForegroundColor Green

# Only the current version's files: older .nupkg stay in ./releases for future delta packages.
$fixedNames = @('RELEASES', "assets.$Channel.json", "releases.$Channel.json", 'MineLauncher-win-Setup.exe', 'MineLauncher-win-Portable.zip')
$versionTag = '-' + $Version
$artifacts = @(Get-ChildItem $releasesDir -File |
    Where-Object { $fixedNames -contains $_.Name -or $_.Name.Contains($versionTag) } |
    Select-Object -ExpandProperty Name |
    Sort-Object)

Write-Host "Файлы этого релиза (манифесты нужны, если обновления будут раздаваться):"
$artifacts | ForEach-Object { Write-Host "  $_" }
Write-Host ('Не удаляйте старые *.nupkg из releases: они нужны vpk для delta при следующем релизе.') -ForegroundColor DarkGray
