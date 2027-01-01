using Clayzor.Lib.Entities.Transactions;

namespace Kesco.App.Web.Transactions.Services;

/// <summary>Типизированный ввод единственного дополнительного условия поиска.</summary>
public sealed record TransactionConditionEdit
{
    /// <summary>Вид специального условия.</summary>
    public TransactionSpecialKind Kind { get; init; }

    /// <summary>Сторона проекта: false — ДО, true — ПОСЛЕ.</summary>
    public bool After { get; init; }

    /// <summary>Проект A для CPMode либо проект выбранной стороны.</summary>
    public TransactionProjectSpec? Project { get; init; }

    /// <summary>Проект B для CPMode.</summary>
    public TransactionProjectSpec? OtherProject { get; init; }

    /// <summary>Подпись первого проекта.</summary>
    public string ProjectLabel { get; init; } = "";

    /// <summary>Подпись второго проекта.</summary>
    public string OtherProjectLabel { get; init; } = "";

    /// <summary>Читаемое описание активного условия.</summary>
    public string Caption => Kind switch
    {
        TransactionSpecialKind.Project => $"Проект {(After ? "ПОСЛЕ" : "ДО")}: {ProjectLabel} — {Describe(Project)}",
        TransactionSpecialKind.DifferentProjects => "Проекты ДО и ПОСЛЕ различаются",
        TransactionSpecialKind.CrossProjects =>
            $"CPMode: ДО ← A «{ProjectLabel}»: {Describe(Project?.Invert())}; ПОСЛЕ ← B «{OtherProjectLabel}»: {Describe(OtherProject?.Invert())}",
        _ => "Условие операции"
    };

    private static string Describe(TransactionProjectSpec? project)
    {
        if (project is null) return "не задан";
        if (project.Id is not int id) return project.Negate ? "непустой проект (IS NOT NULL)" : "пустой проект (IS NULL)";
        if (project.IncludeChildren)
            return project.Negate ? $"вне поддерева {id}; пустой проект исключён" : $"в поддереве {id}, включая сам узел";
        return project.Negate ? $"не равен {id}; пустой проект исключён" : $"равен {id}";
    }
}
