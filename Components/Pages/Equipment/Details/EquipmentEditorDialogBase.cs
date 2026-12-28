using System.Text.Json;
using Clayzor.Lib.Web.Controls.Components.Form;
using Clayzor.Lib.Web.Controls.Components.Presence;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using MudBlazor;
using MudBlazor.Extensions;
using MudBlazor.Extensions.Options;

namespace Kesco.App.Web.Inventory.Components.Pages.Equipment.Details;

/// <summary>Редактор автоматически восстанавливает ввод после рендера.</summary>
public interface IEquipmentDeferredRawRestore { }

/// <summary>Общий жизненный цикл дочернего редактора с сохранением ввода до подтверждённой записи.</summary>
/// <typeparam name="TDraft">Тип пользовательского черновика.</typeparam>
public abstract partial class EquipmentEditorDialogBase<TDraft> : ComponentBase, IDisposable
{
    [Inject] private IServiceProvider SqlServices { get; set; } = null!;

    /// <summary>Отказ уже зарегистрирован в общей панели активного диалога.</summary>
    protected bool ReportedByPanel(Exception error) =>
        SqlServices.GetService(typeof(Clayzor.Lib.Web.Controls.ClayErrorService)) is Clayzor.Lib.Web.Controls.ClayErrorService panel &&
        (panel.IsCurrent(error) || error.InnerException != null && ReportedByPanel(error.InnerException));

    /// <summary>Отказ в доступе, включая обёртку DALC.</summary>
    protected static bool PermissionDenied(Exception error) =>
        error is Microsoft.Data.SqlClient.SqlException sql && Clayzor.Lib.Web.Controls.ClayErrorService.IsPermissionDenied(sql) ||
        error.InnerException != null && PermissionDenied(error.InnerException);

    private EquipmentEditorContext? _attachedContext;
    private bool _draftStateRestored;
    private string? _lastPublishedDraftState;
    private EquipmentEditorContext? _rawRestoreContext;
    private EquipmentEditorReadiness _rawRestoreReadiness;
    private string? _openingDraftState;
    private Dictionary<string, JsonElement>? _openingFields;
    private IDialogReference? _cancelChoiceDialog;
    private bool _committedBaselineUnavailable;
    private bool _acceptedWrite;
    private CommittedSubmission? _unrebasedSubmission;

    private sealed record CommittedSubmission(string Typed, SensitiveInputState? Sensitive, Func<bool>? SensitiveChanged);

    /// <summary>Блокирует поля во время записи и при подтверждённой записи без свежей версии.</summary>
    protected bool EditorInputLocked => _saving || CancelPending || _committedBaselineUnavailable;

    /// <summary>Предупреждение о сохранении выводится вне заблокированных полей.</summary>
    protected RenderFragment CommittedBaselineNotice => builder =>
    {
        if (!_committedBaselineUnavailable) return;
        builder.OpenComponent<MudAlert>(0);
        builder.AddAttribute(1, nameof(MudAlert.Severity), Severity.Warning);
        builder.AddAttribute(2, nameof(MudAlert.ChildContent), (RenderFragment)(content =>
            content.AddContent(0, "Запись сохранена, но не удалось принять сохранённую версию. Закройте и откройте редактор заново.")));
        builder.CloseComponent();
    };

    /// <summary>Команда удаления, доступная только для сохранённой записи.</summary>
    protected static ClayToolbarButtonOptions DeleteButtonOptions { get; } = new() { Text = "Удалить", Color = Color.Error, Icon = Icons.Material.Filled.Delete };

    /// <summary>Переиспользует родительскую операцию удаления и закрывает окно только после подтверждения записи.</summary>
    protected async Task DeleteSavedAsync(Func<Task<EquipmentEditorSaveResult?>> delete)
    {
        if (_saving || _saveBlocked || RawRestoreBlocked || CancelPending || !IsEditorCurrent()) return;
        _saving = true;
        try
        {
            var result = await delete();
            if (!IsEditorCurrent() || result is null) return;
            if (result.CanClose)
                Dialog.Close(DialogResult.Ok(true));
            else
            {
                _saveBlocked = !result.CanRetry;
                _error = result.Message;
            }
        }
        finally { _saving = false; }
    }

    [Inject] private IDialogService CancellationDialogs { get; set; } = null!;

    private bool HasDeferredRawRestore => this is IEquipmentDeferredRawRestore && EditorContext?.RawRestore is not null;

    /// <summary>Запись и принятие результата заблокированы до подтверждённого восстановления полей.</summary>
    protected bool RawRestoreBlocked => HasDeferredRawRestore &&
        (!ReferenceEquals(_rawRestoreContext, EditorContext) || _rawRestoreReadiness != EquipmentEditorReadiness.Ready);

    /// <summary>Показывает состояние автоматического восстановления в текущей области редактора.</summary>
    protected RenderFragment RawRestoreNotice => builder =>
    {
        if (!RawRestoreBlocked)
            return;
        var failed = ReferenceEquals(_rawRestoreContext, EditorContext) && _rawRestoreReadiness == EquipmentEditorReadiness.Failed;
        builder.OpenComponent<MudAlert>(0);
        builder.AddAttribute(1, nameof(MudAlert.Severity), failed ? Severity.Warning : Severity.Info);
        builder.AddAttribute(2, nameof(MudAlert.ChildContent), (RenderFragment)(content =>
        {
            content.AddContent(0, failed ? "Не все поля восстановлены. Сохранение заблокировано." : "Восстановление полей…");
        }));
        builder.CloseComponent();
    };

    /// <summary>Экземпляр MudDialog текущего редактора.</summary>
    [CascadingParameter]
    protected IMudDialogInstance Dialog { get; set; } = null!;

    /// <summary>Серверная команда сохранения.</summary>
    [Parameter]
    public Func<TDraft, Task<EquipmentEditorSaveResult>>? Save { get; set; }

    /// <summary>Контекст карточки и поколения, в котором открыт редактор.</summary>
    [Parameter]
    public EquipmentEditorContext? EditorContext { get; set; }

    /// <summary>Серверная проверка присутствия для сохранённой записи редактора.</summary>
    [Parameter]
    public ClayPresenceTarget? PresenceTarget { get; set; }

    private (EquipmentEditorContext Context, ClayPresenceTarget Target)? _committedPresence;

    /// <summary>Присутствие при открытии или после принятия присвоенного сервером ключа.</summary>
    protected ClayPresenceTarget? ActivePresenceTarget =>
        _committedPresence is { } accepted && ReferenceEquals(accepted.Context, EditorContext) ? accepted.Target : PresenceTarget;

    /// <summary>Отображает присутствие в актуальном редакторе.</summary>
    protected RenderFragment EditorPresence => builder =>
    {
        if (!IsEditorCurrent() || ActivePresenceTarget is not { } target)
            return;

        builder.OpenComponent<ClayPresencePanel>(0);
        builder.AddAttribute(1, nameof(ClayPresencePanel.Target), target);
        builder.CloseComponent();
    };

    /// <summary>Признак выполняющейся команды.</summary>
    protected bool _saving;

    /// <summary>Блокировка повтора при неизвестном исходе записи.</summary>
    protected bool _saveBlocked;

    /// <summary>Ошибка валидации или серверной команды.</summary>
    protected string? _error;

    /// <summary>Признак освобождения компонента для отложенных чтений.</summary>
    protected bool _disposed;

    /// <summary>Явно отменяет редактирование без бизнес-команды.</summary>
    protected void Cancel() => Dialog.Cancel();

    /// <summary>Проверяет точную область ввода перед отменой или сбросом в открытом редакторе.</summary>
    protected async Task CancelScopedAsync()
    {
        if (_saving || CancelPending || !IsEditorCurrent())
            return;
        if (_committedBaselineUnavailable)
        {
            await CloseWithoutCommittedBaselineAsync();
            return;
        }
        if (EditorContext is not { Cancellation: { } cancellation } context)
        {
            Cancel();
            return;
        }

        CancelPending = true;
        long? sensitiveLease = null;
        var resetAccepted = false;
        bool Current() => IsEditorCurrent() && ReferenceEquals(EditorContext, context);
        try
        {
            var sensitive = await ReadSensitiveInputStateAsync();
            if (SensitiveCancellationRoot.HasValue && _sensitiveModule is not null &&
                (sensitive is null || sensitive.Composing))
            {
                if (Current()) _error = "Завершите ввод секретного поля и повторите отмену.";
                return;
            }
            var visible = context.CaptureDraftState();
            var scope = await cancellation.ReadScope();
            if (!Current())
                return;
            if (visible is null || scope is null || _saveBlocked)
            {
                _error = "Не удалось проверить состояние редактора. Ввод оставлен в редакторе.";
                return;
            }

            var choice = ClayEditorCancelChoice.CloseWithoutSaving;
            if (scope.HasRaw || visible != _openingDraftState || sensitive is { Dirty: true })
            {
                var parameters = new DialogParameters<ClayEditorCancelDialog>();
                if (cancellation.IsNew && !_acceptedWrite)
                    parameters.Add(x => x.ResetText, "Отменить мои изменения и начать заново");
                var prompt = await CancellationDialogs.ShowExAsync<ClayEditorCancelDialog>("Отмена изменений", parameters,
                    new DialogOptionsEx { DragMode = MudDialogDragMode.Simple, CloseButton = true, CloseOnEscapeKey = true });
                if (!Current())
                {
                    prompt.Close(DialogResult.Cancel());
                    return;
                }
                _cancelChoiceDialog = prompt;
                var decision = await prompt.Result;
                if (!Current() || decision is not { Canceled: false, Data: ClayEditorCancelChoice selected } ||
                    selected == ClayEditorCancelChoice.Continue)
                    return;
                choice = selected;
            }

            string? replacement = null;
            if (choice == ClayEditorCancelChoice.ResetAndStay)
            {
                replacement = await cancellation.ReadFreshState();
                if (!Current())
                    return;
                if (replacement is null)
                {
                    _error = "Не удалось загрузить исходные данные для сброса. Изменения остались на форме. Продолжите редактирование или повторите загрузку.";
                    return;
                }
            }

            if (!Current())
                return;
            if (sensitive is not null && (sensitiveLease = await FreezeSensitiveInputAsync(sensitive.Revision)) is null)
            {
                if (Current()) _error = "Ввод секретного поля изменился. Повторите отмену.";
                return;
            }
            if (visible != context.CaptureDraftState() ||
                !await cancellation.Replace(scope.Revision, visible, replacement, () => CheckSensitiveLeaseAsync(sensitiveLease)))
            {
                if (Current()) _error = "Ввод или данные редактора изменились. Повторите действие.";
                return;
            }
            if (!Current())
                return;
            if (replacement is null)
            {
                Cancel();
                return;
            }

            context.RestoreDraftState(replacement);
            OnDraftStateRestored();
            SetOpeningDraftState(context.CaptureDraftState());
            _lastPublishedDraftState = _openingDraftState;
            _rawRestoreContext = context;
            _rawRestoreReadiness = EquipmentEditorReadiness.Ready;
            ScopedInputVersion++;
            resetAccepted = true;
            _releaseSensitiveAfterRender = sensitiveLease;
            _error = null;
        }
        catch (Clayzor.Lib.Entities.Inventory.EquipmentSimWriteRejectedException error)
        {
            if (Current()) _error = $"{error.Message} Изменения остались на форме.";
        }
        catch (Exception error) when (IsRawRestoreFailure(error) || error is System.Data.Common.DbException or
            UnauthorizedAccessException or TimeoutException)
        {
            if (Current()) _error = "Не удалось завершить отмену. Ввод сохранён.";
        }
        finally
        {
            cancellation.DiscardFreshState?.Invoke();
            if (!resetAccepted && sensitiveLease is { } lease)
                await ReleaseSensitiveInputAsync(lease);
            _cancelChoiceDialog = null;
            CancelPending = false;
        }
    }

    /// <summary>Отмечает незавершённый выбор или чтение при отмене.</summary>
    protected bool CancelPending { get; private set; }

    /// <summary>Заменяет DOM редактора после проверенного сброса ввода.</summary>
    protected int ScopedInputVersion { get; private set; }

    /// <inheritdoc />
    public override async Task SetParametersAsync(ParameterView parameters)
    {
        await base.SetParametersAsync(parameters);
        if (EditorContext is null)
            return;
        EditorContext.Component = this;
        var attached = !ReferenceEquals(_attachedContext, EditorContext);
        if (attached)
        {
            _attachedContext = EditorContext;
            _draftStateRestored = false;
            _lastPublishedDraftState = null;
            SetOpeningDraftState(EditorContext.CaptureDraftState());
        }
        if (!_draftStateRestored && EditorContext.DraftState is not null)
        {
            _draftStateRestored = true;
            EditorContext.RestoreDraftState(EditorContext.DraftState);
            OnDraftStateRestored();
        }
        if (attached)
            StateHasChanged();
    }

    /// <summary>Принимает завершившуюся первичную загрузку как исходное состояние редактора.</summary>
    protected async Task AcceptLoadedDraftStateAsync()
    {
        if (EditorContext is null)
            return;
        SetOpeningDraftState(EditorContext.CaptureDraftState());
        _lastPublishedDraftState = null;
        await ResetSensitiveWatchAsync();
    }

    private void SetOpeningDraftState(string? state)
    {
        _openingDraftState = state;
        _openingFields = state is null ? null : JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(state);
    }

    /// <summary>Читает исходный снимок выбранной модели дочернего редактора.</summary>
    protected T? OpeningFieldValue<T>(string field) where T : class =>
        _openingFields?.TryGetValue(field, out var original) == true ? original.Deserialize<T>() : null;

    /// <summary>Сравнивает поле с исходным снимком текущего редактора.</summary>
    protected bool IsFieldChanged<T>(string field, T current) =>
        _openingFields?.TryGetValue(field, out var original) == true &&
        !EqualityComparer<T>.Default.Equals(current, original.Deserialize<T>());

    /// <summary>Возвращает исходный текст поля для отслеживания непринятого ввода.</summary>
    protected string? OpeningFieldText(string field) =>
        _openingFields?.TryGetValue(field, out var original) == true ? original.GetString() ?? string.Empty : null;

    /// <summary>Возвращает исходное представление даты для отслеживания непринятого ввода.</summary>
    protected string? OpeningFieldDate(string field, string? format) =>
        _openingFields?.TryGetValue(field, out var original) == true
            ? original.Deserialize<DateTime?>()?.ToString(format) ?? string.Empty
            : null;

    /// <summary>Возвращает исходное представление времени для отслеживания непринятого ввода.</summary>
    protected string? OpeningFieldTime(string field, string format) =>
        _openingFields?.TryGetValue(field, out var original) == true
            ? (original.Deserialize<TimeSpan?>() is { } time ? DateTime.Today.Add(time).ToString(format) : string.Empty)
            : null;

    /// <inheritdoc />
    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        await UpdateSensitiveWatchAsync();
        if (_disposed || EditorContext is null)
            return;
        var context = EditorContext;
        if (HasDeferredRawRestore && !ReferenceEquals(_rawRestoreContext, context))
        {
            await RestoreRawAsync();
            if (ReferenceEquals(EditorContext, context) && _rawRestoreReadiness == EquipmentEditorReadiness.Failed)
                await RestoreRawAsync();
        }
        if (_disposed || !ReferenceEquals(EditorContext, context) || !context.IsCurrent)
            return;
        var state = EditorContext.CaptureDraftState();
        if (state is null || state == _lastPublishedDraftState)
            return;
        _lastPublishedDraftState = state;
        try
        {
            await EditorContext.PublishDraftStateAsync(state);
        }
        catch (Exception ex) when (ex is InvalidOperationException or OperationCanceledException or
            Microsoft.JSInterop.JSException or Microsoft.JSInterop.JSDisconnectedException)
        {
            if (!_disposed)
                _error = "Не удалось сохранить черновик редактора. Измените поле для повтора перед подтверждением записи.";
        }
    }

    private async Task RestoreRawAsync()
    {
        if (!HasDeferredRawRestore || EditorContext is not { } context || !IsEditorCurrent() ||
            (ReferenceEquals(_rawRestoreContext, context) && _rawRestoreReadiness != EquipmentEditorReadiness.Failed))
            return;

        _rawRestoreContext = context;
        _rawRestoreReadiness = EquipmentEditorReadiness.Pending;
        bool Current() => IsEditorCurrent() && ReferenceEquals(EditorContext, context);
        try
        {
            await context.ReportReadinessAsync(EquipmentEditorReadiness.Pending);
            if (!Current())
                return;
            await context.ApplyRawAsync();
            if (!Current())
                return;
            await context.ReportReadinessAsync(EquipmentEditorReadiness.Ready);
            if (Current())
                _rawRestoreReadiness = EquipmentEditorReadiness.Ready;
        }
        catch (Exception ex) when (IsRawRestoreFailure(ex))
        {
            if (!Current())
                return;
            _rawRestoreReadiness = EquipmentEditorReadiness.Failed;
            try { await context.ReportReadinessAsync(EquipmentEditorReadiness.Failed); }
            catch (Exception failure) when (IsRawRestoreFailure(failure)) { }
        }
        finally
        {
            if (Current())
                StateHasChanged();
        }
    }

    private static bool IsRawRestoreFailure(Exception error) =>
        error is InvalidOperationException or OperationCanceledException or JSException or JSDisconnectedException;

    /// <summary>Вызывается после typed restore до начала обязательных чтений.</summary>
    protected virtual void OnDraftStateRestored()
    {
    }

    /// <summary>Проверяет, что отложенное завершение относится к живому редактору.</summary>
    protected bool IsEditorCurrent() => !_disposed && (EditorContext?.IsCurrent ?? true);

    /// <inheritdoc />
    public void Dispose()
    {
        _disposed = true;
        _unrebasedSubmission = null;
        _cancelChoiceDialog?.Close(DialogResult.Cancel());
        _ = ResetSensitiveWatchAsync();
    }

    private async Task CloseWithoutCommittedBaselineAsync()
    {
        if (_unrebasedSubmission is not { } sent || EditorContext is not { } context)
            return;
        bool Current() => IsEditorCurrent() && ReferenceEquals(EditorContext, context) &&
            ReferenceEquals(_unrebasedSubmission, sent);
        CancelPending = true;
        try
        {
            var changed = context.CaptureDraftState() != sent.Typed || sent.SensitiveChanged?.Invoke() == true;
            if (!changed)
            {
                try
                {
                    if (sent.Sensitive is { } original)
                    {
                        var current = await ReadSensitiveInputStateAsync();
                        changed = current is null || current.Revision != original.Revision || current.Composing;
                    }
                    if (!changed && context.Cancellation is { } cancellation)
                    {
                        var scope = await cancellation.ReadScope();
                        changed = scope is null || scope.HasRaw;
                    }
                }
                catch (Exception error) when (IsRawRestoreFailure(error)) { changed = true; }
            }
            if (!Current()) return;

            if (changed || context.CaptureDraftState() != sent.Typed || sent.SensitiveChanged?.Invoke() == true)
            {
                var parameters = new DialogParameters<ClayEditorCancelDialog>
                {
                    { x => x.Message, "Первая запись сохранена. Более поздние изменения не отправлены. Закрыть редактор без этих изменений?" },
                    { x => x.ContinueText, "Оставить окно открытым" },
                    { x => x.AllowReset, false },
                };
                var prompt = await CancellationDialogs.ShowExAsync<ClayEditorCancelDialog>(
                    "Несохранённые изменения", parameters, new DialogOptionsEx { DragMode = MudDialogDragMode.Simple });
                if (!Current())
                {
                    prompt.Close(DialogResult.Cancel());
                    return;
                }
                _cancelChoiceDialog = prompt;
                if (await prompt.Result is not { Canceled: false, Data: ClayEditorCancelChoice.CloseWithoutSaving } || !Current())
                    return;
            }
            Cancel();
        }
        finally
        {
            _cancelChoiceDialog = null;
            CancelPending = false;
        }
    }

    /// <summary>Сравнивает секреты текущего ввода с отправленными, исключительно в памяти редактора.</summary>
    protected virtual Func<bool>? TrackUnsubmittedSensitiveInput(TDraft draft) => null;

    /// <summary>Сохраняет ввод и закрывает диалог либо подтверждает новое состояние для редактирования.</summary>
    protected async Task ApplyAsync(TDraft draft, Func<string?> validate, bool closeAfterSave = true)
    {
        if (_saving || _saveBlocked || _disposed || RawRestoreBlocked || CancelPending)
            return;
        _error = validate();
        if (_error is not null)
            return;
        if (Save is null)
        {
            if (closeAfterSave) Dialog.Close(DialogResult.Ok(draft));
            return;
        }
        _saving = true;
        try
        {
            var context = EditorContext;
            context?.EnsureCurrent();
            var submitted = closeAfterSave ? null : context?.CaptureDraftState();
            var sensitiveChanged = closeAfterSave ? null : TrackUnsubmittedSensitiveInput(draft);
            var sensitive = closeAfterSave ? null : await ReadSensitiveInputStateAsync();
            if (!IsEditorCurrent() || !ReferenceEquals(context, EditorContext))
                return;
            if (!closeAfterSave && (context?.Cancellation is null || submitted is null ||
                context.CaptureDraftState() != submitted || sensitiveChanged?.Invoke() == true || sensitive is { Composing: true }))
            {
                _error = "Не удалось подтвердить исходное состояние редактора. Запись не отправлена.";
                return;
            }

            var result = await Save(draft);
            if (result.CanClose)
            {
                if (closeAfterSave)
                    Dialog.Close(DialogResult.Ok(draft));
                else
                {
                    _acceptedWrite = true;
                    // Даже при отказе повторного чтения запись уже совершена; её нельзя посылать снова.
                    _saveBlocked = true;
                    var sent = _unrebasedSubmission = new CommittedSubmission(submitted!, sensitive, sensitiveChanged);
                    var accepted = await AcceptCommittedBaselineAsync(context!, sent);
                    _committedBaselineUnavailable = _saveBlocked = !accepted;
                    if (accepted)
                        _unrebasedSubmission = null;
                }
                return;
            }
            _saveBlocked = !result.CanRetry;
            _error = result.Message;
        }
        catch (InvalidOperationException ex)
        {
            _error = ex.Message;
        }
        finally
        {
            _saving = false;
        }
    }

    private async Task<bool> AcceptCommittedBaselineAsync(EquipmentEditorContext context, CommittedSubmission sent)
    {
        if (context.Cancellation is not { } cancellation)
            return false;
        bool SameEditorSnapshot() => IsEditorCurrent() && ReferenceEquals(EditorContext, context) &&
            context.CaptureDraftState() == sent.Typed;
        bool Current() => SameEditorSnapshot() && sent.SensitiveChanged?.Invoke() != true;
        long? lease = null;
        var accepted = false;
        try
        {
            if (!Current()) return false;
            var fresh = await cancellation.ReadFreshState();
            if (fresh is null || !Current()) return false;

            var scope = await cancellation.ReadScope();
            if (scope is null || scope.HasRaw || !Current()) return false;
            if (sent.Sensitive is { } original)
            {
                var current = await ReadSensitiveInputStateAsync();
                if (current is null || current.Revision != original.Revision || current.Composing ||
                    (lease = await FreezeSensitiveInputAsync(current.Revision)) is null)
                    return false;
            }
            if (!Current() || !await cancellation.Replace(scope.Revision, sent.Typed, fresh,
                    () => sent.SensitiveChanged?.Invoke() == true ? Task.FromResult(false) : CheckSensitiveLeaseAsync(lease)) ||
                !SameEditorSnapshot())
                return false;

            context.RestoreDraftState(fresh);
            OnDraftStateRestored();
            if (context.ResolveCommittedPresence?.Invoke() is { } target && target.Key != ActivePresenceTarget?.Key)
                _committedPresence = (context, target);
            SetOpeningDraftState(context.CaptureDraftState());
            _lastPublishedDraftState = _openingDraftState;
            ScopedInputVersion++;
            _releaseSensitiveAfterRender = lease;
            accepted = true;
            return true;
        }
        catch (Exception error) when (IsRawRestoreFailure(error) || error is System.Data.Common.DbException or
            UnauthorizedAccessException or TimeoutException or JsonException)
        {
            return false;
        }
        finally
        {
            cancellation.DiscardFreshState?.Invoke();
            if (!accepted && lease is { } held) await ReleaseSensitiveInputAsync(held);
        }
    }
}
