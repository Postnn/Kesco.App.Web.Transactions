using System.Globalization;
using Clayzor.Lib.Entities.Transactions;
using Clayzor.Lib.Web.Controls.Components.Filter;
using Clayzor.Lib.Web.Controls.Components.Grid;
using Kesco.App.Web.Transactions.Services;
using MudBlazor;
using MudBlazor.Extensions;
using MudBlazor.Extensions.Options;

namespace Kesco.App.Web.Transactions.Components.Pages;

public partial class Search
{
    private static readonly IReadOnlyDictionary<int, string> ColumnTitles = new Dictionary<int, string>
    {
        [0] = "Код", [1] = "Дата", [2] = "Плательщик", [3] = "Получатель",
        [4] = "КредитПроект", [5] = "ДебетПроект", [6] = "Сумма", [7] = "Документ",
        [8] = "СуммаРуб", [9] = "Назначение", [10] = "Проекты",
        [11] = "Номер документа подтверждения", [12] = "СкладДО", [13] = "СкладПосле"
    };
    private IReadOnlyDictionary<string, string> _savedPreferences = new Dictionary<string, string>();
    private readonly HashSet<string> _loadedPreferenceKeys = new(StringComparer.OrdinalIgnoreCase);
    private bool? _preferencesLoaded;

    private bool AllowedColumn(int id) => _access?.CanUseProjects == true || id is not (4 or 5 or 10);

    private void RestrictProjectColumns()
    {
        _columnProfile = _columnProfile.Where(AllowedColumn).ToArray();
        _visibleColumns = _visibleColumns.Where(AllowedColumn).ToArray();
    }

    private async Task LoadPreferencesAsync(CancellationToken cancellationToken)
    {
        _preferencesLoaded = false;
        _loadedPreferenceKeys.Clear();
        var values = await TransactionPreferenceStore.LoadAsync(Users, _entry.Clid, cancellationToken);
        int? storedType = values.TryGetValue("TransactionType", out var typeText) && typeText.Length > 0
            ? int.Parse(typeText, CultureInfo.InvariantCulture)
            : null;
        _entry = TransactionSearchEntry.Parse(new Uri(Nav.Uri), storedType);
        if (values.TryGetValue("TransactionColumns", out var columns) && columns.Length > 0)
        {
            var ids = columns.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Select(x => int.Parse(x, CultureInfo.InvariantCulture)).ToArray();
            if (ids.Any(x => x is < 1 or > 13) || ids.Distinct().Count() != ids.Length)
                throw new FormatException("Сохранённый профиль колонок повреждён.");
            if (!ids.Contains(6)) ids = [.. ids, 6];
            _columnProfile = [0, .. ids, .. Enumerable.Range(1, 13).Where(id => !ids.Contains(id))];
            _visibleColumns = [0, .. ids];
        }
        if (values.TryGetValue("TransactionPageSize", out var sizeText) && sizeText.Length > 0)
        {
            var size = int.Parse(sizeText, CultureInfo.InvariantCulture);
            if (size is < 1 or > 999) throw new FormatException("Сохранённый размер страницы повреждён.");
            _query.PageSize = size;
            _initialQuery.PageSize = size;
            _gridOptions.PageSize = size;
        }
        RestrictProjectColumns();
        TransactionGridQuery.ToDomain(_initialQuery.CompositeFilter);
        _query.CompositeFilter = (ClayFilterGroupNode?)_initialQuery.CompositeFilter?.Clone();
        _query.SortColumns = [.. _initialQuery.SortColumns];
        _query.GroupColumns = [.. _initialQuery.GroupColumns];
        RecreateGrid();
        _savedPreferences = new Dictionary<string, string>(values, StringComparer.OrdinalIgnoreCase);
        foreach (var key in values.Keys) _loadedPreferenceKeys.Add(key);
        _preferencesLoaded = true;
    }

    private async Task RefreshPreferenceKeysAsync(CancellationToken cancellationToken)
    {
        var values = await TransactionPreferenceStore.LoadAsync(Users, _entry.Clid, cancellationToken);
        _savedPreferences = new Dictionary<string, string>(values, StringComparer.OrdinalIgnoreCase);
        _loadedPreferenceKeys.Clear();
        foreach (var key in values.Keys) _loadedPreferenceKeys.Add(key);
    }

    private async Task EditColumns()
    {
        if (_loading || CurrentUser is null) return;
        if (_preferencesLoaded == false) await LoadPreferencesAsync(_life.Token);
        CaptureColumnOrder();
        RestrictProjectColumns();
        var items = _columnProfile.Select(id => new ColumnSettingsItem
        {
            SqlName = SqlName(id), DisplayName = ColumnTitles[id], IsVisible = _visibleColumns.Contains(id) || id is 0 or 6,
            IsReadonly = id is 0 or 6
        }).ToList();
        var dialog = await Dialogs.ShowExAsync<ClayColumnSettingsDialog>("Настройки колонок", new DialogParameters
        {
            [nameof(ClayColumnSettingsDialog.Items)] = items,
            [nameof(ClayColumnSettingsDialog.ShowGrouping)] = false,
            [nameof(ClayColumnSettingsDialog.ShowSorting)] = false
        }, new DialogOptionsEx { DragMode = MudDialogDragMode.Simple, CloseOnEscapeKey = true, BackdropClick = false });
        if (await dialog.Result is not { Canceled: false, Data: List<ColumnSettingsItem> accepted }) return;
        if (accepted.Count != _columnProfile.Length || accepted.Select(x => x.SqlName).Distinct().Count() != _columnProfile.Length ||
            accepted.Any(x => !AllowedColumn(ColumnId(x.SqlName))) || !accepted.Any(x => x.SqlName == SqlName(0) && x.IsVisible) ||
            !accepted.Any(x => x.SqlName == SqlName(6) && x.IsVisible))
            throw new FormatException("Колонки «Код» и «Сумма» обязательны; полный каталог должен быть сохранён.");
        _columnProfile = accepted.Select(x => ColumnId(x.SqlName)).ToArray();
        _visibleColumns = accepted.Where(x => x.IsVisible || x.SqlName == SqlName(0) || x.SqlName == SqlName(6))
            .Select(x => ColumnId(x.SqlName)).ToArray();
        _gridOptions.InitialSearchText = _query.SearchText;
        RecreateGrid();
        await SavePreferencesAsync(default);
    }

    private void CaptureColumnOrder()
    {
        if (_grid is not IClayGrid grid) return;
        var visible = grid.GetVisibleColumns().Select(x => x.ColumnId).Where(x => x is >= 0 and <= 13).ToArray();
        if (visible.Length == 0) return;
        var visibleSet = visible.ToHashSet();
        var order = new List<int>(visible);
        foreach (var id in _columnProfile.Where(x => !visibleSet.Contains(x)))
        {
            var next = _columnProfile.SkipWhile(x => x != id).Skip(1).Where(order.Contains).Cast<int?>().FirstOrDefault();
            order.Insert(next.HasValue ? order.IndexOf(next.Value) : order.Count, id);
        }
        _columnProfile = order.ToArray();
        _visibleColumns = order.Where(id => id == 6 || visibleSet.Contains(id) ||
            grid.IsGrouped(SqlName(id)) && grid.GetColumnMetaById(id) is not null && !grid.IsColumnHidden(SqlName(id))).ToArray();
    }

    private async Task SavePreferencesAsync(CancellationToken cancellationToken)
    {
        if (CurrentUser is null || _preferencesLoaded == false) return;
        Dictionary<string, string> Desired()
        {
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["TransactionColumns"] = string.Join(',', _visibleColumns.Where(x => x > 0)),
                ["TransactionPageSize"] = _query.PageSize.ToString(CultureInfo.InvariantCulture)
            };
            if (!_entry.TypeFixed)
                result["TransactionType"] = _entry.TransactionType?.ToString(CultureInfo.InvariantCulture) ?? "";
            return result;
        }
        var values = Desired();
        var principal = (await Auth.GetAuthenticationStateAsync()).User.Identity?.Name;
        foreach (var key in values.Keys.ToArray())
        {
            var pair = new KeyValuePair<string, string>(key, values[key]);
            if (_preferencesLoaded == true && !_loadedPreferenceKeys.Contains(pair.Key))
            {
                await RefreshPreferenceKeysAsync(cancellationToken);
                if (_loadedPreferenceKeys.Contains(pair.Key))
                {
                    var desired = pair.Value;
                    values = Desired();
                    values[pair.Key] = desired;
                }
            }
            if (_preferencesLoaded == true && !_loadedPreferenceKeys.Contains(pair.Key)) continue;
            if (_savedPreferences.GetValueOrDefault(pair.Key) == pair.Value) continue;
            await TransactionPreferenceStore.SaveAsync(Users, _entry.Clid, pair.Key, pair.Value, principal, cancellationToken);
            _savedPreferences = new Dictionary<string, string>(_savedPreferences, StringComparer.OrdinalIgnoreCase)
            {
                [pair.Key] = pair.Value
            };
        }
    }

    private static int ColumnId(string name) => name switch
    {
        "Id" => 0, "Date" => 1, "PersonBeforeId" => 2, "PersonAfterId" => 3,
        "ProjectBeforeId" => 4, "ProjectAfterId" => 5, "Amount" => 6, "BasisDocumentId" => 7,
        "AmountRub" => 8, "Description" => 9, "Projects" => 10, "ProofDocumentNumber" => 11,
        "StoreBeforeId" => 12, "StoreAfterId" => 13,
        _ => throw new FormatException("Неизвестная колонка профиля.")
    };

    private static string SqlName(int id) => id switch
    {
        0 => "Id", 1 => "Date", 2 => "PersonBeforeId", 3 => "PersonAfterId",
        4 => "ProjectBeforeId", 5 => "ProjectAfterId", 6 => "Amount", 7 => "BasisDocumentId",
        8 => "AmountRub", 9 => "Description", 10 => "Projects", 11 => "ProofDocumentNumber",
        12 => "StoreBeforeId", 13 => "StoreAfterId",
        _ => throw new FormatException("Неизвестная колонка профиля.")
    };
}
