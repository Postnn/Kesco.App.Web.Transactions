using Clayzor.Lib.Entities.Transactions;
using Clayzor.Lib.Web.Controls.Components.Grid;
using Clayzor.Lib.Web.Controls.Services;
using Kesco.App.Web.Transactions.Services;
using Microsoft.Data.SqlClient;
using Microsoft.JSInterop;
using MudBlazor;

namespace Kesco.App.Web.Transactions.Components.Pages;

public partial class Search
{
    private async Task ExportExcelAsync(ExcelExportRequest request)
    {
        if (request.VisibleColumns.Count == 0) return;
        try
        {
            var rows = await ExportRowsAsync(request.Mode, request.SelectedIds);
            if (rows.Count == 0)
            {
                Snackbar.Add("Нет данных для выгрузки", Severity.Warning);
                return;
            }
            var bytes = ClayGridExcelGenerator.ExportToExcel(request.Title, request.VisibleColumns, rows,
                new TransactionCellReader(), _query.ExpandedGroups, request.FilterDescription,
                request.GroupDescription, request.Theme);
            var fileName = $"{ClayGridExportFileName.Sanitize(request.Title)}_{DateTime.Now:yyyyMMdd_HHmmss}.xlsx";
            await JS.InvokeVoidAsync("clayGridExcel.downloadFile", fileName, Convert.ToBase64String(bytes));
            Snackbar.Add($"Файл «{fileName}» выгружен", Severity.Success);
        }
        catch (SqlException) { }
        catch (Exception ex) when (ex is FormatException or UnauthorizedAccessException)
        {
            Snackbar.Add(ex.Message, Severity.Warning);
        }
    }

    private Task<string> PrintHtmlAsync(IReadOnlyList<ClayColumnMeta> columns, string title,
        string? filterDescription, string? groupDescription) =>
        PrintHtmlForAsync(columns, title, ExcelExportMode.All, [], filterDescription, groupDescription);

    private Task<string> PrintCurrentHtmlAsync(IReadOnlyList<ClayColumnMeta> columns, string title,
        string? filterDescription, string? groupDescription) =>
        PrintHtmlForAsync(columns, title, ExcelExportMode.CurrentPage, [], filterDescription, groupDescription);

    private Task<string> PrintSelectedHtmlAsync(IReadOnlyList<ClayColumnMeta> columns, string title,
        IReadOnlyList<int> selectedIds, string? filterDescription, string? groupDescription) =>
        PrintHtmlForAsync(columns, title, ExcelExportMode.Selected, selectedIds, filterDescription, groupDescription);

    private async Task<string> PrintHtmlForAsync(IReadOnlyList<ClayColumnMeta> columns, string title,
        ExcelExportMode mode, IReadOnlyList<int> selectedIds, string? filterDescription, string? groupDescription)
    {
        var rows = await ExportRowsAsync(mode, selectedIds);
        return ClayGridPrintHtmlGenerator.Build(title, columns, rows, new TransactionCellReader(),
            filterDescription, groupDescription);
    }

    private async Task<IReadOnlyList<IClayGridRow>> ExportRowsAsync(ExcelExportMode mode,
        IReadOnlyList<int> selectedIds)
    {
        if (CurrentUser is null || mode == ExcelExportMode.Selected && selectedIds.Count == 0) return [];
        var current = await FreshUserAsync(_life.Token);
        var root = DomainFilter(_query.CompositeFilter);
        await TransactionProjectGuard.ValidateAsync(Documents, People, Users, current, root, _life.Token);
        CurrentUser = current;
        if (mode == ExcelExportMode.CurrentPage) return _gridRows;
        if (mode == ExcelExportMode.Selected)
        {
            var selection = new TransactionFilterNode.Leaf(new(TransactionFilterField.Id,
                TransactionFilterOperator.Equals, null)
            {
                Values = selectedIds.Distinct().Select(x => (object)x).ToArray()
            });
            root = root is null
                ? selection
                : new TransactionFilterNode.Group(TransactionFilterLogic.And, [root, selection]);
        }
        var sort = TransactionGridQuery.ToSort(_query.SortColumns);
        var fields = CurrentGroupFields(_query);
        var rows = await TransactionSearchDirectory.ReadAllAsync(Documents, current, root,
            _query.SearchText, sort, fields);
        if (fields.Count == 0)
            return rows.Select(x => new DetailRow<TransactionSearchRow> { Item = x }).ToArray();
        return WithGroupHeaders(rows, fields);
    }

    private IReadOnlyList<IClayGridRow> WithGroupHeaders(IReadOnlyList<TransactionSearchRow> rows,
        IReadOnlyList<TransactionFilterField> fields)
    {
        var counts = new Dictionary<string, int>();
        var displays = new Dictionary<string, string>();
        foreach (var root in _groupTree) Collect(root, counts, displays);
        var result = new List<IClayGridRow>();
        IReadOnlyList<string?>? previous = null;
        foreach (var row in rows)
        {
            var current = fields.Select(x => Encode(TransactionFilter.ReadField(x, row))).ToArray();
            var headers = ClayGroupingEngine.BuildInterleavedHeaders(current, previous, counts);
            foreach (var header in headers)
            {
                if (displays.TryGetValue(header.FullKey, out var display)) header.DisplayValue = display;
                result.Add(header);
            }
            result.Add(new DetailRow<TransactionSearchRow>
            {
                Item = row, GroupKey = string.Join('\u001F', current), Depth = fields.Count - 1
            });
            previous = current;
        }
        return result;
    }

    private static void Collect(GridGroupNode node, Dictionary<string, int> counts,
        Dictionary<string, string> displays)
    {
        counts[node.Aggregate.FullKey] = node.Aggregate.ItemCount;
        displays[node.Aggregate.FullKey] = node.Aggregate.DisplayValue;
        foreach (var child in node.Children) Collect(child, counts, displays);
    }
}
