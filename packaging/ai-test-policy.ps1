# Разрешает ИИ одну базу одного подключения: пишет ai-policy.json, пока в приложении нет окна настроек.
# Только для тестовых баз. Подключение должно быть уже создано в разделе «Запросы».
# Пример: .\packaging\ai-test-policy.ps1 -Connection "LocalDB" -Database "AiDemo"
param(
    [Parameter(Mandatory)][string]$Connection,
    [Parameter(Mandatory)][string]$Database,
    [string]$Directory = (Join-Path $env:APPDATA "AutoProdScripts")
)
$ErrorActionPreference = "Stop"
$policyPath = Join-Path $Directory "ai-policy.json"
if (Test-Path $policyPath) { throw "Файл уже есть: $policyPath. Скрипт его не меняет; чтобы начать заново, переименуйте его." }

$all = [IO.File]::ReadAllText((Join-Path $Directory "connections.json")) | ConvertFrom-Json
$found = @($all | Where-Object { $_.Name -eq $Connection })
if ($found.Count -ne 1) { throw "Подключение «$Connection» не найдено." }
$profile1 = $found[0]
if ($profile1.ExtraParameters) { throw "У подключения заданы дополнительные параметры: для проверки создайте подключение без них." }

# Отпечаток адреса: если подключение направят на другой сервер, разрешение перестанет действовать.
$address = $profile1.Server.Trim()
if ($profile1.Port -and -not $address.Contains(",")) { $address = "$address,$($profile1.Port)" }
$sha = [Security.Cryptography.SHA256]::Create()
$print = -join ($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($address.ToUpperInvariant())) | ForEach-Object { $_.ToString("X2") })

$policy = [ordered]@{
    Format = 1
    Version = 1
    Connections = @([ordered]@{
        ConnectionId = $profile1.Id
        ServerFingerprint = $print
        Databases = @($Database)
        AllowObjectDefinitions = $false
        AllowAiQueriesWithoutConfirmation = $false
    })
}
[IO.File]::WriteAllText($policyPath, ($policy | ConvertTo-Json -Depth 5))
Write-Host "Готово: ИИ разрешена база «$Database» подключения «$Connection»." -ForegroundColor Green
Write-Host "Отозвать разрешение: удалите $policyPath"
