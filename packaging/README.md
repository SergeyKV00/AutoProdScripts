# Packaging

Портативная сборка (копируемая папка):

```powershell
.\publish.ps1
```

Кроме приложения скрипт публикует сервер MCP в подпапку `mcp`. Другая папка назначения: `.\publish.ps1 -Out D:\AutoProdScripts`.

`ai-test-policy.ps1` разрешает ИИ одну тестовую базу без окна приложения; обычно это делают в «Настройки → ИИ → Доступ к базам».

Эквивалент (без сервера MCP):

```powershell
dotnet publish ..\src\AutoProdScripts\AutoProdScripts.csproj -c Release -r win-x64 --self-contained true -o ..\publish\AutoProdScripts
```
