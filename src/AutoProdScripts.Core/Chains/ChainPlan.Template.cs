using System.Text.RegularExpressions;
using AutoProdScripts.Core.Library;
using AutoProdScripts.Core.Sql;

namespace AutoProdScripts.Core.Chains;

// Шаг «Формирование SQL»: проверка шаблона и поиск источника каждого плейсхолдера.
public sealed partial record ChainPlan
{
    [GeneratedRegex(@"^@[\p{L}\p{Nd}_@#$]+$")]
    private static partial Regex ParameterPattern();

    private static PlannedStep ResolveTemplate(
        LibraryChain chain,
        int index,
        IReadOnlyList<PlannedStep> steps,
        IReadOnlyDictionary<int, int> places,
        List<ScriptParameter> common,
        Dictionary<string, bool> optional,
        List<string> problems)
    {
        var planned = steps[places[index]];
        var template = planned.Template!.Text;
        var title = $"Шаг {index + 1} «{planned.Script.Name}»";

        // Колонки предыдущих шагов-запросов. Шаг с ошибкой — тоже «неизвестно»: о нём уже сказано.
        var columns = Enumerable.Range(0, index)
            .Where(i => !chain.Steps[i].IsTemplate)
            .ToDictionary(i => i, i => places.TryGetValue(i, out var place) ? StepColumns.Of(steps[place].Script.Sql) : StepColumns.Unknown);

        var fields = new List<TemplateField>();
        foreach (var name in template.Names)
        {
            var binding = planned.Step.Bindings.FirstOrDefault(b => Same(b.Parameter, name));
            var (field, problem) = binding is null
                ? FindSource(name, columns, common)
                : CheckSource(name, binding, chain, index, columns);
            if (field is null)
            {
                problems.Add($"{title}: {{{{{name}}}}} — {problem}");
                continue;
            }

            fields.Add(field);
            if (field.FromStep is not null)
                continue;

            // Без значения скрипта не будет — выключить такой параметр нельзя.
            optional[field.Source] = false;
            if (common.Any(p => Same(p.Name, field.Source)))
                continue;
            var described = chain.Parameters.FirstOrDefault(p => Same(p.Name, field.Source))?.Clone() ?? new ScriptParameter();
            described.Name = field.Source;
            common.Add(described);
        }

        problems.AddRange(template.Check(repeated: fields.Any(f => f.FromStep is not null)).Take(3).Select(e => $"{title}: {e}"));
        return planned with { Template = new PlannedTemplate(template, fields) };
    }

    /// <summary>
    /// Источник не выбран: «{{@Имя}}» — общий параметр; «{{Имя}}» — колонка предыдущего шага, а если её нет,
    /// имеющийся общий параметр. Подходит несколько шагов — не угадываем.
    /// </summary>
    private static (TemplateField? Field, string? Problem) FindSource(
        string name, IReadOnlyDictionary<int, StepColumns> columns, IReadOnlyList<ScriptParameter> common)
    {
        if (name[0] == '@')
            return CommonField(name, name);

        var found = columns.Where(c => c.Value.Names.Contains(name, StringComparer.OrdinalIgnoreCase)).Select(c => c.Key).ToList();
        var open = columns.Where(c => !c.Value.IsComplete).Select(c => c.Key).Except(found).ToList();
        if (found.Count > 1)
            return (null, $"такая колонка есть в шагах {Numbers(found)}: выберите нужный.");
        if (found.Count == 1)
        {
            return columns[found[0]].Names.Count(c => Same(c, name)) > 1
                ? (null, $"в шаге {found[0] + 1} несколько таких колонок: дайте им разные имена.")
                : (new TemplateField(name, found[0], name, open), null);
        }

        if (common.FirstOrDefault(p => Same(p.Name, "@" + name)) is { } parameter)
            return (new TemplateField(name, null, parameter.Name, open), null);

        return open.Count switch
        {
            1 => (new TemplateField(name, open[0], name, []), null),
            0 => (null, $"нет ни такой колонки в предыдущих шагах, ни параметра @{name}. Выберите источник; новый параметр — {{{{@{name}}}}}."),
            _ => (null, $"колонки шагов {Numbers(open)} заранее неизвестны: выберите нужный шаг.")
        };
    }

    private static (TemplateField? Field, string? Problem) CheckSource(
        string name, ChainBinding binding, LibraryChain chain, int index, IReadOnlyDictionary<int, StepColumns> columns)
    {
        var source = binding.Source.Trim();
        if (binding.FromStep is not { } id)
            return CommonField(name, source.Length == 0 ? name : source);

        var step = chain.Steps.FindIndex(s => s.Id == id);
        if (step < 0 || step >= index)
            return (null, "берётся из шага, который не выполняется раньше.");
        if (chain.Steps[step].IsTemplate)
            return (null, $"берётся из шага {step + 1}, а он только формирует SQL и данных не возвращает.");
        if (source.Length == 0)
            return (null, $"не указана колонка шага {step + 1}.");

        var count = columns[step].Names.Count(c => Same(c, source));
        return count > 1 ? (null, $"в шаге {step + 1} несколько колонок «{source}»: дайте им разные имена.")
            : count == 0 && columns[step].IsComplete ? (null, $"в шаге {step + 1} нет колонки «{source}».")
            : (new TemplateField(name, step, source, []), null);
    }

    private static (TemplateField? Field, string? Problem) CommonField(string name, string source)
    {
        if (ConditionalFragments.IsSwitch(source))
            return (null, "переключатель значения не имеет: выберите параметр.");
        var parameter = source[0] == '@' ? source : "@" + source;
        return ParameterPattern().IsMatch(parameter)
            ? (new TemplateField(name, null, parameter, []), null)
            : (null, $"недопустимое имя параметра «{parameter}»: годятся буквы, цифры и «_».");
    }

    private static string Numbers(IEnumerable<int> steps) => string.Join(", ", steps.Select(s => s + 1));
}
