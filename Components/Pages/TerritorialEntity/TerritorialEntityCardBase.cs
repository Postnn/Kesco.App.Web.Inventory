using System.Globalization;
using System.Text.Json;
using Clayzor.Lib.DALC;
using Clayzor.Lib.Entities.Inventory;
using Clayzor.Lib.Entities.TerritorialEntity;
using Clayzor.Lib.Web.Controls.Components;
using Clayzor.Lib.Web.Controls.Components.Form;
using Clayzor.Lib.Web.Controls.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Routing;
using Microsoft.Data.SqlClient;
using Microsoft.JSInterop;
using MudBlazor;
using MudBlazor.Extensions;
using MudBlazor.Extensions.Options;

namespace Kesco.App.Web.Inventory.Components.Pages.TerritorialEntity;

/// <summary>Общие команды и lifecycle двух карточек справочника.</summary>
public abstract class TerritorialEntityCardBase<TState> : ComponentBase, IAsyncDisposable where TState : class
{
    private const string DraftScope = "main";
    private readonly string _draftOwner = Guid.NewGuid().ToString("N");
    private readonly CancellationTokenSource _lifetime = new();

    /// <summary>Настройки каркаса с уникальным CSS-корнем draft-регистрации.</summary>
    protected ClayEntityFormOptions FormOptions { get; } = new() { MaxWidth = "100%" };

    /// <summary>CSS-селектор корня этой карточки и её draft-области.</summary>
    protected string DraftRootSelector => $".{DraftRootClass}";

    /// <summary>Уникальный CSS-класс корня карточки.</summary>
    protected string DraftRootClass => FormOptions.Class!;

    /// <summary>Назначает уникальный CSS-корень для изоляции draft-ввода.</summary>
    protected TerritorialEntityCardBase() => FormOptions.Class = $"territory-draft-{_draftOwner}";
    private CancellationTokenSource? _routeLoad;
    private readonly Dictionary<string, Task> _pendingDraftWork = new(StringComparer.Ordinal);
    private ClayDraftRegistration? _registration;
    private string? _registrationKey;
    private Guid _ramEditorInstance = Guid.NewGuid();
    private bool _ramClosePending;
    private long _ramCloseRevision;
    private TState? _draftOriginal;
    private DraftRowVersion? _freshVersion;
    private DraftRowVersion? _originalVersion;
    private bool _storageRetryRequired;
    private bool _initialStorageFailed;
    private bool _baselineConflict;
    private bool _readOnlyDraft;
    private bool _restoreRaw;
    private bool _restoreIncomplete;
    private bool _applyingRaw;
    private bool _disposed;
    private bool _loadPending;
    private string? _approvedNavigationTarget;
    private string? _routeKey;
    private (int Generation, string ResultMessage, Func<Task>? OnRefreshed)? _pendingParentRefresh;

    /// <summary>Подтверждённая запись ожидает только обновления родительского списка.</summary>
    protected bool HasPendingParentRefresh => _pendingParentRefresh is { } pending && pending.Generation == EditorGeneration;

    [Inject] protected DbManager Db { get; set; } = null!;
    [Inject] protected NavigationManager Navigation { get; set; } = null!;
    [Inject] protected IJSRuntime JS { get; set; } = null!;
    [Inject] protected IDialogService Dialogs { get; set; } = null!;
    [Inject] protected AuthenticationStateProvider Authentication { get; set; } = null!;
    [Inject] protected ClayDraftService DraftStore { get; set; } = null!;

    protected Employee? CurrentUser { get; private set; }
    protected TerritorialEntityAccess Access { get; private set; } = new();
    protected TState? Clean { get; private set; }
    /// <summary>Принятая исходная версия черновика для сравнения с текущим вводом.</summary>
    protected TState? AcceptedDraftBaseline => _draftOriginal;
    protected TState? Draft { get; private set; }
    protected bool Dirty => Draft is not null && !StatesEqual(Draft,
        SupportsEditorCancellation ? _draftOriginal : Clean);
    protected bool Busy { get; private set; }
    protected bool Loading { get; private set; } = true;
    protected bool StorageBlocked { get; private set; }
    protected bool ConfirmedCleanupPending => false;
    /// <summary>Сверка версий и восстановление ввода без повторной записи.</summary>
    protected bool NeedsEditorRecovery => _baselineConflict || _restoreIncomplete || _storageRetryRequired;
    /// <summary>Команда для версий, требующих явного решения.</summary>
    protected ClayToolbarButtonOptions RecoveryCommand => new()
    {
        Text = _baselineConflict ? "Сверить изменения" : "Повторить восстановление",
        Title = "Сверить данные или восстановить непринятый ввод", Icon = Icons.Material.Filled.Refresh
    };

    protected bool CanRefresh => !Busy && !Loading && !_ramClosePending && (!StorageBlocked || _restoreIncomplete ||
        _storageRetryRequired || _baselineConflict && Editable && Clean is not null && MergeFields.Count > 0);
    protected bool DraftInputSuppressed => Loading || Busy || ConfirmedCleanupPending || _initialStorageFailed || _ramClosePending;
    protected bool CanCommit => !Loading && !Busy && !_ramClosePending && CanRegisterDraft && !_restoreRaw && !_restoreIncomplete && !_applyingRaw && !StorageBlocked && _registration is not null;
    protected string? Message { get; set; }
    protected IReadOnlyList<string> Validation { get; set; } = [];
    protected CancellationToken Lifetime => _lifetime.Token;

    /// <summary>Действующая регистрация карточки после загрузки и проверки владельца.</summary>
    protected ClayDraftRegistration? EditorDraftRegistration => _registration;
    protected abstract string FormKey { get; }
    protected abstract string EntityKey { get; }
    protected abstract string RouteKey { get; }
    protected abstract bool Editable { get; }
    protected virtual bool CanRegisterDraft => Editable;
    protected virtual bool CanReadMissingDraft => false;

    /// <summary>Использовать защищённый RAM-черновик текущего экземпляра редактора.</summary>
    protected virtual bool UsesRamDraft => false;

    /// <summary>Редактор предоставляет свежее чтение для безопасных команд отмены и обновления.</summary>
    protected virtual bool SupportsEditorCancellation => false;

    /// <summary>Объект в сообщениях об отказе перечитать исходную запись.</summary>
    protected virtual string FreshEditorObject => "актуальную территорию";

    /// <summary>Дополнительный живой ввод редактора, ожидающий явной отмены.</summary>
    protected virtual bool HasEditorTransientChanges => false;

    /// <summary>Поколение полей редактора, меняющееся при принятии нового снимка или отказе от ввода.</summary>
    protected int EditorGeneration { get; private set; }

    /// <summary>Данные и метаданные, полученные без изменения отображаемого состояния.</summary>
    protected sealed record FreshEditorState(TState Data, TerritorialEntityAccess Access, DraftRowVersion? Version,
        Action? ApplyMetadata = null);

    /// <summary>Читает карточку и её зависимости во временный контейнер.</summary>
    protected virtual Task<FreshEditorState?> ReadFreshEditorAsync(Employee actor, CancellationToken token) =>
        Task.FromResult<FreshEditorState?>(null);
    protected virtual IReadOnlyList<DraftMergeField> MergeFields => [];
    protected virtual DraftRowVersion? ReadDraftRowVersion() => null;

    protected sealed record DraftRowVersion(string Key, int ChangedBy, string? ChangedByName, DateTime ChangedAt);

    protected sealed record CompareRead(TState? Target, TState? Source = null, bool ChangedKey = false);

    protected virtual Task<CompareRead> ReadForComparisonAsync(TState proposed, Employee actor, CancellationToken token) =>
        Task.FromResult(new CompareRead(null));

    /// <summary>Меняет маршрут после подтверждённой и завершённой записи.</summary>
    protected void NavigateAfterConfirmedWrite(string uri)
    {
        const string parentMarker = "_clayParentRefresh";
        var currentQuery = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(new Uri(Navigation.Uri).Query);
        if (currentQuery.TryGetValue(parentMarker, out var registration) &&
            !Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(Navigation.ToAbsoluteUri(uri).Query).ContainsKey(parentMarker))
            uri = Microsoft.AspNetCore.WebUtilities.QueryHelpers.AddQueryString(uri, parentMarker, registration.ToString());
        _approvedNavigationTarget = Navigation.ToAbsoluteUri(uri).AbsoluteUri;
        Navigation.NavigateTo(uri, replace: true);
    }

    protected virtual bool SameComparisonValues(TState actual, TState proposed) => StatesEqual(actual, proposed);

    /// <summary>Возвращает часть снимка, относящуюся к бизнес-команде.</summary>
    protected virtual TState ForBusinessIntent(TState state) => state;

    /// <summary>Сравнивает содержимое карточки после восстановления черновика.</summary>
    protected virtual bool StatesEqual(TState? left, TState? right) => EqualityComparer<TState>.Default.Equals(left, right);

    /// <summary>Загружает разрешения карточки после подтверждения сотрудника.</summary>
    protected virtual async Task LoadAccessAsync(Employee user, CancellationToken routeToken)
    {
        var access = await TerritorialEntityData.ReadAccessAsync(Db, user, routeToken);
        routeToken.ThrowIfCancellationRequested();
        Access = access;
    }

    /// <summary>Определяет ожидаемый доменный отказ без повтора.</summary>
    protected virtual bool IsDomainRejection(Exception exception) => exception is TerritorialEntityRuleException;

    protected abstract Task<TState?> LoadCardAsync(CancellationToken routeToken);

    protected static ClayToolbarButtonOptions OkButton { get; } = new() { Text = "ОК", Icon = Icons.Material.Filled.Check, Color = Color.Primary, Variant = Variant.Filled };
    protected static ClayToolbarButtonOptions ApplyButton { get; } = new() { Text = "Применить", Icon = Icons.Material.Filled.Save };
    protected static ClayToolbarButtonOptions ReloadButton { get; } = new() { Text = "Обновить", Icon = Icons.Material.Filled.Refresh };
    protected static ClayToolbarButtonOptions CancelButton { get; } = new() { Text = "Отмена", Icon = Icons.Material.Filled.Close };
    protected static ClayToolbarButtonOptions DeleteButton { get; } = new() { Text = "Удалить", Icon = Icons.Material.Filled.Delete };

    /// <inheritdoc />
    protected override void OnParametersSet()
    {
        if (string.Equals(_routeKey, RouteKey, StringComparison.Ordinal)) return;
        _routeKey = RouteKey;
        EditorGeneration++;
        _pendingParentRefresh = null;
        _ramEditorInstance = Guid.NewGuid();
        _ramClosePending = false;
        _ramCloseRevision = 0;
        _routeLoad?.Cancel();
        _routeLoad?.Dispose();
        _routeLoad = CancellationTokenSource.CreateLinkedTokenSource(Lifetime);
        FormOptions.Class = $"territory-draft-{_draftOwner}-{Guid.NewGuid():N}";
        _loadPending = Loading = true;
        _restoreRaw = _restoreIncomplete = _applyingRaw = StorageBlocked = false;
        _storageRetryRequired = _initialStorageFailed = _baselineConflict = _readOnlyDraft = false;
        CurrentUser = null;
        Access = new();
        _draftOriginal = Clean = Draft = null;
        _originalVersion = _freshVersion = null;
        Message = null;
        Validation = [];
    }

    /// <inheritdoc />
    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (_loadPending && _routeLoad is { } load)
        {
            _loadPending = false;
            var token = load.Token;
            await ReleaseDraftAsync();
            if (!token.IsCancellationRequested) await LoadAsync(token);
            return;
        }
        if (!_restoreRaw || _registration is null) return;
        _restoreRaw = false;
        await RestoreRawAsync(pendingOnly: false);
    }

    private Task RetryRawAsync() => RestoreRawAsync(pendingOnly: true);

    private async Task RestoreRawAsync(bool pendingOnly)
    {
        if (_applyingRaw || _registration is not { } registration || _routeLoad is not { } route) return;
        var token = route.Token;
        var generation = EditorGeneration;
        var employeeId = CurrentUser?.Id;
        var local = Draft;
        bool Current() => IsCurrentEditor(registration, generation, token) && CurrentUser?.Id == employeeId;
        _applyingRaw = _restoreIncomplete = true;
        try
        {
            if (pendingOnly)
            {
                var actor = await Employee.GetCurrentWithRolesAsync(Db, await ReadPrincipalAsync(), token);
                if (!Current()) return;
                if (actor is null || actor.Id != employeeId)
                {
                    if (!StorageBlocked) Message = "Не удалось подтвердить сотрудника для восстановления. Ввод сохранён.";
                    return;
                }
                if (!ReferenceEquals(local, Draft))
                {
                    if (!StorageBlocked) Message = "Ввод изменился. Повторите восстановление ввода.";
                    return;
                }
            }

            var result = pendingOnly
                ? await registration.ApplyPendingRawAsync(DraftScope, token)
                : await registration.ApplyRawWithResultAsync(DraftScope, token);
            if (!Current()) return;
            var readiness = await registration.GetRestoreReadinessAsync(token);
            if (!Current()) return;

            _restoreIncomplete = result.Pending.Count != 0 || !MainRawReady(readiness);
            if (!StorageBlocked) Message = _restoreIncomplete ? "Часть ввода ожидает восстановления. Повторите восстановление ввода." : null;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception e) when (e is JSException or InvalidOperationException or SqlException or UnauthorizedAccessException)
        {
            if (Current() && !StorageBlocked)
                Message = "Не удалось восстановить ввод. Повторите восстановление ввода.";
        }
        finally
        {
            if (Current())
            {
                _applyingRaw = false;
                StateHasChanged();
            }
        }
    }

    private static bool MainRawReady(ClayDraftRestoreReadiness readiness) =>
        !readiness.PendingScopes.Contains(DraftScope) && !readiness.FailedScopes.Contains(DraftScope);

    protected async Task UpdateDraftAsync(TState value)
    {
        if (DraftInputSuppressed || !Editable) return;
        Draft = value;
        if (_registration is not { } registration) return;
        try { await PersistAsync(); }
        catch (Exception exception) when (exception is JSException or InvalidOperationException)
        {
            if (!ReferenceEquals(registration, _registration) || Loading) return;
            _storageRetryRequired = StorageBlocked = true;
            Message = "Черновик не удалось сохранить в браузере. Введённые данные остаются на форме.";
        }
    }

    protected async Task RefreshAsync()
    {
        if (!CanRefresh || _routeLoad is not { } load) return;
        var token = load.Token;
        if (_storageRetryRequired)
        {
            _storageRetryRequired = _initialStorageFailed = false;
            StorageBlocked = false;
            await RegisterDraftAsync(token);
            return;
        }
        if (_restoreIncomplete) { await RetryRawAsync(); return; }
        if (SupportsEditorCancellation && _registration is not null)
        {
            await RefreshEditorAsync(token);
            return;
        }
        if (_baselineConflict)
        {
            await ResolveFieldConflictsAsync(token);
            return;
        }
        if (StorageBlocked) return;
        if (Dirty && !await ConfirmAsync("Обновление", "Отменить несохранённые изменения и загрузить запись повторно?")) return;
        if (token.IsCancellationRequested || Loading) return;
        if (_registration is not null)
        {
            await _registration.DiscardAsync(Lifetime);
            if (token.IsCancellationRequested) return;
            await ReleaseDraftAsync();
        }
        if (!token.IsCancellationRequested) await LoadAsync(token);
    }

    protected async Task CancelAsync()
    {
        if (Busy) return;
        if (_ramClosePending)
        {
            await CloseAsync();
            return;
        }
        if (SupportsEditorCancellation)
        {
            await CancelEditorAsync();
            return;
        }
        var token = _routeLoad?.Token ?? Lifetime;
        var generation = EditorGeneration;
        var ramRegistration = UsesRamDraft ? _registration : null;
        ClayDraftEditorScopeState? ramScope = null;
        if (ramRegistration is not null)
        {
            try { ramScope = await ramRegistration.ReadEditorScopeAsync(DraftScope, token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            catch (Exception error) when (error is JSException or InvalidOperationException)
            {
                Message = "Не удалось проверить состояние ввода. Форма осталась открытой.";
                return;
            }
            if (!IsCurrentEditor(ramRegistration, generation, token) || ramScope is null) return;
        }
        if (ConfirmedCleanupPending &&
            !await ConfirmAsync("Закрытие формы", "База подтвердила операцию. Закрыть форму?")) return;
        if ((Dirty || ramScope?.HasRaw == true || _restoreRaw || _restoreIncomplete || _applyingRaw) &&
            !await ConfirmAsync("Закрытие формы", "Закрыть форму без сохранения изменений?")) return;
        if (token.IsCancellationRequested) return;
        if (ramRegistration is not null && ramScope is not null)
        {
            if (IsCurrentEditor(ramRegistration, generation, token) &&
                await TryCloseRamDraftAsync(ramRegistration, ramScope.Revision, token))
                await CloseAsync();
            return;
        }
        if (!Loading && _registration is { } registration && !StorageBlocked)
        {
            Busy = true;
            try
            {
                await registration.DiscardAsync(Lifetime);
                if (token.IsCancellationRequested) return;
                await ReleaseDraftAsync();
                if (token.IsCancellationRequested) return;
                await LoadAsync(token);
            }
            catch (Exception e) when (e is JSException or InvalidOperationException)
            {
                if (!token.IsCancellationRequested)
                {
                    StorageBlocked = true;
                    Message = "Не удалось завершить отмену. Ввод сохранён.";
                }
                return;
            }
            finally { Busy = false; }
        }
        if (!token.IsCancellationRequested) await CloseAsync();
    }

    private async Task CancelEditorAsync()
    {
        if (Loading || _routeLoad is not { } route) return;
        var token = route.Token;
        var registration = _registration;
        var currentGeneration = EditorGeneration;
        if (registration is null)
        {
            if (!Dirty && !Loading) await CloseAsync();
            else Message = "Хранилище черновика недоступно. Ввод сохранён на форме.";
            return;
        }

        Busy = true;
        try
        {
            var scope = await registration.ReadEditorScopeAsync(DraftScope, token);
            if (!IsCurrentEditor(registration, currentGeneration, token)) return;
            if (!Dirty && !HasEditorTransientChanges && !scope.HasRaw && !_restoreRaw && !_restoreIncomplete && !_applyingRaw)
            {
                await CloseAsync();
                return;
            }

            var dialog = await Dialogs.ShowExAsync<ClayEditorCancelDialog>("Отмена изменений",
                new DialogParameters(), new DialogOptionsEx
                {
                    DragMode = MudDialogDragMode.Simple, CloseOnEscapeKey = true, CloseButton = true,
                });
            var result = await dialog.Result;
            if (!IsCurrentEditor(registration, currentGeneration, token) ||
                result is not { Canceled: false, Data: ClayEditorCancelChoice choice } ||
                choice == ClayEditorCancelChoice.Continue) return;

            if (choice == ClayEditorCancelChoice.ResetAndStay)
            {
                var fresh = await ReadEditorForTransitionAsync(token);
                if (!IsCurrentEditor(registration, currentGeneration, token)) return;
                if (fresh is null)
                {
                    Message = $"Не удалось прочитать {FreshEditorObject}. Ввод сохранён.";
                    return;
                }
                await AcceptFreshEditorAsync(registration, currentGeneration, scope.Revision, fresh, token);
                return;
            }

            if (UsesRamDraft)
            {
                if (!await TryCloseRamDraftAsync(registration, scope.Revision, token)) return;
            }
            else
            {
                if (!await registration.ReplaceEditorScopeAsync(DraftScope, scope.Revision, null, token))
                {
                    if (!token.IsCancellationRequested) Message = "Ввод изменился. Подтвердите отмену ещё раз.";
                    return;
                }
                if (!IsCurrentEditor(registration, currentGeneration, token)) return;
            }
            EditorGeneration++;
            Draft = Clean = _draftOriginal = null;
            Validation = [];
            _restoreRaw = _restoreIncomplete = _applyingRaw = false;
            Message = "Ввод отменён. Если вкладка осталась открытой, закройте её или обновите страницу.";
            await CloseAsync();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception e) when (e is JSException or SqlException or InvalidOperationException)
        {
            if (!token.IsCancellationRequested) Message = "Не удалось завершить отмену. Ввод сохранён на форме.";
        }
        finally { Busy = false; }
    }

    private async Task RefreshEditorAsync(CancellationToken token)
    {
        if (_registration is not { } registration) return;
        var generation = EditorGeneration;
        var showMerge = false;
        Busy = true;
        try
        {
            var scope = await registration.ReadEditorScopeAsync(DraftScope, token);
            if (!IsCurrentEditor(registration, generation, token)) return;

            var fresh = await ReadEditorForTransitionAsync(token);
            if (!IsCurrentEditor(registration, generation, token)) return;
            if (fresh is null)
            {
                Message = $"Не удалось прочитать {FreshEditorObject}. Черновик сохранён.";
                return;
            }
            if (!Dirty && !scope.HasRaw && !_baselineConflict && !_restoreIncomplete)
            {
                await AcceptFreshEditorAsync(registration, generation, scope.Revision, fresh, token);
                return;
            }

            var latest = await registration.ReadEditorScopeAsync(DraftScope, token);
            if (!IsCurrentEditor(registration, generation, token)) return;
            if (latest.Revision != scope.Revision)
            {
                Message = "Ввод изменился во время обновления. Повторите чтение для сверки.";
                return;
            }
            Clean = fresh.Data;
            _freshVersion = fresh.Version;
            ApplyFreshMetadata(fresh);
            _baselineConflict = !StatesEqual(_draftOriginal, Clean) || _originalVersion != _freshVersion;
            _readOnlyDraft = !CanRegisterDraft;
            StorageBlocked = _readOnlyDraft || _baselineConflict || _restoreIncomplete;
            Message = _baselineConflict ? "Карточка изменилась. Проверьте различия с локальным вводом."
                : "Данные перечитаны. Ваш ввод сохранён.";
            showMerge = _baselineConflict && Editable && MergeFields.Count > 0 && !_restoreIncomplete;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception e) when (e is JSException or SqlException or InvalidOperationException)
        {
            if (!token.IsCancellationRequested) Message = "Не удалось обновить данные для сверки. Черновик сохранён.";
        }
        finally { Busy = false; }
        if (showMerge && IsCurrentEditor(registration, generation, token))
            await ResolveFieldConflictsAsync(token);
    }

    private bool IsCurrentEditor(ClayDraftRegistration registration, int generation, CancellationToken token) =>
        !_disposed && !token.IsCancellationRequested && generation == EditorGeneration &&
        ReferenceEquals(_registration, registration);

    private async Task<FreshEditorState?> ReadEditorForTransitionAsync(CancellationToken token)
    {
        var actor = await Employee.GetCurrentWithRolesAsync(Db, await ReadPrincipalAsync(), token);
        if (actor is null || actor.Id != CurrentUser?.Id) return null;
        return await ReadFreshEditorAsync(actor, token);
    }

    private void ApplyFreshMetadata(FreshEditorState fresh)
    {
        Access = fresh.Access;
        fresh.ApplyMetadata?.Invoke();
    }

    private async Task AcceptFreshEditorAsync(ClayDraftRegistration registration, int generation, long revision,
        FreshEditorState fresh, CancellationToken token)
    {
        var snapshot = JsonSerializer.Serialize(new DraftSnapshot(fresh.Data, fresh.Data, fresh.Version));
        if (!await registration.ReplaceEditorScopeAsync(DraftScope, revision, snapshot, token))
        {
            if (!token.IsCancellationRequested) Message = "Ввод изменился. Повторите команду.";
            return;
        }
        if (!IsCurrentEditor(registration, generation, token)) return;
        EditorGeneration++;
        Draft = Clean = _draftOriginal = fresh.Data;
        _originalVersion = _freshVersion = fresh.Version;
        ApplyFreshMetadata(fresh);
        _restoreRaw = _restoreIncomplete = _applyingRaw = _baselineConflict = false;
        _readOnlyDraft = StorageBlocked = !CanRegisterDraft;
        Validation = [];
        Message = Editable ? null : "Данные обновлены. Карточка открыта для просмотра.";
    }

    protected async Task BeforeNavigationAsync(LocationChangingContext context)
    {
        var approved = string.Equals(_approvedNavigationTarget,
            Navigation.ToAbsoluteUri(context.TargetLocation).AbsoluteUri, StringComparison.Ordinal);
        _approvedNavigationTarget = null;
        if (UsesRamDraft && _registration is { } registration)
        {
            using var request = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken, Lifetime);
            if ((Busy && !approved) || !await TryCloseRamForExitAsync(registration, request.Token, confirmDirty: !approved))
                context.PreventNavigation();
            return;
        }

        if (approved) return;
        if (Busy)
        {
            context.PreventNavigation();
            return;
        }
        if (!Dirty) return;
        context.PreventNavigation();
        if (!await ConfirmAsync("Закрытие формы", "Покинуть форму с несохранёнными изменениями?")) return;
        _approvedNavigationTarget = Navigation.ToAbsoluteUri(context.TargetLocation).AbsoluteUri;
        Navigation.NavigateTo(context.TargetLocation);
    }

    /// <summary>Закрывает окно после подтверждённого удаления временного черновика.</summary>
    protected async Task CloseAsync()
    {
        if (UsesRamDraft && _registration is { } registration &&
            !await TryCloseRamForExitAsync(registration, _routeLoad?.Token ?? Lifetime, confirmDirty: false))
            return;

        await JS.InvokeVoidAsync("clayModelEquipmentForm.close", Lifetime);
    }

    private async Task<bool> TryCloseRamForExitAsync(ClayDraftRegistration registration, CancellationToken token, bool confirmDirty)
    {
        if (_ramClosePending)
            return await TryCloseRamDraftAsync(registration, _ramCloseRevision, token);

        var generation = EditorGeneration;
        try
        {
            var scope = await registration.ReadEditorScopeAsync(DraftScope, token);
            if (!IsCurrentEditor(registration, generation, token)) return false;
            if (Dirty || HasEditorTransientChanges || scope.HasRaw || _restoreRaw || _restoreIncomplete || _applyingRaw)
            {
                if (!confirmDirty)
                {
                    Message = "Форма осталась открытой. Новый ввод сохранён.";
                    return false;
                }
                if (!await ConfirmAsync("Закрытие формы", "Покинуть форму с несохранёнными изменениями?"))
                    return false;
            }
            return IsCurrentEditor(registration, generation, token) &&
                await TryCloseRamDraftAsync(registration, scope.Revision, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return false; }
        catch (Exception e) when (e is JSException or InvalidOperationException)
        {
            if (!token.IsCancellationRequested)
                Message = "Не удалось проверить состояние ввода. Форма осталась открытой.";
            return false;
        }
    }

    private async Task<bool> TryCloseRamDraftAsync(ClayDraftRegistration registration, long revision, CancellationToken token)
    {
        _ramClosePending = true;
        _ramCloseRevision = revision;
        try
        {
            if (!await registration.CloseRamIfRevisionAsync(revision, token))
            {
                _ramClosePending = false;
                _ramCloseRevision = 0;
                Message = "Ввод изменился. Повторите закрытие после проверки.";
                return false;
            }
            if (!ReferenceEquals(_registration, registration)) return false;

            _registration = null;
            _registrationKey = null;
            _ramEditorInstance = Guid.NewGuid();
            _ramClosePending = false;
            _ramCloseRevision = 0;
            return !token.IsCancellationRequested;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return false; }
        catch (Exception e) when (e is JSException or InvalidOperationException)
        {
            Message = "Не удалось удалить временные данные. Повторите закрытие.";
            return false;
        }
    }

    /// <summary>Различает подтверждение родителя, отказ и отсутствие вызывающего окна.</summary>
    protected async Task<bool?> RefreshOpenerAsync()
    {
        var generation = EditorGeneration;
        bool? refreshed;
        try { refreshed = await JS.InvokeAsync<bool?>("clayModelEquipmentForm.refreshOpener", Lifetime); }
        catch (Exception e) when (e is JSException or InvalidOperationException) { refreshed = false; }
        if (refreshed == false && generation == EditorGeneration && !Lifetime.IsCancellationRequested)
            Message = "Операция подтверждена. Обновить родительское окно не удалось.";
        return refreshed;
    }

    /// <summary>Завершает подтверждённую запись либо оставляет отдельный повтор уведомления.</summary>
    protected Task CompleteParentAwareWriteAsync(string resultMessage, Func<Task>? onRefreshed = null)
        => NotifyParentAfterWriteAsync((EditorGeneration, resultMessage, onRefreshed), retrying: false);

    /// <summary>Повторяет только уведомление родителя, не перезапуская запись.</summary>
    protected Task RetryParentRefreshAsync() => !Busy && HasPendingParentRefresh && _pendingParentRefresh is { } pending
        ? NotifyParentAfterWriteAsync(pending, retrying: true) : Task.CompletedTask;

    private async Task NotifyParentAfterWriteAsync(
        (int Generation, string ResultMessage, Func<Task>? OnRefreshed) pending, bool retrying)
    {
        Busy = true;
        bool? refreshed;
        try { refreshed = await RefreshOpenerAsync(); }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested) { return; }
        finally { Busy = false; }

        if (pending.Generation != EditorGeneration || Lifetime.IsCancellationRequested) return;
        if (refreshed == false || retrying && refreshed is null)
        {
            _pendingParentRefresh = pending;
            Message = $"{pending.ResultMessage}, но родительский список не обновлён.";
            return;
        }

        _pendingParentRefresh = null;
        if (retrying) Message = $"{pending.ResultMessage}. Родительский список обновлён.";
        if (pending.OnRefreshed is not null) await pending.OnRefreshed();
    }

    protected async Task<bool> ConfirmAsync(string title, string message)
    {
        var parameters = new DialogParameters<ConfirmDialog>
        {
            { d => d.Title, title }, { d => d.Message, message }, { d => d.ConfirmText, "Да" }, { d => d.CancelText, "Нет" },
        };
        var dialog = await Dialogs.ShowExAsync<ConfirmDialog>(title, parameters, new DialogOptionsEx { DragMode = MudDialogDragMode.Simple });
        return await dialog.Result is { Canceled: false };
    }

    protected async Task<bool> ExecuteWriteAsync(string operation, Func<string?, Task> action,
        Func<int>? readConfirmedId = null, Guid? serverAttemptId = null)
    {
        if (!CanCommit || _registration is not { } registration) return false;
        var token = _routeLoad?.Token ?? Lifetime;
        var generation = EditorGeneration;
        var employeeId = CurrentUser?.Id;
        bool Current() => IsCurrentEditor(registration, generation, token) && CurrentUser?.Id == employeeId;
        Busy = true;
        _pendingParentRefresh = null;
        Message = null;
        try
        {
            var readiness = await registration.GetRestoreReadinessAsync(token);
            if (!Current()) return false;
            if (!MainRawReady(readiness))
            {
                _restoreIncomplete = true;
                Message = "Часть ввода ожидает восстановления. Нажмите Обновить.";
                return false;
            }
            await PersistAsync();
            if (!Current()) return false;
            var principal = await ReadPrincipalAsync();
            if (!Current()) return false;
            await action(principal);
            return Current();
        }
        catch (Exception exception)
        {
            if (_disposed || token.IsCancellationRequested || !ReferenceEquals(registration, _registration)) return false;
            if (SupportsEditorCancellation && exception is TerritorialEntityRuleException { BaselineConflict: true })
            {
                await ReadAfterWriteConflictAsync();
                return false;
            }
            Message = exception is SqlException
                ? "База отклонила операцию. Проверьте данные или связанность записи."
                : exception.Message;
            return false;
        }
        finally { Busy = false; }
    }

    private async Task ReadAfterWriteConflictAsync()
    {
        if (_registration is not { } registration || _routeLoad is not { } route) return;
        var token = route.Token;
        var generation = EditorGeneration;
        _baselineConflict = StorageBlocked = true;
        try
        {
            var fresh = await ReadEditorForTransitionAsync(token);
            if (!IsCurrentEditor(registration, generation, token)) return;
            if (fresh is null)
            {
                Message = "Запись недоступна для сверки. Ваш ввод сохранён.";
                return;
            }
            Clean = fresh.Data;
            _freshVersion = fresh.Version;
            ApplyFreshMetadata(fresh);
            _readOnlyDraft = !CanRegisterDraft;
            Message = "Карточка изменилась. Нажмите «Сверить изменения».";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception e) when (e is SqlException or InvalidOperationException or JSException)
        {
            if (IsCurrentEditor(registration, generation, token))
                Message = "Не удалось перечитать карточку для сверки. Ваш ввод сохранён.";
        }
    }

    private async Task ResolveFieldConflictsAsync(CancellationToken token)
    {
        if (!Editable || _registration is not { } registration || Clean is not { } fresh || Draft is not { } local) return;
        var generation = EditorGeneration;
        var employeeId = CurrentUser?.Id;
        var original = _draftOriginal;
        var version = _freshVersion;
        bool CurrentEditor() => IsCurrentEditor(registration, generation, token) && CurrentUser?.Id == employeeId && Editable;
        bool CurrentSnapshot() => CurrentEditor() && _freshVersion == version &&
            StatesEqual(Clean, fresh) && StatesEqual(Draft, local) && StatesEqual(_draftOriginal, original);

        Busy = true;
        try
        {
            var readiness = await registration.GetRestoreReadinessAsync(token);
            if (!CurrentSnapshot()) return;
            if (!MainRawReady(readiness))
            {
                _restoreIncomplete = true;
                Message = "Ввод восстановлен частично. Сохранение приостановлено.";
                return;
            }
            var state = await registration.ReadRebaseStateAsync(DraftScope, token);
            if (!CurrentSnapshot()) return;
            var plan = new DraftFieldMerge<TState>(original, local, fresh, MergeFields, state.RawKeys);
            IReadOnlyDictionary<string, bool> choice = new Dictionary<string, bool>();
            if (plan.Conflicts.Count != 0)
            {
                var parameters = new DialogParameters<DraftConflictDialog> { { d => d.Conflicts, plan.Conflicts } };
                var dialog = await Dialogs.ShowExAsync<DraftConflictDialog>("Сверка карточки", parameters,
                    new DialogOptionsEx { DragMode = MudDialogDragMode.Simple, CloseOnEscapeKey = true, CloseButton = true });
                try
                {
                    if (await dialog.Result.WaitAsync(token) is not { Canceled: false, Data: IReadOnlyDictionary<string, bool> selected }) return;
                    choice = selected;
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    dialog.Close(DialogResult.Cancel());
                    return;
                }
            }

            if (!CurrentSnapshot()) return;
            var resolved = plan.Select(choice);
            var json = JsonSerializer.Serialize(new DraftSnapshot(fresh, resolved.State, version));
            var persisted = await registration.RebaseScopeAsync(DraftScope, state.Revision, json, resolved.DiscardedRaw, token);
            if (!CurrentSnapshot()) return;
            if (!persisted)
            {
                StorageBlocked = true;
                Message = "Не удалось завершить сверку. Ввод не изменён. Нажмите «Сверить изменения» для повтора.";
                return;
            }

            _draftOriginal = fresh;
            _originalVersion = version;
            Draft = resolved.State;
            _baselineConflict = false;
            _storageRetryRequired = StorageBlocked = false;
            Message = "Данные сверены.";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception e) when (e is JSException or InvalidOperationException or JsonException)
        {
            if (CurrentEditor()) Message = "Не удалось подтвердить сохранение выбора. Повторите сверку.";
        }
        finally { if (IsCurrentEditor(registration, generation, token)) Busy = false; }
    }

    protected Task AfterDraftCleanupAsync(Func<Task> action) => action();

    protected void Accept(TState value)
    {
        _draftOriginal = Clean = Draft = value;
        _originalVersion = _freshVersion = ReadDraftRowVersion();
    }

    /// <summary>Принимает сохранённую версию, сохраняя более поздние введённые значения.</summary>
    protected void AcceptCommitted(TState submitted, TState accepted)
    {
        var later = Draft is { } current && !StatesEqual(current, submitted) ? current : null;
        Accept(accepted);
        if (later is not null)
            Draft = later;
    }

    private async Task LoadAsync(CancellationToken token)
    {
        Loading = true;
        _restoreIncomplete = _readOnlyDraft = false;
        StorageBlocked = false;
        Message = null;
        Validation = [];
        _draftOriginal = Clean = Draft = null;
        _originalVersion = _freshVersion = null;
        var openingDraft = false;
        try
        {
            var principal = await ReadPrincipalAsync();
            token.ThrowIfCancellationRequested();
            var employee = await Employee.GetCurrentWithRolesAsync(Db, principal, token);
            token.ThrowIfCancellationRequested();
            CurrentUser = employee;
            if (CurrentUser is null)
            {
                Message = "Не удалось подтвердить текущего сотрудника.";
                return;
            }
            await LoadAccessAsync(CurrentUser, token);
            token.ThrowIfCancellationRequested();
            var card = await LoadCardAsync(token);
            token.ThrowIfCancellationRequested();
            Clean = Draft = card;
            _freshVersion = ReadDraftRowVersion();
            if (Draft is not null || CanReadMissingDraft)
            {
                openingDraft = true;
                await RegisterDraftAsync(token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            if (token.IsCancellationRequested) return;
            Message = Draft is null ? "Не удалось загрузить карточку. Повторите загрузку."
                : "Не удалось подключить хранилище черновика. Сохранение приостановлено.";
            _storageRetryRequired = _initialStorageFailed = openingDraft && exception is JSException or InvalidOperationException;
            StorageBlocked = openingDraft;
            if (_storageRetryRequired)
                Message = "Хранилище недоступно. Сохранение приостановлено.";
        }
        finally
        {
            if (!token.IsCancellationRequested && !_disposed)
            {
                Loading = false;
                StateHasChanged();
            }
        }
    }

    private async Task RegisterDraftAsync(CancellationToken token)
    {
        if (CurrentUser is not { } actor) return;
        var user = actor.Id.ToString(CultureInfo.InvariantCulture);
        var key = EntityKey;
        var root = DraftRootSelector;
        var canWrite = CanRegisterDraft;
        if (UsesRamDraft && !canWrite) return;
        var instance = _ramEditorInstance;
        bool Current() => !_disposed && !token.IsCancellationRequested && CurrentUser?.Id == actor.Id &&
            _ramEditorInstance == instance && EntityKey == key && CanRegisterDraft;
        await WithDraftKeyAsync(key, async () =>
        {
            token.ThrowIfCancellationRequested();
            var registration = UsesRamDraft
                ? await DraftStore.RegisterRamHandleAsync(FormKey, key, user, 1, root, instance, Lifetime)
                : await DraftStore.RegisterHandleAsync(FormKey, key, user, 1, root, Lifetime);
            if (token.IsCancellationRequested || (Clean is null || !canWrite) && !registration.Restore.HasDraft)
            {
                await registration.DisposeAsync();
                return;
            }
            _registration = registration;
            _registrationKey = key;
            await RestoreDraftAsync(registration, token);
            if (!token.IsCancellationRequested && !canWrite)
            {
                _readOnlyDraft = StorageBlocked = true;
                Message = "Черновик доступен для просмотра. Сейчас запись запрещена.";
            }
        });
    }

    private async Task RestoreDraftAsync(ClayDraftRegistration registration, CancellationToken token)
    {
        var restore = registration.Restore;
        _draftOriginal = Clean;
        _originalVersion = _freshVersion;
        if (SupportsEditorCancellation && restore.CancelledScopes?.Contains(DraftScope) == true)
        {
            if (Clean is not null && CanRegisterDraft)
            {
                await registration.OpenScopeAsync(DraftScope, token);
                token.ThrowIfCancellationRequested();
                await PersistAsync();
            }
            return;
        }
        if (restore.TypedScopes?.TryGetValue(DraftScope, out var json) == true &&
            JsonSerializer.Deserialize<DraftSnapshot>(json) is { } existing)
        {
            _draftOriginal = existing.Original;
            var sameBaseline = StatesEqual(existing.Original, Clean);
            _originalVersion = existing.Version ?? (SupportsEditorCancellation && sameBaseline ? _freshVersion : null);
            Draft = existing.Current;
            if (!sameBaseline || _originalVersion != _freshVersion)
            {
                _baselineConflict = StorageBlocked = true;
                Message = "Карточка изменилась после создания черновика. Нажмите «Сверить изменения».";
            }
        }
        else if (restore.HasDraft)
        {
            _baselineConflict = StorageBlocked = true;
            Message = "Исходный снимок отсутствует. Нажмите «Сверить изменения».";
            _draftOriginal = null;
            _originalVersion = null;
        }
        else
        {
            await PersistAsync();
            if (token.IsCancellationRequested) return;
        }
        _restoreRaw = restore.HasDraft;
    }

    private Task PersistAsync() => _registration!.SaveTypedScopeAsync(DraftScope, JsonSerializer.Serialize(new DraftSnapshot(_draftOriginal, Draft!, _originalVersion)), Lifetime);

    protected async Task<string?> ReadPrincipalAsync()
    {
        var identity = (await Authentication.GetAuthenticationStateAsync()).User.Identity;
        return identity?.IsAuthenticated == true ? identity.Name : null;
    }

    private async Task ReleaseDraftAsync()
    {
        if (_registration is not { } registration || _registrationKey is not { } key) return;
        _registration = null;
        _registrationKey = null;
        await WithDraftKeyAsync(key, () => registration.DisposeAsync().AsTask());
    }

    private async Task WithDraftKeyAsync(string key, Func<Task> work)
    {
        // Очередь только по ключу: B может открыться сразу, а возврат к A дождётся освобождения A.
        _pendingDraftWork.TryGetValue(key, out var previous);
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingDraftWork[key] = completed.Task;
        try
        {
            if (previous is not null) await previous;
            await work();
        }
        finally
        {
            if (_pendingDraftWork[key] == completed.Task) _pendingDraftWork.Remove(key);
            completed.TrySetResult();
        }
    }

    /// <inheritdoc />
    public virtual async ValueTask DisposeAsync()
    {
        _disposed = true;
        await _lifetime.CancelAsync();
        _routeLoad?.Dispose();
        await ReleaseDraftAsync();
        _lifetime.Dispose();
    }

    private sealed record DraftSnapshot(TState? Original, TState Current, DraftRowVersion? Version = null);
}
