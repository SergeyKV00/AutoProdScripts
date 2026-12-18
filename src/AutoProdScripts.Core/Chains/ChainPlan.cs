using AutoProdScripts.Core.Execution;
using AutoProdScripts.Core.Library;
using AutoProdScripts.Core.Sql;
using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace AutoProdScripts.Core.Chains;

/// <summary>Параметр шага и откуда он берётся.</summary>
/// <param name="FromStep">Номер шага-источника с нуля; null — общий параметр.</param>
public sealed record StepInput(string Parameter, int? FromStep, string Source);

/// <summary>Плейсхолдер шаблона и откуда берётся его значение.</summary>
/// <param name="FromStep">Номер шага-источника с нуля; null — общий параметр.</param>
/// <param name="Source">Колонка шага или имя общего параметра.</param>
/// <param name="Unchecked">
/// Источник найден сам, а эти шаги заранее не показывают всех колонок (SELECT *): если такая колонка окажется
/// и там, источник неоднозначен.
/// </param>
public sealed record TemplateField(string Name, int? FromStep, string Source, IReadOnlyList<int> Unchecked);

public sealed record PlannedTemplate(SqlTemplate Text, IReadOnlyList<TemplateField> Fields);

/// <param name="Preview">Текст шага для показа: без частей выключенных параметров и без пустых строк на их месте.</param>
/// <param name="Template">Задан у шага «Формирование SQL»; такой шаг на сервер не отправляется.</param>
public sealed record PlannedStep(
    ChainStep Step,
    LibraryScript Script,
    IReadOnlyList<StepInput> Inputs,
    IReadOnlyList<int> TableSources,
    string Preview,
    PlannedTemplate? Template = null);

/// <summary>
/// Разбор цепочки до обращения к серверам: всё, что можно проверить заранее, проверяется здесь.
/// </summary>
/// <param name="OptionalParameters">
/// Общие параметры, которые можно выключить: во всех шагах они стоят только в условных частях («--?»).
/// </param>
public sealed partial record ChainPlan(
    IReadOnlyList<PlannedStep> Steps,
    IReadOnlyList<ScriptParameter> CommonParameters,
    IReadOnlyList<string> Problems,
    IReadOnlySet<string> OptionalParameters)
{
    /// <summary>Сочетаний выключенных параметров шага, проверяемых полностью; при большем числе — по одному и все сразу.</summary>
    private const int MaxCheckedOptional = 6;

    public bool IsValid => Problems.Count == 0;

    /// <param name="disabled">
    /// Выключенные общие параметры. У шагов из скриптов убираются их условные части — <see cref="PlannedStep.Script"/>
    /// содержит уже тот текст, который будет выполнен.
    /// </param>
    public static ChainPlan Build(LibraryChain chain, Func<Guid, LibraryScript?> findScript, IReadOnlySet<string>? disabled = null)
    {
        var steps = new List<PlannedStep>();
        var common = new List<ScriptParameter>();
        var problems = new List<string>();
        var outputs = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        // Место в steps по номеру шага цепочки: пока есть ошибки, они могут не совпадать.
        var places = new Dictionary<int, int>();
        // Общий параметр можно выключить, только если он условный во всех шагах, где берётся.
        var optional = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        // Имена параметров в SQL Server не зависят от регистра — и набор выключенных тоже.
        var disabledNames = (disabled ?? new HashSet<string>()).ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (chain.Steps.Count == 0)
            problems.Add("В цепочке нет шагов.");

        for (var index = 0; index < chain.Steps.Count; index++)
        {
            var step = chain.Steps[index];
            var title = $"Шаг {index + 1}";
            var script = step.Inline?.Clone() ?? findScript(step.ScriptId)?.Clone();
            if (step.Inline is not null && string.IsNullOrWhiteSpace(script!.Name))
                script.Name = $"Скрипт шага {index + 1}";
            if (script is null)
            {
                problems.Add($"{title}: не выбран скрипт или он удалён из библиотеки.");
                continue;
            }

            if (step.IsTemplate)
            {
                // Источники находим после остальных шагов: нужны все общие параметры.
                places[index] = steps.Count;
                steps.Add(new PlannedStep(step, script, [], [], script.Sql, new PlannedTemplate(SqlTemplate.Parse(script.Sql), [])));
                continue;
            }

            var layout = ConditionalFragments.Find(script.Sql);
            if (!layout.IsValid)
            {
                problems.Add($"{title} «{script.Name}»: {layout.Errors[0]}");
                continue;
            }

            var analysis = ReadOnlyValidator.Analyze(script.Sql);
            if (!analysis.IsAllowed)
            {
                problems.Add($"{title} «{script.Name}» не прошёл проверку «только чтение»: {analysis.Violations[0]}");
                continue;
            }

            // Параметры шага и его переключатели («#Имя#»): переключатель — всегда общий, под своим именем.
            var names = ConditionalFragments.WithSwitches(analysis.Parameters, layout);

            // Имя общего параметра для каждого параметра шага (кроме взятых из других шагов).
            var commonNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var name in names)
            {
                if (ConditionalFragments.IsSwitch(name))
                {
                    commonNames[name] = name;
                    continue;
                }

                var binding = step.Bindings.FirstOrDefault(b => Same(b.Parameter, name));
                if (binding?.FromStep is null)
                    commonNames[name] = string.IsNullOrWhiteSpace(binding?.Source) ? name : binding.Source.Trim();
            }

            var stepOptional = names.Where(n => commonNames.ContainsKey(n) && layout.IsOptional(n)).ToList();
            if (CheckCombinations(script.Sql, layout, stepOptional) is { } broken)
            {
                problems.Add($"{title} «{script.Name}»: {broken}");
                continue;
            }

            var off = stepOptional.Where(n => disabledNames.Contains(commonNames[n])).ToList();
            var run = analysis;
            var preview = layout.Preview(script.Sql, off);
            if (off.Count > 0)
            {
                script.Sql = layout.Apply(script.Sql, off);
                run = ReadOnlyValidator.Analyze(script.Sql);
            }

            var inputs = new List<StepInput>();
            foreach (var name in names)
            {
                if (commonNames.TryGetValue(name, out var shared))
                    optional[shared] = optional.GetValueOrDefault(shared, true) && layout.IsOptional(name);

                // Выключенный параметр в запрос не идёт, но в списке общих остаётся — его можно включить.
                // Переключатель в запрос не идёт никогда.
                var used = run.Parameters.Contains(name, StringComparer.OrdinalIgnoreCase);

                var binding = ConditionalFragments.IsSwitch(name) ? null : step.Bindings.FirstOrDefault(b => Same(b.Parameter, name));
                if (binding?.FromStep is { } sourceId)
                {
                    var source = chain.Steps.FindIndex(s => s.Id == sourceId);
                    if (source < 0 || source >= index)
                        problems.Add($"{title}: параметр {name} берётся из шага, который не выполняется раньше.");
                    else if (chain.Steps[source].IsTemplate)
                        problems.Add($"{title}: параметр {name} берётся из шага {source + 1}, а он только формирует SQL и данных не возвращает.");
                    else if (binding.Source.Trim().Length == 0)
                        problems.Add($"{title}: для параметра {name} не указана колонка шага {source + 1}.");
                    else if (used)
                        inputs.Add(new StepInput(name, source, binding.Source.Trim()));
                    continue;
                }

                var commonName = commonNames[name];
                if (used)
                    inputs.Add(new StepInput(name, null, commonName));
                if (common.Any(p => Same(p.Name, commonName)))
                    continue;

                // Подпись и тип — из цепочки, а пока их там нет, из самого скрипта.
                var described = chain.Parameters.FirstOrDefault(p => Same(p.Name, commonName))?.Clone()
                                ?? script.Parameters.FirstOrDefault(p => Same(p.Name, name))?.Clone()
                                ?? new ScriptParameter();
                described.Name = commonName;
                common.Add(described);
            }

            var references = TableNames.Referenced(script.Sql);
            var tables = outputs.Where(o => references.Contains(o.Key)).Select(o => o.Value).ToList();
            var created = TableNames.Created(script.Sql);
            foreach (var table in outputs.Keys.Where(created.Contains))
                problems.Add($"{title}: скрипт сам создаёт {table}, а это имя занято результатом шага {outputs[table] + 1}.");

            var output = step.OutputTable.Trim();
            if (output.Length > 0)
            {
                if (!QueryRunner.IsValidTableName(output))
                    problems.Add($"{title}: имя таблицы должно быть вида #name (буквы, цифры, «_»).");
                else if (!outputs.TryAdd(output, index))
                    problems.Add($"{title}: имя {output} уже занято другим шагом.");
            }

            places[index] = steps.Count;
            steps.Add(new PlannedStep(step, script, inputs, tables, preview));
        }

        foreach (var (index, place) in places.Where(p => steps[p.Value].Template is not null).OrderBy(p => p.Key))
            steps[place] = ResolveTemplate(chain, index, steps, places, common, optional, problems);

        var optionalNames = common.Where(p => optional.GetValueOrDefault(p.Name)).Select(p => p.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return new ChainPlan(steps, common, problems, optionalNames);
    }

    /// <summary>
    /// Шаг должен проходить проверку при любом наборе выключенных условных параметров: иначе цепочка
    /// упала бы посередине, уже выполнив предыдущие шаги.
    /// </summary>
    /// <returns>Описание проблемы или null.</returns>
    private static string? CheckCombinations(string sql, ConditionalLayout layout, IReadOnlyList<string> names)
    {
        IEnumerable<IReadOnlyList<string>> sets;
        if (names.Count <= MaxCheckedOptional)
        {
            sets = Enumerable.Range(1, (1 << names.Count) - 1)
                .Select(mask => (IReadOnlyList<string>)names.Where((_, i) => (mask & (1 << i)) != 0).ToList());
        }
        else
        {
            sets = names.Select(n => (IReadOnlyList<string>)[n]).Append(names);
        }

        foreach (var set in sets)
        {
            var analysis = ReadOnlyValidator.Analyze(layout.Apply(sql, set));
            if (!analysis.IsAllowed)
                return $"если выключить {string.Join(", ", set)}, скрипт не проходит проверку: {analysis.Violations[0]}";
        }

        return null;
    }

    private static bool Same(string left, string right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private sealed class TableNames : TSqlFragmentVisitor
    {
        private readonly HashSet<string> _referenced = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _created = new(StringComparer.OrdinalIgnoreCase);

        public static HashSet<string> Referenced(string sql) => Collect(sql)._referenced;

        public static HashSet<string> Created(string sql) => Collect(sql)._created;

        private static TableNames Collect(string sql)
        {
            var visitor = new TableNames();
            new TSql170Parser(initialQuotedIdentifiers: true).Parse(new StringReader(sql), out _).Accept(visitor);
            return visitor;
        }

        public override void Visit(NamedTableReference node) => _referenced.Add(node.SchemaObject.BaseIdentifier.Value);

        public override void Visit(CreateTableStatement node) => _created.Add(node.SchemaObjectName.BaseIdentifier.Value);

        public override void Visit(SelectStatement node)
        {
            if (node.Into is not null)
                _created.Add(node.Into.BaseIdentifier.Value);
        }
    }
}
