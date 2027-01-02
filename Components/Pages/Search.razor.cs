using System.Globalization;
using Clayzor.Lib.DALC;
using Clayzor.Lib.Entities.Inventory;
using Clayzor.Lib.Entities.Transactions;
using Clayzor.Lib.Web.Controls.Components.Form;
using Kesco.App.Web.Transactions.Services;
using Microsoft.AspNetCore.Components;
using MudBlazor;
using MudBlazor.Extensions;
using MudBlazor.Extensions.Options;
using Clayzor.Lib.Web.Controls.Components.Filter;
using Clayzor.Lib.Web.Controls.Components.Grid;
using Microsoft.Data.SqlClient;
using Microsoft.JSInterop;

namespace Kesco.App.Web.Transactions.Components.Pages;

public partial class Search
{
    private static readonly ClayToolbarButtonOptions _find = new() { Text = "Найти", Icon = Icons.Material.Filled.Search, Color = Color.Primary };
    private static readonly ClayToolbarButtonOptions _create = new() { Text = "Создать", Icon = Icons.Material.Filled.Add };
    private static readonly ClayToolbarButtonOptions _conditions = new() { Text = "Условия операций", Icon = Icons.Material.Filled.Tune };
    private static readonly ClayToolbarButtonOptions _swap = new() { Text = "Поменять стороны", Icon = Icons.Material.Filled.SwapHoriz };
    private static readonly ClayToolbarButtonOptions _columns = new() { Text = "Настройки колонок", Icon = Icons.Material.Filled.ViewColumn };
    private static readonly ClayToolbarButtonOptions _storedType = new()
        { Text = "Применить тип из профиля", Icon = Icons.Material.Filled.FilterAlt };
    private static readonly ClayToolbarButtonOptions _extraction = new() { Text = "Выписка", Icon = Icons.Material.Filled.Assessment };
    private readonly ClayGridOptions _gridOptions = new()
    {
        Id = "transactions-search",
        Title = "Операции",
        PageSize = 20,
        ShowTitle = false,
        ShowAddButton = false,
        ShowColumnSettings = false,
        ShowPrint = true,
        ShowExcel = true,
        ShowTotalWhenPagerHidden = true,
        FilterTrayExpandedByDefault = true,
        EnableValueFilter = true,
        ColumnMenuMode = ColumnMenuMode.Always,
        FilterColumnTypes = new Dictionary<string, ColumnType>
        {
            ["Id"] = ColumnType.Number, ["Date"] = ColumnType.Date, ["ChangedAt"] = ColumnType.Date,
            ["Amount"] = ColumnType.Decimal, ["AmountRub"] = ColumnType.Decimal,
            ["CurrencyId"] = ColumnType.Number, ["TypeId"] = ColumnType.Number, ["GroupId"] = ColumnType.Number,
            ["ChangedBy"] = ColumnType.Number, ["StoreBeforeId"] = ColumnType.Number, ["StoreAfterId"] = ColumnType.Number,
            ["PersonBeforeId"] = ColumnType.Number, ["PersonAfterId"] = ColumnType.Number,
            ["ManagerBeforeId"] = ColumnType.Number, ["ManagerAfterId"] = ColumnType.Number,
            ["ProjectBeforeId"] = ColumnType.Number, ["ProjectAfterId"] = ColumnType.Number,
            ["BasisDocumentId"] = ColumnType.Number, ["ProofDocumentId"] = ColumnType.Number,
            ["ContractDocumentId"] = ColumnType.Number, ["AnnexDocumentId"] = ColumnType.Number,
            ["ProofTypeId"] = ColumnType.Number, ["BankBefore"] = ColumnType.Boolean,
            ["BankAfter"] = ColumnType.Boolean, ["ResidentBefore"] = ColumnType.Boolean, ["ResidentAfter"] = ColumnType.Boolean
        }
    };
    private readonly ClayDataQuery _query = new();
    private ClayGrid<IClayGridRow>? _grid;
    private ElementReference _columnDropRoot;
    private DotNetObjectReference<Search>? _columnDropReference;
    private ClayDataQuery _initialQuery = new();
    private TransactionSearchEntry _entry = new();
    private IReadOnlyList<TransactionSearchRow> _rows = [];
    private IReadOnlyList<IClayGridRow> _gridRows = [];
    private IReadOnlyList<TransactionCurrencyTotal> _totals = [];
    private List<GridGroupNode> _groupTree = [];
    private readonly CancellationTokenSource _life = new();
    private readonly string _refreshRegistrationId = Guid.NewGuid().ToString("N");
    private DotNetObjectReference<Search>? _refreshReference;
    private bool _refreshRegistered;
    private CancellationTokenSource? _read;
    private Employee? CurrentUser;
    private TransactionAccess? _access;
    private string? _issue;
    private bool _loaded, _loading, _hasSearched, _lastReadSucceeded;
    private int _page = 1, _total, _gridKey, _operationCount, _groupCount;
    private long _revision;
    private ClayPeriod _operationPeriod = new(ClayPeriodKind.Day, DateTime.Today, DateTime.Today);
    private ClayPeriod _changePeriod = new(ClayPeriodKind.Custom, null, null);
    private bool _stale;
    private readonly Dictionary<int, TransactionConditionEdit> _parameterEdits = new();
    private int _parameterSlot;
    private int[] _columnProfile = [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13];
    private int[] _visibleColumns = [0, 1, 2, 3, 6, 9];

    private string TotalsText => string.Join("; ", _totals.Select(x =>
        $"{x.Amount:N2} ({(x.CurrencyId.HasValue ? x.CurrencyId.Value : "без валюты")}); RUB {x.AmountRub:N2}"));

    /// <inheritdoc />
    protected override void OnInitialized()
    {
        _entry = TransactionSearchEntry.Parse(new Uri(Nav.Uri), null);
        _gridOptions.EmptyText = "Поиск ещё не выполнен.";
        if (_entry.FixedFilter.TryGetValue("date", out var operationDate))
            _operationPeriod = UrlPeriod(operationDate);
        if (_entry.FixedFilter.TryGetValue("ChangeDate", out var changeDate))
            _changePeriod = UrlPeriod(changeDate);
        var nodes = new List<IClayFilterNode>();
        if (PeriodLeaf("Date", _operationPeriod, "tx-date") is { } date) nodes.Add(date);
        if (PeriodLeaf("ChangedAt", _changePeriod, "tx-change") is { } changed) nodes.Add(changed);
        _initialQuery = new()
        {
            CompositeFilter = new() { Logic = LogicalOperator.And, Nodes = nodes },
            SortColumns = [new("Id", true)]
        };
        _query.CompositeFilter = (ClayFilterGroupNode?)_initialQuery.CompositeFilter?.Clone();
        _query.SortColumns = [new("Id", true)];
        _query.PageSize = 20;
        if (_entry.FixedFilter.TryGetValue("text", out var text))
        {
            _query.SearchText = text;
            _initialQuery.SearchText = text;
            _gridOptions.InitialSearchText = text;
        }
    }

    /// <inheritdoc />
    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (!firstRender) return;
        try
        {
            CurrentUser = await Session.RequireAsync(Auth, _life.Token);
            var principal = (await Auth.GetAuthenticationStateAsync()).User.Identity?.Name;
            _access = await Directory.AccessAsync(Documents, Users, principal, _life.Token);
            await LoadPreferencesAsync(_life.Token);
            var catalog = await TransactionCatalog.ReadDocumentsAsync(Documents, _life.Token);
            var currencies = await TransactionCatalog.ReadCurrenciesAsync(Resources, _life.Token);
            _life.Token.ThrowIfCancellationRequested();
            _gridOptions.FilterLookupOptions = new Dictionary<string, IReadOnlyList<ClayFilterOption>>
            {
                ["TypeId"] = catalog.Types.Select(x => new ClayFilterOption { Value = x.Id, Label = x.Name }).ToArray(),
                ["GroupId"] = new[]
                {
                    new ClayFilterOption { Value = 1, Label = "ОПЛАТЫ" },
                    new ClayFilterOption { Value = 2, Label = "РЕАЛИЗАЦИИ" },
                    new ClayFilterOption { Value = 3, Label = "ОПЕРАЦИИ ПО КАССЕ" }
                },
                ["CurrencyId"] = currencies.Select(x => new ClayFilterOption
                {
                    Value = x.Id, Label = $"{x.Name} ({x.Symbol})"
                }).ToArray(),
                ["ProofTypeId"] = catalog.DocumentTypes.Select(x => new ClayFilterOption { Value = x.Id, Label = x.Name }).ToArray()
            };
            _loaded = true;
        }
        catch (OperationCanceledException) when (_life.IsCancellationRequested) { }
        catch (Exception ex) when (ex is UnauthorizedAccessException or FormatException) { _issue = ex.Message; }
        catch (SqlException) { }
        if (_life.IsCancellationRequested) return;
        await InvokeAsync(StateHasChanged);
        if (_loaded)
        {
            _columnDropReference ??= DotNetObjectReference.Create(this);
            await JS.InvokeVoidAsync("transactionsEditor.watchColumnDrops", _columnDropRoot, _columnDropReference);
            await JS.InvokeAsync<bool>("clayGridInline.focusFirst", _life.Token, new object[] { ".clay-grid-search input" });
        }
    }

    [Inject(Key = "DS_user")] private DbManager Users { get; set; } = null!;
    [Inject(Key = "DS_person")] private DbManager People { get; set; } = null!;
    [Inject(Key = "DS_resource")] private DbManager Resources { get; set; } = null!;
    [Inject] private TransactionDirectory Directory { get; set; } = null!;

    private async Task<Employee> FreshUserAsync(CancellationToken cancellationToken)
    {
        var principal = (await Auth.GetAuthenticationStateAsync()).User.Identity?.Name;
        return await Employee.GetCurrentWithRolesAsync(Users, principal, cancellationToken) ??
            throw new UnauthorizedAccessException("Не удалось подтвердить текущего сотрудника.");
    }

    private bool ShowNavigation => !_entry.HideMenu && _access?.CanUseProjects == true;

    private Task Find() => SearchAsync();

    /// <summary>Сохраняет порядок колонок после штатного перетаскивания без нового запроса данных.</summary>
    [JSInvokable]
    public async Task SaveColumnOrderAfterDrop()
    {
        CaptureColumnOrder();
        await SavePreferencesAsync(default);
    }

    /// <summary>Единый вход загрузки страницы из команды и событий грида.</summary>
    public async Task OnQueryChangedAsync(ClayDataQuery query)
    {
        if (!_loaded) return;
        CaptureColumnOrder();
        if (TypeSignature(query.CompositeFilter) != TypeSignature(_query.CompositeFilter))
            CaptureTypePreference(query.CompositeFilter);
        SynchronizePeriods(query);
        _hasSearched = true;
        await ReadAsync(query);
    }

    private async Task SearchAsync()
    {
        if (!_loaded || _loading) return;
        _hasSearched = true;
        _query.PageNumber = 1;
        await ReadAsync(_query);
    }

    private async Task ReadAsync(ClayDataQuery query)
    {
        if (_life.IsCancellationRequested) return;
        var revision = ++_revision;
        _read?.Cancel();
        _read?.Dispose();
        _read = new();
        var ct = _read.Token;
        var snapshot = Snapshot(query);
        if (snapshot.GroupColumns.SequenceEqual(_query.GroupColumns))
            snapshot.ExpandedGroups = [.. _query.ExpandedGroups];
        _query.SearchText = snapshot.SearchText;
        _query.CompositeFilter = (ClayFilterGroupNode?)snapshot.CompositeFilter?.Clone();
        _query.SortColumns = [.. snapshot.SortColumns];
        _query.GroupColumns = [.. snapshot.GroupColumns];
        _query.ExpandedGroups = [.. snapshot.ExpandedGroups];
        _query.PageNumber = snapshot.PageNumber;
        _query.PageSize = snapshot.PageSize;
        _page = snapshot.PageNumber;
        _loading = true;
        _lastReadSucceeded = false;
        _issue = null;
        _gridOptions.EmptyText = "Нет данных.";
        try
        {
            var current = await FreshUserAsync(ct);
            if (revision != _revision || ct.IsCancellationRequested) return;
            _access = await TransactionAccess.ReadAsync(Documents, current, ct);
            RestrictProjectColumns();
            var filter = DomainFilter(snapshot.CompositeFilter);
            await TransactionProjectGuard.ValidateAsync(Documents, People, Users, current, filter, ct);
            if (revision != _revision || ct.IsCancellationRequested) return;
            CurrentUser = current;
            var sort = TransactionGridQuery.ToSort(snapshot.SortColumns);
            if (snapshot.GroupColumns.Count > 0)
            {
                var grouped = await ReadGroupedAsync(snapshot, filter, sort, current, ct);
                if (revision != _revision || ct.IsCancellationRequested) return;
                _query.PageNumber = _page = snapshot.PageNumber;
                _rows = [];
                _gridRows = grouped.Rows;
                _groupTree = grouped.Tree;
                _totals = grouped.Totals;
                _total = grouped.EffectiveRows;
                _operationCount = grouped.OperationCount;
                _groupCount = grouped.GroupCount;
            }
            else
            {
                var result = await TransactionSearchDirectory.ReadPageAsync(Documents, current, filter,
                    snapshot.SearchText, sort, snapshot.PageNumber, snapshot.PageSize, ct);
                if (result.Rows.Count == 0 && snapshot.PageNumber > 1)
                {
                    var lastPage = Math.Max(1, (result.Total + snapshot.PageSize - 1) / snapshot.PageSize);
                    if (lastPage != snapshot.PageNumber)
                    {
                        snapshot.PageNumber = lastPage;
                        if (result.Total > 0)
                            result = await TransactionSearchDirectory.ReadPageAsync(Documents, current, filter,
                                snapshot.SearchText, sort, snapshot.PageNumber, snapshot.PageSize, ct);
                    }
                }
                if (revision != _revision || ct.IsCancellationRequested) return;
                _query.PageNumber = _page = snapshot.PageNumber;
                _rows = result.Rows;
                _groupTree = [];
                _gridRows = result.Rows.Select(x => (IClayGridRow)new DetailRow<TransactionSearchRow> { Item = x }).ToArray();
                _totals = result.Totals;
                _total = result.Total;
                _operationCount = result.Total;
                _groupCount = 0;
            }
            _query.TotalCount = _total;
            _stale = false;
            await SavePreferencesAsync(ct);
            _lastReadSucceeded = true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception) when (revision != _revision || ct.IsCancellationRequested) { }
        catch (SqlException) when (revision == _revision) { ClearReadResults(); }
        catch (Exception ex) when (revision == _revision && ex is FormatException or UnauthorizedAccessException)
        {
            ClearReadResults();
            _issue = ex.Message;
        }
        finally
        {
            if (revision == _revision && !_life.IsCancellationRequested)
            {
                _loading = false;
                await InvokeAsync(StateHasChanged);
            }
        }
    }

    private void ClearReadResults()
    {
        _rows = [];
        _gridRows = [];
        _groupTree = [];
        _totals = [];
        _total = 0;
        _operationCount = 0;
        _groupCount = 0;
        _query.TotalCount = 0;
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (_refreshRegistered)
        {
            try { await JS.InvokeVoidAsync("clayFormWindow.unregisterRefresh", _refreshRegistrationId); }
            catch (Exception ex) when (ex is JSDisconnectedException or InvalidOperationException) { }
        }
        _refreshReference?.Dispose();
        if (_columnDropReference is not null)
        {
            try { await JS.InvokeVoidAsync("transactionsEditor.unwatchColumnDrops", _columnDropRoot); }
            catch (Exception ex) when (ex is JSDisconnectedException or InvalidOperationException) { }
        }
        _columnDropReference?.Dispose();
        await _life.CancelAsync();
        if (_read is not null) await _read.CancelAsync();
        _read?.Dispose();
        _life.Dispose();
    }

    private static ClayDataQuery Snapshot(ClayDataQuery query) => new()
    {
        SearchText = query.SearchText,
        GroupEnabled = query.GroupEnabled,
        GroupColumns = [.. query.GroupColumns],
        ExpandedGroups = [.. query.ExpandedGroups],
        SortColumns = [.. query.SortColumns],
        PageNumber = query.PageNumber,
        PageSize = query.PageSize,
        TotalCount = query.TotalCount,
        CompositeFilter = (ClayFilterGroupNode?)query.CompositeFilter?.Clone()
    };

    private void SynchronizePeriods(ClayDataQuery query)
    {
        if (query.CompositeFilter is null || query.CompositeFilter.Nodes.Count == 0)
        {
            var root = new ClayFilterGroupNode { Logic = LogicalOperator.And };
            if (PeriodLeaf("Date", _operationPeriod, "tx-date") is { } date) root.Nodes.Add(date);
            if (PeriodLeaf("ChangedAt", _changePeriod, "tx-change") is { } changed) root.Nodes.Add(changed);
            query.CompositeFilter = root;
            _query.CompositeFilter = (ClayFilterGroupNode)root.Clone();
            RecreateGrid();
            return;
        }
        SynchronizePeriod(query.CompositeFilter, "Date", "date", ref _operationPeriod);
        SynchronizePeriod(query.CompositeFilter, "ChangedAt", "ChangeDate", ref _changePeriod);
    }

    private static bool ContainsColumn(ClayFilterGroupNode root, string field) =>
        root.Nodes.OfType<ColumnFilter>().Any(x => string.Equals(x.Column, field, StringComparison.OrdinalIgnoreCase)) ||
        root.Nodes.OfType<ClayFilterGroupNode>().Any(x => ContainsColumn(x, field));

    private void SynchronizePeriod(ClayFilterGroupNode root, string field, string key, ref ClayPeriod target)
    {
        if (_entry.FixedFilter.ContainsKey(key)) return;
        if (!ContainsColumn(root, field))
        {
            target = new(ClayPeriodKind.Custom, null, null);
            return;
        }
        if (CountColumns(root, field) != 1)
        {
            target = new(ClayPeriodKind.Custom, null, null);
            return;
        }
        var leaf = FindColumn(root, field);
        if (leaf?.Value is not DateTime || leaf.Operator == ColumnFilterOperator.GreaterThan ||
            leaf.HasSecondClause && leaf.SecondOperator is not (ColumnFilterOperator.LessThan or ColumnFilterOperator.LessThanOrEqual))
        {
            target = new(ClayPeriodKind.Custom, null, null);
            return;
        }
        DateTime? from = leaf.Operator switch
        {
            ColumnFilterOperator.Equals or ColumnFilterOperator.GreaterThanOrEqual => ((DateTime)leaf.Value).Date,
            _ => null
        };
        DateTime? to = leaf.Operator == ColumnFilterOperator.Equals ? ((DateTime)leaf.Value).Date : null;
        if (leaf.HasSecondClause && leaf.SecondValue is DateTime second)
        {
            if (leaf.SecondOperator == ColumnFilterOperator.LessThan) to = second.Date.AddDays(-1);
            else if (leaf.SecondOperator == ColumnFilterOperator.LessThanOrEqual) to = second.Date;
        }
        else if (leaf.Operator == ColumnFilterOperator.LessThan) to = ((DateTime)leaf.Value).Date.AddDays(-1);
        else if (leaf.Operator == ColumnFilterOperator.LessThanOrEqual) to = ((DateTime)leaf.Value).Date;
        target = new(PeriodKind(from, to), from, to);
    }

    private static ClayPeriodKind PeriodKind(DateTime? from, DateTime? to)
    {
        if (from is not { } start || to is not { } end) return ClayPeriodKind.Custom;
        if (start == end) return ClayPeriodKind.Day;
        if (start.DayOfWeek == DayOfWeek.Monday && end == start.AddDays(6)) return ClayPeriodKind.Week;
        if (start.Day == 1 && end == start.AddMonths(1).AddDays(-1)) return ClayPeriodKind.Month;
        var quarter = new DateTime(start.Year, (start.Month - 1) / 3 * 3 + 1, 1);
        if (start == quarter && end == quarter.AddMonths(3).AddDays(-1)) return ClayPeriodKind.Quarter;
        if (start.Month == 1 && start.Day == 1 && end.Year == start.Year && end.Month == 12 && end.Day == 31)
            return ClayPeriodKind.Year;
        return ClayPeriodKind.Custom;
    }

    private static ColumnFilter? FindColumn(ClayFilterGroupNode root, string field) =>
        root.Nodes.OfType<ColumnFilter>().FirstOrDefault(x => string.Equals(x.Column, field, StringComparison.OrdinalIgnoreCase)) ??
        root.Nodes.OfType<ClayFilterGroupNode>().Select(x => FindColumn(x, field)).FirstOrDefault(x => x is not null);

    private static int CountColumns(ClayFilterGroupNode root, string field) =>
        root.Nodes.OfType<ColumnFilter>().Count(x => string.Equals(x.Column, field, StringComparison.OrdinalIgnoreCase)) +
        root.Nodes.OfType<ClayFilterGroupNode>().Sum(x => CountColumns(x, field));

    private void RecreateGrid()
    {
        _initialQuery = Snapshot(_query);
        _gridOptions.PageSize = _query.PageSize;
        _gridOptions.InitialSearchText = _query.SearchText;
        _gridKey++;
    }

    private async Task ChangeOperationPeriod(ClayPeriod value)
    {
        if (_entry.FixedFilter.ContainsKey("date"))
        {
            _issue = "Дата операции зафиксирована параметром URL и не может быть изменена.";
            return;
        }
        _operationPeriod = value;
        if (!UpdatePeriod("Date", value, "tx-date")) return;
        _page = 1;
        _query.PageNumber = 1;
        _hasSearched = true;
        await ReadAsync(_query);
    }

    private void ChangeModifiedPeriod(ClayPeriod value)
    {
        if (_entry.FixedFilter.ContainsKey("ChangeDate"))
        {
            _issue = "Дата изменения зафиксирована параметром URL и не может быть изменена.";
            return;
        }
        _changePeriod = value;
        UpdatePeriod("ChangedAt", value, "tx-change");
    }

    private static ClayPeriod UrlPeriod(string? raw)
    {
        if (string.IsNullOrEmpty(raw)) return new(ClayPeriodKind.Custom, null, null);
        var parts = raw.Split(';');
        DateTime? Parse(string? value) => string.IsNullOrEmpty(value) ? null :
            DateTime.TryParseExact(value, "dd.MM.yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
                ? day : throw new FormatException("Неверная дата в параметре поиска.");
        return new(ClayPeriodKind.Custom, Parse(parts[0]), Parse(parts.Length > 1 ? parts[1] : null));
    }

    private static ColumnFilter? PeriodLeaf(string field, ClayPeriod value, string owner)
    {
        if (!value.From.HasValue && !value.To.HasValue) return null;
        var leaf = new ColumnFilter
        {
            Column = field, ParamName = owner + "-range",
            Operator = value.From.HasValue ? ColumnFilterOperator.GreaterThanOrEqual : ColumnFilterOperator.LessThan,
            Value = value.From?.Date ?? value.To!.Value.Date.AddDays(1)
        };
        if (value.From.HasValue && value.To.HasValue)
        {
            leaf.SecondOperator = ColumnFilterOperator.LessThan;
            leaf.SecondValue = value.To.Value.Date.AddDays(1);
        }
        return leaf;
    }

    private bool UpdatePeriod(string field, ClayPeriod value, string owner)
    {
        if (value.From.HasValue && value.To.HasValue && value.From > value.To)
        {
            _issue = "Начало периода позже окончания.";
            return false;
        }
        if (value.Kind != ClayPeriodKind.Custom && !value.IsComplete)
        {
            _issue = "Укажите полный период.";
            return false;
        }
        var current = (ClayFilterGroupNode?)_query.CompositeFilter?.Clone() ?? new();
        RemoveOwned(current, owner, field);
        if (current.Logic == LogicalOperator.Or && current.Nodes.Count > 0)
            current = new() { Logic = LogicalOperator.And, Nodes = [current] };
        current.Logic = LogicalOperator.And;
        if (PeriodLeaf(field, value, owner) is { } period) current.Nodes.Add(period);
        _query.CompositeFilter = current;
        _initialQuery.CompositeFilter = (ClayFilterGroupNode?)current.Clone();
        _gridOptions.InitialSearchText = _query.SearchText;
        RecreateGrid();
        _issue = null;
        _stale = true;
        return true;
    }

    private static void RemoveOwned(ClayFilterGroupNode group, string owner, string field)
    {
        group.Nodes.RemoveAll(node => node is ColumnFilter leaf &&
            (leaf.ParamName.StartsWith(owner + "-", StringComparison.Ordinal) ||
             string.Equals(leaf.Column, field, StringComparison.OrdinalIgnoreCase)));
        foreach (var nested in group.Nodes.OfType<ClayFilterGroupNode>()) RemoveOwned(nested, owner, field);
        group.Nodes.RemoveAll(node => node is ClayFilterGroupNode nested && nested.Nodes.Count == 0);
    }

    private async Task EditCondition(int? slot)
    {
        if (_loading || CurrentUser is null || _access?.CanUseProjects != true ||
            slot.HasValue && !_parameterEdits.ContainsKey(slot.Value)) return;
        var dialog = await Dialogs.ShowExAsync<TransactionConditionDialog>("Условия операций", new DialogParameters
        {
            [nameof(TransactionConditionDialog.Actor)] = CurrentUser.Id,
            [nameof(TransactionConditionDialog.Existing)] = slot.HasValue ? _parameterEdits[slot.Value] : null,
            [nameof(TransactionConditionDialog.After)] = false
        }, new DialogOptionsEx { DragMode = MudDialogDragMode.Simple, CloseOnEscapeKey = true, BackdropClick = false });
        if (await dialog.Result is not { Canceled: false, Data: TransactionConditionEdit edit }) return;
        var target = slot ?? ++_parameterSlot;
        _parameterEdits[target] = edit;
        var root = (ClayFilterGroupNode?)_query.CompositeFilter?.Clone() ?? new();
        if (slot.HasValue)
        {
            if (!ReplaceSlot(root, target, edit.Caption)) return;
        }
        else
        {
            if (root.Logic == LogicalOperator.Or && root.Nodes.Count > 0)
                root = new() { Logic = LogicalOperator.And, Nodes = [root] };
            root.Nodes.Add(new ClayNamedCondition("TxParam", target, edit.Caption));
        }
        _query.CompositeFilter = root;
        _initialQuery.CompositeFilter = (ClayFilterGroupNode)root.Clone();
        _page = 1;
        _query.PageNumber = 1;
        RecreateGrid();
        _hasSearched = true;
        await ReadAsync(_query);
    }

    private static bool ReplaceSlot(ClayFilterGroupNode group, int slot, string caption)
    {
        for (var i = 0; i < group.Nodes.Count; i++)
        {
            switch (group.Nodes[i])
            {
                case ClayNamedCondition condition when condition.Kind == "TxParam" && condition.Id == slot:
                    group.Nodes[i] = condition with { Caption = caption };
                    return true;
                case ClayFilterGroupNode nested when ReplaceSlot(nested, slot, caption):
                    return true;
            }
        }
        return false;
    }

    private async Task ApplyStoredType()
    {
        if (_entry.TypeFixed || _entry.TransactionType is not int type || _loading) return;
        var root = (ClayFilterGroupNode?)_query.CompositeFilter?.Clone() ?? new();
        RemoveTypeLeaves(root);
        if (root.Logic == LogicalOperator.Or && root.Nodes.Count > 0)
            root = new() { Logic = LogicalOperator.And, Nodes = [root] };
        var group = type is -1 or -2 or -3;
        root.Nodes.Add(new ColumnFilter
        {
            Column = group ? "GroupId" : "TypeId", Operator = ColumnFilterOperator.Equals,
            Value = group ? -type : type, ParamName = "tx-type-profile"
        });
        _query.CompositeFilter = root;
        CaptureTypePreference(root);
        RecreateGrid();
        _hasSearched = true;
        await ReadAsync(_query);
    }

    private static string TypeSignature(ClayFilterGroupNode? root)
    {
        var values = new List<string>();
        Read(root);
        return string.Join("|", values);

        void Read(ClayFilterGroupNode? group)
        {
            if (group is null) return;
            values.AddRange(group.Nodes.OfType<ColumnFilter>()
                .Where(x => x.Column is "TypeId" or "GroupId")
                .Select(x => $"{x.Column}:{x.Operator}:{x.Value}"));
            foreach (var nested in group.Nodes.OfType<ClayFilterGroupNode>()) Read(nested);
        }
    }

    private void CaptureTypePreference(ClayFilterGroupNode? root)
    {
        if (_entry.TypeFixed) return;
        var leaves = new List<ColumnFilter>();
        Read(root);
        if (leaves.Count == 0) _entry = _entry with { TransactionType = null };
        else if (leaves.Count == 1 && leaves[0].Value is int value && leaves[0].Operator == ColumnFilterOperator.Equals)
            _entry = _entry with { TransactionType = leaves[0].Column == "GroupId" ? -value : value };

        void Read(ClayFilterGroupNode? group)
        {
            if (group is null) return;
            leaves.AddRange(group.Nodes.OfType<ColumnFilter>().Where(x => x.Column is "TypeId" or "GroupId"));
            foreach (var nested in group.Nodes.OfType<ClayFilterGroupNode>()) Read(nested);
        }
    }

    private static void RemoveTypeLeaves(ClayFilterGroupNode root)
    {
        root.Nodes.RemoveAll(x => x is ColumnFilter leaf && leaf.Column is "TypeId" or "GroupId");
        foreach (var nested in root.Nodes.OfType<ClayFilterGroupNode>()) RemoveTypeLeaves(nested);
        root.Nodes.RemoveAll(x => x is ClayFilterGroupNode nested && nested.Nodes.Count == 0);
    }

    private TransactionFilterNode? DomainFilter(ClayFilterGroupNode? root)
    {
        var user = TransactionGridQuery.ToDomain(root, ParameterNodes());
        var fixedUrl = TransactionLegacyFilter.Parse(_entry.FixedFilter);
        var nodes = new List<TransactionFilterNode>();
        if (_entry.TypeActive && _entry.TransactionType is int type)
        {
            var group = type is -1 or -2 or -3;
            nodes.Add(new TransactionFilterNode.Leaf(new(
                group ? TransactionFilterField.GroupId : TransactionFilterField.TypeId,
                TransactionFilterOperator.Equals, group ? -type : type)));
        }
        if (fixedUrl is not null) nodes.Add(fixedUrl);
        if (user is not null) nodes.Add(user);
        return nodes.Count == 0 ? null : nodes.Count == 1 ? nodes[0] :
            new TransactionFilterNode.Group(TransactionFilterLogic.And, nodes);
    }

    private IReadOnlyDictionary<int, TransactionFilterNode> ParameterNodes() => _parameterEdits.ToDictionary(
        x => x.Key, x => (TransactionFilterNode)new TransactionFilterNode.Special(new(x.Value.Kind)
        {
            After = x.Value.After,
            Project = x.Value.Project,
            OtherProject = x.Value.OtherProject
        }));

    private int[] ActiveParameterSlots()
    {
        var slots = new List<int>();
        Read(_query.CompositeFilter);
        return _parameterEdits.Keys.Where(slots.Contains).OrderBy(x => x).ToArray();

        void Read(ClayFilterGroupNode? group)
        {
            if (group is null) return;
            slots.AddRange(group.Nodes.OfType<ClayNamedCondition>()
                .Where(x => x.Kind == "TxParam").Select(x => x.Id));
            foreach (var nested in group.Nodes.OfType<ClayFilterGroupNode>()) Read(nested);
        }
    }

    private async Task SwapSidesAsync()
    {
        if (_loading || _query.CompositeFilter is null) return;
        var root = TransactionGridQuery.SwapSides(_query.CompositeFilter);
        _query.CompositeFilter = root;
        _initialQuery.CompositeFilter = (ClayFilterGroupNode)root.Clone();
        RecreateGrid();
        _page = 1;
        _query.PageNumber = 1;
        _hasSearched = true;
        await ReadAsync(_query);
    }

    private async Task EnsureRefreshRegistrationAsync()
    {
        if (_refreshRegistered || _life.IsCancellationRequested) return;
        try
        {
            await JS.InvokeVoidAsync("clayFormWindow.registerRefresh", _life.Token, _refreshRegistrationId,
                _refreshReference ??= DotNetObjectReference.Create(this));
            _refreshRegistered = true;
        }
        catch
        {
            _refreshReference?.Dispose();
            _refreshReference = null;
            throw;
        }
    }

    /// <summary>Перечитывает текущий принятый запрос после подтверждённой записи дочернего окна.</summary>
    [JSInvokable]
    public async Task<bool> RefreshFromChildAsync()
    {
        if (_life.IsCancellationRequested) return false;
        await InvokeAsync(async () =>
        {
            if (_hasSearched) await ReadAsync(_query);
        });
        return !_life.IsCancellationRequested && (!_hasSearched || _lastReadSucceeded);
    }

    private async Task Open(int id)
    {
        await EnsureRefreshRegistrationAsync();
        if (_life.IsCancellationRequested) return;
        var url = Nav.GetUriWithQueryParameters("finop.aspx", new Dictionary<string, object?> { ["id"] = id });
        await Windows.OpenAsync(url, $"transaction-{id}", _life.Token, refreshRegistrationId: _refreshRegistrationId);
    }

    private void Create() => Nav.NavigateTo("finop.aspx");
    private void Extraction() => Nav.NavigateTo("extraction.aspx");

    /// <inheritdoc />
    public Task ExcelExportAsync(ExcelExportRequest request) => ExportExcelAsync(request);
    /// <inheritdoc />
    public Task<string> BuildPrintHtmlAsync(IReadOnlyList<ClayColumnMeta> columns, string title,
        string? filterDescription, string? groupDescription) => PrintHtmlAsync(columns, title, filterDescription, groupDescription);
    /// <inheritdoc />
    public Task<string> BuildPrintHtmlForCurrentPageAsync(IReadOnlyList<ClayColumnMeta> columns, string title,
        string? filterDescription, string? groupDescription) =>
        PrintCurrentHtmlAsync(columns, title, filterDescription, groupDescription);
    /// <inheritdoc />
    public Task<string> BuildPrintHtmlForSelectedAsync(IReadOnlyList<ClayColumnMeta> columns, string title,
        IReadOnlyList<int> selectedIds, string? filterDescription, string? groupDescription) =>
        PrintSelectedHtmlAsync(columns, title, selectedIds, filterDescription, groupDescription);
    /// <inheritdoc />
    public bool IsLevelFullyExpanded(int depth) => GroupLevelExpanded(depth);
    /// <inheritdoc />
    public Task ToggleLevelExpandedAsync(int depth) => ToggleGroupLevelAsync(depth);
    /// <inheritdoc />
    public Task<Dictionary<string, HashSet<int>>> LoadGroupChildIdsAsync(IReadOnlyList<string> groupFullKeys,
        ClayDataQuery query) => Task.FromResult(new Dictionary<string, HashSet<int>>());
    /// <inheritdoc />
    public async Task<DistinctValuesResult> LoadDistinctValuesAsync(string sqlName, ClayDataQuery query, int limit = 100)
    {
        if (!Enum.TryParse<TransactionFilterField>(sqlName, out var field))
            throw new FormatException("Неизвестная колонка уникальных значений.");
        var snapshot = Snapshot(query);
        var current = await FreshUserAsync(_life.Token);
        var filter = DomainFilter(TransactionGridQuery.WithoutColumn(snapshot.CompositeFilter, sqlName));
        await TransactionProjectGuard.ValidateAsync(Documents, People, Users, current, filter, _life.Token);
        CurrentUser = current;
        var result = await TransactionSearchDirectory.DistinctAsync(Documents, current, field, filter,
            snapshot.SearchText, limit, _life.Token);
        return new()
        {
            Values = result.Values, Capped = result.Capped, HasBlanks = result.HasBlanks, TotalDistinct = result.Total
        };
    }
}
