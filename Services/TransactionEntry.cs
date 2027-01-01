using System.Globalization;
using Clayzor.Lib.Entities.Transactions;
using Clayzor.Lib.Web.Controls.Services;

namespace Kesco.App.Web.Transactions.Services;

/// <summary>Разобранный вход редактора финансовой операции.</summary>
public sealed record FinOpEntry
{
    /// <summary>Существующий код либо 0 для новой операции.</summary>
    public int Id { get; init; }

    /// <summary>Нормализованный положительный код документа-источника.</summary>
    public int? SourceDocumentId { get; init; }

    /// <summary>Режим размещения docview=yes.</summary>
    public bool DocView { get; init; }

    /// <summary>Наличие toolBar или docView скрывает общее меню.</summary>
    public bool HideMenu { get; init; }

    /// <summary>Доверенный callback вызывающей V4-формы.</summary>
    public string CallbackUrl { get; init; } = "";
    /// <summary>Ключ зарегистрированного получателя результата.</summary>
    public string CallbackKey { get; init; } = "";
    /// <summary>Контрол получателя результата.</summary>
    public string Control { get; init; } = "";
    /// <summary>Идентификатор refresh-регистрации родительского Search.</summary>
    public string? ParentRefresh { get; init; }
    /// <summary>Нужен возврат подтверждённого ID внешнему вызывающему.</summary>
    public bool HasResultCallback => CallbackUrl.Length > 0 || CallbackKey.Length > 0;

    /// <summary>Отсутствие ID и ID=0 создают новую карточку без записи.</summary>
    public bool IsNew => Id == 0;

    /// <summary>Разбирает только объявленные параметры и отклоняет неоднозначный ввод.</summary>
    public static FinOpEntry Parse(Uri address)
    {
        var query = ClayPageQuery.Parse(address, "id", "docID", "sourceDocID", "docview", "toolBar",
            "callbackUrl", "callbackkey", "control", "_clayParentRefresh");
        var id = query.TryGetValue("id", out var rawId) ? ParseId(rawId.ToString(), "id") : 0;
        int? document = null;
        if (query.TryGetValue("docID", out var rawDocument))
            document = ParseId(rawDocument.ToString(), "docID");
        if (document is null && query.TryGetValue("sourceDocID", out var rawSource))
            document = ParseId(rawSource.ToString(), "sourceDocID");
        if (document is 0)
            document = null;
        if (id > 0 && document.HasValue)
            throw new FormatException("Нельзя совмещать существующую операцию и документ-источник.");
        var parent = query.TryGetValue("_clayParentRefresh", out var refresh) ? refresh.ToString() : null;
        if (parent is not null && !Guid.TryParseExact(parent, "N", out _))
            throw new FormatException("Некорректный идентификатор родительского обновления.");
        return new()
        {
            Id = id,
            SourceDocumentId = document,
            DocView = query.TryGetValue("docview", out var mode) && mode.ToString() == "yes",
            HideMenu = query.ContainsKey("toolBar") || query.ContainsKey("docview"),
            CallbackUrl = query.TryGetValue("callbackUrl", out var callback) ? callback.ToString() : "",
            CallbackKey = query.TryGetValue("callbackkey", out var key) ? key.ToString() : "",
            Control = query.TryGetValue("control", out var control) ? control.ToString() : "",
            ParentRefresh = parent
        };
    }

    private static int ParseId(string value, string name)
    {
        if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) || id < 0)
            throw new FormatException($"Параметр «{name}» должен содержать целый код.");
        return id;
    }
}

/// <summary>Входные ограничения и изменяемый тип поиска финансовых операций.</summary>
public sealed record TransactionSearchEntry
{
    /// <summary>Область настроек CLID.</summary>
    public int Clid { get; init; }

    /// <summary>Выбранный код типа или группы, без самостоятельной активации сохранённого значения.</summary>
    public int? TransactionType { get; init; }

    /// <summary>Тип участвует в следующем поиске.</summary>
    public bool TypeActive { get; init; }

    /// <summary>Фиксированный URL-параметр нельзя изменить или сбросить.</summary>
    public bool TypeFixed { get; init; }

    /// <summary>Режим toolBar/docView скрывает навигационные команды.</summary>
    public bool HideMenu { get; init; }

    /// <summary>Несбрасываемые предметные условия корневого URL в канонических именах legacy.</summary>
    public IReadOnlyDictionary<string, string?> FixedFilter { get; init; } =
        new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

    private static readonly string[] FilterKeys =
    [
        "text", "date", "ChangeDate", "TransactionType", "summ", "TransactionValuta", "TransactionChange",
        "TransactionStoreB", "TransactionStoreA", "TransactionPersonB", "TransactionPersonA", "TranBBank",
        "TranABank", "TranBInDoc", "TranAInDoc", "TranKindBResident", "TranKindAResident", "TransactionSubDoc",
        "TransactionDocument", "TransactionProjectB", "TransactionProjectA", "TransactionCPMode",
        "sign1", "doc1", "nosz", "l1", "l2"
    ];

    /// <summary>Применяет приоритет фиксированного URL, сохранённого и изменяемого значения.</summary>
    public static TransactionSearchEntry Parse(Uri address, int? storedType)
    {
        var query = ClayPageQuery.Parse(address, FilterKeys.Concat(["_TransactionType", "clid", "toolBar", "docView"]).ToArray());
        var hideMenu = query.ContainsKey("toolBar") || query.ContainsKey("docView");
        var fixedFilter = FilterKeys.Where(key => key != "TransactionType" && query.ContainsKey(key))
            .ToDictionary(key => key, key => (string?)query[key].ToString(), StringComparer.OrdinalIgnoreCase);
        _ = TransactionLegacyFilter.Parse(fixedFilter);
        var clid = query.TryGetValue("clid", out var rawClid)
            ? ParseType(rawClid.ToString(), "clid")
            : 0;
        if (clid < 0)
            throw new FormatException("Параметр «clid» должен быть неотрицательным.");
        if (query.TryGetValue("TransactionType", out var fixedValue))
        {
            var fixedType = fixedValue.ToString();
            return new()
            {
                Clid = clid,
                TransactionType = fixedType.Length == 0 ? null : ParseType(fixedType, "TransactionType"),
                TypeActive = fixedType.Length > 0,
                TypeFixed = true,
                HideMenu = hideMenu,
                FixedFilter = fixedFilter
            };
        }
        int? requested = query.TryGetValue("_TransactionType", out var editable)
            ? ParseType(editable.ToString(), "_TransactionType")
            : null;
        return new()
        {
            Clid = clid,
            TransactionType = storedType ?? requested,
            TypeActive = false,
            TypeFixed = false,
            HideMenu = hideMenu,
            FixedFilter = fixedFilter
        };
    }

    private static int ParseType(string value, string name) =>
        int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result)
            ? result
            : throw new FormatException($"Параметр «{name}» должен содержать целый код.");
}
