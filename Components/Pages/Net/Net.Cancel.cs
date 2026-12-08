using System.Text.Json;
using Clayzor.Lib.Web.Controls.Components.Form;
using Clayzor.Lib.Web.Controls.Services;
using Microsoft.AspNetCore.Components.Routing;
using Microsoft.Data.SqlClient;
using MudBlazor;
using MudBlazor.Extensions;
using MudBlazor.Extensions.Options;

namespace Kesco.App.Web.Inventory.Components.Pages.Net;

public partial class Net
{
    private bool _cancellingInput;
    private bool _netDraftClosed;
    private NetCloseRequest? _pendingNetClose;

    private bool ConfirmNetExternalExit => IsModified || _saving || _poeRunning ||
        _operationContext is { } context && (_pendingNetClose is not null || HasUnacceptedNetInput(context));

    private bool HasUnacceptedNetInput(NetOperationContext context) =>
        IsModified || !context.InputReady || context.InputConflict || context.InputFailed || RequiresReconciliation;

    private async Task CancelAsync()
    {
        if (!_disposed && await PrepareNetExitAsync(_pageCts.Token))
            await CloseAsync();
    }

    private async Task RefreshAsync()
    {
        if (!_disposed)
            await PrepareNetExitAsync(_pageCts.Token, refresh: true);
    }

    private async Task BeforeInternalNavigationAsync(LocationChangingContext context)
    {
        if (_disposed) return;
        if (_allowNavigation)
        {
            _allowNavigation = false;
            return;
        }

        using var request = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken, _pageCts.Token);
        if (!await PrepareNetExitAsync(request.Token))
            context.PreventNavigation();
    }

    private async Task<bool> PrepareNetExitAsync(CancellationToken token, bool refresh = false)
    {
        if (_disposed || _loading || _saving || _poeRunning || _inspectingOperation || token.IsCancellationRequested)
            return false;

        if (_netDraftClosed) return !refresh;
        if (_pendingNetClose is { } pending)
            return !refresh && await CloseNetDraftAsync(pending.Context, pending.Revision, token);
        if (_operationContext is not { } context || !IsCurrentInput(context))
            return !refresh && !IsModified;

        var registration = context.Registration;
        var id = context.PortId;
        var version = _loadVersion;
        var model = _model!;
        var live = Snapshot(model);
        bool Current() => !token.IsCancellationRequested && IsCurrentSave(model, version) && IsCurrentInput(context);
        bool SameInput() => Snapshot(model) == live;

        _saving = _cancellingInput = true;
        try
        {
            ClayDraftEditorScopeState scope;
            await context.InputGate.WaitAsync(token);
            try { scope = await registration.ReadEditorScopeAsync(NetInputScope, token); }
            finally { context.InputGate.Release(); }
            if (!Current()) return false;
            if (!HasUnacceptedNetInput(context) && !scope.HasRaw)
            {
                if (refresh)
                {
                    await LoadCurrentAsync(id);
                    return false;
                }
                return await CloseNetDraftAsync(context, scope.Revision, token);
            }

            ClayEditorCancelChoice choice;
            if (refresh)
            {
                choice = await ConfirmAsync("Обновление", "Отменить несохранённые изменения и загрузить запись повторно?")
                    ? ClayEditorCancelChoice.ResetAndStay
                    : ClayEditorCancelChoice.Continue;
            }
            else
            {
                var dialog = await DialogService.ShowExAsync<ClayEditorCancelDialog>("Отмена изменений",
                    new DialogParameters(), new DialogOptionsEx { DragMode = MudDialogDragMode.Simple, CloseButton = true, CloseOnEscapeKey = true, MaxWidth = MaxWidth.Small });
                DialogResult? result;
                try { result = await dialog.Result.WaitAsync(token); }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    dialog.Close(DialogResult.Cancel());
                    return false;
                }

                if (result is not { Canceled: false, Data: ClayEditorCancelChoice selected })
                    return false;
                choice = selected;
            }

            if (!Current() || choice == ClayEditorCancelChoice.Continue)
                return false;

            if (choice == ClayEditorCancelChoice.ResetAndStay)
            {
                var accepted = false;
                await LoadDataAsync(id, version, null, null, acceptReset: async (port, actor, fresh) =>
                {
                    if (!Current() || !SameInput() || actor.Id != context.EmployeeId || port.EquipmentId != model.EquipmentId)
                        return false;
                    var input = new NetEditorInput(id, port.ChangedAtUtc, fresh, fresh);
                    if (!await registration.ReplaceEditorScopeAsync(NetInputScope, scope.Revision, JsonSerializer.Serialize(input), token) ||
                        !Current())
                        return false;
                    context.InputBaseline = fresh;
                    context.InputVersion = port.ChangedAtUtc;
                    context.LastSavedInput = input;
                    context.LastInputRevision = 0;
                    context.InputReady = context.InputRestoreStarted = true;
                    context.InputConflict = context.InputFailed = false;
                    context.InputReview = null;
                    accepted = true;
                    return true;
                }, cancellationToken: token);
                if (!IsCurrent(version, id) || token.IsCancellationRequested)
                    return false;
                if (accepted)
                    InvalidateNetInputView();
                else
                    _validationMessage = "Не удалось принять актуальный порт. Черновик остался на форме.";
                return false;
            }

            if (!SameInput())
            {
                if (Current()) _validationMessage = "Ввод изменился. Подтвердите отмену ещё раз.";
                return false;
            }
            return await CloseNetDraftAsync(context, scope.Revision, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return false; }
        catch (Exception error) when (IsOperationStateError(error) || error is SqlException or TimeoutException)
        {
            if (Current()) _validationMessage = refresh
                ? "Не удалось обновить запись. Черновик сохранён."
                : "Не удалось завершить отмену. Черновик сохранён.";
            return false;
        }
        finally
        {
            _saving = _cancellingInput = false;
            if (!_disposed) await InvokeAsync(StateHasChanged);
        }
    }

    private async Task<bool> CloseNetDraftAsync(NetOperationContext context, long revision, CancellationToken token)
    {
        if (!IsCurrentInput(context) || token.IsCancellationRequested || _pendingNetClose is { InProgress: true })
            return false;
        var request = _pendingNetClose ??= new NetCloseRequest(context, revision, _loadVersion);
        if (!ReferenceEquals(request.Context, context))
            return false;
        bool Current() => ReferenceEquals(_pendingNetClose, request) && IsCurrent(request.Version, context.PortId) &&
            IsCurrentInput(context);

        request.InProgress = true;
        var locked = false;
        try
        {
            await context.InputGate.WaitAsync(token);
            locked = true;
            if (!Current()) return false;
            if (!await context.Registration.CloseRamIfRevisionAsync(request.Revision, token))
            {
                if (Current())
                {
                    _pendingNetClose = null;
                    _validationMessage = "Ввод изменился перед закрытием. Проверьте данные и подтвердите закрытие ещё раз.";
                }
                return false;
            }
            if (!Current()) return false;
            _operationContext = null;
            _pendingNetClose = null;
            _netDraftClosed = true;
            _netDraftInstance = Guid.NewGuid();
            CurrentUser = null;
            InvalidateNetInputView();
            return true;
        }
        catch (Exception error) when (IsOperationStateError(error))
        {
            if (Current())
                _validationMessage = "Не удалось подтвердить удаление черновика. Нажмите «Отмена», чтобы повторить закрытие.";
            return false;
        }
        finally
        {
            if (locked) context.InputGate.Release();
            request.InProgress = false;
        }
    }

    private sealed record NetCloseRequest(NetOperationContext Context, long Revision, int Version)
    {
        internal bool InProgress { get; set; }
    }

    private void InvalidateNetInputView()
    {
        _loadVersion++;
        _employeeVersion++;
        _socketVersion++;
        _inputViewRevision++;
    }
}
