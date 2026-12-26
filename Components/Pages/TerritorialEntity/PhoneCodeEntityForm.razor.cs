using Clayzor.Lib.Web.Controls.Components.Presence;
using System.Data.SqlTypes;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Clayzor.Lib.Entities.Inventory;
using Clayzor.Lib.Entities.TerritorialEntity;
using Clayzor.Lib.Web.Controls.Components;
using Clayzor.Lib.Web.Controls.Components.Form;
using Clayzor.Lib.Web.Controls.Components.Select;
using Clayzor.Lib.Web.Controls.Services;
using Clayzor.Lib.Web.DBSelect.TerritorialEntity;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using MudBlazor;
using MudBlazor.Extensions;
using MudBlazor.Extensions.Options;

namespace Kesco.App.Web.Inventory.Components.Pages.TerritorialEntity;

/// <summary>Карточка телефонного кода со строковым неизменяемым ключом существующей записи.</summary>
public partial class PhoneCodeEntityForm
{
    /// <summary>Черновик сохраняет даже ещё не разобранную длину области.</summary>
    public sealed record FormState(int? TerritoryId, string Code, string? Length, int? TypeId, string Comment)
    {
        /// <summary>Идентификатор привязки поиска к текущей редакции формы.</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? SearchEpoch { get; init; }
    }

    /// <summary>Строковый код, который передал query parser, включая ведущие нули.</summary>
    [SupplyParameterFromQuery(Name = "id")] public string? QueryId { get; set; }

    /// <summary>Предлагаемая территория при открытии из карточки сохранённой территории.</summary>
    [SupplyParameterFromQuery(Name = "areaid")] public string? QueryTerritory { get; set; }

    [Inject] private ClayFormWindowService WindowService { get; set; } = null!;

    [Inject] private ClaySelectAdvancedSearchService TerritorySearch { get; set; } = null!;

    private readonly ClaySelectOptions _territoryOptions = new() { Label = "Территория", Required = true, AutoSelectSingle = true, AlwaysShowAdvancedSearch = true, DraftKey = "phone-code.territory", AdvanceFocusOnSelection = true };
    private readonly ClayTextOptions _codeOptions = new() { Label = "Телефонный код", Required = true, MaxLength = 20, DraftKey = "phone-code.code", Class = "territorial-field-phone" };
    private readonly ClayTextOptions _lengthOptions = new() { Label = "Длина кода области", Required = true, DraftKey = "phone-code.length", Class = "territorial-field-phone" };
    private readonly ClayDropDownListOptions _typeOptions = new() { Label = "Тип телефонной связи", Required = true, DraftKey = "phone-code.type", Class = "territorial-field-type", AdvanceFocusOnSelection = true };
    private readonly ClayTextOptions _commentOptions = new() { Label = "Комментарий", MaxLength = 100, DraftKey = "phone-code.comment" };
    private TerritorialEntitySelectDataSource _territorySource = null!;
    private TerritorialEntityOption[] _types = [];
    private PhoneCodeEntityRecord? _original;
    private bool _territoryConflict;
    private bool _deleted;
    private string? _lastServerCode;
    private string? _notFoundMessage;
    private string? _writeFailureMessage;
    private const string DeletedMessage = "Телефонный код удалён.";
    private bool ShowNotFound => Message is not null && Message == _notFoundMessage && Draft is null;
    private Severity MessageSeverity => Message == DeletedMessage ? Severity.Info
        : Message is not null && Message == _writeFailureMessage ? Severity.Error
        : Severity.Warning;

    private (int Generation, int EmployeeId, string Key, bool Editing)? _presenceContext;
    private ClayPresenceTarget? _presenceTarget;

    private ClayPresenceTarget? PhoneCodePresence()
    {
        if (Loading || _deleted || string.IsNullOrEmpty(QueryId) ||
            _original is not { Code: { Length: > 0 } code } || CurrentUser is not { Id: > 0 } actor)
            return null;
        var context = (Generation: EditorGeneration, EmployeeId: actor.Id, Key: code, Editing: Editable);
        if (_presenceContext != context)
        {
            _presenceContext = context;
            var lifetime = Lifetime;
            _presenceTarget = TerritorialCardPresence.PhoneCode(Db, context.EmployeeId, context.Key, context.Editing,
                () => !lifetime.IsCancellationRequested && !Loading && !_deleted && !string.IsNullOrEmpty(QueryId) &&
                    EditorGeneration == context.Generation && _original?.Code == context.Key &&
                    CurrentUser?.Id == context.EmployeeId && Editable == context.Editing);
        }
        return _presenceTarget;
    }

    protected override string FormKey => "phone-code-form";
    protected override string EntityKey => !string.IsNullOrEmpty(QueryId) && _original is { } original
        ? $"existing:{original.Code}" : RouteKey;
    protected override string RouteKey => string.IsNullOrEmpty(QueryId) ? $"new:{QueryTerritory}" : $"existing:{QueryId}";
    /// <inheritdoc />
    /// <inheritdoc />
    protected override bool UsesRamDraft => true;
    protected override bool Editable => !_deleted && (_original is null ? string.IsNullOrEmpty(QueryId) && Access.PhoneInsert : Access.PhoneUpdate);
    private bool CanDelete => !_deleted && _original is not null && Access.PhoneDelete;
    private bool CanCommitPhone => CanCommit;
    protected override bool CanRegisterDraft => Editable || CanDelete;
    /// <inheritdoc />
    protected override bool IsDomainRejection(Exception exception) => base.IsDomainRejection(exception);
    /// <inheritdoc />
    protected override bool SupportsEditorCancellation => true;
    /// <inheritdoc />
    protected override string FreshEditorObject => "актуальный телефонный код";

    /// <inheritdoc />
    protected override bool HasEditorTransientChanges => _activeSearch is not null && Draft?.SearchEpoch is not null;

    /// <inheritdoc />
    protected override DraftRowVersion? ReadDraftRowVersion() => _original is { } row ? VersionOf(row) : null;

    private static bool AreaLengthChanged(string? baseline, string? current) =>
        TerritorialEntityRules.TryParseAreaLength(baseline, out var original) &&
        TerritorialEntityRules.TryParseAreaLength(current, out var proposed)
            ? original != proposed
            : (baseline ?? string.Empty) != (current ?? string.Empty);

    private static DraftRowVersion VersionOf(PhoneCodeEntityRecord row) =>
        new(row.Code, row.ChangedBy, row.ChangedByName, row.ChangedAt);

    /// <inheritdoc />
    protected override bool StatesEqual(FormState? left, FormState? right) =>
        base.StatesEqual(left is null ? null : ForBusinessIntent(left), right is null ? null : ForBusinessIntent(right));

    /// <inheritdoc />
    protected override FormState ForBusinessIntent(FormState state) =>
        state.SearchEpoch is null ? state : state with { SearchEpoch = null };

    /// <inheritdoc />
    protected override async Task<FreshEditorState?> ReadFreshEditorAsync(Employee actor, CancellationToken token)
    {
        var code = string.IsNullOrEmpty(QueryId) ? null : QueryId;
        var queryTerritory = QueryTerritory;
        var access = await TerritorialEntityData.ReadAccessAsync(Db, actor, token);
        if (code is null ? !access.PhoneInsert : !access.PhoneUpdate) return null;

        PhoneCodeEntityRecord? original = null;
        int? defaultTerritory = null;
        var territoryConflict = false;
        if (code is not null)
        {
            if (string.IsNullOrWhiteSpace(code) || code.Length > 20 || _original?.Code != code) return null;
            original = await TerritorialEntityData.ReadPhoneAsync(Db, code, token);
            if (original is null || original.Code != code || original.ChangedAt < SqlDateTime.MinValue.Value ||
                original.ChangedAt > SqlDateTime.MaxValue.Value)
                return null;
            var territory = await _territorySource.GetByIdAsync(original.TerritoryId, token);
            territoryConflict = territory?.IsPhoneCodeTerritory != true;
        }
        else if (queryTerritory is not null)
        {
            if (!TerritorialEntityRoutes.TryPositiveId(queryTerritory, out var id)) return null;
            var territory = await _territorySource.GetByIdAsync(id, token);
            if (territory?.IsPhoneCodeTerritory != true) return null;
            defaultTerritory = territory.Id;
        }

        var types = (await TerritorialEntityData.ReadPhoneTypesAsync(Db, token)).ToArray();
        token.ThrowIfCancellationRequested();
        var state = original is null ? new FormState(defaultTerritory, "", null, null, "") : ToState(original);
        return new FreshEditorState(state, access, original is null ? null : VersionOf(original), () =>
        {
            _original = original;
            _types = types;
            _territoryConflict = territoryConflict;
            UpdateAccess();
        });
    }

    protected override IReadOnlyList<DraftMergeField> MergeFields =>
    [
        .. (QueryId is null ? new DraftMergeField[] { new("Code", "Телефонный код", "phone-code.code") } : []),
        new("TerritoryId", "Территория", "phone-code.territory"),
        new("Length", "Длина кода области", "phone-code.length"),
        new("TypeId", "Тип телефонной связи", "phone-code.type"),
        new("Comment", "Комментарий", "phone-code.comment"),
    ];
    protected override async Task<CompareRead> ReadForComparisonAsync(FormState proposed, Employee actor, CancellationToken token)
    {
        var code = QueryId ?? proposed.Code;
        if (string.IsNullOrWhiteSpace(code) || code.Length > 20) return new(null);
        var access = await TerritorialEntityData.ReadAccessAsync(Db, actor, token);
        if (!(access.PhoneInsert || access.PhoneUpdate || access.PhoneDelete)) return new(null);
        var found = await TerritorialEntityData.ReadPhoneAsync(Db, code, token);
        return new(found is null ? null : ToState(found));
    }

    protected override async Task<FormState?> LoadCardAsync(CancellationToken routeToken)
    {
        _original = null;
        _deleted = false;
        _territoryConflict = false;
        _lastServerCode = null;
        _notFoundMessage = _writeFailureMessage = null;
        var source = _territorySource = new TerritorialEntitySelectDataSource(Db);
        var code = QueryId;
        var territory = QueryTerritory;
        int? defaultTerritory = null;
        PhoneCodeEntityRecord? original = null;
        var territoryConflict = false;
        if (!string.IsNullOrEmpty(code))
        {
            if (code.Length > 20 || string.IsNullOrWhiteSpace(code))
            {
                Message = "Некорректный телефонный код.";
                return null;
            }
            original = await TerritorialEntityData.ReadPhoneAsync(Db, code, routeToken);
            routeToken.ThrowIfCancellationRequested();
            if (original is null)
            {
                UpdateAccess();
                Message = _notFoundMessage = $"Телефонный код {code} не найден или недоступен!";
                return null;
            }
            var savedTerritory = await source.GetByIdAsync(original.TerritoryId, routeToken);
            routeToken.ThrowIfCancellationRequested();
            territoryConflict = savedTerritory?.IsPhoneCodeTerritory != true;
        }
        else if (territory is not null)
        {
            if (TerritorialEntityRoutes.TryPositiveId(territory, out var id) &&
                (await source.GetByIdAsync(id, routeToken))?.IsPhoneCodeTerritory == true)
                defaultTerritory = id;
            routeToken.ThrowIfCancellationRequested();
            if (defaultTerritory is null)
                Message = "Переданная территория не найдена или не подходит для телефонного кода. Выберите другую.";
        }
        var types = await TerritorialEntityData.ReadPhoneTypesAsync(Db, routeToken);
        routeToken.ThrowIfCancellationRequested();
        _original = original;
        _territoryConflict = territoryConflict;
        _types = types.ToArray();
        UpdateAccess();
        return _original is null ? new(defaultTerritory, "", null, null, "") : ToState(_original);
    }

    private Task RefreshPhoneAsync() => RefreshAsync();

    private async Task CloseNotFoundAsync()
    {
        if (Busy || Loading || !ShowNotFound) return;
        var generation = EditorGeneration;
        await RefreshOpenerAsync();
        if (generation == EditorGeneration && Draft is null && _original is null)
            await CloseAsync();
    }

    private void UpdateAccess()
    {
        _territoryOptions.ReadOnly = !Editable;
        _codeOptions.ReadOnly = _original is not null || !Editable;
        _lengthOptions.ReadOnly = _typeOptions.ReadOnly = _commentOptions.ReadOnly = !Editable;
    }

    private async Task ChangeTerritoryAsync(int? value)
    {
        if (Draft is null || DraftInputSuppressed || !Editable) return;
        _territoryConflict = false;
        await ChangePhoneDraftAsync(Draft with { TerritoryId = value });
    }

    private Task ChangePhoneDraftAsync(FormState value)
    {
        if (DraftInputSuppressed || !Editable || Draft is null || value == Draft) return Task.CompletedTask;
        if (Validation.Count > 0) Validation = ValidatePhoneDraft(value, out _);
        return UpdateDraftAsync(value);
    }

    private Task ChangePhoneDraftAsync(int generation, Func<FormState, FormState> update) =>
        generation == EditorGeneration && Draft is { } draft ? ChangePhoneDraftAsync(update(draft)) : Task.CompletedTask;

    private const string TerritorySearchScope = "phone-code.territory-search";
    private CancellationTokenSource? _activeSearch;
    private int _activeSearchGeneration;
    private ClayDraftRegistration? _resumedSearch;
    private string? _searchRoute;

    protected override void OnParametersSet()
    {
        if (_searchRoute != RouteKey)
        {
            _activeSearch?.Cancel();
            _searchRoute = RouteKey;
        }
        base.OnParametersSet();
    }

    /// <inheritdoc />
    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        await base.OnAfterRenderAsync(firstRender);
        if (_activeSearch is not null && _activeSearchGeneration != EditorGeneration)
            _activeSearch.Cancel();
        if (!CanSearchTerritory || _activeSearch is not null || EditorDraftRegistration is not { } registration ||
            ReferenceEquals(_resumedSearch, registration))
            return;
        _resumedSearch = registration;
        if (registration.Restore.TypedScopes?.TryGetValue(TerritorySearchScope, out var payload) != true)
            return;
        TerritorySearchLease? lease;
        try { lease = JsonSerializer.Deserialize<TerritorySearchLease>(payload!); }
        catch (JsonException) { return; }
        if (lease is { Version: 1 } && lease.Actor == CurrentUser?.Id && lease.Route == RouteKey &&
            lease.PreviousTerritory == Draft?.TerritoryId && lease.Epoch is { } epoch && Draft?.SearchEpoch == epoch)
            await RunTerritorySearchAsync(registration, null, lease);
    }

    private bool CanSearchTerritory => Editable && CanCommit && !DraftInputSuppressed && Draft is not null;

    private async Task<ClaySelectExternalResult<TerritorialEntityLookup, int?>?> FindTerritoryAsync(ClaySelectAdvancedSearchContext context)
    {
        if (CanSearchTerritory && _activeSearch is null && EditorDraftRegistration is { } registration)
            await RunTerritorySearchAsync(registration, context, null);
        return null;
    }

    private async Task RunTerritorySearchAsync(ClayDraftRegistration registration,
        ClaySelectAdvancedSearchContext? context, TerritorySearchLease? restored)
    {
        if (CurrentUser is not { } actor) return;
        using var request = CancellationTokenSource.CreateLinkedTokenSource(Lifetime);
        _activeSearch = request;
        var ct = request.Token;
        var route = RouteKey;
        var generation = _activeSearchGeneration = EditorGeneration;
        var source = _territorySource;
        var previous = Draft?.TerritoryId;
        var url = Navigation.ToAbsoluteUri(TerritorialEntityRoutes.Search).AbsoluteUri;
        var proof = restored?.Proof ?? Guid.NewGuid().ToString("N");
        var epoch = restored?.Epoch ?? Guid.NewGuid().ToString("N");
        bool EditorCurrent() => !ct.IsCancellationRequested && CanSearchTerritory && CurrentUser?.Id == actor.Id &&
            route == RouteKey && generation == EditorGeneration && ReferenceEquals(registration, EditorDraftRegistration) &&
            ReferenceEquals(source, _territorySource) && Draft?.TerritoryId == previous;
        bool Current() => EditorCurrent() && Draft?.SearchEpoch == epoch;

        async Task<bool> Ready(CancellationToken token)
        {
            var ready = false;
            await InvokeAsync(() => { ready = !token.IsCancellationRequested && Current(); });
            return ready;
        }

        async Task<ClaySelectReturnDecision> Apply(JsonElement value, CancellationToken token)
        {
            var decision = ClaySelectReturnDecision.Stale;
            await InvokeAsync(async () =>
            {
                if (!Current()) return;
                if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var id) || id <= 0)
                {
                    decision = ClaySelectReturnDecision.Rejected;
                    return;
                }

                TerritorialEntityLookup? item;
                try { item = await source.GetByIdAsync(id, token); }
                catch (Exception) when (!token.IsCancellationRequested)
                {
                    if (!Current() || token.IsCancellationRequested) return;
                    Message = "Не удалось проверить выбранную территорию. Повторите выбор в окне поиска.";
                    StateHasChanged();
                    decision = ClaySelectReturnDecision.Rejected;
                    return;
                }

                if (!Current()) return;
                if (item?.IsPhoneCodeTerritory != true)
                {
                    Message = "Выбранная территория недоступна или не подходит для телефонного кода.";
                    StateHasChanged();
                    decision = ClaySelectReturnDecision.Rejected;
                    return;
                }

                if (context is null)
                {
                    await ChangeTerritoryAsync(item.Id);
                    StateHasChanged();
                    decision = ClaySelectReturnDecision.Accepted;
                }
                else
                    decision = await context.ApplyAsync(
                        ClaySelectExternalResult<TerritorialEntityLookup, int?>.FromItem(item), token);

                if (decision == ClaySelectReturnDecision.Accepted &&
                    (token.IsCancellationRequested || !ReferenceEquals(registration, EditorDraftRegistration) ||
                     route != RouteKey || Draft?.TerritoryId != item.Id || StorageBlocked))
                    decision = ClaySelectReturnDecision.Indeterminate;
            });
            return decision;
        }

        async Task SaveRequest(string requestId, CancellationToken token)
        {
            if (!EditorCurrent() || Draft is not { } state) throw new OperationCanceledException(token);
            await UpdateDraftAsync(state with { SearchEpoch = epoch });
            if (!Current()) throw new OperationCanceledException(token);
            var lease = new TerritorySearchLease(1, actor.Id, route, previous, requestId, proof, epoch);
            await registration.OpenScopeAsync(TerritorySearchScope, token);
            if (registration.IsEnabled && await registration.SaveTypedScopeAsync(TerritorySearchScope, JsonSerializer.Serialize(lease), token) <= 0)
                throw new InvalidOperationException("Не удалось подтвердить контекст поиска.");
            if (!Current()) throw new OperationCanceledException(token);
        }

        try
        {
            var accepted = restored is null
                ? await TerritorySearch.OpenRecoverableAsync(url, false, proof, Ready, SaveRequest, Apply, ct)
                : await TerritorySearch.ResumeUndispatchedAsync(url, false, restored.RequestId, proof, Ready, Apply, ct);
            if (accepted && !ct.IsCancellationRequested && ReferenceEquals(registration, EditorDraftRegistration))
            {
                var state = await registration.ReadEditorScopeAsync(TerritorySearchScope, ct);
                await registration.ReplaceEditorScopeAsync(TerritorySearchScope, state.Revision, null, ct);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is InvalidOperationException or ArgumentException or JSException or JSDisconnectedException)
        {
            Message = "Не удалось завершить поиск территории.";
            StateHasChanged();
        }
        finally { if (ReferenceEquals(_activeSearch, request)) _activeSearch = null; }
    }

    private sealed record TerritorySearchLease(int Version, int Actor, string Route, int? PreviousTerritory, string RequestId, string Proof, string? Epoch);

    private async Task ViewSavedTerritoryAsync(int id)
    {
        var item = await _territorySource.GetByIdAsync(id, Lifetime);
        if (item is not null) await OpenTerritoryAsync(item);
        else Message = "Территория недоступна.";
    }

    private async Task OpenTerritoryAsync(TerritorialEntityLookup item)
    {
        var generation = EditorGeneration;
        bool Current() => generation == EditorGeneration && !Lifetime.IsCancellationRequested;
        try
        {
            if (!await WindowService.OpenAsync(Navigation.ToAbsoluteUri(TerritorialEntityRoutes.TerritoryEdit(item.Id)).AbsoluteUri,
                "phone-code-territory", Lifetime) && Current())
                Message = "Браузер заблокировал открытие карточки территории.";
        }
        catch (OperationCanceledException) when (!Current()) { }
        catch (Exception exception) when (exception is JSException or InvalidOperationException)
        {
            if (Current()) Message = "Не удалось открыть карточку территории.";
        }
    }

    private string PhoneCodeEditLink(string code) =>
        Navigation.ToAbsoluteUri(TerritorialEntityRoutes.PhoneEdit(code)).AbsoluteUri;

    private IReadOnlyList<string> ValidatePhoneDraft(FormState draft, out PhoneCodeEntityRecord value)
    {
        if (!TerritorialEntityRules.TryParseAreaLength(draft.Length, out var length))
            length = string.IsNullOrEmpty(draft.Length) || draft.Length == "0" ? 0 : -1;
        value = (_original ?? new PhoneCodeEntityRecord()) with
        {
            Code = draft.Code, TerritoryId = draft.TerritoryId ?? 0, Length = length, TypeId = draft.TypeId ?? -1, Comment = draft.Comment,
        };
        return TerritorialEntityRules.Validate(value);
    }

    private void RefreshFieldNotifications()
    {
        if (Draft is { } draft) Validation = ValidatePhoneDraft(draft, out _);
    }

    private async Task SaveAsync(bool close)
    {
        if (Busy || Draft is not { } draft) return;
        if (!Editable)
        {
            if (close && !Dirty && _original is not null) await CloseAsync();
            return;
        }
        if (Dirty && !CanCommitPhone) return;
        Validation = ValidatePhoneDraft(draft, out var value);
        if (Validation.Count != 0)
        {
            await FocusInvalidFieldAsync(value);
            return;
        }
        if (!Dirty && _original is not null)
        {
            if (close) await CloseAsync();
            return;
        }
        if (!CanCommitPhone || CurrentUser is not { } actor) return;
        var generation = EditorGeneration;
        var original = _original;
        var inserting = original is null;
        PhoneCodeEntityRecord? saved = null;
        if (!await ExecutePhoneWriteAsync(inserting ? "phone-code.insert" : "phone-code.update", async principal =>
            saved = await TerritorialEntityData.SavePhoneAsync(Db, principal, actor.Id, original, value, Lifetime)) ||
            generation != EditorGeneration) return;
        _lastServerCode = value.Code;
        if (saved is null)
        {
            Message = "Запись подтверждена сервером. Не удалось перечитать сохранённый код.";
            return;
        }
        _original = saved;
        AcceptCommitted(draft, ToState(saved));
        UpdateAccess();
        await AfterDraftCleanupAsync(() => CompleteParentAwareWriteAsync("Запись сохранена", async () =>
        {
            if (generation != EditorGeneration || Dirty) return;
            if (close) await CloseAsync();
            else if (inserting)
                NavigateAfterConfirmedWrite(PhoneCodeEditLink(saved.Code));
            else if (!Dirty) await RefreshAsync();
        }));
    }

    private async Task FocusInvalidFieldAsync(PhoneCodeEntityRecord value)
    {
        var key = value.TerritoryId <= 0 ? _territoryOptions.DraftKey
            : _original is null && (!TerritorialEntityRules.IsRequiredText(value.Code) || value.Code.Length > 20) ? _codeOptions.DraftKey
            : value.Length is < 1 or > byte.MaxValue ? _lengthOptions.DraftKey
            : value.TypeId < 0 ? _typeOptions.DraftKey
            : value.Comment.Length > 100 ? _commentOptions.DraftKey : null;
        if (key is null) return;
        try { await JS.InvokeVoidAsync("clayNumPool.focus", Lifetime, DraftRootSelector, key); }
        catch (Exception exception) when (exception is JSException or InvalidOperationException or OperationCanceledException) { }
    }

    private async Task DeleteAsync()
    {
        if (_original is not { } original || !CanDelete || !CanCommitPhone ||
            Draft is not { } submitted || CurrentUser is not { } actor) return;
        var generation = EditorGeneration;
        if (!await ConfirmPhoneCodeDeleteAsync() || generation != EditorGeneration ||
            !CanDelete || !CanCommitPhone || CurrentUser?.Id != actor.Id ||
            !ReferenceEquals(Draft, submitted) || !ReferenceEquals(_original, original))
            return;
        Validation = [];
        if (!await ExecutePhoneWriteAsync("phone-code.delete", principal =>
            TerritorialEntityData.DeletePhoneAsync(Db, principal, actor.Id, original, Lifetime)) ||
            generation != EditorGeneration) return;
        _deleted = true;
        _lastServerCode = null;
        AcceptCommitted(submitted, ToState(original));
        UpdateAccess();
        Message = DeletedMessage;
        await AfterDraftCleanupAsync(() => CompleteParentAwareWriteAsync("Запись удалена", async () =>
        {
            if (generation == EditorGeneration && !Dirty) await CloseAsync();
        }));
    }

    private async Task<bool> ConfirmPhoneCodeDeleteAsync()
    {
        const string title = "Сообщение";
        var parameters = new DialogParameters<ConfirmDialog>
        {
            { dialog => dialog.Title, title },
            { dialog => dialog.Message, "Вы уверены, что хотите удалить информацию о телефонном коде?" },
            { dialog => dialog.ConfirmText, "Да" },
            { dialog => dialog.CancelText, "Нет" },
        };
        var dialog = await Dialogs.ShowExAsync<ConfirmDialog>(title, parameters,
            new DialogOptionsEx { DragMode = MudDialogDragMode.Simple, BackdropClick = false, CloseOnEscapeKey = true });
        return await dialog.Result is { Canceled: false };
    }

    private async Task<bool> ExecutePhoneWriteAsync(string operation, Func<string?, Task> write)
    {
        var generation = EditorGeneration;
        _writeFailureMessage = null;
        var failed = false;
        var result = await ExecuteWriteAsync(operation, async principal =>
        {
            try { await write(principal); }
            catch (Exception exception) when (exception is not (OperationCanceledException or TerritorialEntityRuleException { BaselineConflict: true }))
            {
                failed = true;
                throw;
            }
        });
        if (!result && failed && generation == EditorGeneration)
            _writeFailureMessage = Message;
        return result;
    }

    private static FormState ToState(PhoneCodeEntityRecord value) => new(value.TerritoryId, value.Code,
        value.Length.ToString(CultureInfo.InvariantCulture), value.TypeId, value.Comment);
}
