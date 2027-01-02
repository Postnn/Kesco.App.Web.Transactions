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
            var bytes = ClayGridExcelGenerator.ExportToExcel(request.Title, ExportColumns(request.VisibleColumns, rows), rows,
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
        return ClayGridPrintHtmlGenerator.Build(title, ExportColumns(columns, rows, forPrint: true), rows,
            new TransactionCellReader(print: true),
            filterDescription, groupDescription);
    }

    private static IReadOnlyList<ClayColumnMeta> ExportColumns(IReadOnlyList<ClayColumnMeta> columns,
        IReadOnlyList<IClayGridRow> rows, bool forPrint = false)
    {
        var details = rows.OfType<DetailRow<TransactionSearchRow>>().ToArray();
        var currencyIds = details.Select(x => x.Item.CurrencyId).Distinct().ToArray();
        var units = details.Select(x => x.Item.Unit).Where(x => !string.IsNullOrWhiteSpace(x))
            .Distinct(StringComparer.Ordinal).ToArray();
        var unit = currencyIds.Length == 1 && currencyIds[0].HasValue && units.Length == 1 &&
            details.All(x => !string.IsNullOrWhiteSpace(x.Item.Unit)) ? units[0] : null;
        var result = columns.Select(column => column.ColumnId != 6 || unit is null ? column : new ClayColumnMeta
        {
            ColumnId = column.ColumnId, SqlName = column.SqlName, DisplayName = $"{column.DisplayName} ({unit})",
            SortName = column.SortName, Groupable = column.Groupable, Filterable = column.Filterable,
            AllowValueFilter = column.AllowValueFilter, BoolTrueLabel = column.BoolTrueLabel,
            BoolFalseLabel = column.BoolFalseLabel, Type = column.Type
        }).ToList();
        if (currencyIds.Length > 1 && (!forPrint || units.Length == 1) &&
            result.FindIndex(x => x.ColumnId == 6) is var amountIndex && amountIndex >= 0)
            result.Insert(amountIndex + 1, new ClayColumnMeta
            {
                ColumnId = 100, SqlName = "CurrencyUnit", DisplayName = "Валюта",
                SortName = "CurrencyUnit", Type = result[amountIndex].Type
            });
        return result;
    }

    private async Task<IReadOnlyList<IClayGridRow>> ExportRowsAsync(ExcelExportMode mode,
        IReadOnlyList<int> selectedIds)
    {
        if (CurrentUser is null || mode == ExcelExportMode.Selected && selectedIds.Count == 0) return [];
        var current = await FreshUserAsync(_life.Token);
        var access = await TransactionAccess.ReadAsync(Documents, current, _life.Token);
        if (!access.CanBrowse) throw new UnauthorizedAccessException("Чтение финансовых операций отозвано.");
        var root = DomainFilter(_query.CompositeFilter);
        await TransactionProjectGuard.ValidateAsync(Documents, People, Users, current, root, _life.Token);
        CurrentUser = current;
        var fields = CurrentGroupFields(_query);
        if (!access.CanUseProjects && fields.Any(x => x is TransactionFilterField.ProjectBeforeId or
            TransactionFilterField.ProjectAfterId or TransactionFilterField.ProjectBeforeName or
            TransactionFilterField.ProjectAfterName))
            throw new UnauthorizedAccessException("Группировка по бизнес-проектам недоступна.");
        if (mode == ExcelExportMode.CurrentPage)
            return MaskProjects(access, _gridRows, fields);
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
        var rows = await TransactionSearchDirectory.ReadAllAsync(Documents, current, root,
            _query.SearchText, sort, fields);
        if (fields.Count == 0)
            return rows.Select(x => new DetailRow<TransactionSearchRow> { Item = x }).ToArray();
        TransactionSearchDirectory.MaskProjects(access, rows);
        return WithGroupHeaders(rows, fields, !access.CanUseProjects);
    }

    private IReadOnlyList<IClayGridRow> WithGroupHeaders(IReadOnlyList<TransactionSearchRow> rows,
        IReadOnlyList<TransactionFilterField> fields, bool maskProjects)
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
                var projectGroup = header.Depth < fields.Count && fields[header.Depth] is
                    TransactionFilterField.ProjectBeforeId or TransactionFilterField.ProjectAfterId or
                    TransactionFilterField.ProjectBeforeName or TransactionFilterField.ProjectAfterName;
                if (maskProjects && projectGroup) header.DisplayValue = "";
                else if (displays.TryGetValue(header.FullKey, out var display)) header.DisplayValue = display;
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

    private static IReadOnlyList<IClayGridRow> MaskProjects(TransactionAccess access, IEnumerable<IClayGridRow> rows,
        IReadOnlyList<TransactionFilterField> fields)
    {
        if (access.CanUseProjects) return rows.ToArray();
        var result = new List<IClayGridRow>();
        foreach (var row in rows)
        {
            if (row is GroupHeaderRow header)
            {
                result.Add(new GroupHeaderRow
                {
                    FullKey = header.FullKey, ItemCount = header.ItemCount, Depth = header.Depth,
                    IsExpanded = header.IsExpanded, GroupKeys = [.. header.GroupKeys],
                    SelectedItemCount = header.SelectedItemCount,
                    DisplayValue = header.Depth < fields.Count && fields[header.Depth] is
                        TransactionFilterField.ProjectBeforeId or TransactionFilterField.ProjectAfterId or
                        TransactionFilterField.ProjectBeforeName or TransactionFilterField.ProjectAfterName
                        ? "" : header.DisplayValue
                });
            }
            else if (row is DetailRow<TransactionSearchRow> detail)
            {
                var item = detail.Item.Clone();
                TransactionSearchDirectory.MaskProjects(access, [item]);
                result.Add(new DetailRow<TransactionSearchRow>
                {
                    Item = item, GroupKey = detail.GroupKey, Depth = detail.Depth
                });
            }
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
