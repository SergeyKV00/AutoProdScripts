using System.Text.RegularExpressions;

namespace AutoProdScripts.Core.Regions;

/// <summary>Порядок и поиск регионов в списке выбора.</summary>
public static partial class RegionList
{
    [GeneratedRegex(@"\d+")]
    private static partial Regex Digits();

    /// <summary>По коду; числа в коде сравниваются как числа: «r2» раньше «r10».</summary>
    public static IReadOnlyList<Region> ByCode(IEnumerable<Region> regions) =>
        regions.OrderBy(r => Digits().Replace(r.Code, m => m.Value.PadLeft(32, '0')), StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>Набранное есть в коде или названии; пустая строка подходит всем.</summary>
    public static bool Matches(Region region, string search)
    {
        search = search.Trim();
        return region.Code.Contains(search, StringComparison.OrdinalIgnoreCase)
               || region.Name.Contains(search, StringComparison.OrdinalIgnoreCase);
    }
}
