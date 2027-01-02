using System.Globalization;
using Clayzor.Lib.Entities;
using Clayzor.Lib.Entities.BProjects;
using Clayzor.Lib.Entities.Inventory;
using Clayzor.Lib.Entities.Resources;
using Clayzor.Lib.Entities.Stores;
using Clayzor.Lib.Entities.Transactions;
using Clayzor.Lib.Web.Controls.Components.Form;
using Clayzor.Lib.Web.Controls.Components.Select;
using Clayzor.Lib.Web.DBSelect.BProjects;
using Clayzor.Lib.Web.DBSelect.Documents;
using Clayzor.Lib.Web.DBSelect.Equipment;
using Clayzor.Lib.Web.DBSelect.Persons;
using Clayzor.Lib.Web.DBSelect.Transactions;
using Microsoft.AspNetCore.Components;
using MudBlazor;

namespace Kesco.App.Web.Transactions.Components.Pages;

public partial class FinOp
{
    private readonly ClayDropDownListOptions _typeOptions = new() { Label = "Тип операции", Required = true, DraftKey = "Type" };
    private readonly ClayDropDownListOptions _currencyOptions = new() { Label = "Валюта", Required = true, DraftKey = "Currency" };
    private readonly ClayDatePickerOptions _dateOptions = new() { Label = "Дата", Required = true, DraftKey = "Date" };
    private readonly ClayNumberOptions _amountOptions = new()
        { Label = "Сумма", Required = true, Precision = 2, HideSpinButtons = true, DraftKey = "Amount" };
    private readonly ClayNumberOptions _rubOptions = new()
        { Label = "Сумма RUB", Required = true, Precision = 2, HideSpinButtons = true, DraftKey = "AmountRub" };
    private readonly ClayNumberOptions _quantityOptions = new()
        { Label = "Количество", Required = true, Precision = 4, Format = "0.####", HideSpinButtons = true, DraftKey = "Quantity" };
    private readonly ClayTextAreaOptions _descriptionOptions = new()
        { Label = "Назначение", MaxLength = 300, Lines = 4, DraftKey = "Description" };
    private readonly ClaySelectOptions _basisOptions = Select("Основание", key: "Basis");
    private readonly ClaySelectOptions _proofOptions = Select("Подтверждение", key: "Proof");
    private readonly ClaySelectOptions _contractOptions = Select("Договор", key: "Contract");
    private readonly ClaySelectOptions _annexOptions = Select("Приложение", key: "Annex");
    private readonly ClaySelectOptions _resourceOptions = Select("Ресурс", true, "Resource");
    private readonly ClaySelectOptions _personBeforeOptions = Select("Владелец", true, "PersonBefore");
    private readonly ClaySelectOptions _personAfterOptions = Select("Владелец", true, "PersonAfter");
    private readonly ClaySelectOptions _keeperBeforeOptions = Select("Хранитель", key: "KeeperBefore");
    private readonly ClaySelectOptions _keeperAfterOptions = Select("Хранитель", key: "KeeperAfter");
    private readonly ClaySelectOptions _storeBeforeOptions = Select("Склад", key: "StoreBefore");
    private readonly ClaySelectOptions _storeAfterOptions = Select("Склад", key: "StoreAfter");
    private readonly ClaySelectOptions _projectBeforeOptions = Select("Бизнес-проект", key: "ProjectBefore");
    private readonly ClaySelectOptions _projectAfterOptions = Select("Бизнес-проект", key: "ProjectAfter");
    private readonly ClayToolbarButtonOptions _swap = new()
        { Text = "Поменять стороны", Icon = Icons.Material.Filled.SwapHoriz, Title = "Поменять стороны" };
    private readonly ClayToolbarButtonOptions _menuSearch = new()
        { Text = "Поиск фин. операции", Icon = Icons.Material.Filled.Search, Title = "Поиск фин. операции" };
    private readonly ClayToolbarButtonOptions _menuCreate = new()
        { Text = "Создать фин. операцию", Icon = Icons.Material.Filled.Add, Title = "Создать фин. операцию" };
    private readonly ClayToolbarButtonOptions _menuExtraction = new()
        { Text = "Выписка...", Icon = Icons.Material.Filled.Assessment, Title = "Выписка..." };
    private readonly ClayToolbarButtonOptions _delete = new()
        { Text = "Удалить", Icon = Icons.Material.Filled.Delete, Color = Color.Error, Title = "Удалить операцию" };
    private readonly ClayToolbarButtonOptions _retryReturn = new()
        { Text = "Повторить возврат", Icon = Icons.Material.Filled.Refresh, Title = "Повторить только возврат в поиск" };
    private readonly ClayToolbarButtonOptions _retryDelivery = new()
        { Text = "Повторить передачу результата", Icon = Icons.Material.Filled.Refresh, Title = "Повторить только передачу подтверждённого результата" };
    private readonly Dictionary<string, string> _selectedText = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _documentCreateUrls = new(StringComparer.Ordinal);

    private TransactionTypeInfo[] _types = [];
    private TransactionTypeInfo[] _concreteTypes = [];
    private TransactionCurrencyInfo[] _currencies = [];
    private TransactionDocumentSelectDataSource? _basisDocuments, _proofDocuments, _contractDocuments, _annexDocuments;
    private PersonSelectDataSource? _personBeforeSource, _personAfterSource, _keeperBeforeSource, _keeperAfterSource;
    private TransactionStoreSelectDataSource? _storeBeforeSource, _storeAfterSource;
    private ProjectSelectDataSource? _projectBeforeSource, _projectAfterSource;
    private ResourceSelectDataSource? _resourceSource;
    private int? _keeperBefore, _keeperAfter, _contractTypeId;
    private readonly ClayRadioGroupOptions _loanOptions = new();
    private readonly ClayRadioOption<int?>[] _loanTypes =
    [
        new((int)ТипыТранзакций.Оплата_процентов, "Оплата процентов"),
        new((int)ТипыТранзакций.Заём, "Получение/возврат займа")
    ];
    private ElementReference _editorRoot;
    private long _inputRevision;
    private bool _rawPending, _recalculating;
    private int _pendingLookups;
    private bool _lookupBusy => _pendingLookups > 0;
    private int _conversionVersion;
    private CancellationTokenSource? _conversion;
    private (int Id, long Edit)? _duplicateConsent;
    private readonly Dictionary<int, long> _duplicateConsentEdits = new();
    private readonly Dictionary<int, string> _duplicateRowTokens = new();
    private IReadOnlyList<FinancialTransaction> _operations = [];
    private bool _operationsStale;
    private bool _deferredCalculation;
    private bool _documentCalculation;
    private IReadOnlyList<FinancialTransaction> _correctionOriginals = [];
    private IReadOnlyDictionary<int, DateTime> _sourceStamps = new Dictionary<int, DateTime>();
    private int _primaryIndex;

    private bool CanSelectType(TransactionTypeInfo type)
    {
        if (_access is null || Session?.CurrentUser is not { } current) return false;
        if (!_entry.IsNew)
            return _original is not null && _access.CanWriteGroup(current, type.GroupId, _original, _model ?? _original);
        return _model is { } row && (row.PersonBeforeId.HasValue || row.PersonAfterId.HasValue)
            ? _access.CanWriteGroup(current, type.GroupId, null, row)
            : _access.CanWriteGroup(type.GroupId);
    }

    private string Title => _model is null && _error is not null ? "Финансовая операция" :
        _entry.IsNew ? "Новая финансовая операция" : $"Финансовая операция №{_entry.Id}";
    private bool CanDeleteCurrent => _access?.CanDelete == true && Session.CurrentUser is { } current &&
        _original is not null && _access.CanWriteGroup(current, _original.GroupId, _original, _original);

    private bool MoneySides => _model?.TypeId is 1 or 6 or 7;
    private bool ShowLoanSwitch => _model?.ContractDocumentId is > 0 && _contractTypeId is
        (int)ТипыДокументов.Договор_займа or (int)ТипыДокументов.Договор_кредита;
    private bool Modified => !_done && _model is not null && _original is not null &&
        TransactionWriteCoordinator.BusinessChanged(_original, _model);

    private static ClaySelectOptions Select(string label, bool required = false, string? key = null) => new()
    {
        Label = label,
        Required = required,
        KeepSelectionWhileSearching = true,
        Clearable = true,
        DraftKey = key ?? label,
        SuppressRequiredMessage = true
    };

    private void ApplyOptions()
    {
        _personBeforeOptions.Label = _personAfterOptions.Label = MoneySides ? "Наименование" : "Владелец";
        _keeperBeforeOptions.Label = _keeperAfterOptions.Label = MoneySides ? "Банк" : "Хранитель";
        _storeBeforeOptions.Label = _storeAfterOptions.Label = MoneySides ? "Счёт" : "Склад";
        var selects = new[]
        {
            _basisOptions, _proofOptions, _contractOptions, _annexOptions, _resourceOptions,
            _personBeforeOptions, _personAfterOptions, _keeperBeforeOptions, _keeperAfterOptions,
            _storeBeforeOptions, _storeAfterOptions, _projectBeforeOptions, _projectAfterOptions
        };
        foreach (var option in selects) option.ReadOnly = !Writable;
        _typeOptions.ReadOnly = _currencyOptions.ReadOnly = _dateOptions.ReadOnly = !Writable;
        _amountOptions.ReadOnly = _rubOptions.ReadOnly = _quantityOptions.ReadOnly = !Writable;
        _descriptionOptions.ReadOnly = !Writable;
        _loanOptions.ReadOnly = !Writable;
        _personBeforeOptions.AlwaysShowAdvancedSearch = _personAfterOptions.AlwaysShowAdvancedSearch = true;
        _projectBeforeOptions.Disabled = _projectAfterOptions.Disabled = _access?.CanUseProjects != true;
    }

    private void InitializeSources()
    {
        var actor = Session.CurrentUser ?? throw new UnauthorizedAccessException();
        _basisDocuments = new(Documents.CreateIndependent(), DocumentScope(TransactionDocumentKind.Basis));
        _proofDocuments = new(Documents.CreateIndependent(), DocumentScope(TransactionDocumentKind.Proof));
        _contractDocuments = new(Documents.CreateIndependent(), DocumentScope(TransactionDocumentKind.Contract));
        _annexDocuments = new(Documents.CreateIndependent(), DocumentScope(TransactionDocumentKind.Annex));
        _personBeforeSource = new(People.CreateIndependent());
        _personAfterSource = new(People.CreateIndependent());
        _keeperBeforeSource = new(People.CreateIndependent());
        _keeperAfterSource = new(People.CreateIndependent());
        _storeBeforeSource = new(People, StoreScope(true));
        _storeAfterSource = new(People, StoreScope(false));
        _projectBeforeSource = new(People, Users, actor.Id);
        _projectAfterSource = new(People, Users, actor.Id);
        _resourceSource = new(Resources.CreateIndependent());
    }

    private TransactionDocumentScope DocumentScope(TransactionDocumentKind kind) => new()
    {
        Kind = kind,
        TransactionTypeId = _model?.TypeId,
        PersonBeforeId = _model?.PersonBeforeId,
        PersonAfterId = _model?.PersonAfterId,
        ContractDocumentId = _model?.ContractDocumentId
    };

    private void RefreshDocumentContexts()
    {
        _basisDocuments?.Change(DocumentScope(TransactionDocumentKind.Basis));
        _proofDocuments?.Change(DocumentScope(TransactionDocumentKind.Proof));
        _contractDocuments?.Change(DocumentScope(TransactionDocumentKind.Contract));
        _annexDocuments?.Change(DocumentScope(TransactionDocumentKind.Annex));
    }

    private TransactionStoreScope StoreScope(bool before)
    {
        var row = _model;
        return new()
        {
            PersonId = before ? row?.PersonBeforeId : row?.PersonAfterId,
            KeeperId = before ? _keeperBefore : _keeperAfter,
            ResourceId = row?.ResourceId,
            Day = row?.Date ?? DateTime.Today
        };
    }

    private void RefreshStoreContexts()
    {
        _storeBeforeSource?.Change(StoreScope(true));
        _storeAfterSource?.Change(StoreScope(false));
    }

    private void NoteSelection(string key, string? text)
    {
        _selectedText[key] = text ?? "";
        QueueDraftSave();
    }
    private void TrackInput()
    {
        _inputRevision++;
        _rawPending = true;
        _allowConfirmedNavigation = false;
    }

    private Dictionary<string, string> ExpectedInput()
    {
        var row = _model ?? new FinancialTransaction();
        var result = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Date"] = row.Date?.ToString(_dateOptions.DateFormat, CultureInfo.CurrentCulture) ?? "",
            ["Amount"] = Money(row.Amount),
            ["AmountRub"] = Money(row.AmountRub),
            ["Quantity"] = row.Quantity?.ToString("0.##########", CultureInfo.CurrentCulture) ?? "",
            ["Description"] = row.Description ?? ""
        };
        var ids = new Dictionary<string, int?>
        {
            ["Basis"] = row.BasisDocumentId, ["Proof"] = row.ProofDocumentId,
            ["Contract"] = row.ContractDocumentId, ["Annex"] = row.AnnexDocumentId,
            ["Resource"] = row.ResourceId, ["PersonBefore"] = row.PersonBeforeId, ["PersonAfter"] = row.PersonAfterId,
            ["KeeperBefore"] = _keeperBefore, ["KeeperAfter"] = _keeperAfter,
            ["StoreBefore"] = row.StoreBeforeId, ["StoreAfter"] = row.StoreAfterId,
            ["ProjectBefore"] = row.ProjectBeforeId, ["ProjectAfter"] = row.ProjectAfterId
        };
        if (_access?.CanUseProjects != true)
        {
            ids.Remove("ProjectBefore");
            ids.Remove("ProjectAfter");
        }
        foreach (var pair in ids)
            result[pair.Key] = Text(pair.Key).Length > 0 ? Text(pair.Key) :
                pair.Value is int id ? "#" + id.ToString(CultureInfo.InvariantCulture) : "";
        foreach (var pair in _selectedText.Where(x => !ids.ContainsKey(x.Key) &&
            (_access?.CanUseProjects == true || x.Key is not ("ProjectBefore" or "ProjectAfter"))))
            result[pair.Key] = pair.Value;
        return result;
    }

    private static string Money(decimal? value) => value?.ToString("0.00", CultureInfo.CurrentCulture) ?? "";
}
