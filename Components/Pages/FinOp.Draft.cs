using System.Text.Json;
using Clayzor.Lib.Entities.Transactions;
using Clayzor.Lib.Web.Controls.Components;
using Clayzor.Lib.Web.Controls.Components.Form;
using Clayzor.Lib.Web.Controls.Services;
using Microsoft.JSInterop;
using MudBlazor;

namespace Kesco.App.Web.Transactions.Components.Pages;

public partial class FinOp
{
    private readonly Guid _draftInstance = Guid.NewGuid();
    private readonly string _draftRootId = $"finop-{Guid.NewGuid():N}";
    private readonly ClayToolbarButtonOptions _retryDraft = new()
        { Text = "Повторить восстановление", Icon = Icons.Material.Filled.Refresh };
    private readonly ClayToolbarButtonOptions _retryCleanup = new()
        { Text = "Повторить очистку", Icon = Icons.Material.Filled.Refresh };
    private ClayDraftRegistration? _draft;
    private long? _draftCleanupRevision;
    private Task _draftWrite = Task.CompletedTask;
    private bool _draftStarted, _draftConflict, _draftRestorePending, _draftCleanupPending;

    private sealed class DraftSnapshot
    {
        public int EntryId { get; set; }
        public FinancialTransaction Original { get; set; } = new();
        public FinancialTransaction Model { get; set; } = new();
        public Dictionary<string, string> SelectedText { get; set; } = new(StringComparer.Ordinal);
        public FinancialTransaction[] Operations { get; set; } = [];
        public bool OperationsStale { get; set; }
        public bool DeferredCalculation { get; set; }
        public bool DocumentCalculation { get; set; }
        public FinancialTransaction[] CorrectionOriginals { get; set; } = [];
        public Dictionary<int, DateTime> SourceStamps { get; set; } = [];
        public int PrimaryIndex { get; set; }
    }

    private string SnapshotJson(FinancialTransaction original, FinancialTransaction model, bool clearSelection = false) => JsonSerializer.Serialize(
        new DraftSnapshot
        {
            EntryId = _entry.Id,
            Original = original,
            Model = model,
            SelectedText = clearSelection ? new(StringComparer.Ordinal) : new(_selectedText, StringComparer.Ordinal),
            Operations = _operations.ToArray(),
            OperationsStale = _operationsStale,
            DeferredCalculation = _deferredCalculation,
            DocumentCalculation = _documentCalculation,
            CorrectionOriginals = _correctionOriginals.ToArray(),
            SourceStamps = new(_sourceStamps),
            PrimaryIndex = _primaryIndex
        });

    private async Task InitializeDraft()
    {
        if (_draftStarted || !_loaded || _model is null || _original is null || !Writable) return;
        _draftStarted = true;
        ClayDraftRegistration? registration = null;
        try
        {
            var actor = Session.CurrentUser?.Id ?? 0;
            registration = await Drafts.RegisterRamHandleAsync("Transactions.FinOp",
                _entry.IsNew ? "new" : _entry.Id.ToString(), actor.ToString(), 1, "#" + _draftRootId,
                _draftInstance, _life.Token);
            if (_life.IsCancellationRequested || _draftStarted == false || _done)
            {
                await registration.DisposeAsync();
                return;
            }
            _draft = registration;
            if (registration.Restore.HasDraft && registration.Restore.TypedScopes?.TryGetValue("main", out var json) == true)
            {
                var snapshot = JsonSerializer.Deserialize<DraftSnapshot>(json);
                if (snapshot is null || snapshot.EntryId != _entry.Id ||
                    JsonSerializer.Serialize(snapshot.Original) != JsonSerializer.Serialize(_original))
                {
                    _draftConflict = true;
                    _error = "Исходная операция изменилась или черновик принадлежит другому входу. Запись заблокирована; доступен сброс с перечитыванием.";
                }
                else
                {
                    _model = snapshot.Model;
                    _keeperBefore = _model.KeeperBeforeId;
                    _keeperAfter = _model.KeeperAfterId;
                    _selectedText.Clear();
                    foreach (var pair in snapshot.SelectedText) _selectedText[pair.Key] = pair.Value;
                    _operations = snapshot.Operations;
                    _operationsStale = snapshot.OperationsStale;
                    _deferredCalculation = snapshot.DeferredCalculation;
                    _documentCalculation = snapshot.DocumentCalculation;
                    _correctionOriginals = snapshot.CorrectionOriginals;
                    _sourceStamps = snapshot.SourceStamps;
                    _primaryIndex = snapshot.PrimaryIndex;
                    _duplicateConsent = null;
                    _duplicateConsentEdits.Clear();
                    _duplicateRowTokens.Clear();
                    var primaryMismatch = _operations.Count > 0 &&
                        (_primaryIndex < 0 || _primaryIndex >= _operations.Count ||
                         TransactionWriteCoordinator.BusinessChanged(_model, _operations[_primaryIndex]));
                    var linksChanged = _model.BasisDocumentId != snapshot.Original.BasisDocumentId ||
                        _model.ProofDocumentId != snapshot.Original.ProofDocumentId ||
                        _model.ContractDocumentId != snapshot.Original.ContractDocumentId ||
                        _model.AnnexDocumentId != snapshot.Original.AnnexDocumentId;
                    if (primaryMismatch || linksChanged && _operations.Count == 0)
                    {
                        _deferredCalculation = true;
                        _operationsStale = true;
                        _error = "Черновик содержит неподтверждённый документный расчёт. Запись заблокирована; повторно выберите источник или выполните сброс.";
                    }
                    ApplyType(_model.TypeId, false);
                    RefreshStoreContexts();
                    RefreshDocumentContexts();
                    _edit++;
                }
            }
            await InvokeAsync(StateHasChanged);
            await Task.Yield();
            if (!_draftConflict) await RestoreRaw(registration);
        }
        catch (Exception ex) when (ex is JSException or InvalidOperationException or JsonException)
        {
            if (registration is not null && !ReferenceEquals(_draft, registration)) await registration.DisposeAsync();
            _draftRestorePending = true;
            _draftConflict = ex is JsonException && _draft is not null;
            _draftStarted = _draft is not null;
            _error = "Не удалось восстановить черновик. Запись заблокирована; введённые поля сохранены.";
        }
        catch (OperationCanceledException) when (_life.IsCancellationRequested)
        {
            if (registration is not null && !ReferenceEquals(_draft, registration)) await registration.DisposeAsync();
        }
    }

    private async Task RestoreRaw(ClayDraftRegistration registration)
    {
        var raw = await registration.ApplyRawWithResultAsync("main", _life.Token);
        var readiness = await registration.GetRestoreReadinessAsync(_life.Token);
        if (!ReferenceEquals(_draft, registration)) return;
        _draftRestorePending = raw.Pending.Count > 0 || readiness.PendingScopes.Contains("main") || readiness.FailedScopes.Contains("main");
        if (!_draftRestorePending && !_draftConflict && !_operationsStale) _error = null;
    }

    private async Task RetryDraft()
    {
        if (_busy || _done || _model is null) return;
        try
        {
            if (_draft is null)
            {
                _draftStarted = false;
                await InitializeDraft();
            }
            else
            {
                var raw = await _draft.ApplyPendingRawAsync("main", _life.Token);
                var readiness = await _draft.GetRestoreReadinessAsync(_life.Token);
                _draftRestorePending = raw.Pending.Count > 0 || readiness.PendingScopes.Contains("main") || readiness.FailedScopes.Contains("main");
            }
        }
        catch (Exception ex) when (ex is JSException or InvalidOperationException)
        {
            _draftRestorePending = true;
            _error = "Восстановление ещё не завершено. Повторите только чтение черновика.";
        }
    }

    private void QueueDraftSave()
    {
        _allowConfirmedNavigation = false;
        var registration = _draft;
        if (registration is null || _done || _draftConflict) return;
        _draftWrite = PersistDraft(_draftWrite, registration);
    }

    private async Task PersistDraft(Task previous, ClayDraftRegistration registration)
    {
        try
        {
            await previous;
            await Task.Delay(200, _life.Token);
            if (!ReferenceEquals(_draft, registration) || _done || _busy || _lookupBusy || _recalculating || _model is null || _original is null) return;
            var revision = await registration.SaveTypedScopeAsync("main", SnapshotJson(_original, _model), _life.Token);
            if (registration.IsEnabled && revision <= 0) throw new InvalidOperationException("Черновик не подтверждён.");
        }
        catch (OperationCanceledException) when (_life.IsCancellationRequested) { }
        catch (Exception ex) when (ex is JSException or InvalidOperationException)
        {
            if (ReferenceEquals(_draft, registration)) _error = "Не удалось сохранить временный черновик. Перед записью будет выполнена повторная проверка.";
        }
    }

    private async Task SaveCurrentDraft()
    {
        if (_draft is null || _model is null || _original is null) return;
        var revision = await _draft.SaveTypedScopeAsync("main", SnapshotJson(_original, _model), _life.Token);
        if (_draft.IsEnabled && revision <= 0) throw new InvalidOperationException("Черновик не подтверждён.");
    }

    private async Task<ClayDraftEditorCloseState?> DraftState()
    {
        if (_draft is null) return null;
        await _draftWrite;
        return await _draft.ReadEditorCloseStateAsync(_life.Token);
    }

    private async Task<bool> ReplaceDraft(FinancialTransaction original, FinancialTransaction model, bool clearSelection = false)
    {
        if (_draft is null) return true;
        await _draftWrite;
        var state = await _draft.ReadEditorCloseStateAsync(_life.Token);
        var replaced = await _draft.ReplaceEditorScopeAsync("main", state.Revision, SnapshotJson(original, model, clearSelection), _life.Token);
        if (!replaced) _error = "Ввод изменился во время сброса. Локальные поля и черновик сохранены; повторите решение.";
        return replaced;
    }

    private async Task<bool> AcceptSavedDraft(bool lateInput)
    {
        if (lateInput)
            _error = "Подтверждённая версия сохранена. Более поздний ввод оставлен в форме; закрытие по OK отменено.";
        if (_draft is null || _model is null || _original is null) return !lateInput;
        await _draftWrite;
        await _draft.EnsureScopesCanBeAcceptedAsync(["main"], _life.Token);
        if (lateInput)
        {
            await SaveCurrentDraft();
            return false;
        }
        return await ReplaceDraft(_original, _model);
    }

    private async Task<bool> RebindSavedDraft()
    {
        if (_draft is null) return true;
        await CloseDraft();
        if (_draftCleanupPending) return false;
        _draftStarted = false;
        await InitializeDraft();
        return !_draftRestorePending && !_draftConflict;
    }

    private async Task CloseDraft()
    {
        if (_draft is null) return;
        try
        {
            var revision = _draftCleanupRevision;
            if (revision is null)
            {
                var state = await DraftState();
                if (state is null) return;
                revision = state.Revision;
            }
            _draftCleanupRevision = revision;
            if (!await _draft.CloseRamIfRevisionAsync(revision.Value, _life.Token))
            {
                _draftCleanupPending = true;
                _error = "Появился более поздний ввод. Форма остаётся открытой; повторное сохранение не выполнялось.";
                return;
            }
            await _draft.DisposeAsync();
            _draft = null;
            _draftCleanupRevision = null;
            _draftCleanupPending = false;
        }
        catch (Exception ex) when (ex is JSException or InvalidOperationException)
        {
            _draftCleanupPending = true;
            _error = "Не удалось очистить временный черновик. Повторите только закрытие; финансовая команда не повторяется.";
        }
    }
}
