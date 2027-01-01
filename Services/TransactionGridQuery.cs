using System.Globalization;
using Clayzor.Lib.Entities.Transactions;
using Clayzor.Lib.Web.Controls.Components.Filter;
using Clayzor.Lib.Web.Controls.Components.Grid;

namespace Kesco.App.Web.Transactions.Services;

/// <summary>Преобразует дерево ClayGrid в проверяемую предметную модель операций.</summary>
public static class TransactionGridQuery
{
    private static readonly IReadOnlyDictionary<string, TransactionFilterField> Fields =
        new Dictionary<string, TransactionFilterField>(StringComparer.OrdinalIgnoreCase)
        {
            ["Id"] = TransactionFilterField.Id,
            ["Date"] = TransactionFilterField.Date,
            ["ChangedAt"] = TransactionFilterField.ChangedAt,
            ["Amount"] = TransactionFilterField.Amount,
            ["AmountRub"] = TransactionFilterField.AmountRub,
            ["CurrencyId"] = TransactionFilterField.CurrencyId,
            ["TypeId"] = TransactionFilterField.TypeId,
            ["GroupId"] = TransactionFilterField.GroupId,
            ["ChangedBy"] = TransactionFilterField.ChangedBy,
            ["StoreBeforeId"] = TransactionFilterField.StoreBeforeId,
            ["StoreAfterId"] = TransactionFilterField.StoreAfterId,
            ["PersonBeforeId"] = TransactionFilterField.PersonBeforeId,
            ["PersonAfterId"] = TransactionFilterField.PersonAfterId,
            ["ManagerBeforeId"] = TransactionFilterField.ManagerBeforeId,
            ["ManagerAfterId"] = TransactionFilterField.ManagerAfterId,
            ["ProjectBeforeId"] = TransactionFilterField.ProjectBeforeId,
            ["ProjectAfterId"] = TransactionFilterField.ProjectAfterId,
            ["BasisDocumentId"] = TransactionFilterField.BasisDocumentId,
            ["ProofDocumentId"] = TransactionFilterField.ProofDocumentId,
            ["ContractDocumentId"] = TransactionFilterField.ContractDocumentId,
            ["AnnexDocumentId"] = TransactionFilterField.AnnexDocumentId,
            ["ProofTypeId"] = TransactionFilterField.ProofTypeId,
            ["Description"] = TransactionFilterField.Description,
            ["BankBefore"] = TransactionFilterField.BankBefore,
            ["BankAfter"] = TransactionFilterField.BankAfter,
            ["ResidentBefore"] = TransactionFilterField.ResidentBefore,
            ["ResidentAfter"] = TransactionFilterField.ResidentAfter
        };

    /// <summary>Фиксированные условия, доступные в меню «Доп. условие».</summary>
    public static IReadOnlyList<ClayNamedCondition> Conditions { get; } =
    [
        new("Transactions", 1, "Основание подписано указанным сотрудником или за него"),
        new("Transactions", 2, "Лицо ДО имеет карточку физлица без ОПФ"),
        new("Transactions", 3, "Лицо ПОСЛЕ имеет карточку физлица без ОПФ")
    ];

    /// <summary>Проверяет и преобразует всё дерево без молчаливого удаления узлов.</summary>
    public static TransactionFilterNode? ToDomain(ClayFilterGroupNode? root,
        IReadOnlyDictionary<int, TransactionFilterNode>? parameters = null)
    {
        if (root is null) return null;
        var converted = ConvertGroup(root, parameters);
        return converted.Nodes.Count == 0 ? null : converted;
    }

    /// <summary>Удаляет условия собственной колонки из глубокой копии, сохраняя именованные узлы и группы.</summary>
    public static ClayFilterGroupNode? WithoutColumn(ClayFilterGroupNode? root, string column)
    {
        if (root is null) return null;
        var copy = (ClayFilterGroupNode)root.Clone();
        Remove(copy);
        return copy.Nodes.Count == 0 ? null : copy;

        void Remove(ClayFilterGroupNode group)
        {
            group.Nodes.RemoveAll(node => node is ColumnFilter leaf && string.Equals(leaf.Column, column, StringComparison.OrdinalIgnoreCase) ||
                node is ValueFilter values && string.Equals(values.Column, column, StringComparison.OrdinalIgnoreCase));
            foreach (var nested in group.Nodes.OfType<ClayFilterGroupNode>()) Remove(nested);
            group.Nodes.RemoveAll(node => node is ClayFilterGroupNode nested && nested.Nodes.Count == 0);
        }
    }

    /// <summary>Меняет стороны только у лиц, счетов, распорядителей и банковских признаков.</summary>
    public static ClayFilterGroupNode SwapSides(ClayFilterGroupNode root)
    {
        var copy = (ClayFilterGroupNode)root.Clone();
        Swap(copy);
        return copy;

        static void Swap(ClayFilterGroupNode group)
        {
            for (var i = 0; i < group.Nodes.Count; i++)
            {
                switch (group.Nodes[i])
                {
                    case ColumnFilter leaf:
                        leaf.Column = SwapField(leaf.Column);
                        break;
                    case ValueFilter values:
                        values.Column = SwapField(values.Column);
                        break;
                    case ClayFilterGroupNode nested:
                        Swap(nested);
                        break;
                }
            }
        }

        static string SwapField(string field) => field switch
        {
            "PersonBeforeId" => "PersonAfterId", "PersonAfterId" => "PersonBeforeId",
            "StoreBeforeId" => "StoreAfterId", "StoreAfterId" => "StoreBeforeId",
            "ManagerBeforeId" => "ManagerAfterId", "ManagerAfterId" => "ManagerBeforeId",
            "BankBefore" => "BankAfter", "BankAfter" => "BankBefore",
            _ => field
        };
    }

    /// <summary>Преобразует серверные ключи сортировки.</summary>
    public static IReadOnlyList<TransactionSort> ToSort(IEnumerable<SortColumn> sort) => sort.Select(item =>
        Enum.TryParse<TransactionFilterField>(item.Column, true, out var field)
            ? new TransactionSort(field, item.Desc)
            : throw new FormatException("Недопустимая колонка сортировки.")).ToArray();

    private static TransactionFilterNode.Group ConvertGroup(ClayFilterGroupNode group,
        IReadOnlyDictionary<int, TransactionFilterNode>? parameters)
    {
        if (!Enum.IsDefined(group.Logic)) throw new FormatException("Недопустимая связка фильтра.");
        return new(group.Logic == LogicalOperator.Or ? TransactionFilterLogic.Or : TransactionFilterLogic.And,
            group.Nodes.Select(node => ConvertNode(node, parameters))
                .Where(node => node is not TransactionFilterNode.Group nested || nested.Nodes.Count > 0).ToArray());
    }

    private static TransactionFilterNode ConvertNode(IClayFilterNode node,
        IReadOnlyDictionary<int, TransactionFilterNode>? parameters) => node switch
    {
        ClayFilterGroupNode group => ConvertGroup(group, parameters),
        ColumnFilter column => ConvertColumn(column),
        ValueFilter values => ConvertValues(values),
        ClayNamedCondition condition => ConvertNamed(condition, parameters),
        _ => throw new FormatException("Неизвестный узел фильтра.")
    };

    private static TransactionFilterNode ConvertColumn(ColumnFilter column)
    {
        var field = ConvertField(column.Column);
        var first = ConvertClause(field, column.Operator,
            ConvertValue(column.Column, column.Operator, column.Value));
        if (!column.HasSecondClause) return first;
        var second = ConvertClause(field, column.SecondOperator,
            ConvertValue(column.Column, column.SecondOperator, column.SecondValue));
        return new TransactionFilterNode.Group(column.LogicalOperator == LogicalOperator.Or
            ? TransactionFilterLogic.Or : TransactionFilterLogic.And, [first, second]);
    }

    private static TransactionFilterNode ConvertClause(TransactionFilterField field, ColumnFilterOperator source,
        object? value)
    {
        var operation = ConvertOperator(source);
        if (value is not DateTime date || field is not (TransactionFilterField.Date or TransactionFilterField.ChangedAt) ||
            operation is not (TransactionFilterOperator.Equals or TransactionFilterOperator.NotEquals or
                TransactionFilterOperator.LessThanOrEqual))
            return new TransactionFilterNode.Leaf(new(field, operation, value));
        var day = date.Date;
        if (operation == TransactionFilterOperator.LessThanOrEqual)
            return new TransactionFilterNode.Leaf(new(field, TransactionFilterOperator.LessThan, day.AddDays(1)));
        var before = new TransactionFilterNode.Leaf(new(field,
            operation == TransactionFilterOperator.Equals ? TransactionFilterOperator.GreaterThanOrEqual : TransactionFilterOperator.LessThan, day));
        var after = new TransactionFilterNode.Leaf(new(field,
            operation == TransactionFilterOperator.Equals ? TransactionFilterOperator.LessThan : TransactionFilterOperator.GreaterThanOrEqual,
            day.AddDays(1)));
        return new TransactionFilterNode.Group(operation == TransactionFilterOperator.Equals
            ? TransactionFilterLogic.And : TransactionFilterLogic.Or, [before, after]);
    }

    private static TransactionFilterNode ConvertValues(ValueFilter filter)
    {
        var field = ConvertField(filter.Column);
        if (filter.Values.Count == 0 && !filter.BlankChecked)
            throw new FormatException("Не выбраны значения фильтра.");
        var nodes = new List<TransactionFilterNode>();
        if (filter.Values.Count > 0)
            nodes.Add(new TransactionFilterNode.Leaf(new(field, TransactionFilterOperator.Equals, null)
            {
                Values = filter.Values.Select(value => ConvertValue(filter.Column, ColumnFilterOperator.Equals, value)!).ToArray(),
                Negate = filter.Negate
            }));
        if (filter.BlankChecked)
            nodes.Add(new TransactionFilterNode.Leaf(new(field, TransactionFilterOperator.IsNull, null)));
        if (nodes.Count == 0) throw new FormatException("Не выбраны значения фильтра.");
        return nodes.Count == 1 ? nodes[0] : new TransactionFilterNode.Group(TransactionFilterLogic.Or, nodes);
    }

    private static TransactionFilterNode ConvertNamed(ClayNamedCondition condition,
        IReadOnlyDictionary<int, TransactionFilterNode>? parameters)
    {
        if (condition.Kind == "TxParam")
            return parameters?.TryGetValue(condition.Id, out var value) == true
                ? value
                : throw new FormatException("Параметр условия утрачен. Повторите настройку.");
        if (condition.Kind != "Transactions") throw new FormatException("Недопустимый вид условия.");
        return condition.Id switch
        {
            1 => new TransactionFilterNode.Special(new(TransactionSpecialKind.BasisSigned) { EmployeeId = 7 }),
            2 => new TransactionFilterNode.Special(new(TransactionSpecialKind.PhysicalBefore)),
            3 => new TransactionFilterNode.Special(new(TransactionSpecialKind.PhysicalAfter)),
            _ => throw new FormatException("Дополнительное условие недоступно.")
        };
    }

    private static TransactionFilterField ConvertField(string name) =>
        Fields.TryGetValue(name, out var field) ? field : throw new FormatException($"Неизвестная колонка «{name}».");

    private static TransactionFilterOperator ConvertOperator(ColumnFilterOperator op) => op switch
    {
        ColumnFilterOperator.Equals => TransactionFilterOperator.Equals,
        ColumnFilterOperator.NotEquals => TransactionFilterOperator.NotEquals,
        ColumnFilterOperator.IsNull => TransactionFilterOperator.IsNull,
        ColumnFilterOperator.IsNotNull => TransactionFilterOperator.IsNotNull,
        ColumnFilterOperator.GreaterThan => TransactionFilterOperator.GreaterThan,
        ColumnFilterOperator.GreaterThanOrEqual => TransactionFilterOperator.GreaterThanOrEqual,
        ColumnFilterOperator.LessThan => TransactionFilterOperator.LessThan,
        ColumnFilterOperator.LessThanOrEqual => TransactionFilterOperator.LessThanOrEqual,
        ColumnFilterOperator.Contains => TransactionFilterOperator.Contains,
        ColumnFilterOperator.NotContains => TransactionFilterOperator.NotContains,
        ColumnFilterOperator.StartsWith => TransactionFilterOperator.StartsWith,
        ColumnFilterOperator.NotStartsWith => TransactionFilterOperator.NotStartsWith,
        ColumnFilterOperator.EndsWith => TransactionFilterOperator.EndsWith,
        ColumnFilterOperator.NotEndsWith => TransactionFilterOperator.NotEndsWith,
        ColumnFilterOperator.IsEmpty => TransactionFilterOperator.IsEmpty,
        ColumnFilterOperator.IsNotEmpty => TransactionFilterOperator.IsNotEmpty,
        _ => throw new FormatException("Недопустимый оператор фильтра.")
    };

    private static object? ConvertValue(string column, ColumnFilterOperator op, object? value)
    {
        if (op is ColumnFilterOperator.IsNull or ColumnFilterOperator.IsNotNull or
            ColumnFilterOperator.IsEmpty or ColumnFilterOperator.IsNotEmpty) return null;
        if (value is null || value as string == "") throw new FormatException("Не задано значение фильтра.");
        var field = ConvertField(column);
        if (field is TransactionFilterField.Date or TransactionFilterField.ChangedAt)
        {
            if (value is DateTime date) return date;
            if (DateTime.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture), new CultureInfo("ru-RU"),
                    DateTimeStyles.None, out var local)) return local;
            if (DateTime.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture), CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind, out var invariant)) return invariant;
            throw new FormatException("Неверная дата фильтра.");
        }
        if (field is TransactionFilterField.Amount or TransactionFilterField.AmountRub)
            return Convert.ToDecimal(value, CultureInfo.InvariantCulture);
        if (field is TransactionFilterField.Description)
            return Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";
        if (field is TransactionFilterField.BankBefore or TransactionFilterField.BankAfter or
            TransactionFilterField.ResidentBefore or TransactionFilterField.ResidentAfter)
        {
            if (value is string text && text == "0") return false;
            if (value is string text2 && text2 == "1") return true;
            return Convert.ToBoolean(value, CultureInfo.InvariantCulture);
        }
        return Convert.ToInt32(value, CultureInfo.InvariantCulture);
    }
}
