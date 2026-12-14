<#
.SYNOPSIS
Запускает локальный стенд для проверки загрузки файлов на /playground.

.DESCRIPTION
Run запускает PostgreSQL и MinIO через Compose, File Service по профилю http и Next.js.
Debug поднимает зависимости и Next.js. File Service запускается кнопкой Debug в Rider.
Оба режима печатают новый тестовый JWT на 30 минут. Скопируй его в поле «Тестовый JWT».
Если сервис уже работает на нужном порту, скрипт проверяет его и использует текущий экземпляр.
Ctrl+C останавливает только процессы, созданные этим запуском скрипта.

.EXAMPLE
.\DirectoryService\scripts\start-file-playground.ps1

.EXAMPLE
.\DirectoryService\scripts\start-file-playground.ps1 -Mode Debug
#>
[CmdletBinding()]
param(
    [ValidateSet('Run', 'Debug')]
    [string]$Mode = 'Run'
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$repoRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..'))
$compose = Join-Path $repoRoot 'docker-compose.yml'
$fileProject = Join-Path $repoRoot 'FileService\FileService\FileService.Web\FileService.Web.csproj'
$client = Join-Path $repoRoot 'client'
$fileServiceUrl = 'http://localhost:5256'
$playgroundUrl = 'http://localhost:3001/playground'
$logDirectory = Join-Path ([IO.Path]::GetTempPath()) "file-playground-$PID"
$started = [Collections.Generic.List[Diagnostics.Process]]::new()

function Test-PortInUse([int]$Port) {
    return [Net.NetworkInformation.IPGlobalProperties]::GetIPGlobalProperties().
        GetActiveTcpListeners().Port -contains $Port
}

function New-PlaygroundJwt {
    # У тестового владельца постоянный UUID, чтобы после перезапуска можно было открыть его прежние файлы.
    $testUserId = '51bcde41-55b4-4a46-8424-2fe2d245f1ff'
    $settings = Join-Path ([IO.Path]::GetTempPath()) "file-playground-jwt-$([guid]::NewGuid().ToString('N')).json"
    try {
        # dotnet user-jwts записывает параметры схемы в JSON. Направляем эту запись во временный файл.
        [IO.File]::WriteAllText($settings, '{}')
        $jwtArguments = @(
            'user-jwts', 'create', '--project', $fileProject,
            '--appsettings-file', $settings, '--audience', $fileServiceUrl,
            '--name', $testUserId, '--valid-for', '30m', '--output', 'token'
        )
        $jwt = (& dotnet.exe @jwtArguments | Out-String).Trim()
        if ($LASTEXITCODE -ne 0 -or $jwt -notmatch '^[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+$') {
            throw 'Не удалось создать тестовый JWT для File Service.'
        }

        return $jwt
    } finally {
        Remove-Item -LiteralPath $settings -Force -ErrorAction SilentlyContinue
    }
}

function Start-PlaygroundProcess {
    param([string]$Name, [string]$Command, [string]$Arguments, [string]$Directory)

    # Логи пишутся в отдельные файлы, а окно со скриптом управляет обоими процессами.
    New-Item -ItemType Directory -Path $logDirectory -Force | Out-Null
    $startOptions = @{
        FilePath = $Command
        ArgumentList = $Arguments
        WorkingDirectory = $Directory
        WindowStyle = 'Hidden'
        RedirectStandardOutput = Join-Path $logDirectory "$Name.log"
        RedirectStandardError = Join-Path $logDirectory "$Name.error.log"
        PassThru = $true
    }

    $child = Start-Process @startOptions
    $started.Add($child)
    Write-Host "Запускаю $Name. Логи в $logDirectory"
    return $child
}

function Wait-PlaygroundService {
    param(
        [string]$Url,
        [string]$Marker,
        [Diagnostics.Process]$Child
    )

    $deadline = (Get-Date).AddSeconds(60)
    do {
        if ($Child -and $Child.HasExited) {
            throw "Процесс завершился при запуске. Логи в $logDirectory"
        }

        try {
            $response = Invoke-WebRequest -Uri $Url -UseBasicParsing -TimeoutSec 4
            if ($response.StatusCode -eq 200 -and $response.Content -like "*$Marker*") {
                return
            }
        } catch {
            # HTTP ещё может быть недоступен, пока сервис собирается или подключается к зависимостям.
        }

        Start-Sleep -Seconds 1
    } while ((Get-Date) -lt $deadline)

    $hint = if ($Child) { "Логи в $logDirectory" } else { 'Проверь, какой процесс занимает порт.' }
    throw "Сервис не готов на $Url. $hint"
}

try {
    Write-Host 'Запускаю PostgreSQL и MinIO в Docker.'
    & docker.exe compose --project-directory $repoRoot -f $compose up -d --wait --wait-timeout 60 postgres minio
    if ($LASTEXITCODE -ne 0) {
        throw 'Docker Compose не смог запустить PostgreSQL и MinIO. Проверь Docker Desktop и вывод выше.'
    }

    # Выпускаем JWT до старта File Service, чтобы при первом запуске ключ уже появился в User Secrets.
    $playgroundJwt = New-PlaygroundJwt
    $backend = $null
    $backendRunning = Test-PortInUse 5256
    if (-not $backendRunning -and $Mode -eq 'Run') {
        $arguments = "run --project `"$fileProject`" --launch-profile http"
        $backend = Start-PlaygroundProcess 'file-service' 'dotnet.exe' $arguments (Split-Path $fileProject)
    }
    if ($backend -or $backendRunning) {
        Wait-PlaygroundService "$fileServiceUrl/health/ready" 'Healthy' $backend
        Write-Host "File Service готов на $fileServiceUrl"
    }

    $frontend = $null
    if (-not (Test-PortInUse 3001)) {
        # У Next.js свой backend URL. Задаём его только для запускаемого процесса.
        $previousUrl = [Environment]::GetEnvironmentVariable('FILE_SERVICE_URL', 'Process')
        try {
            [Environment]::SetEnvironmentVariable('FILE_SERVICE_URL', $fileServiceUrl, 'Process')
            $frontend = Start-PlaygroundProcess 'next' 'cmd.exe' '/d /c npm.cmd run dev -- --hostname 127.0.0.1 --port 3001' $client
        } finally {
            [Environment]::SetEnvironmentVariable('FILE_SERVICE_URL', $previousUrl, 'Process')
        }
    }
    Wait-PlaygroundService $playgroundUrl 'file-upload-title' $frontend
    Write-Host "Playground доступен по адресу $playgroundUrl"
    Write-Host 'Скопируй токен в поле «Тестовый JWT» (действует 30 минут):'
    Write-Host $playgroundJwt

    if ($Mode -eq 'Debug' -and -not $backendRunning) {
        Write-Host 'В Rider выбери FileService: http и нажми Debug.'
    } elseif ($Mode -eq 'Debug') {
        Write-Host 'Порт 5256 уже занят File Service. Для запуска отладки используй его сессию Rider или сначала освободи порт.'
    }

    if ($started.Count -gt 0) {
        Write-Host 'Ctrl+C остановит процессы, запущенные этим скриптом.'
        while ($true) {
            foreach ($child in $started) {
                if ($child.HasExited) {
                    throw "Один из процессов завершился. Логи в $logDirectory"
                }
            }
            Start-Sleep -Seconds 1
        }
    }
} finally {
    foreach ($child in $started) {
        if (-not $child.HasExited) {
            # dotnet run и npm запускают дочерние процессы, включая сами HTTP-серверы.
            & taskkill.exe /PID $child.Id /T /F 2>$null | Out-Null
        }
    }
}
