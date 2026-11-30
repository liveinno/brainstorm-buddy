namespace BrainstormBuddy.Memory.Spaces;

/// <summary>
/// 6 системных сфер жизни (BB-083, MEMORY_PROJECTS_PEOPLE_MEETINGS_PLAN):
/// существуют из коробки (<c>kind='life_area'</c>, <c>is_system_area=1</c>),
/// не удаляются и не архивируются. Seed идемпотентен: сопоставление по имени
/// регистронезависимо (COLLATE NOCASE), поэтому пользовательский проект
/// «Здоровье» повышается до системной сферы, а не дублируется.
/// </summary>
public static class SystemLifeAreas
{
    public const string Work = "Работа";
    public const string Finance = "Финансы";
    public const string Health = "Здоровье";
    public const string Family = "Отношения и семья";
    public const string Household = "Быт и еда";
    public const string Learning = "Обучение и идеи";

    /// <summary>Все системные сферы в каноническом порядке отображения.</summary>
    public static readonly IReadOnlyList<string> All = new[]
    {
        Work, Finance, Health, Family, Household, Learning,
    };

    /// <summary>Имя — системная сфера жизни (регистронезависимо, OrdinalIgnoreCase
    /// эквивалентен SQLite COLLATE NOCASE для сопоставления по имени).</summary>
    public static bool IsSystemAreaName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        foreach (var area in All)
            if (string.Equals(area, name.Trim(), StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }

    /// <summary>Отображаемое имя пространства: СИСТЕМНЫЕ сферы локализуются
    /// (<see cref="UiText"/>), пользовательские имена возвращаются как есть —
    /// имя сущности в mem_project остаётся каноном (идемпотентный сид, логи,
    /// LLM-промпт роутера видят каноническое имя, сортируем по канону).
    /// Локализуем только при точном совпадении с каноном: переименованная
    /// пользователем сфера отображается её именем, а не переводом.</summary>
    /// <param name="name">Имя из mem_project.</param>
    /// <param name="isSystemArea">флаг <see cref="MemoryProject.IsSystemArea"/>;
    /// перевод только для системных сфер (пользовательский проект «Работа»
    /// остаётся «Работа»).</param>
    public static string DisplayName(string name, bool isSystemArea)
    {
        if (!isSystemArea) return name;
        if (string.Equals(name, Work, StringComparison.Ordinal))
            return UiText.Tr("Работа", "Work");
        if (string.Equals(name, Finance, StringComparison.Ordinal))
            return UiText.Tr("Финансы", "Finance");
        if (string.Equals(name, Health, StringComparison.Ordinal))
            return UiText.Tr("Здоровье", "Health");
        if (string.Equals(name, Family, StringComparison.Ordinal))
            return UiText.Tr("Отношения и семья", "Relationships & Family");
        if (string.Equals(name, Household, StringComparison.Ordinal))
            return UiText.Tr("Быт и еда", "Household & Food");
        if (string.Equals(name, Learning, StringComparison.Ordinal))
            return UiText.Tr("Обучение и идеи", "Learning & Ideas");
        return name;
    }
}
