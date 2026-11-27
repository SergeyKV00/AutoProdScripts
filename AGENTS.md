# AGENTS.md — AutoProdScripts

Краткий гайд для локальных Cursor-агентов. Подробности: [README.md](README.md).

## What this app is / Что это

Windows WPF IDE для ежедневной работы с **ProductionScripts**: выбрать папку репо → ветка от base → SQL → commit/push → **Create PR** в Azure DevOps → ссылка на PR.

Repo: https://github.com/SergeyKV00/AutoProdScripts

## Stack

- **WPF + .NET 8**
- **AvalonEdit** (SQL editor)
- **Git for Windows** — вызов CLI `git` (не LibGit2Sharp-only)
- **Azure DevOps REST** + PAT (MVP)

## Locked decisions

| Тема | Решение |
|------|---------|
| UI | **только русский (RU)** |
| Repos | **один** репозиторий (v1) |
| Distribution | **portable-папка** (не MSI / не forced single-file) |
| Base branch | выбор из local/remote; **persist last selected** (обычно `master`) |
| Auth | PAT в **Windows Credential Manager** / DPAPI |

## Org / paths

- ADO org hint: https://cit-damu.visualstudio.com/
- Пример ProductionScripts: `C:\Users\damumed\source\repos\ProductionScripts`

## Conventions for agents

- **Не коммитить секреты** (PAT, токены, credentials) — ни в код, ни в docs, ни в settings examples.
- UI-строки оставлять **на русском**.
- Тема: читаемость важнее декора — **тёмный UI + приглушённая SQL-подсветка** (см. недавний contrast/SQL theme fix).
- Темы (Вид → Цветовая схема): Тёмная (по умолчанию), Светлая, GTA VI. Цвета только через `DynamicResource` + словари `Themes/*Theme.xaml` (одинаковые ключи); новые цвета добавлять во все три темы. Юмор GTA — только в декоративных подписях, названия функций не менять.
- Не расширять scope без запроса (один репо, portable, git CLI, RU UI).
- Быстрое добавление: `mapping/use-folders.yaml` рядом с exe (в проекте `src/AutoProdScripts/mapping/`, копируется в выход сборки; `USE` → относительная папка в репозитории скриптов). Репозиторий скриптов только читается при анализе и получает сами `.sql`. Конфликты папок с разными `USE` только в отчёте, без автоисправления. «Создать PR» из диалога вызывает существующий Create PR.

## Раздел «Запросы»

- Отдельный функционал, не зависит от git/PR. Только MS SQL Server; логика в `src/AutoProdScripts.Core`, тесты в `tests/`.
- **Только чтение** (временные таблицы разрешены). `ReadOnlyValidator` — белый список: новое разрешать только вместе с тестами на обход; проверку и откат транзакции в `QueryRunner` не убирать.
- Пароли подключений — только Credential Manager. Пароли, значения параметров и результаты не писать в лог и файлы; в тестах только выдуманные данные.
- Цепочки (`Core/Chains`): всё проверяемое заранее — в `ChainPlan` до первого запроса; каждый шаг — своя откатываемая транзакция, данные переносит приложение (параметры и `#таблицы`); обрезанный результат не передавать.
- Не класть элементы (даже пустой `TextBlock`) поверх списков без `IsHitTestVisible="False"`; клики проверять через `InputHitTest`, а не только имитацией событий.
- Условные параметры (`Core/Sql/ConditionalFragments`): `--?` в конце строки или блок `--?{` … `--?}`; без параметра — переключатель `--? #Имя#` / `--?{ #Имя#` (имя с решётками, в запрос не передаётся, в цепочке всегда общий под своим именем); пометки ищутся токенизатором (не в литералах/комментариях). Части выключенных параметров вырезаются **до** `ReadOnlyValidator` (строки становятся пустыми, номера строк сохраняются) — проверяется ровно то, что уйдёт на сервер. В цепочках `ChainPlan` заранее проверяет шаг при любых сочетаниях выключенных параметров.
- Регионы (`Core/Regions`): все базы региона на одном кластере; скрипт хранит только имя базы (`KMIS` → `KMIS_ast`, или с `{region}`). Неполный результат по регионам всегда явно помечать.
- Подключения: среды (PROD/TEST/DEV) убраны — вместо них группы (`DbConnectionProfile.Group`, вложенность через `/`); старое поле `Environment` при загрузке переносится в группу. Тип СУБД — `DbProvider` (пока только SqlServer).
- Explorer (`DbExplorerPanel`): дерево подключений и объектов, загрузка **ленивая** (`Core/Explorer/IDbMetadataProvider`, у SQL Server — только SELECT из `sys.*`, имена только параметрами). Генерация INSERT/UPDATE/DELETE — только текстом; «Редактирование данных» не делаем. Панель на всю высоту раздела, три независимые сворачиваемые секции (`ExplorerSection`: открытые редакторы, подключения, библиотека); какие показывать — Вид → Explorer и «⋯» панели, все сразу скрыть нельзя. Состояние панели — `Core/Workspace/ExplorerStateStore` (`explorer.json`). Выбор в дереве не меняет подключения открытых вкладок.
- Автодополнение (`Core/Completion`): свой лексер терпит незаконченный текст; разбор и подбор — без сервера, с тестами. Схема — `SqlSchemaCache` (объекты один раз, колонки по требованию, только каталожные SELECT провайдера). UI — `Editors/SqlCompletion` (сам при начале слова, после «.», «@», «#»; Ctrl+Пробел). Вставка только по Enter/Tab/щелчку; пробел и знаки закрывают список; Enter на уже набранном целиком слове переводит строку. «USE база» выше курсора переключает подсказки на эту базу.
- У вкладки с подключением к кластеру — своя база (`QueryDocument.Database`), подставляется только при запуске. У шага цепочки так же — `ChainStep.Database` (на копию профиля, только для этого шага).
- Вкладки (`QueryDocument`) ≠ скрипты библиотеки: у вкладки своё подключение, параметры, результаты и запуск. Состояние вкладок — `Core/Workspace/OpenTabsStore` (`open-tabs.json`, только этот ПК, без значений параметров и результатов). У каждой вкладки цепочки свой `ChainView` (`QueryDocument.Chain`); одна и та же цепочка открывается не больше чем в одной вкладке.
- Библиотека — локально в `%AppData%`, без git: скрипт = один JSON с постоянным `Id` (`Core/Library`), личные отметки отдельно в `state.json`.
- Обмен — `*.apsq` (`LibraryExchange`): новые поля с личными данными или привязкой к ПК обязательно вырезать при экспорте; файл при импорте считать недоверенным.

## Build / run (кратко)

```powershell
dotnet restore AutoProdScripts.sln
dotnet run --project src\AutoProdScripts\AutoProdScripts.csproj
```

Portable publish:

```powershell
.\packaging\publish.ps1
# или: dotnet publish ... -r win-x64 --self-contained true -o .\publish\AutoProdScripts
```

Полные команды, структура и Phase TODO — в [README.md](README.md).
