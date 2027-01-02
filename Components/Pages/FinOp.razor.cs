using System.Globalization;
using Clayzor.Lib.DALC;
using Clayzor.Lib.Entities;
using Clayzor.Lib.Entities.BProjects;
using Clayzor.Lib.Entities.Inventory;
using Clayzor.Lib.Entities.Stores;
using Clayzor.Lib.Entities.Transactions;
using Clayzor.Lib.Web.DBSelect.BProjects;
using Clayzor.Lib.Web.DBSelect.Transactions;
using Clayzor.Lib.Web.Controls.Components;
using Clayzor.Lib.Web.Controls.Components.Form;
using Clayzor.Lib.Web.Controls.Components.Select;
using Clayzor.Lib.Web.Controls.Services;
using Kesco.App.Web.Transactions.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Routing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Data.SqlClient;
using Microsoft.JSInterop;
using MudBlazor;
using MudBlazor.Extensions;
using MudBlazor.Extensions.Options;

namespace Kesco.App.Web.Transactions.Components.Pages;

public partial class FinOp
{
    [Inject(Key = "DS_user")] private DbManager Users { get; set; } = null!;
    [Inject(Key = "DS_person")] private DbManager People { get; set; } = null!;
    [Inject(Key = "DS_resource")] private DbManager Resources { get; set; } = null!;
    [Inject] private ClayFormWindowService Windows { get; set; } = null!;

    private readonly CancellationTokenSource _life = new();
    private FinOpEntry _entry = new();
    private FinancialTransaction? _original, _model;
    private TransactionAccess? _access;
    private string? _error;
    private IReadOnlyList<string> _errors = [];
    private bool _loaded, _busy, _unknown, _done, _closing, _pendingReturn, _navigationPending, _swapRunning;
    private int? _pendingResultId;
    private string? _pendingParentRefresh;
    private long _edit;
    private bool _allowConfirmedNavigation;
    private bool _postSaveUrlSync;
    private bool _closeAfterDelivery;
    private bool _legacyDeliveryNavigated;

    private bool Writable => !_done && !_unknown && _access is not null &&
        (_entry.IsNew ? _access.CanCreate : _access.CanEdit && Session?.CurrentUser is { } current &&
            _original is not null && _access.CanWriteGroup(current, _original.GroupId, _original, _original));

    /// <inheritdoc />
    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (!firstRender)
        {
            await InitializeDraft();
            return;
        }
        await LoadRouteAsync();
    }

    private async Task LoadRouteAsync()
    {
        _loaded = false;
        try
        {
            await Session.RequireAsync(Auth, _life.Token);
            ThrowIfStopped();
            _entry = FinOpEntry.Parse(new Uri(Nav.Uri));
            _access = await Directory.AccessAsync(Documents, Users, await Principal(), _life.Token);
            ThrowIfStopped();
            if (!_access.CanBrowse) throw new UnauthorizedAccessException("Нет доступа к финансовым операциям.");
            (_types, _) = await TransactionCatalog.ReadDocumentsAsync(Documents, _life.Token);
            ThrowIfStopped();
            _concreteTypes = _types.Where(x => x.Id >= 0 && CanSelectType(x)).ToArray();
            _currencies = await TransactionCatalog.ReadCurrenciesAsync(Resources, _life.Token);
            ThrowIfStopped();
            var loaded = _entry.Id > 0
                ? await Directory.GetAsync(Documents, Users, await Principal(), _entry.Id, _life.Token)
                : NewTransaction();
            ThrowIfStopped();
            _original = loaded;
            _model = _original.Clone();
            _keeperBefore = _model.KeeperBeforeId;
            _keeperAfter = _model.KeeperAfterId;
            InitializeSources();
            ApplyType(_model.TypeId, false);
            await RefreshProjectText();
            await RefreshDocumentCreateUrls();
            await RefreshContractType();
            if (Writable && _entry.SourceDocumentId is int source)
            {
                if (!await AllowDuplicate(source))
                {
                    _operationsStale = true;
                    _error = "Создание по документу отменено: операция с этим документом уже существует.";
                }
                else await FillDocument(source, true, proofSource: true);
            }
            _loaded = true;
        }
        catch (OperationCanceledException) when (_life.IsCancellationRequested || _done) { }
        catch (Exception ex) when (ex is UnauthorizedAccessException or FormatException) { _error = ex.Message; }
        catch (SqlException) { _error = null; }
        finally { if (!_life.IsCancellationRequested && !_done) _loaded = true; }
        if (!_life.IsCancellationRequested && !_done) await InvokeAsync(StateHasChanged);
    }

    /// <inheritdoc />
    protected override void OnParametersSet() => ApplyOptions();

    private FinancialTransaction NewTransaction() => new()
    {
        Date = DateTime.Today,
        CurrencyId = (int)Валюты.Рубль,
        Description = ""
    };

    private async Task<string?> Principal()
    {
        var state = await Auth.GetAuthenticationStateAsync();
        return state.User.Identity?.Name;
    }

    private void ThrowIfStopped()
    {
        if (_done || _life.IsCancellationRequested) throw new OperationCanceledException();
        _life.Token.ThrowIfCancellationRequested();
    }

    private void BeginLookup() => _pendingLookups++;
    private void EndLookup()
    {
        _pendingLookups = Math.Max(0, _pendingLookups - 1);
        if (_pendingLookups == 0) QueueDraftSave();
    }

    private void Set(Action<FinancialTransaction> change, bool storeContext = false, bool preservePlan = false)
    {
        if (!Writable || _busy || _model is null) return;
        change(_model);
        if (_operations.Count > 1 || _correctionOriginals.Count > 0 || _sourceStamps.Count > 0)
        {
            if (!preservePlan) _operationsStale = true;
        }
        if (!_operationsStale && _operations.Count > 0 && _primaryIndex >= 0 && _primaryIndex < _operations.Count)
        {
            var operations = _operations.ToArray();
            operations[_primaryIndex] = _model.Clone();
            _operations = operations;
        }
        _edit++;
        _errors = [];
        _error = null;
        if (storeContext) RefreshStoreContexts();
        QueueDraftSave();
    }

    private async Task ChangeType(int? id)
    {
        _documentCalculation = false;
        Set(row => row.TypeId = id);
        ApplyType(id, true);
        await RefreshDocumentCreateUrls();
        await RecalculateRub();
    }

    private async Task ChangeLoanType(int? id)
    {
        if (!Writable || _busy || !ShowLoanSwitch || id is not ((int)ТипыТранзакций.Оплата_процентов or
            (int)ТипыТранзакций.Заём)) return;
        await ChangeType(id);
    }

    private async Task RefreshContractType()
    {
        var contract = _model?.ContractDocumentId;
        _contractTypeId = null;
        if (contract is not > 0) return;
        var edit = _edit;
        var type = await TransactionFill.SourceTypeAsync(Documents, contract.Value, _life.Token);
        if (edit == _edit && _model?.ContractDocumentId == contract) _contractTypeId = type;
    }

    private void ApplyType(int? id, bool userChange)
    {
        if (_model is null) return;
        var previousGroup = _model.GroupId;
        _concreteTypes = _types.Where(x => x.Id >= 0 &&
            (CanSelectType(x) || _model.TypeId == x.Id)).ToArray();
        _model.GroupId = _types.SingleOrDefault(x => x.Id == id)?.GroupId;
        if (userChange && _model.TypeId is 1 or 6 or 7) _model.ResourceId = _model.CurrencyId;
        if (userChange) RefreshStoreContexts();
        if (userChange) RefreshDocumentContexts();
        ApplyOptions();
    }

    private async Task ChangeDocument(string key, int? id)
    {
        if (!Writable || _busy || _model is null || id == CurrentDocumentId(key) && !_operationsStale) return;
        if (key == "Contract") _contractTypeId = null;
        BeginLookup();
        try
        {
            if (key == "Proof" && id.HasValue && !await AllowDuplicate(id.Value)) return;
            Set(row =>
            {
                switch (key)
                {
                    case "Basis": row.BasisDocumentId = id; break;
                    case "Proof": row.ProofDocumentId = id; break;
                    case "Contract":
                        row.ContractDocumentId = id;
                        if (id is null) row.AnnexDocumentId = null;
                        break;
                    case "Annex": row.AnnexDocumentId = id; break;
                    default: throw new ArgumentOutOfRangeException(nameof(key));
                }
            });
            if (key == "Contract")
            {
                RefreshDocumentContexts();
                if (id is null) NoteSelection("Annex", null);
                else if (_model?.AnnexDocumentId is int annex && _annexDocuments is not null)
                {
                    var edit = _edit;
                    var current = await _annexDocuments.GetByIdAsync(annex, _life.Token);
                    if (edit != _edit) return;
                    if (current is null)
                    {
                        Set(row => row.AnnexDocumentId = null);
                        NoteSelection("Annex", null);
                        _error = "Приложение не связано непосредственно с новым договором и было очищено.";
                    }
                }
            }
            if (id.HasValue)
                await FillDocument(id.Value, proofSource: key == "Proof",
                    preservePlan: key == "Contract" && _operations.Count > 1 && !_deferredCalculation);
            if (key == "Contract") await RefreshContractType();
        }
        catch (Exception ex) when (ex is SqlException or FormatException or UnauthorizedAccessException)
        {
            if (key == "Proof") _deferredCalculation = true;
            _operationsStale = true;
            _error = ex is SqlException ? null : ex.Message;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (key == "Proof") _deferredCalculation = true;
            _operationsStale = true;
            _error = "Не удалось выполнить расчёт по документу. Смешанная модель не может быть сохранена.";
        }
        catch (OperationCanceledException) when (!_life.IsCancellationRequested)
        {
            if (key == "Proof") _deferredCalculation = true;
            _operationsStale = true;
        }
        finally { EndLookup(); }
    }

    private int? CurrentDocumentId(string key) => key switch
    {
        "Basis" => _model?.BasisDocumentId,
        "Proof" => _model?.ProofDocumentId,
        "Contract" => _model?.ContractDocumentId,
        "Annex" => _model?.AnnexDocumentId,
        _ => throw new ArgumentOutOfRangeException(nameof(key))
    };

    private async Task FillDocument(int id, bool initialEntry = false, bool proofSource = false, bool preservePlan = false)
    {
        if (_model is null) return;
        var edit = _edit;
        if (preservePlan)
        {
            await FillContractPreservingPlan(id);
            return;
        }
        var type = await TransactionFill.SourceTypeAsync(Documents, id, _life.Token);
        if (type is (int)ТипыДокументов.Акт_услуг or (int)ТипыДокументов.ТТН)
        {
            var chain = await TransactionFill.ReadCorrectionChainAsync(Documents, id, type, _life.Token);
            if (chain.RequiresCorrection)
            {
                var plan = await TransactionFill.BuildCorrectionSetAsync(Documents, People, Resources, Users,
                    await Principal(), id, type, _life.Token);
                if (edit != _edit)
                {
                    _operationsStale = true;
                    return;
                }
                if (!await ConfirmCorrection(plan))
                {
                    _operations = [];
                    _correctionOriginals = [];
                    _sourceStamps = new Dictionary<int, DateTime>();
                    _deferredCalculation = true;
                    _operationsStale = true;
                    _error = "Пересоздание цепочки отменено. Финансовые изменения не выполнялись.";
                    return;
                }
                _operations = plan.Rows;
                _correctionOriginals = plan.Originals;
                _sourceStamps = plan.SourceStamps;
                _primaryIndex = plan.PrimaryIndex;
                _deferredCalculation = false;
                _operationsStale = false;
                _documentCalculation = true;
                _model = plan.Rows[plan.PrimaryIndex].Clone();
                _edit++;
                RefreshDuplicateConsent(id);
                ApplyType(_model.TypeId, false);
                RefreshStoreContexts();
                RefreshDocumentContexts();
                QueueDraftSave();
                await RefreshDocumentCreateUrls();
                await RefreshContractType();
                return;
            }
        }
        if (initialEntry && type is (int)ТипыДокументов.Платёжное_поручение or (int)ТипыДокументов.SWIFT or
            (int)ТипыДокументов.Мемориальный_ордер)
        {
            var context = await TransactionFill.PaymentTypeContextAsync(Documents, People, id, _life.Token);
            if (edit != _edit) { _operationsStale = true; return; }
            var choice = await ChoosePaymentType(TransactionCreationRules.PaymentTypes(context));
            if (edit != _edit) { _operationsStale = true; return; }
            if (choice is not int selected)
            {
                _operations = [];
                _deferredCalculation = true;
                _operationsStale = true;
                _error = "Выбор типа отменён. Документ-источник не применён; финансовая запись не выполнялась.";
                return;
            }
            var selectedModel = _model.Clone();
            selectedModel.TypeId = selected;
            selectedModel.GroupId = null;
            _model = selectedModel;
        }
        var result = await TransactionFill.FillAsync(Documents, People, Resources, _model, id, _life.Token);
        if (edit != _edit) { _operationsStale = true; return; }
        _correctionOriginals = [];
        _sourceStamps = new Dictionary<int, DateTime>();
        _primaryIndex = result.PrimaryOperationIndex;
        if (!result.Applied)
        {
            _operations = [];
            if (result.HasAutoFill) _operationsStale = true;
            else _operationsStale = _deferredCalculation;
            if (result.HasAutoFill) _deferredCalculation = true;
            if (result.DeferredReason is not null) _error = result.DeferredReason;
            return;
        }
        if (proofSource) _deferredCalculation = false;
        if (!_entry.IsNew && _original is not null && result.Operations.Count > 0)
            result.Operations[result.PrimaryOperationIndex].Id = _original.Id;
        _operations = result.Operations;
        _operationsStale = _deferredCalculation;
        _documentCalculation = type is (int)ТипыДокументов.Платёжное_поручение or
            (int)ТипыДокументов.SWIFT or (int)ТипыДокументов.Мемориальный_ордер;
        _model = result.Model;
        _edit++;
        RefreshDuplicateConsent(id);
        ApplyType(_model.TypeId, false);
        RefreshStoreContexts();
        RefreshDocumentContexts();
        QueueDraftSave();
        await RefreshDocumentCreateUrls();
        if (!_documentCalculation && !_operationsStale) await RecalculateRub();
        await RefreshContractType();
    }

    private async Task FillContractPreservingPlan(int id)
    {
        if (_model is null) return;
        var edit = _edit;
        var result = await TransactionFill.FillAsync(Documents, People, Resources, _model, id, _life.Token);
        if (edit != _edit)
        {
            _operationsStale = true;
            return;
        }
        if (!result.Applied)
        {
            _operations = [];
            if (result.HasAutoFill) _operationsStale = true;
            else _operationsStale = _deferredCalculation;
            if (result.HasAutoFill) _deferredCalculation = true;
            if (result.DeferredReason is not null) _error = result.DeferredReason;
            return;
        }
        var before = _model;
        _model = result.Model;
        if (before.PersonBeforeId != result.Model.PersonBeforeId || before.PersonAfterId != result.Model.PersonAfterId)
        {
            _operationsStale = true;
            _documentCalculation = true;
            return;
        }
        for (var index = 0; index < _operations.Count; index++)
        {
            var row = _operations[index];
            if (index == _primaryIndex || row.ContractDocumentId.HasValue)
                row.ContractDocumentId = result.Model.ContractDocumentId;
            if (index == _primaryIndex || row.AnnexDocumentId.HasValue)
                row.AnnexDocumentId = result.Model.AnnexDocumentId;
        }
        _deferredCalculation = false;
        _operationsStale = false;
        _documentCalculation = true;
        _edit++;
        ApplyType(_model.TypeId, false);
        RefreshStoreContexts();
        RefreshDocumentContexts();
        QueueDraftSave();
        await RefreshDocumentCreateUrls();
        await RefreshContractType();
    }

    private async Task<int?> ChoosePaymentType(IReadOnlyList<TransactionTypeChoice> choices)
    {
        if (choices.Count == 0) return null;
        var dialog = await Dialogs.ShowExAsync<PaymentTypeDialog>("Тип финансовой операции", new DialogParameters
        {
            [nameof(PaymentTypeDialog.Choices)] = choices
        }, new DialogOptionsEx { DragMode = MudDialogDragMode.Simple, BackdropClick = false });
        return await dialog.Result is { Canceled: false, Data: int id } && choices.Any(x => x.Id == id) ? id : null;
    }

    private async Task<bool> ConfirmCorrection(CorrectionSetPlan plan)
    {
        var dialog = await Dialogs.ShowExAsync<ConfirmDialog>("Пересоздание цепочки", new DialogParameters
        {
            [nameof(ConfirmDialog.Title)] = "Корректирующие документы",
            [nameof(ConfirmDialog.Message)] = $"Будет атомарно пересоздана цепочка из {plan.ChainIds.Count} документов: {plan.Rows.Count} новых и {plan.Originals.Count} заменяемых операций. Продолжить?",
            [nameof(ConfirmDialog.ConfirmText)] = "Пересоздать цепочку",
            [nameof(ConfirmDialog.CancelText)] = "Отмена"
        }, new DialogOptionsEx { DragMode = MudDialogDragMode.Simple, BackdropClick = false });
        return await dialog.Result is { Canceled: false, Data: true };
    }

    private void RefreshDuplicateConsent(int id)
    {
        if (_duplicateConsent?.Id == id) _duplicateConsent = (id, _edit);
    }

    private bool HasDuplicateConsent(int id, long edit) =>
        _duplicateConsentEdits.TryGetValue(id, out var revision) && revision == edit;

    private async Task<bool> AllowDuplicate(int id)
    {
        var duplicates = await TransactionCreationRules.DuplicatesAsync(Documents, id, _entry.Id, _life.Token);
        if (duplicates.Count == 0) return true;
        if (!await ConfirmDuplicateChoice()) return false;
        _duplicateConsent = (id, _edit);
        _duplicateConsentEdits[id] = _edit;
        _duplicateRowTokens[id] = TransactionDuplicateConfirmationRequiredException.CompositionToken(id, duplicates);
        return true;
    }

    private async Task<bool> ConfirmDuplicateChoice()
    {
        var dialog = await Dialogs.ShowExAsync<ConfirmDialog>("Дубликат операции", new DialogParameters
        {
            [nameof(ConfirmDialog.Title)] = "Документ уже использован",
            [nameof(ConfirmDialog.Message)] = "С этим документом уже есть финансовая операция. Создать ещё одну?",
            [nameof(ConfirmDialog.ConfirmText)] = "Создать ещё одну",
            [nameof(ConfirmDialog.CancelText)] = "Отмена"
        }, new DialogOptionsEx { DragMode = MudDialogDragMode.Simple, BackdropClick = false });
        return await dialog.Result is { Canceled: false, Data: true };
    }

    private async Task ChangeDate(DateTime? value)
    {
        Set(row => row.Date = value, true);
        await RecalculateRub();
    }
    private async Task ChangeAmount(decimal? value)
    {
        if (!Writable || _busy || _model is null) return;
        _documentCalculation = false;
        Set(row =>
        {
            row.Amount = value;
            if (row.CurrencyId == (int)Валюты.Рубль) row.AmountRub = value;
        });
        await RecalculateRub();
    }
    private void ChangeRub(decimal? value)
    {
        CancelConversion();
        Set(row => row.AmountRub = value, preservePlan: true);
    }
    private void ChangeQuantity(decimal? value)
    {
        _documentCalculation = false;
        Set(row => row.Quantity = value, true);
    }
    private async Task ChangeCurrency(int? value)
    {
        _documentCalculation = false;
        Set(row =>
        {
            row.CurrencyId = value;
            if (row.TypeId is 1 or 6 or 7) row.ResourceId = value;
            if (value == (int)Валюты.Рубль) row.AmountRub = row.Amount;
        }, true);
        await RecalculateRub();
    }
    private async Task ChangeResource(int? value)
    {
        _documentCalculation = false;
        Set(row => row.ResourceId = value, true);
        await RecalculateRub();
    }
    private void ChangeDescription(string? value) => Set(row => row.Description = value ?? "", preservePlan: true);

    private void CancelConversion()
    {
        _conversionVersion++;
        _conversion?.Cancel();
        _conversion?.Dispose();
        _conversion = null;
        _recalculating = false;
    }

    private async Task RecalculateRub()
    {
        if (_model is null) return;
        CancelConversion();
        var version = _conversionVersion;
        var edit = _edit;
        var group = _model.GroupId;
        var currency = _model.CurrencyId;
        var resource = _model.ResourceId;
        var amount = _model.Amount;
        var date = _model.Date;
        var request = CancellationTokenSource.CreateLinkedTokenSource(_life.Token);
        _conversion = request;
        _recalculating = true;
        try
        {
            var result = await TransactionConversion.ToRubAsync(Resources, group, currency, resource,
                group == 1 && _documentCalculation ? _model.Quantity ?? amount : amount, date, request.Token);
            if (version != _conversionVersion || edit != _edit || _model is null) return;
            _model.AmountRub = result;
            _error = null;
        }
        catch (TransactionRateUnavailableException ex) when (!request.IsCancellationRequested)
        {
            if (version != _conversionVersion || edit != _edit || _model is null) return;
            _model.AmountRub = null;
            _error = ex.Message;
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (SqlException) when (!request.IsCancellationRequested)
        {
            if (version == _conversionVersion && edit == _edit && _model is not null)
            {
                _model.AmountRub = null;
                _error = null;
            }
        }
        finally
        {
            if (version == _conversionVersion)
            {
                _recalculating = false;
                _conversion = null;
                QueueDraftSave();
            }
            request.Dispose();
        }
    }

    private async Task<ClaySelectExternalResult<PersonLookup, int?>?> SearchPerson(bool before,
        ClaySelectAdvancedSearchContext context, bool keeper = false)
    {
        if (!Writable || _busy) return null;
        if (!Uri.TryCreate(Config["URI_person_search"], UriKind.Absolute, out var address) ||
            address.Scheme is not ("http" or "https") || address.UserInfo.Length > 0 || address.Fragment.Length > 0)
        {
            _error = "Не настроен адрес расширенного поиска лиц.";
            return null;
        }
        var initial = keeper ? before ? _keeperBefore : _keeperAfter :
            before ? _model?.PersonBeforeId : _model?.PersonAfterId;
        BeginLookup();
        try
        {
            var url = QueryHelpers.AddQueryString(address.AbsoluteUri, new Dictionary<string, string?>
            {
                ["clid"] = "28", ["_PersonWhereSearch"] = "1", ["Search"] = context.SearchText
            });
            await AdvancedSearch.OpenItemAsync<PersonLookup, int?>(url,
                (id, name) => new PersonLookup { Id = id, Name = name }, async (result, token) =>
                {
                    var current = keeper ? before ? _keeperBefore : _keeperAfter : before ? _model?.PersonBeforeId : _model?.PersonAfterId;
                    if (current != initial || !Writable || _done || token.IsCancellationRequested ||
                        _life.IsCancellationRequested) return ClaySelectReturnDecision.Stale;
                    var decision = await context.ApplyAsync(result, token);
                    if (decision != ClaySelectReturnDecision.Accepted || result.Item is null) return decision;
                    var actual = keeper ? before ? _keeperBefore : _keeperAfter : before ? _model?.PersonBeforeId : _model?.PersonAfterId;
                    return actual == result.Item.Id ? decision : ClaySelectReturnDecision.Indeterminate;
                }, _life.Token);
        }
        catch (OperationCanceledException) when (_life.IsCancellationRequested) { }
        catch (Exception ex) when (ex is JSException or InvalidOperationException or FormatException)
        {
            if (!_life.IsCancellationRequested) _error = "Не удалось открыть справочник лиц или принять его ответ. Выбор не изменён.";
        }
        finally { EndLookup(); }
        return null;
    }

    private async Task<ClaySelectExternalResult<StoreOption, int?>?> SearchStore(bool before,
        ClaySelectAdvancedSearchContext context)
    {
        if (!Writable || _busy) return null;
        if (!ExternalAddress(Config["URI_store_search"], out var address))
        {
            _error = "Не настроен адрес расширенного поиска складов.";
            return null;
        }
        var initial = before ? _model?.StoreBeforeId : _model?.StoreAfterId;
        var edit = _edit;
        BeginLookup();
        try
        {
            var url = QueryHelpers.AddQueryString(address.AbsoluteUri, new Dictionary<string, string?>
            {
                ["clid"] = "23", ["Search"] = context.SearchText, ["StoreKindType"] = "1",
                ["StoreManager"] = (before ? _model?.PersonBeforeId : _model?.PersonAfterId)?.ToString(CultureInfo.InvariantCulture),
                ["StoreResource"] = _model?.ResourceId is > 0 ? _model.ResourceId.Value.ToString(CultureInfo.InvariantCulture) : null,
                ["StoreKeeper"] = (before ? _keeperBefore : _keeperAfter)?.ToString(CultureInfo.InvariantCulture),
                ["StoreActual"] = (_model?.Date ?? DateTime.Today).ToString("yyyyMMdd", CultureInfo.InvariantCulture)
            });
            await AdvancedSearch.OpenItemAsync<StoreOption, int?>(url,
                (id, name) => new StoreOption { Id = id, Name = name }, async (result, token) =>
                {
                    var current = before ? _model?.StoreBeforeId : _model?.StoreAfterId;
                    if (current != initial || edit != _edit || !Writable || _done || token.IsCancellationRequested)
                        return ClaySelectReturnDecision.Stale;
                    if (result.Item is null) return ClaySelectReturnDecision.Rejected;
                    var selected = (await TransactionParties.StoresAsync(People, StoreScope(before), "",
                        result.Item.Id, 1, token)).SingleOrDefault();
                    if (selected is null) return ClaySelectReturnDecision.Rejected;
                    if (selected.Id == initial) return ClaySelectReturnDecision.Accepted;
                    var decision = await context.ApplyAsync(ClaySelectExternalResult<StoreOption, int?>.FromItem(selected), token);
                    var actual = before ? _model?.StoreBeforeId : _model?.StoreAfterId;
                    return decision == ClaySelectReturnDecision.Accepted && actual == selected.Id
                        ? decision : ClaySelectReturnDecision.Indeterminate;
                }, _life.Token);
        }
        catch (OperationCanceledException) when (_life.IsCancellationRequested) { }
        catch (Exception ex) when (ex is JSException or InvalidOperationException or FormatException)
        {
            if (!_life.IsCancellationRequested) _error = "Не удалось открыть справочник складов или принять его ответ.";
        }
        finally { EndLookup(); }
        return null;
    }

    private async Task<ClaySelectExternalResult<BusinessProject, int?>?> SearchProject(bool before,
        ClaySelectAdvancedSearchContext context)
    {
        if (!Writable || _busy || _access?.CanUseProjects != true) return null;
        if (!ExternalAddress(Config["URI_bproject_search"], out var address))
        {
            _error = "Не настроен адрес расширенного поиска бизнес-проектов.";
            return null;
        }
        var initial = before ? _model?.ProjectBeforeId : _model?.ProjectAfterId;
        var edit = _edit;
        BeginLookup();
        try
        {
            var url = QueryHelpers.AddQueryString(address.AbsoluteUri, new Dictionary<string, string?>
            {
                ["clid"] = "24", ["search"] = context.SearchText
            });
            await AdvancedSearch.OpenItemAsync<BusinessProject, int?>(url,
                (id, name) => new BusinessProject { Id = id, Name = name }, async (result, token) =>
                {
                    var current = before ? _model?.ProjectBeforeId : _model?.ProjectAfterId;
                    if (current != initial || edit != _edit || !Writable || _done || token.IsCancellationRequested)
                        return ClaySelectReturnDecision.Stale;
                    if (result.Item is null) return ClaySelectReturnDecision.Rejected;
                    var source = before ? _projectBeforeSource : _projectAfterSource;
                    var selected = source is null ? null : await source.GetByIdAsync(result.Item.Id, token);
                    if (selected is null) return ClaySelectReturnDecision.Rejected;
                    if (selected.Id == initial) return ClaySelectReturnDecision.Accepted;
                    var decision = await context.ApplyAsync(ClaySelectExternalResult<BusinessProject, int?>.FromItem(selected), token);
                    var actual = before ? _model?.ProjectBeforeId : _model?.ProjectAfterId;
                    return decision == ClaySelectReturnDecision.Accepted && actual == selected.Id
                        ? decision : ClaySelectReturnDecision.Indeterminate;
                }, _life.Token);
        }
        catch (OperationCanceledException) when (_life.IsCancellationRequested) { }
        catch (Exception ex) when (ex is JSException or InvalidOperationException or FormatException)
        {
            if (!_life.IsCancellationRequested) _error = "Не удалось открыть справочник проектов или принять его ответ.";
        }
        finally { EndLookup(); }
        return null;
    }

    private static bool ExternalAddress(string? configured, out Uri address) =>
        Uri.TryCreate(configured, UriKind.Absolute, out address!) && address.Scheme is "http" or "https" &&
        address.UserInfo.Length == 0 && address.Fragment.Length == 0;

    private Func<TransactionDocumentLookup, Task>? DocumentViewHandler() =>
        ExternalAddress(Config["URI_doc_form"], out _) ? ViewDocument : null;

    private Func<ClaySelectAdvancedSearchContext,
        Task<ClaySelectExternalResult<TransactionDocumentLookup, int?>?>>? DocumentAdvancedHandler(string key) =>
        ExternalAddress(Config["URI_doc_search"], out _)
            ? context => SearchDocument(key, context)
            : null;

    private Func<ClaySelectAdvancedSearchContext,
        Task<ClaySelectExternalResult<TransactionDocumentLookup, int?>?>>? DocumentCreateHandler(string key) =>
        Config["Transactions:DocumentCreateReturn"] == "ClaySelect" && _documentCreateUrls.ContainsKey(key)
            ? context => CreateDocument(key, context) : null;

    private TransactionDocumentSelectDataSource? DocumentSource(string key) => key switch
    {
        "Basis" => _basisDocuments,
        "Proof" => _proofDocuments,
        "Contract" => _contractDocuments,
        "Annex" => _annexDocuments,
        _ => null
    };

    private async Task<ClaySelectExternalResult<TransactionDocumentLookup, int?>?> SearchDocument(string key,
        ClaySelectAdvancedSearchContext context)
    {
        if (!Writable || _busy || !ExternalAddress(Config["URI_doc_search"], out var address)) return null;
        var initial = CurrentDocumentId(key);
        var edit = _edit;
        BeginLookup();
        try
        {
            var scope = DocumentScope((TransactionDocumentKind)Enum.Parse<TransactionDocumentKind>(key));
            var parameters = new Dictionary<string, string?>
            {
                ["search"] = context.SearchText,
                ["types"] = string.Join(',', TransactionDocuments.FixedTypes(scope.Kind, scope.TransactionTypeId)),
                ["persons"] = string.Join(',', new[] { scope.PersonBeforeId, scope.PersonAfterId }
                    .Where(x => x.HasValue).Select(x => x!.Value)),
                ["linkedDoc"] = scope.ContractDocumentId?.ToString(CultureInfo.InvariantCulture)
            };
            if (scope.Kind is TransactionDocumentKind.Basis or TransactionDocumentKind.Proof &&
                scope.TransactionTypeId is (int)ТипыТранзакций.Оплата or (int)ТипыТранзакций.Реализация)
                parameters["Выполнен"] = "1";
            var url = QueryHelpers.AddQueryString(address.AbsoluteUri, parameters);
            await AdvancedSearch.OpenItemAsync<TransactionDocumentLookup, int?>(url,
                (id, name) => new TransactionDocumentLookup { Id = id, Name = name }, async (result, token) =>
                {
                    if (CurrentDocumentId(key) != initial || edit != _edit || !Writable || _done ||
                        token.IsCancellationRequested) return ClaySelectReturnDecision.Stale;
                    if (result.Item is null) return ClaySelectReturnDecision.Rejected;
                    if (result.Item.Id == initial) return ClaySelectReturnDecision.Accepted;
                    var selected = DocumentSource(key) is { } source
                        ? await source.GetByIdAsync(result.Item.Id, token) : null;
                    if (selected is null) return ClaySelectReturnDecision.Rejected;
                    var decision = await context.ApplyAsync(
                        ClaySelectExternalResult<TransactionDocumentLookup, int?>.FromItem(selected), token);
                    return decision == ClaySelectReturnDecision.Accepted && CurrentDocumentId(key) == selected.Id
                        ? decision : ClaySelectReturnDecision.Indeterminate;
                }, _life.Token);
        }
        catch (OperationCanceledException) when (_life.IsCancellationRequested) { }
        catch (SqlException) { }
        catch (Exception ex) when (ex is JSException or InvalidOperationException or FormatException)
        {
            if (!_life.IsCancellationRequested) _error = "Не удалось открыть поиск документов или принять его ответ.";
        }
        finally { EndLookup(); }
        return null;
    }

    private async Task<ClaySelectExternalResult<TransactionDocumentLookup, int?>?> CreateDocument(string key,
        ClaySelectAdvancedSearchContext context)
    {
        if (!Writable || _busy || !_documentCreateUrls.TryGetValue(key, out var configured) ||
            !ExternalAddress(configured, out var address)) return null;
        var initial = CurrentDocumentId(key);
        var edit = _edit;
        BeginLookup();
        try
        {
            var url = QueryHelpers.AddQueryString(address.AbsoluteUri, "search", context.SearchText);
            await AdvancedSearch.OpenItemAsync<TransactionDocumentLookup, int?>(url,
                (id, name) => new TransactionDocumentLookup { Id = id, Name = name }, async (result, token) =>
                {
                    if (CurrentDocumentId(key) != initial || edit != _edit || !Writable || _done ||
                        token.IsCancellationRequested) return ClaySelectReturnDecision.Stale;
                    if (result.Item is null) return ClaySelectReturnDecision.Rejected;
                    var selected = DocumentSource(key) is { } source
                        ? await source.GetByIdAsync(result.Item.Id, token) : null;
                    if (selected is null) return ClaySelectReturnDecision.Rejected;
                    return await context.ApplyAsync(
                        ClaySelectExternalResult<TransactionDocumentLookup, int?>.FromItem(selected), token);
                }, _life.Token);
        }
        catch (OperationCanceledException) when (_life.IsCancellationRequested) { }
        catch (SqlException) { }
        catch (Exception ex) when (ex is JSException or InvalidOperationException or FormatException)
        {
            if (!_life.IsCancellationRequested) _error = "Не удалось создать или выбрать связанный документ.";
        }
        finally { EndLookup(); }
        return null;
    }

    private async Task ViewDocument(TransactionDocumentLookup item)
    {
        if (item.Id <= 0) return;
        if (!ExternalAddress(Config["URI_doc_form"], out var address))
        {
            _error = "Не настроен адрес карточки документа.";
            return;
        }
        try
        {
            var url = QueryHelpers.AddQueryString(address.AbsoluteUri, "id", item.Id.ToString(CultureInfo.InvariantCulture));
            if (!await Windows.OpenAsync(url, $"transaction-document-{item.Id}", _life.Token))
                _error = "Не удалось открыть карточку документа.";
        }
        catch (Exception ex) when (ex is JSException or InvalidOperationException)
        {
            _error = "Не удалось открыть карточку документа.";
        }
    }

    private async Task RefreshDocumentCreateUrls()
    {
        _documentCreateUrls.Clear();
        foreach (var key in new[] { "Basis", "Proof", "Contract", "Annex" })
        {
            var kind = Enum.Parse<TransactionDocumentKind>(key);
            var url = await TransactionDocuments.CreateAddressAsync(Documents, kind, _model?.TypeId, _life.Token);
            if (ExternalAddress(url, out _)) _documentCreateUrls[key] = url!;
        }
    }

    private async Task ChangePerson(bool before, int? value)
    {
        if (!Writable || _busy) return;
        BeginLookup();
        try
        {
            Set(row =>
            {
                if (before)
                {
                    row.PersonBeforeId = value;
                    if (value is null) { row.StoreBeforeId = null; row.ProjectBeforeId = null; }
                }
                else
                {
                    row.PersonAfterId = value;
                    if (value is null) { row.StoreAfterId = null; row.ProjectAfterId = null; }
                }
            }, true);
            ApplyType(_model.TypeId, false);
            RefreshDocumentContexts();
            if (value is null) return;
            var edit = _edit;
            var project = await TransactionParties.PersonProjectAsync(People, value.Value, _life.Token);
            if (edit != _edit) return;
            Set(row => { if (before) row.ProjectBeforeId = project; else row.ProjectAfterId = project; });
            await ReconcileStore(before);
        }
        catch (Exception ex) when (ex is SqlException or FormatException) { _error = ex is FormatException ? ex.Message : null; }
        finally { EndLookup(); }
    }

    private async Task ChangeKeeper(bool before, int? value)
    {
        if (!Writable || _busy) return;
        BeginLookup();
        try
        {
            if (before) _keeperBefore = value; else _keeperAfter = value;
            Set(row => { if (before) row.KeeperBeforeId = value; else row.KeeperAfterId = value; }, true);
            await ReconcileStore(before);
        }
        catch (Exception ex) when (ex is SqlException or FormatException or UnauthorizedAccessException)
        { _error = ex is FormatException or UnauthorizedAccessException ? ex.Message : null; }
        finally { EndLookup(); }
    }

    private async Task ChangeStore(bool before, int? value)
    {
        if (!Writable || _busy) return;
        BeginLookup();
        try
        {
            Set(row => { if (before) row.StoreBeforeId = value; else row.StoreAfterId = value; });
            if (value is null) return;
            var edit = _edit;
            var context = await TransactionParties.StoreContextAsync(People, value.Value, _life.Token) ??
                throw new FormatException("Выбранный склад недоступен.");
            if (edit != _edit) return;
            if (before) _keeperBefore = context.KeeperId; else _keeperAfter = context.KeeperId;
            Set(row =>
            {
                if (before)
                {
                    row.KeeperBeforeId = context.KeeperId;
                    if (context.ManagerId.HasValue) row.PersonBeforeId = context.ManagerId;
                }
                else
                {
                    row.KeeperAfterId = context.KeeperId;
                    if (context.ManagerId.HasValue) row.PersonAfterId = context.ManagerId;
                }
            }, true);
            ApplyType(_model.TypeId, false);
            RefreshDocumentContexts();
            var person = before ? _model!.PersonBeforeId : _model!.PersonAfterId;
            if (person is null) return;
            edit = _edit;
            var project = await TransactionParties.PersonProjectAsync(People, person.Value, _life.Token);
            if (edit != _edit) return;
            Set(row => { if (before) row.ProjectBeforeId = project; else row.ProjectAfterId = project; });
        }
        catch (Exception ex) when (ex is SqlException or FormatException) { _error = ex is FormatException ? ex.Message : null; }
        finally { EndLookup(); }
    }

    private async Task ReconcileStore(bool before)
    {
        if (_model is null) return;
        var current = before ? _model.StoreBeforeId : _model.StoreAfterId;
        if (before && current == (int)Склады.Потери)
            throw new UnauthorizedAccessException("Склад «Потери» недопустим на стороне ДО.");
        if (current is (int)Склады.Деньги_в_пути or (int)Склады.Потери) return;
        if (current.HasValue)
        {
            var edit = _edit;
            var rows = await TransactionParties.StoresAsync(People, StoreScope(before), "", current.Value, 1, _life.Token);
            if (edit != _edit) return;
            if (rows.SingleOrDefault() is not null) return;
            Set(row => { if (before) row.StoreBeforeId = null; else row.StoreAfterId = null; });
            NoteSelection(before ? "StoreBefore" : "StoreAfter", null);
        }
        var revision = _edit;
        var candidates = await TransactionParties.StoresAsync(People, StoreScope(before), "", 0, 2, _life.Token);
        if (revision != _edit || candidates.Count != 1) return;
        var selected = candidates[0];
        Set(row => { if (before) row.StoreBeforeId = selected.Id; else row.StoreAfterId = selected.Id; });
        NoteSelection(before ? "StoreBefore" : "StoreAfter", selected.DisplayName);
    }

    private void ChangeProject(bool before, int? value) => Set(row =>
    {
        if (before) row.ProjectBeforeId = value; else row.ProjectAfterId = value;
    });

    private async Task PersonTextInput(bool before, ChangeEventArgs args)
    {
        if (!Writable || _busy || _swapRunning || _model?.PersonBeforeId is not int first ||
            _model.PersonAfterId is not int second || first == second) return;
        var text = args.Value?.ToString() ?? "";
        if (text.Length > 0 && text.Equals(Text(before ? "PersonAfter" : "PersonBefore"), StringComparison.Ordinal))
            await Swap();
    }

    private async Task Swap()
    {
        if (_model is null || !Writable || _busy || _swapRunning) return;
        _swapRunning = true;
        BeginLookup();
        try
        {
            Set(row =>
            {
                (row.PersonBeforeId, row.PersonAfterId) = (row.PersonAfterId, row.PersonBeforeId);
                (row.StoreBeforeId, row.StoreAfterId) = (row.StoreAfterId, row.StoreBeforeId);
                (row.ProjectBeforeId, row.ProjectAfterId) = (row.ProjectAfterId, row.ProjectBeforeId);
                (row.KeeperBeforeId, row.KeeperAfterId) = (row.KeeperAfterId, row.KeeperBeforeId);
            }, true);
            (_keeperBefore, _keeperAfter) = (_keeperAfter, _keeperBefore);
            ApplyType(_model.TypeId, false);
            SwapText("PersonBefore", "PersonAfter");
            SwapText("KeeperBefore", "KeeperAfter");
            SwapText("StoreBefore", "StoreAfter");
            SwapText("ProjectBefore", "ProjectAfter");
            RefreshDocumentContexts();
            if (_model.ContractDocumentId is int contractId)
            {
                var edit = _edit;
                var contract = await TransactionParties.ContractStoresAsync(Documents, contractId, _life.Token);
                if (edit != _edit || contract is null) return;
                var before = TransactionParties.MatchContractStore(contract, _model.PersonBeforeId);
                var after = TransactionParties.MatchContractStore(contract, _model.PersonAfterId);
                Set(row =>
                {
                    if (before.Matched) row.StoreBeforeId = before.StoreId;
                    if (after.Matched) row.StoreAfterId = after.StoreId;
                }, true);
                if (before.Matched) NoteSelection("StoreBefore", null);
                if (after.Matched) NoteSelection("StoreAfter", null);
            }
            await ReconcileStore(true);
            await ReconcileStore(false);
        }
        catch (Exception ex) when (ex is SqlException or FormatException or UnauthorizedAccessException)
        { _error = ex is FormatException or UnauthorizedAccessException ? ex.Message : null; }
        finally
        {
            _swapRunning = false;
            EndLookup();
        }
    }

    private void SwapText(string before, string after) =>
        (_selectedText[before], _selectedText[after]) = (Text(after), Text(before));

    private string Text(string key) => _selectedText.TryGetValue(key, out var value) ? value : "";

    private async Task<bool> RefreshProjectText()
    {
        if (_model is null || _access?.CanUseProjects != true) return true;
        var edit = _edit;
        async Task<bool> Restore(string key, ProjectSelectDataSource? source, int? id)
        {
            if (source is null || id is not > 0 || Text(key).Length > 0) return true;
            BusinessProject? selected;
            try { selected = await source.GetByIdAsync(id.Value, _life.Token); }
            catch (Exception ex) when (ex is FormatException or UnauthorizedAccessException or SqlException)
            {
                _error = "Выбранный проект недоступен.";
                return false;
            }
            if (selected is null)
            {
                _error = "Выбранный проект недоступен.";
                return false;
            }
            var currentId = key == "ProjectBefore" ? _model?.ProjectBeforeId : _model?.ProjectAfterId;
            if (edit == _edit && currentId == id && Text(key).Length == 0) NoteSelection(key, selected.Name);
            return true;
        }
        return await Restore("ProjectBefore", _projectBeforeSource, _model.ProjectBeforeId) &&
            await Restore("ProjectAfter", _projectAfterSource, _model.ProjectAfterId);
    }

    private async Task<bool> PendingInput()
    {
        if (_model is null)
        {
            _rawPending = false;
            return false;
        }
        if (!await RefreshProjectText())
        {
            _rawPending = true;
            return true;
        }
        var expected = ExpectedInput();
        _rawPending = await JS.InvokeAsync<bool>("transactionsEditor.pendingInput", _life.Token, _editorRoot, expected);
        return _rawPending;
    }

    private Task<ClayEditorState?> ReadState() => ReadStateCore(false);

    private async Task<ClayEditorState?> ReadStateCore(bool abandonDelivery)
    {
        if (_busy || _lookupBusy || _recalculating || _done) return null;
        if (_model is null)
            return _loaded ? new(false, 0, _edit, null, _inputRevision) : null;
        var edit = _edit;
        var input = _inputRevision;
        try
        {
            _rawPending = await PendingInput();
            var draft = await DraftState();
            if (edit != _edit || input != _inputRevision || _busy || _done) return null;
            return new(Modified || _rawPending || _unknown || _draftConflict || _draftRestorePending ||
                _draftCleanupPending || !abandonDelivery && (_pendingResultId.HasValue || _pendingParentRefresh is not null),
                0, edit, draft?.Revision, input);
        }
        catch (Exception ex) when (ex is JSException or InvalidOperationException)
        {
            _error = "Не удалось проверить фактический ввод. Поля сохранены в форме.";
            return null;
        }
    }

    private async Task Refresh()
    {
        if (_model is null) return;
        if (!await RefreshProjectText()) return;
        var validationTarget = _model.Clone();
        TransactionWriteCoordinator.NormalizeForSave(validationTarget, _documentCalculation, _entry.IsNew ? null : _original);
        _errors = TransactionWriteCoordinator.Validate(validationTarget);
        _error = _rawPending ? "Завершите ввод поля или вернитесь к выбранному значению." : null;
    }

    private async Task Reset()
    {
        if (_busy || _unknown || _done) return;
        CancelConversion();
        _busy = true;
        try
        {
            _entry = FinOpEntry.Parse(new Uri(Nav.Uri));
            _access = await Directory.AccessAsync(Documents, Users, await Principal(), _life.Token);
            if (!_access.CanBrowse) throw new UnauthorizedAccessException("Нет доступа к финансовым операциям.");
            ThrowIfStopped();
            var fresh = _entry.IsNew ? NewTransaction() :
                await Directory.GetAsync(Documents, Users, await Principal(), _entry.Id, _life.Token);
            ThrowIfStopped();
            var freshModel = fresh.Clone();
            _operations = [];
            _correctionOriginals = [];
            _sourceStamps = new Dictionary<int, DateTime>();
            _primaryIndex = 0;
            _operationsStale = false;
            _deferredCalculation = false;
            _documentCalculation = false;
            if (!await ReplaceDraft(fresh, freshModel, true)) return;
            ThrowIfStopped();
            if (_basisDocuments is null) InitializeSources();
            _original = fresh;
            _model = freshModel;
            _keeperBefore = _model.KeeperBeforeId;
            _keeperAfter = _model.KeeperAfterId;
            _selectedText.Clear();
            _duplicateConsent = null;
            _duplicateConsentEdits.Clear();
            _duplicateRowTokens.Clear();
            _operations = [];
            _correctionOriginals = [];
            _sourceStamps = new Dictionary<int, DateTime>();
            _primaryIndex = 0;
            _operationsStale = false;
            _deferredCalculation = false;
            _documentCalculation = false;
            _errors = [];
            _error = null;
            _draftConflict = _draftRestorePending = _draftCleanupPending = false;
            _rawPending = false;
            _edit++;
            ApplyType(_model.TypeId, false);
            RefreshStoreContexts();
            RefreshDocumentContexts();
            await RefreshProjectText();
            await RefreshDocumentCreateUrls();
            await RefreshContractType();
        }
        catch (OperationCanceledException) when (_life.IsCancellationRequested || _done) { }
        catch (UnauthorizedAccessException ex)
        {
            _original = null;
            _model = null;
            _operations = [];
            _correctionOriginals = [];
            _sourceStamps = new Dictionary<int, DateTime>();
            _selectedText.Clear();
            _keeperBefore = _keeperAfter = null;
            _loaded = true;
            _error = ex.Message;
        }
        catch (Exception ex) when (ex is FormatException) { _error = ex.Message; }
        catch (SqlException) { }
        catch (Exception ex) when (ex is JSException or InvalidOperationException)
        { _error = "Не удалось применить сброс черновика. Введённые значения сохранены; повторите решение."; }
        finally { _busy = false; }
    }

    private async Task Save(bool close) => await Write(close, []);

    private async Task Write(bool close, IReadOnlyCollection<TransactionWarningKind> acknowledged)
    {
        if (_pendingResultId.HasValue || _pendingParentRefresh is not null)
        {
            await PendingInput();
            _closeAfterDelivery = close && !_rawPending && !Modified;
            await DeliverPendingResultAsync();
            return;
        }
        if (_operationsStale)
        {
            _error = "Изменился ввод после расчёта дополнительных проводок. Повторно выберите документ-источник.";
            return;
        }
        if (!Writable || _busy || _lookupBusy || _recalculating || !_loaded || _model is null || _original is null ||
            _draftConflict || _draftRestorePending || _draftCleanupPending) return;
        var edit = _edit;
        var input = _inputRevision;
        var acknowledgedDuplicates = new HashSet<string>();
        _busy = true;
        _error = null;
        try
        {
            while (true)
            {
                if (await PendingInput())
                {
                    if (_error is null) _error = "Завершите ввод поля перед сохранением.";
                    return;
                }
                if (edit != _edit || input != _inputRevision) return;
                var validationTarget = _model.Clone();
                TransactionWriteCoordinator.NormalizeForSave(validationTarget, _documentCalculation, _entry.IsNew ? null : _original);
                _errors = TransactionWriteCoordinator.Validate(validationTarget);
                if (_errors.Count > 0) return;
                if (_draft is not null)
                {
                    await _draftWrite;
                    await _draft.EnsureScopesCanBeAcceptedAsync(["main"], _life.Token);
                    await SaveCurrentDraft();
                }
                if (edit != _edit || input != _inputRevision) return;
                var duplicateId = _model.ProofDocumentId ?? _entry.SourceDocumentId;
                if (duplicateId is > 0 && !HasDuplicateConsent(duplicateId.Value, edit))
                {
                    if (!await AllowDuplicate(duplicateId.Value)) return;
                    if (edit != _edit || input != _inputRevision) return;
                }
                acknowledgedDuplicates.Clear();
                foreach (var token in _duplicateRowTokens.Where(x => HasDuplicateConsent(x.Key, edit)))
                    acknowledgedDuplicates.Add(token.Value);
                var original = _entry.IsNew ? null : _original;
                var target = _model.Clone();
                var principal = await Principal();
                ThrowIfStopped();
                if (edit != _edit || input != _inputRevision || _draftConflict || _draftRestorePending || _draftCleanupPending) return;
                TransactionWriteResult result;
                try
                {
                    if (_sourceStamps.Count > 0)
                    {
                        var set = await TransactionWriteCoordinator.ReplaceSetAsync(Documents, Users, People, principal,
                            _correctionOriginals, _operations, acknowledged, acknowledgedDuplicates, _sourceStamps, _life.Token,
                            preserveDocumentCalculation: _documentCalculation);
                        var index = set.Ids.Count > 0 ? Math.Min(_primaryIndex, set.Ids.Count - 1) : 0;
                        result = new TransactionWriteResult
                        {
                            Status = set.Status,
                            Id = set.Ids.Count > 0 ? set.Ids[index] : 0,
                            Transaction = set.Rows.Count > index ? set.Rows[index] : null
                        };
                    }
                    else if (!_entry.IsNew && _operations.Count > 1)
                    {
                        var set = await TransactionWriteCoordinator.UpdateSetAsync(Documents, Users, People, principal,
                            _original!, _operations, _primaryIndex, acknowledged, acknowledgedDuplicates, _life.Token,
                            _documentCalculation);
                        var index = set.Ids.Count > 0 ? Math.Min(_primaryIndex, set.Ids.Count - 1) : 0;
                        result = new TransactionWriteResult
                        {
                            Status = set.Status,
                            Id = set.Ids.Count > 0 ? set.Ids[index] : 0,
                            Transaction = set.Rows.Count > index ? set.Rows[index] : null
                        };
                    }
                    else if (_entry.IsNew && _operations.Count > 1)
                    {
                        var set = await TransactionWriteCoordinator.CreateSetAsync(Documents, Users, People, principal,
                            _operations, acknowledged, acknowledgedDuplicates, _life.Token,
                            preserveDocumentCalculation: _documentCalculation);
                        var index = set.Ids.Count > 0 ? Math.Min(_primaryIndex, set.Ids.Count - 1) : 0;
                        result = new TransactionWriteResult
                        {
                            Status = set.Status,
                            Id = set.Ids.Count > 0 ? set.Ids[index] : 0,
                            Transaction = set.Rows.Count > index ? set.Rows[index] : null
                        };
                    }
                    else
                        result = await TransactionWriteCoordinator.SaveAsync(Documents, Users, People, principal,
                            original, target, acknowledged, _life.Token, acknowledgedDuplicates, _documentCalculation);
                }
                catch (TransactionDuplicateConfirmationRequiredException duplicate)
                {
                    if (edit != _edit || input != _inputRevision || !await ConfirmDuplicateChoice()) return;
                    acknowledgedDuplicates.UnionWith(duplicate.RowTokens);
                    foreach (var row in duplicate.Rows)
                    {
                        _duplicateConsent = (row.Key, edit);
                        _duplicateConsentEdits[row.Key] = edit;
                        _duplicateRowTokens[row.Key] = TransactionDuplicateConfirmationRequiredException.CompositionToken(
                            row.Key, row.Value);
                    }
                    continue;
                }
                catch (TransactionConfirmationRequiredException confirmation)
                {
                    if (edit != _edit || input != _inputRevision || !await ConfirmWarnings(confirmation.Warnings)) return;
                    if (edit != _edit || input != _inputRevision) return;
                    acknowledged = confirmation.Warnings;
                    continue;
                }
                if (_done || _life.IsCancellationRequested) return;
                if (result.Status == TransactionWriteStatus.Conflict)
                {
                    _error = "Операция изменена другим редактором. Ваш ввод сохранён; сверьте и перечитайте запись.";
                    return;
                }
                if (result.Status == TransactionWriteStatus.NotFound)
                {
                    _error = "Операция уже удалена или недоступна. Повторная запись не выполнялась.";
                    return;
                }
                if (result.Status == TransactionWriteStatus.ReadFailed)
                {
                    _unknown = true;
                    QueueConfirmedResult(result.Id);
                    if (_entry.IsNew)
                    {
                        _entry = _entry with { Id = result.Id };
                        _model.Id = result.Id;
                        _postSaveUrlSync = true;
                        Nav.NavigateTo(Nav.GetUriWithQueryParameters("finop.aspx", AddressParameters(result.Id)), replace: true);
                        await RebindSavedDraft();
                    }
                    _error = $"Запись подтверждена с кодом {result.Id}, но перечитывание не удалось. Не повторяйте сохранение.";
                    await DeliverConfirmedResultAsync(result.Id);
                    return;
                }
                if (result.Status != TransactionWriteStatus.Saved || result.Transaction is null)
                    throw new InvalidOperationException("Не подтверждён результат сохранения.");
                var creating = _entry.IsNew;
                var lateInput = edit != _edit || input != _inputRevision;
                _closeAfterDelivery = close && !lateInput;
                _entry = _entry with { Id = result.Id };
                _original = result.Transaction;
                if (lateInput)
                {
                    _model.Id = result.Id;
                    _model.ChangedBy = result.Transaction.ChangedBy;
                    _model.ChangedAt = result.Transaction.ChangedAt;
                }
                else _model = result.Transaction.Clone();
                _keeperBefore = _model.KeeperBeforeId;
                _keeperAfter = _model.KeeperAfterId;
                _rawPending = lateInput;
                _errors = [];
                _duplicateConsent = null;
                _duplicateConsentEdits.Clear();
                _duplicateRowTokens.Clear();
                _operations = [];
                _correctionOriginals = [];
                _sourceStamps = new Dictionary<int, DateTime>();
                _primaryIndex = 0;
                _operationsStale = false;
                _deferredCalculation = false;
                _documentCalculation = false;
                _edit++;
                QueueConfirmedResult(result.Id);
                if (creating)
                {
                    _postSaveUrlSync = true;
                    Nav.NavigateTo(Nav.GetUriWithQueryParameters("finop.aspx", AddressParameters(result.Id)), replace: true);
                    if (!await RebindSavedDraft())
                    {
                        await DeliverConfirmedResultAsync(result.Id);
                        return;
                    }
                    if (lateInput)
                    {
                        await SaveCurrentDraft();
                        _error = "Подтверждённая версия сохранена. Более поздний ввод оставлен в форме; закрытие по OK отменено.";
                    }
                }
                else if (!await AcceptSavedDraft(lateInput) && !lateInput)
                {
                    await DeliverConfirmedResultAsync(result.Id);
                    return;
                }
                if (!await DeliverConfirmedResultAsync(result.Id)) return;
                if (_closeAfterDelivery)
                {
                    _closeAfterDelivery = false;
                    if (!_legacyDeliveryNavigated) await Close();
                }
                return;
            }
        }
        catch (OperationCanceledException) when (_life.IsCancellationRequested || _done) { }
        catch (TransactionCommitUnknownException ex)
        {
            if (_done || _life.IsCancellationRequested) return;
            _unknown = true;
            if (ex.Id > 0 && _entry.IsNew && _model is not null)
            {
                _entry = _entry with { Id = ex.Id };
                _model.Id = ex.Id;
                QueueConfirmedResult(ex.Id);
                _postSaveUrlSync = true;
                Nav.NavigateTo(Nav.GetUriWithQueryParameters("finop.aspx", AddressParameters(ex.Id)), replace: true);
                await RebindSavedDraft();
                await DeliverConfirmedResultAsync(ex.Id);
            }
            _error = ex.Ids.Count > 0 ? $"{ex.Message} Коды для сверки: {string.Join(", ", ex.Ids)}." : ex.Message;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or FormatException) { _error = ex.Message; }
        catch (SqlException) { }
        catch (Exception ex) when (ex is InvalidOperationException or JSException) { _error = ex.Message; }
        finally { _busy = false; }
    }

    private async Task<bool> ConfirmWarnings(IReadOnlyCollection<TransactionWarningKind> warnings)
    {
        var text = string.Join("\n", warnings.Select(WarningText));
        var dialog = await Dialogs.ShowExAsync<ConfirmDialog>("Подтверждение записи", new DialogParameters
        {
            [nameof(ConfirmDialog.Title)] = "Незаполненные связи",
            [nameof(ConfirmDialog.Message)] = text + "\nПродолжить запись?",
            [nameof(ConfirmDialog.ConfirmText)] = "Записать",
            [nameof(ConfirmDialog.CancelText)] = "Вернуться к редактированию"
        }, new DialogOptionsEx { DragMode = MudDialogDragMode.Simple, BackdropClick = false });
        return await dialog.Result is { Canceled: false, Data: true };
    }

    private static string WarningText(TransactionWarningKind warning) => warning switch
    {
        TransactionWarningKind.Basis => "Не выбран документ-основание.",
        TransactionWarningKind.Proof => "Не выбран подтверждающий документ.",
        TransactionWarningKind.Contract => "Не выбран договор.",
        TransactionWarningKind.StoreBefore => "Не выбран склад ДО.",
        TransactionWarningKind.StoreAfter => "Не выбран склад ПОСЛЕ.",
        _ => throw new ArgumentOutOfRangeException(nameof(warning))
    };

    private async Task Delete()
    {
        if (_entry.IsNew || !CanDeleteCurrent || _busy || Modified || _unknown || _original is null) return;
        var edit = _edit;
        var input = _inputRevision;
        var dialog = await Dialogs.ShowExAsync<ConfirmDialog>("Удаление операции", new DialogParameters
        {
            [nameof(ConfirmDialog.Title)] = "Удаление финансовой операции",
            [nameof(ConfirmDialog.Message)] = $"Удалить финансовую операцию №{_entry.Id}?",
            [nameof(ConfirmDialog.ConfirmText)] = "Удалить",
            [nameof(ConfirmDialog.CancelText)] = "Отмена"
        }, new DialogOptionsEx { DragMode = MudDialogDragMode.Simple, BackdropClick = false });
        if (await dialog.Result is not { Canceled: false, Data: true } || edit != _edit) return;
        if (_done || _life.IsCancellationRequested) return;
        _busy = true;
        try
        {
            var result = await TransactionWriteCoordinator.DeleteAsync(Documents, Users, await Principal(), _original, _life.Token);
            if (_done || _life.IsCancellationRequested) return;
            if (result.Status == TransactionWriteStatus.Deleted)
            {
                if (edit != _edit || input != _inputRevision)
                {
                    _unknown = true;
                    _error = "Удаление подтверждено. Более поздний ввод сохранён только как черновик; финансовая команда не повторяется.";
                }
                else
                {
                    _closeAfterDelivery = true;
                    if (!await DeliverConfirmedResultAsync(result.Id)) return;
                    if (!_legacyDeliveryNavigated) await Close();
                }
            }
            else _error = result.Status == TransactionWriteStatus.NotFound
                ? "Операция уже удалена другим редактором." : "Версия операции изменилась. Перечитайте запись перед удалением.";
        }
        catch (OperationCanceledException) when (_life.IsCancellationRequested || _done) { }
        catch (TransactionCommitUnknownException ex)
        {
            if (!_done && !_life.IsCancellationRequested) { _unknown = true; _error = ex.Message; }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or FormatException) { _error = ex.Message; }
        catch (SqlException) { }
        finally { _busy = false; }
    }

    private Dictionary<string, object?> AddressParameters(int id)
    {
        var result = new Dictionary<string, object?> { ["id"] = id };
        if (_entry.DocView) result["docview"] = "yes";
        if (_entry.HideMenu) result["toolBar"] = "0";
        if (_entry.HasResultCallback)
        {
            if (_entry.CallbackUrl.Length > 0) result["callbackUrl"] = _entry.CallbackUrl;
            if (_entry.CallbackKey.Length > 0) result["callbackkey"] = _entry.CallbackKey;
            if (_entry.Control.Length > 0) result["control"] = _entry.Control;
        }
        if (_entry.ParentRefresh is not null) result["_clayParentRefresh"] = _entry.ParentRefresh;
        return result;
    }

    private void QueueConfirmedResult(int id)
    {
        _legacyDeliveryNavigated = false;
        if (_entry.HasResultCallback) _pendingResultId = id;
        if (_entry.ParentRefresh is not null) _pendingParentRefresh = _entry.ParentRefresh;
    }

    private async Task<bool> DeliverConfirmedResultAsync(int id)
    {
        QueueConfirmedResult(id);
        await DeliverPendingResultAsync();
        return !_pendingResultId.HasValue && _pendingParentRefresh is null;
    }

    private async Task DeliverPendingResultAsync()
    {
        if (_pendingParentRefresh is string parent)
        {
            try
            {
                var delivered = await JS.InvokeAsync<bool?>("transactionsEditor.refreshParent", _life.Token, parent);
                if (delivered != true)
                {
                    _error = "Запись подтверждена, но родительский список не обновлён. Повторите только передачу.";
                    return;
                }
                _pendingParentRefresh = null;
            }
            catch (Exception ex) when (ex is JSException or InvalidOperationException)
            {
                _error = "Запись подтверждена, но родительский список не обновлён. Повторите только передачу.";
                return;
            }
        }
        if (_pendingResultId is int id)
        {
            try
            {
                var value = id.ToString(CultureInfo.InvariantCulture);
                var items = new[] { new { value, label = value } };
                bool delivered;
                if (ResultAddress() is not string address)
                {
                    delivered = false;
                }
                else
                {
                    var target = new Uri(address);
                    var callbackQuery = QueryHelpers.ParseQuery(target.Query);
                    var key = _entry.CallbackKey.Length > 0 ? _entry.CallbackKey :
                        callbackQuery.GetValueOrDefault("callbackkey").ToString();
                    var control = _entry.Control.Length > 0 ? _entry.Control :
                        callbackQuery.GetValueOrDefault("control").ToString();
                    var sameOrigin = target.GetLeftPart(UriPartial.Authority).Equals(
                        new Uri(Nav.Uri).GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase);
                    if (key.Length > 0 && sameOrigin)
                    {
                        delivered = await JS.InvokeAsync<bool>("transactionsEditor.deliverResult", _life.Token,
                            address, control, key, items);
                    }
                    else
                    {
                        if (!_closeAfterDelivery || _rawPending)
                        {
                            _error = "Запись подтверждена. Завершите ввод и нажмите OK либо повторите передачу.";
                            return;
                        }
                        delivered = await JS.InvokeAsync<bool>("clayDialogResult.finish", _life.Token,
                            address, control, key, false, items);
                        _legacyDeliveryNavigated = delivered;
                    }
                }
                if (!delivered)
                {
                    _error = "Запись подтверждена, но результат не передан вызывающему окну. Повторите только передачу.";
                    return;
                }
                _pendingResultId = null;
            }
            catch (Exception ex) when (ex is JSException or InvalidOperationException)
            {
                _error = "Запись подтверждена, но результат не передан вызывающему окну. Повторите только передачу.";
                return;
            }
        }
        if (!_pendingResultId.HasValue && _pendingParentRefresh is null && _error is
            "Запись подтверждена, но результат не передан вызывающему окну. Повторите только передачу." or
            "Запись подтверждена. Завершите ввод и нажмите OK либо повторите передачу." or
            "Запись подтверждена, но родительский список не обновлён. Повторите только передачу.")
            _error = null;
    }

    private bool RequiresLegacyDelivery()
    {
        if (_pendingResultId is null || ResultAddress() is not string address) return false;
        var target = new Uri(address);
        var key = _entry.CallbackKey.Length > 0 ? _entry.CallbackKey :
            QueryHelpers.ParseQuery(target.Query).GetValueOrDefault("callbackkey").ToString();
        return key.Length == 0 || !target.GetLeftPart(UriPartial.Authority).Equals(
            new Uri(Nav.Uri).GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase);
    }

    private string? ResultAddress()
    {
        var address = new Uri(Nav.Uri);
        var query = QueryHelpers.ParseQuery(address.Query);
        var callback = query.GetValueOrDefault("callbackUrl").ToString();
        if (callback.Length == 0) callback = "DialogResult.ashx";
        if (!Uri.TryCreate(new Uri(Nav.BaseUri), callback, out var target) ||
            !target.GetLeftPart(UriPartial.Authority).Equals(address.GetLeftPart(UriPartial.Authority),
                StringComparison.OrdinalIgnoreCase) &&
            !Config.GetSection("ClayDialog:TrustedOrigins").GetChildren().Any(item =>
                string.Equals(item.Value?.TrimEnd('/'), target.GetLeftPart(UriPartial.Authority).TrimEnd('/'),
                    StringComparison.OrdinalIgnoreCase)) ||
            !target.AbsolutePath.EndsWith("/DialogResult.ashx", StringComparison.OrdinalIgnoreCase) ||
            target.Fragment.Length != 0) return null;
        return target.AbsoluteUri;
    }

    private async Task RetryDelivery()
    {
        if (_busy) return;
        await PendingInput();
        if (!_closeAfterDelivery && !_rawPending && !Modified && RequiresLegacyDelivery()) _closeAfterDelivery = true;
        await DeliverPendingResultAsync();
        if (!_pendingResultId.HasValue && _pendingParentRefresh is null && _closeAfterDelivery)
        {
            _closeAfterDelivery = false;
            if (!_legacyDeliveryNavigated) await Close();
        }
    }

    private async Task<bool> ConfirmDeliveryAbandonAsync(string confirmText)
    {
        var dialog = await Dialogs.ShowExAsync<ConfirmDialog>("Переход из финансовой операции", new DialogParameters
        {
            [nameof(ConfirmDialog.Title)] = "Передача результата не подтверждена",
            [nameof(ConfirmDialog.Message)] = "Запись сохранена, но результат или обновление родительского списка не подтверждены. Можно остаться и повторить передачу либо уйти без неё. Повторная финансовая запись не выполняется.",
            [nameof(ConfirmDialog.ConfirmText)] = confirmText,
            [nameof(ConfirmDialog.CancelText)] = "Остаться"
        }, new DialogOptionsEx { DragMode = MudDialogDragMode.Simple, BackdropClick = false });
        return await dialog.Result is { Canceled: false, Data: true } && !_life.IsCancellationRequested;
    }

    private async Task Close()
    {
        if (_done || _closing) return;
        _closing = true;
        var abandonDelivery = false;
        try
        {
            if (_pendingResultId.HasValue || _pendingParentRefresh is not null)
            {
                await DeliverPendingResultAsync();
                if (_pendingResultId.HasValue || _pendingParentRefresh is not null)
                {
                    if (!await ConfirmDeliveryAbandonAsync("Закрыть без передачи")) return;
                    abandonDelivery = true;
                }
            }
            await CloseDraft();
            if (_draftCleanupPending) return;
            _done = true;
            await JS.InvokeVoidAsync("transactionsEditor.close", _life.Token, "search.aspx");
            if (abandonDelivery)
            {
                _pendingResultId = null;
                _pendingParentRefresh = null;
            }
            _pendingReturn = false;
        }
        catch (Exception ex) when (ex is JSException or InvalidOperationException)
        {
            _done = false;
            _pendingReturn = true;
            _error = "Результат уже определён. Повторите только возврат в поиск; финансовая команда повторно не отправляется.";
        }
        finally { _closing = false; }
    }

    private async Task BeforeNavigationAsync(LocationChangingContext context)
    {
        if (_postSaveUrlSync)
        {
            _postSaveUrlSync = false;
            return;
        }
        if (_done) return;
        if (_busy || _navigationPending)
        {
            context.PreventNavigation();
            return;
        }
        _navigationPending = true;
        var abandonDelivery = false;
        try
        {
            if (_pendingResultId.HasValue || _pendingParentRefresh is not null)
            {
                await DeliverPendingResultAsync();
                if (_pendingResultId.HasValue || _pendingParentRefresh is not null)
                {
                    if (!await ConfirmDeliveryAbandonAsync("Перейти без передачи"))
                    {
                        context.PreventNavigation();
                        return;
                    }
                    abandonDelivery = true;
                }
            }
            var state = await ReadStateCore(abandonDelivery);
            if (state is null)
            {
                context.PreventNavigation();
                return;
            }
            if (state.Modified)
            {
                var dialog = await Dialogs.ShowExAsync<ConfirmDialog>("Переход из финансовой операции", new DialogParameters
                {
                    [nameof(ConfirmDialog.Title)] = "Несохранённые изменения",
                    [nameof(ConfirmDialog.Message)] = "Перейти без сохранения изменений финансовой операции?",
                    [nameof(ConfirmDialog.ConfirmText)] = "Перейти",
                    [nameof(ConfirmDialog.CancelText)] = "Остаться"
                }, new DialogOptionsEx { DragMode = MudDialogDragMode.Simple, BackdropClick = false });
                if (await dialog.Result is not { Canceled: false, Data: true } || _life.IsCancellationRequested)
                {
                    context.PreventNavigation();
                    return;
                }
            }
            await CloseDraft();
            if (_draftCleanupPending)
            {
                context.PreventNavigation();
                return;
            }
            if (abandonDelivery)
            {
                _pendingResultId = null;
                _pendingParentRefresh = null;
            }
            _allowConfirmedNavigation = true;
        }
        finally { _navigationPending = false; }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await _life.CancelAsync();
        _conversion?.Dispose();
        if (_draft is not null) await _draft.DisposeAsync();
        _draft = null;
        _life.Dispose();
        _basisDocuments?.Dispose();
        _proofDocuments?.Dispose();
        _contractDocuments?.Dispose();
        _annexDocuments?.Dispose();
        _personBeforeSource?.Dispose();
        _personAfterSource?.Dispose();
        _keeperBeforeSource?.Dispose();
        _keeperAfterSource?.Dispose();
        _storeBeforeSource?.Dispose();
        _storeAfterSource?.Dispose();
        _resourceSource?.Dispose();
    }
}
