using System.Globalization;
using System.Text.Json;
using Clayzor.Lib.Entities.Inventory;
using Clayzor.Lib.Entities.Transactions;
using Clayzor.Lib.Web.Controls.Components.Grid;

namespace Kesco.App.Web.Transactions.Components.Pages;

public partial class Search
{
    private sealed record GroupedResult
    {
        public IReadOnlyList<IClayGridRow> Rows { get; init; } = [];
        public IReadOnlyList<TransactionCurrencyTotal> Totals { get; init; } = [];
        public List<GridGroupNode> Tree { get; init; } = [];
        public int EffectiveRows { get; init; }
        public int OperationCount { get; init; }
        public int GroupCount { get; init; }
    }

    private async Task<GroupedResult> ReadGroupedAsync(ClayDataQuery snapshot, TransactionFilterNode? filter,
        IReadOnlyList<TransactionSort> sort, Employee currentUser, CancellationToken cancellationToken)
    {
        var fields = CurrentGroupFields(snapshot);
        var raw = await TransactionSearchDirectory.ReadAggregatesAsync(Documents, currentUser, fields, filter,
            snapshot.SearchText, sort, cancellationToken);
        var totals = await TransactionSearchDirectory.ReadTotalsAsync(Documents, currentUser, filter,
            snapshot.SearchText, cancellationToken);
        var rawByKey = new Dictionary<string, TransactionGroupAggregate>(StringComparer.Ordinal);
        foreach (var row in raw)
            for (var length = 1; length <= row.Keys.Count; length++)
                rawByKey.TryAdd(string.Join('\u001F', row.Keys.Take(length).Select(Encode)), row);
        var encoded = raw.Select(x => new GridGroupRow
        {
            Keys = x.Keys.Select(x => (object?)Encode(x)).ToList(), Cnt = x.Count
        }).ToArray();
        var aggregates = ClayGroupingEngine.BuildAggregates(encoded);
        foreach (var aggregate in aggregates)
        {
            var original = rawByKey[aggregate.FullKey];
            aggregate.RawKeys = original.Keys.Take(aggregate.Depth + 1).ToList();
            aggregate.KeyValues = aggregate.RawKeys.Select(ValueText).ToList();
        }
        var tree = ClayGroupingEngine.BuildTree(aggregates);
        var operations = ClayGroupingEngine.ComputeParentCounts(tree);
        foreach (var root in tree) ApplyDisplay(root, rawByKey);
        var expanded = new HashSet<string>(snapshot.ExpandedGroups);
        var effective = tree.Sum(x => ClayGroupingEngine.ComputeEffectiveRows(x, expanded));
        if (effective > 10000)
            throw new FormatException("Количество строк после группировки больше 10000. Уточните запрос.");
        if (snapshot.PageNumber > 1)
            snapshot.PageNumber = Math.Min(snapshot.PageNumber, Math.Max(1,
                (effective + snapshot.PageSize - 1) / snapshot.PageSize));
        var layout = new List<GridLayoutItem>();
        var current = 1;
        ClayGroupingEngine.WalkTree(tree, expanded, (snapshot.PageNumber - 1) * snapshot.PageSize + 1,
            snapshot.PageNumber * snapshot.PageSize, ref current, layout);
        var rows = new List<IClayGridRow>();
        foreach (var item in layout)
        {
            if (item.Header is not null) rows.Add(item.Header);
            if (!item.HasDetailRange) continue;
            var groupFilter = GroupFilter(filter, fields, item.Aggregate!.RawKeys);
            var details = await TransactionSearchDirectory.ReadRangeAsync(Documents, currentUser, groupFilter,
                snapshot.SearchText, sort, item.DetailStart, item.DetailEnd, cancellationToken);
            rows.AddRange(details.Select(x => new DetailRow<TransactionSearchRow>
            {
                Item = x, GroupKey = item.Aggregate.FullKey, Depth = item.Aggregate.Depth
            }));
        }
        return new()
        {
            Rows = rows, Totals = totals, Tree = tree, EffectiveRows = effective,
            OperationCount = operations, GroupCount = aggregates.Count
        };
    }

    private static List<TransactionFilterField> CurrentGroupFields(ClayDataQuery snapshot)
    {
        var fields = snapshot.GroupColumns.Select(x => Enum.TryParse<TransactionFilterField>(x, out var field)
            ? field
            : throw new FormatException("Недопустимая колонка группировки.")).ToList();
        if (fields.Count > 0 && !fields.Contains(TransactionFilterField.CurrencyId)) fields.Add(TransactionFilterField.CurrencyId);
        return fields;
    }

    private async Task ToggleGroupAsync(GroupHeaderRow header)
    {
        if (_loading || _query.GroupColumns.Count == 0) return;
        if (!_query.ExpandedGroups.Add(header.FullKey)) _query.ExpandedGroups.Remove(header.FullKey);
        _page = 1;
        _query.PageNumber = 1;
        await ReadAsync(_query);
    }

    private bool GroupLevelExpanded(int depth)
    {
        var keys = new List<string>();
        Walk(_groupTree, depth, keys);
        return keys.Count > 0 && keys.All(_query.ExpandedGroups.Contains);
    }

    private async Task ToggleGroupLevelAsync(int depth)
    {
        if (_loading || _query.GroupColumns.Count == 0) return;
        var keys = new List<string>();
        Walk(_groupTree, depth, keys);
        var expand = !GroupLevelExpanded(depth);
        if (expand)
        {
            foreach (var root in _groupTree) AddParents(root, depth, _query.ExpandedGroups);
            foreach (var key in keys) _query.ExpandedGroups.Add(key);
        }
        else foreach (var key in keys) _query.ExpandedGroups.Remove(key);
        _page = 1;
        _query.PageNumber = 1;
        await ReadAsync(_query);
    }

    private static void Walk(IEnumerable<GridGroupNode> nodes, int depth, List<string> keys)
    {
        foreach (var node in nodes)
        {
            if (node.Aggregate.Depth == depth) keys.Add(node.Aggregate.FullKey);
            Walk(node.Children, depth, keys);
        }
    }

    private static void AddParents(GridGroupNode node, int depth, HashSet<string> expanded)
    {
        if (node.Aggregate.Depth <= depth) expanded.Add(node.Aggregate.FullKey);
        if (node.Aggregate.Depth < depth)
            foreach (var child in node.Children) AddParents(child, depth, expanded);
    }

    private static TransactionFilterNode GroupFilter(TransactionFilterNode? filter,
        IReadOnlyList<TransactionFilterField> fields, IReadOnlyList<object?> keys)
    {
        var nodes = new List<TransactionFilterNode>();
        if (filter is not null) nodes.Add(filter);
        for (var i = 0; i < fields.Count && i < keys.Count; i++)
            nodes.Add(new TransactionFilterNode.Leaf(new(fields[i], keys[i] is null
                ? TransactionFilterOperator.IsNull
                : TransactionFilterOperator.Equals, keys[i])));
        return new TransactionFilterNode.Group(TransactionFilterLogic.And, nodes);
    }

    private static (IReadOnlyList<TransactionCurrencyTotal> Amounts, decimal Rub) ApplyDisplay(GridGroupNode node,
        IReadOnlyDictionary<string, TransactionGroupAggregate> raw)
    {
        var amounts = new List<TransactionCurrencyTotal>();
        decimal rub = 0;
        if (node.Children.Count == 0 && raw.TryGetValue(node.Aggregate.FullKey, out var item))
        {
            amounts.Add(new()
            {
                CurrencyId = item.Keys.LastOrDefault() is null ? null : Convert.ToInt32(item.Keys.Last(), CultureInfo.InvariantCulture),
                Amount = item.Amount, AmountRub = item.AmountRub
            });
            rub = item.AmountRub;
        }
        foreach (var child in node.Children)
        {
            var totals = ApplyDisplay(child, raw);
            amounts.AddRange(totals.Amounts);
            rub += totals.Rub;
        }
        var byCurrency = amounts.GroupBy(x => x.CurrencyId).Select(x => new
        {
            CurrencyId = x.Key, Amount = x.Sum(v => v.Amount)
        }).OrderBy(x => x.CurrencyId.HasValue ? 0 : 1).ThenBy(x => x.CurrencyId).ToArray();
        var amountText = string.Join(" / ", byCurrency.Select(x => x.Amount.ToString("N2", CultureInfo.CurrentCulture) +
            (byCurrency.Length > 1 ? $" [{ValueText(x.CurrencyId)}]" : "")));
        var value = node.Aggregate.RawKeys.LastOrDefault();
        node.Aggregate.DisplayValue = $"{ValueText(value)}; {amountText}; RUB {rub.ToString("N2", CultureInfo.CurrentCulture)}";
        return (byCurrency.Select(x => new TransactionCurrencyTotal { CurrencyId = x.CurrencyId, Amount = x.Amount }).ToArray(), rub);
    }

    private static string ValueText(object? value) => value switch
    {
        null => "(нет значения)",
        DateTime date => date.ToString("dd.MM.yyyy HH:mm:ss", CultureInfo.CurrentCulture),
        bool flag => flag ? "Да" : "Нет",
        _ => Convert.ToString(value, CultureInfo.CurrentCulture) ?? ""
    };

    private static string Encode(object? value) => JsonSerializer.Serialize(value);
}
