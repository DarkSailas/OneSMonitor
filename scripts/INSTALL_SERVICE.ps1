# ==============================================================================
# Параметры службы (Настройте для конкретного проекта)
# ==============================================================================
$serviceName = "OneSMonitor"
$displayName = "1C Monitoring Service (OneSMonitor)"
$description = "Приложение для мониторинга кластеров 1С, баз данных и системных ресурсов"
$exeName = "OneSMonitor.Api.exe"
$requiresDotNet10 = $true
$domainAccountWarning = "ВАЖНО: По умолчанию служба создана от имени 'LocalSystem'. Если вы используете WMI для удаленного мониторинга других серверов, вам может потребоваться сменить пользователя на доменную учетную запись в services.msc."

# ==============================================================================
# Общая логика установки службы Windows (.NET Core / .NET 10)
# ==============================================================================

# 1. Проверка прав администратора
$currentPrincipal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $currentPrincipal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    Write-Error "Скрипт должен быть запущен от имени Администратора!"
    Read-Host "Нажмите Enter для выхода..."
    exit
}

# 2. Проверка наличия .NET Runtime (если требуется)
if ($requiresDotNet10) {
    $dotnetRuntimes = dotnet --list-runtimes 2>$null
    if (-not $dotnetRuntimes) {
        Write-Warning "Не удалось проверить наличие .NET Runtime. Убедитесь, что .NET 10 установлен."
        $confirm = Read-Host "Продолжить установку? (y/N)"
        if ($confirm -ne 'y') { exit }
    } elseif ($dotnetRuntimes -notmatch 'Microsoft\.NETCore\.App\s+10\.') {
        Write-Warning "Не найден .NET 10 Runtime. Установленные версии:"
        $dotnetRuntimes | ForEach-Object { Write-Host "  $_" }
        $confirm = Read-Host "Продолжить установку? (y/N)"
        if ($confirm -ne 'y') { exit }
    } else {
        Write-Host ".NET Runtime 10 найден." -ForegroundColor Green
    }
}

# 3. Определение пути к приложению (текущая папка)
$workDir = Get-Location
$exePath = Join-Path $workDir $exeName

if (-not (Test-Path $exePath)) {
    # Попробуем найти в родительских папках (на случай запуска из папки scripts)
    $parentDir = Split-Path $workDir -Parent
    $exePath = Join-Path $parentDir $exeName
    if (-not (Test-Path $exePath)) {
        # Попробуем найти в publish
        $publishPath = Join-Path $workDir "publish\$exeName"
        if (Test-Path $publishPath) {
            $exePath = $publishPath
            $workDir = Join-Path $workDir "publish"
        } else {
            $publishPathParent = Join-Path $parentDir "publish\$exeName"
            if (Test-Path $publishPathParent) {
                $exePath = $publishPathParent
                $workDir = Join-Path $parentDir "publish"
            } else {
                Write-Error "Файл $exeName не найден в текущей папке или папке publish!"
                Read-Host "Нажмите Enter для выхода..."
                exit
            }
        }
    } else {
        $workDir = $parentDir
    }
}

Write-Host "--- Установка службы: $displayName ---" -ForegroundColor Cyan
Write-Host "Рабочий каталог: $workDir" -ForegroundColor Gray
Write-Host "Исполняемый файл: $exePath" -ForegroundColor Gray

# 4. Удаление старой службы, если она существует
$existingService = Get-Service $serviceName -ErrorAction SilentlyContinue
if ($existingService) {
    Write-Host "Найдена существующая служба '$serviceName'. Удаление..." -ForegroundColor Yellow
    Stop-Service $serviceName -ErrorAction SilentlyContinue
    Start-Sleep -Seconds 2
    
    # Проверяем путь, чтобы не удалить чужую службу случайно
    $svcCheck = sc.exe qc $serviceName 2>$null
    if ($svcCheck -match [regex]::Escape($exeName)) {
        sc.exe delete $serviceName | Out-Null
        Start-Sleep -Seconds 2
        Write-Host "Предыдущая служба удалена." -ForegroundColor Green
    } else {
        Write-Warning "Служба '$serviceName' существует, но имя исполняемого файла не совпадает."
        $confirm = Read-Host "Всё равно удалить существующую службу? (y/N)"
        if ($confirm -eq 'y') {
            sc.exe delete $serviceName | Out-Null
            Start-Sleep -Seconds 2
        } else {
            Write-Error "Установка прервана."
            Read-Host "Нажмите Enter для выхода..."
            exit
        }
    }
}

# 5. Создание новой службы
Write-Host "Создание службы..." -ForegroundColor Green
New-Service -Name $serviceName `
            -BinaryPathName "`"$exePath`"" `
            -DisplayName $displayName `
            -Description $description `
            -StartupType Automatic

# 6. Установка рабочей директории службы в реестре
$registryPath = "HKLM:\System\CurrentControlSet\Services\$serviceName"
Set-ItemProperty -Path $registryPath -Name "ImagePath" -Value "`"$exePath`""
Set-ItemProperty -Path $registryPath -Name "Description" -Value $description

Write-Host "`nСлужба создана." -ForegroundColor White
if ($domainAccountWarning) {
    Write-Host $domainAccountWarning -ForegroundColor Magenta
}

# 7. Запуск службы
Write-Host "`nЗапуск службы..." -ForegroundColor Gray
Start-Service $serviceName -ErrorAction SilentlyContinue

# 8. Проверка статуса
Start-Sleep -Seconds 3
$svcStatus = Get-Service $serviceName -ErrorAction SilentlyContinue
if ($svcStatus.Status -eq 'Running') {
    Write-Host "`n--- Установка завершена! Служба запущена. ---" -ForegroundColor Green
} else {
    Write-Warning "Служба установлена, но не запустилась. Статус: $($svcStatus.Status)"
    Write-Host "Проверьте журнал событий Windows (Event Viewer) для диагностики."
}

Read-Host "`nНажмите Enter для завершения..."
