<#
    Сборка пакета панели DayZPulse для Linux.

    Публикует self-contained сборку под linux-x64 в один tar.gz:
      dayzpulse-linux-x64.tar.gz
        DayZPulse            (исполняемый файл)
        wwwroot/...          (веб-часть)
        install-linux.sh     (установщик: /opt + systemd)

    Запуск (из корня проекта):
      powershell -ExecutionPolicy Bypass -File linux\build-linux.ps1
      powershell -ExecutionPolicy Bypass -File linux\build-linux.ps1 -Version 2.3.0

    Архив кладётся в dist\upload\.
#>
param(
    [string]$Version = "",
    [string]$Arch    = "x64",
    [string]$Runtime = ""
)

$ErrorActionPreference = "Stop"
[Console]::OutputEncoding = [Text.Encoding]::UTF8
$ProgressPreference = "SilentlyContinue"

# На этой машине IPv6 без рабочего маршрута: .NET иначе падает при
# скачивании runtime-пакетов с nuget.org.
if (-not $env:DOTNET_SYSTEM_NET_DISABLEIPV6) { $env:DOTNET_SYSTEM_NET_DISABLEIPV6 = '1' }

$linuxDir = $PSScriptRoot
$root     = Split-Path -Parent $linuxDir
$project  = Join-Path $root 'DayZPulse.csproj'
$out      = Join-Path $root 'dist\upload'
$appDir   = Join-Path $root 'dist\linux-app'
$stage    = Join-Path $env:TEMP ("dayzpulse-linux-" + [Guid]::NewGuid().ToString("N"))

if ([string]::IsNullOrWhiteSpace($Runtime)) { $Runtime = "linux-$Arch" }

if ([string]::IsNullOrWhiteSpace($Version)) {
    $match = Select-String -Path $project -Pattern '<Version>([^<]+)</Version>' | Select-Object -First 1
    $Version = if ($match) { $match.Matches[0].Groups[1].Value } else { "0.0.0" }
}

New-Item -ItemType Directory -Force -Path $out   | Out-Null
New-Item -ItemType Directory -Force -Path $stage | Out-Null

Write-Host "==> Публикация панели для $Runtime (self-contained, многофайловая)" -ForegroundColor Cyan

# Многофайловая публикация нужна для обновления по изменившимся файлам:
# панель качает только DayZPulse.dll (пара МБ), а не весь пакет (~100 МБ).
$publishArgs = @(
    $project,
    '-c', 'Release',
    '-f', 'net10.0',
    '-r', $Runtime,
    '--self-contained', 'true',
    '-p:PublishSingleFile=false',
    '-p:DebugType=None',
    '-p:DebugSymbols=false',
    "-p:Version=$Version",
    "-p:InformationalVersion=$Version",
    '-o', $appDir
)

if (Test-Path $appDir) { Remove-Item $appDir -Recurse -Force }
& dotnet publish @publishArgs
if ($LASTEXITCODE -ne 0) { throw "Публикация завершилась с кодом $LASTEXITCODE" }

$exe = Join-Path $appDir 'DayZPulse'
if (-not (Test-Path $exe)) {
    throw "Не найден исполняемый файл панели в $appDir"
}

# Файлы, не нужные в поставке.
Get-ChildItem $appDir -Recurse -File -Include '*.pdb' -ErrorAction SilentlyContinue | Remove-Item -Force -ErrorAction SilentlyContinue

# Готовим установочный архив из ПАПКИ публикации (первичная установка).
# Установщик кладём только в архив: в каталоге обновления ему не место —
# иначе панель считала бы его «изменившимся» файлом и тянула бы снова.
Copy-Item (Join-Path $linuxDir 'install-linux.sh') $stage -Force
Copy-Item (Join-Path $appDir '*') $stage -Recurse -Force

$archive = Join-Path $out "dayzpulse-linux-$Arch.tar.gz"
if (Test-Path $archive) { Remove-Item $archive -Force }

Write-Host "==> Упаковка архива" -ForegroundColor Cyan
# tar есть в Windows 10+ (bsdtar) — отдельные утилиты не нужны.
& tar -czf $archive -C $stage .
if ($LASTEXITCODE -ne 0) { throw "Не удалось создать архив (tar): код $LASTEXITCODE" }

Remove-Item $stage -Recurse -Force

# Сразу собираем и манифест обновления по этой же публикации: иначе файлы
# обновления и манифест расходятся, и панель «обновляется» на старые файлы.
Write-Host "==> Манифест обновления панели (Linux)" -ForegroundColor Cyan
& powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $root 'dist\build-panel-files.ps1') `
    -Platform linux -Version $Version -AppDir $appDir
if ($LASTEXITCODE -ne 0) { throw "Не удалось собрать манифест обновления (код $LASTEXITCODE)" }

$mb = [Math]::Round((Get-Item $archive).Length / 1MB, 1)
Write-Host ""
Write-Host "Готово: $archive ($mb МБ)" -ForegroundColor Green
Write-Host "Установка на сервере:" -ForegroundColor Cyan
Write-Host "  tar -xzf dayzpulse-linux-$Arch.tar.gz -C /tmp/dzp && sudo /tmp/dzp/install-linux.sh /tmp/dzp/dayzpulse-linux-$Arch.tar.gz"
