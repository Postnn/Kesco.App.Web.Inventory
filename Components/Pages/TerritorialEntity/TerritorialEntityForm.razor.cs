using Clayzor.Lib.Web.Controls.Components.Presence;
using System.Globalization;
using System.Text.Json;
using Clayzor.Lib.Entities;
using Clayzor.Lib.Entities.Inventory;
using Clayzor.Lib.Entities.TerritorialEntity;
using Clayzor.Lib.Web.Controls.Components;
using Clayzor.Lib.Web.Controls.Components.Form;
using Clayzor.Lib.Web.Controls.Components.Grid;
using Clayzor.Lib.Web.Controls.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using MudBlazor;
using MudBlazor.Extensions;
using MudBlazor.Extensions.Options;

namespace Kesco.App.Web.Inventory.Components.Pages.TerritorialEntity;

/// <summary>Карточка территории с отдельным контекстом родителя и телефонных кодов.</summary>
public partial class TerritorialEntityForm
{
    /// <summary>Черновик карточки с исходным представлением ОКСМ.</summary>
    public sealed record FormState(TerritorialEntityRecord Record, string? Classification);

    /// <summary>Строковый параметр маршрута, где 0 означает явное создание.</summary>
    [SupplyParameterFromQuery(Name = "id")] public string? QueryId { get; set; }

    /// <summary>Параметр контекста нового дочернего узла.</summary>
    [SupplyParameterFromQuery(Name = "parent")] public string? QueryParent { get; set; }

    [Inject] private ClayFormWindowService WindowService { get; set; } = null!;

    private readonly ClayDropDownListOptions _typeOptions = new() { Label = "Тип", Required = true, DraftKey = "territory.type", Class = "territorial-field-type", AdvanceFocusOnSelection = true };
    private readonly ClayTextOptions _classificationOptions = new() { Label = "Код ОКСМ", DraftKey = "territory.oksm", Class = "territorial-field-short" };
    private readonly ClayTextOptions _nameOptions = new() { Label = "Название территории на русском языке", Required = true, MaxLength = 80, DraftKey = "territory.name" };
    private readonly ClayTextOptions _alternateNameOptions = new() { Label = "Альтернативное название территории на русском языке", MaxLength = 80, DraftKey = "territory.alternate-name" };
    private readonly ClayTextOptions _captionOptions = new() { Label = "Международное название территории на английском языке", MaxLength = 50, DraftKey = "territory.caption" };
    private readonly ClayTextOptions _alternateCaptionOptions = new() { Label = "Альтернативное международное название территории на английском языке", MaxLength = 50, DraftKey = "territory.alternate-caption" };
    private readonly ClayTextOptions _abbreviationOptions = new() { Label = "Аббревиатура", MaxLength = 4, DraftKey = "territory.abbreviation", Class = "territorial-field-short" };
    private readonly ClayTextOptions _countryOptions = new() { Label = "Тел. код страны", Required = true, MaxLength = 20, DraftKey = "territory.country-code", Class = "territorial-field-phone" };
    private readonly ClayTextOptions _directionOptions = new() { Label = "Направление", Required = true, MaxLength = 300, DraftKey = "territory.direction" };
    private TerritorialEntityOption[] _types = [];
    private int _id;
    private bool _recordAvailable;
    private string? _errorMessage;
    private readonly ClayToolbarButtonOptions _exportButton = new() { Text = "Экспорт в 1С", Icon = Icons.Material.Filled.FileDownload };
    private readonly ClayGridOptions _phoneGridOptions = new()
    {
        Id = "territory-phone-code-list",
        Dynamic = true,
        DynamicGridId = (int)Запросы.Телефонные_коды,
        ShowTitle = false,
        ShowPagination = true,
        FilterTrayExpandedByDefault = true,
        ColumnMenuMode = ColumnMenuMode.Always,
        SelectVisible = true,
        ShowPrint = true,
        ShowExcel = true,
        FillAvailableHeight = true,
        CompactLayout = true,
        Breakpoint = Breakpoint.None,
    };
    private ClayGrid<IClayGridRow>? _phoneGrid;
    private (int Generation, int EmployeeId, int Key, bool Editing)? _presenceContext;
    private ClayPresenceTarget? _presenceTarget;

    private ClayPresenceTarget? TerritoryPresence()
    {
        if (Loading || !_recordAvailable || _id <= 0 || Clean?.Record.Id != _id || CurrentUser is not { Id: > 0 } actor)
            return null;
        var context = (Generation: EditorGeneration, EmployeeId: actor.Id, Key: _id, Editing: Editable);
        if (_presenceContext != context)
        {
            _presenceContext = context;
            var lifetime = Lifetime;
            _presenceTarget = TerritorialCardPresence.Territory(Db, context.EmployeeId, context.Key, context.Editing,
                () => !lifetime.IsCancellationRequested && !Loading && _recordAvailable && EditorGeneration == context.Generation &&
                    _id == context.Key && Clean?.Record.Id == context.Key && CurrentUser?.Id == context.EmployeeId &&
                    Editable == context.Editing);
        }
        return _presenceTarget;
    }

    protected override string FormKey => "territory-form";
    protected override string EntityKey => _id > 0 ? _id.ToString(CultureInfo.InvariantCulture)
        : $"new:{(TerritorialEntityRoutes.TryPositiveId(QueryParent, out var parent) ? parent : 0)}";
    protected override string RouteKey => $"{QueryId}:{QueryParent}";
    protected override bool Editable => _recordAvailable && (_id == 0 ? Access.TerritoryInsert : Access.TerritoryUpdate);
    private bool CanDeleteTerritory => _recordAvailable && _id > 0 && Access.TerritoryDelete;
    protected override bool CanRegisterDraft => Editable || CanDeleteTerritory;
    protected override bool SupportsEditorCancellation => true;
    /// <inheritdoc />
    protected override bool UsesRamDraft => true;

    protected override DraftRowVersion? ReadDraftRowVersion() => Clean?.Record is { Id: > 0 } current ? VersionOf(current) : null;

    protected override async Task<FreshEditorState?> ReadFreshEditorAsync(
        Clayzor.Lib.Entities.Inventory.Employee actor, CancellationToken token)
    {
        if (!TerritorialEntityRoutes.TryTerritoryId(QueryId, out var id) || id != _id) return null;
        var access = await TerritorialEntityData.ReadAccessAsync(Db, actor, token);
        var record = id == 0
            ? await ReadNewTerritoryAsync(QueryParent, access, token)
            : await TerritorialEntityData.ReadTerritoryAsync(Db, id, token);
        if (record is null) return null;
        var types = (await TerritorialEntityData.ReadTerritoryTypesAsync(Db, token)).ToArray();
        token.ThrowIfCancellationRequested();
        return new FreshEditorState(ToFormState(record), access, id > 0 ? VersionOf(record) : null,
            () => ApplyTypes(types));
    }

    private static FormState ToFormState(TerritorialEntityRecord record) =>
        new(record, record.CountryClassification?.ToString(CultureInfo.InvariantCulture));

    private static DraftRowVersion VersionOf(TerritorialEntityRecord record) =>
        new(record.Id.ToString(CultureInfo.InvariantCulture), record.ChangedBy, record.ChangedByName, record.ChangedAt);
    protected override IReadOnlyList<DraftMergeField> MergeFields =>
    [
        new("Record.Type", "Тип", "territory.type"),
        new("Classification", "Код ОКСМ", "territory.oksm"),
        new("Record.Name", "Название территории на русском языке", "territory.name"),
        new("Record.AlternateName", "Альтернативное название на русском языке", "territory.alternate-name"),
        new("Record.Caption", "Международное название на английском языке", "territory.caption"),
        new("Record.AlternateCaption", "Альтернативное международное название", "territory.alternate-caption"),
        new("Record.Abbreviation", "Аббревиатура", "territory.abbreviation"),
        new("Record.CountryCode", "Тел. код страны", "territory.country-code"),
        new("Record.Direction", "Направление", "territory.direction"),
    ];
    protected override bool CanReadMissingDraft => (Access.TerritoryUpdate || Access.TerritoryDelete) && TerritorialEntityRoutes.TryPositiveId(QueryId, out _);

    protected override async Task<CompareRead> ReadForComparisonAsync(FormState proposed, Clayzor.Lib.Entities.Inventory.Employee actor, CancellationToken token)
    {
        if (!TerritorialEntityRoutes.TryPositiveId(QueryId, out var id)) return new(null);
        var record = await TerritorialEntityData.ReadTerritoryAsync(Db, id, token);
        return new(record is null ? null : new FormState(record, record.CountryClassification?.ToString(CultureInfo.InvariantCulture)));
    }

    protected override async Task<FormState?> LoadCardAsync(CancellationToken routeToken)
    {
        _id = 0;
        _recordAvailable = false;
        _errorMessage = null;
        var queryParent = QueryParent;
        if (!TerritorialEntityRoutes.TryTerritoryId(QueryId, out var id))
        {
            Message = QueryId is null ? "Не передан код территории" : "Некорректный код территории.";
            return null;
        }
        routeToken.ThrowIfCancellationRequested();
        _id = id;
        var record = id == 0
            ? await ReadNewTerritoryAsync(queryParent, Access, routeToken)
            : await TerritorialEntityData.ReadTerritoryAsync(Db, id, routeToken);
        routeToken.ThrowIfCancellationRequested();
        if (record is null)
        {
            if (id > 0) Message = _errorMessage = $"Территория с кодом {id} не найдена в БД или недоступна";
            return null;
        }
        var types = await TerritorialEntityData.ReadTerritoryTypesAsync(Db, routeToken);
        routeToken.ThrowIfCancellationRequested();
        ApplyTypes(types.ToArray());
        if (!Editable) Message = "Карточка открыта для просмотра.";
        return ToFormState(record);
    }

    private async Task<TerritorialEntityRecord?> ReadNewTerritoryAsync(
        string? queryParent, TerritorialEntityAccess access, CancellationToken token)
    {
        int? parent = null;
        if (queryParent is not null)
        {
            if (!TerritorialEntityRoutes.TryPositiveId(queryParent, out var id) ||
                await TerritorialEntityData.FindTerritoryAsync(Db, id, token) is null)
            {
                token.ThrowIfCancellationRequested();
                Message = "Родительская территория не найдена или недоступна.";
                return null;
            }
            parent = id;
        }
        if (access.TerritoryInsert)
            return new TerritorialEntityRecord { ParentId = parent };
        Message = "Создание территории сейчас запрещено.";
        return null;
    }

    private void ApplyTypes(TerritorialEntityOption[] types)
    {
        _recordAvailable = true;
        _types = types;
        _phoneGridOptions.DynamicContext = _id > 0
            ? new(TerritorialEntityRoutes.PhoneListContext, "КодТерритории", _id, "areaid")
            : null;
        foreach (var option in new ClayInputOptions[] { _typeOptions, _classificationOptions, _nameOptions, _alternateNameOptions,
            _captionOptions, _alternateCaptionOptions, _abbreviationOptions, _countryOptions, _directionOptions })
            option.ReadOnly = !Editable;
    }

    private Task ChangeAsync(int generation, Func<TerritorialEntityRecord, TerritorialEntityRecord> update) =>
        Draft is { } current ? ChangeDraftAsync(generation, current with { Record = update(current.Record) }) : Task.CompletedTask;

    private Task ChangeTypeAsync(int generation, int? value) =>
        ChangeAsync(generation, record => record with { Type = (ТипыТерриитории)(value ?? 0) });

    private Task ChangeClassificationAsync(int generation, string? value) =>
        Draft is { } current ? ChangeDraftAsync(generation, current with { Classification = value }) : Task.CompletedTask;

    private Task ChangeDraftAsync(int generation, FormState draft)
    {
        if (generation != EditorGeneration || DraftInputSuppressed || !Editable || draft == Draft)
            return Task.CompletedTask;
        if (Validation.Count > 0) Validation = ValidateDraft(draft, out _);
        return UpdateDraftAsync(draft);
    }

    private static IReadOnlyList<string> ValidateDraft(FormState draft, out TerritorialEntityRecord record)
    {
        var parsed = TerritorialEntityRules.TryParseCountryClassification(draft.Classification, out var classification);
        record = draft.Record with { CountryClassification = classification };
        var errors = TerritorialEntityRules.Validate(record).ToList();
        if (!parsed) errors.Add("Код ОКСМ должен быть положительным целым числом.");
        return errors;
    }

    private void RefreshFieldNotifications()
    {
        if (Draft is { } draft) Validation = ValidateDraft(draft, out _);
    }

    private async Task SaveAsync(bool close)
    {
        if (Busy || Draft is not { } draft || Clean is not { } original || CurrentUser is not { } actor) return;
        if (!Dirty && !close) return;
        if (!Editable)
        {
            if (!Dirty && close) await CloseAsync();
            return;
        }
        if (Dirty && !CanCommit) return;
        Validation = ValidateDraft(draft, out var record);
        if (Validation.Count != 0) return;
        if (!Dirty) { await CloseAsync(); return; }
        var creating = _id == 0;
        TerritorialEntityRecord? saved = null;
        if (!await ExecuteTerritoryWriteAsync(creating ? "territory.create" : "territory.update", async principal =>
            saved = creating
                ? await TerritorialEntityData.CreateTerritoryAsync(Db, principal, actor.Id, record, Lifetime)
                : await TerritorialEntityData.UpdateTerritoryAsync(Db, principal, actor.Id, original.Record, record, Lifetime)))
            return;
        AcceptCommitted(draft, ToFormState(saved!));
        if (creating)
        {
            _id = saved!.Id;
            ApplyTypes(_types);
        }
        await AfterDraftCleanupAsync(() => CompleteWriteAsync(creating && !close ? saved!.Id : null, close, "Запись сохранена"));
    }

    private async Task DeleteTerritoryAsync()
    {
        if (!CanDeleteTerritory || !CanCommit || Dirty || Clean is not { } original ||
            CurrentUser is not { } actor) return;
        var generation = EditorGeneration;
        if (!await ConfirmTerritoryDeleteAsync() ||
            generation != EditorGeneration || CurrentUser?.Id != actor.Id ||
            !CanDeleteTerritory || !CanCommit || Dirty || !ReferenceEquals(Clean, original))
            return;

        Validation = [];
        if (!await ExecuteTerritoryWriteAsync("territory.delete", principal =>
            TerritorialEntityData.DeleteTerritoryAsync(Db, principal, actor.Id, original.Record, Lifetime)))
            return;
        _recordAvailable = false;
        await AfterDraftCleanupAsync(() => CompleteWriteAsync(null, close: true, "Запись удалена"));
    }

    private async Task<bool> ConfirmTerritoryDeleteAsync()
    {
        const string title = "Сообщение";
        var parameters = new DialogParameters<ConfirmDialog>
        {
            { dialog => dialog.Title, title },
            { dialog => dialog.Message, "Вы уверены, что хотите удалить информацию о территории?" },
            { dialog => dialog.ConfirmText, "Да" },
            { dialog => dialog.CancelText, "Нет" },
        };
        var dialog = await Dialogs.ShowExAsync<ConfirmDialog>(title, parameters,
            new DialogOptionsEx { DragMode = MudDialogDragMode.Simple, BackdropClick = false, CloseOnEscapeKey = true });
        return await dialog.Result is { Canceled: false };
    }

    private async Task<bool> ExecuteTerritoryWriteAsync(string operation, Func<string?, Task> write)
    {
        var generation = EditorGeneration;
        _errorMessage = null;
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
            _errorMessage = Message;
        return result;
    }

    /// <inheritdoc />
    protected override bool IsDomainRejection(Exception exception) => exception is TerritorialEntityRuleException;

    private Task CompleteWriteAsync(int? createdId, bool close, string resultMessage)
        => CompleteParentAwareWriteAsync(resultMessage, () => LeaveAfterConfirmedWriteAsync(createdId, close));

    private async Task LeaveAfterConfirmedWriteAsync(int? createdId, bool close)
    {
        var generation = EditorGeneration;
        if ((close || createdId is not null) && EditorDraftRegistration is { } registration)
        {
            bool Current() => generation == EditorGeneration && !Lifetime.IsCancellationRequested &&
                ReferenceEquals(EditorDraftRegistration, registration);
            try
            {
                var scope = await registration.ReadEditorScopeAsync("main", Lifetime);
                if (!Current()) return;
                if (Dirty || scope.HasRaw)
                {
                    Message = "Запись подтверждена. Более поздний ввод остался в открытой карточке.";
                    return;
                }
            }
            catch (Exception exception) when (exception is JSException or InvalidOperationException or OperationCanceledException)
            {
                if (Current()) Message = "Запись подтверждена. Не удалось проверить более поздний ввод. Форма оставлена открытой.";
                return;
            }
        }
        if (close)
            await CloseAsync();
        else if (createdId is int id)
            NavigateAfterConfirmedWrite(TerritorialEntityRoutes.TerritoryEdit(id));
            else if (!Dirty) await RefreshAsync();
    }

    [Inject] private IConfiguration Configuration { get; set; } = null!;

    private string? ExportUrl(int id)
    {
        var link = Clayzor.Lib.Web.Menu.Queries.InventoryMenuUrlBuilder.BuildCardLink("@URI_export_dir",
            id.ToString(CultureInfo.InvariantCulture), Configuration, Navigation.Uri);
        if (link.Href is null) return null;
        var url = new UriBuilder(link.Href);
        var query = System.Web.HttpUtility.ParseQueryString(url.Query);
        query["DirOU"] = "15";
        url.Query = query.ToString();
        return url.Uri.AbsoluteUri;
    }

    private bool _exportDialogOpen;

    private async Task OpenExportAsync()
    {
        if (_exportDialogOpen || Busy || Loading || Clean?.Record.Id is not int id || id <= 0 || ExportUrl(id) is not { } url) return;
        var generation = EditorGeneration;
        bool Current() => generation == EditorGeneration && !Lifetime.IsCancellationRequested && Clean?.Record.Id == id;
        _exportDialogOpen = true;
        try
        {
            var actor = await Clayzor.Lib.Entities.Inventory.Employee.GetCurrentAsync(Db, await ReadPrincipalAsync(), Lifetime);
            if (!Current()) return;
            if (actor is null || actor.Id != CurrentUser?.Id || await TerritorialEntityData.ReadTerritoryAsync(Db, id, Lifetime) is null)
            {
                if (Current()) Message = "Территория недоступна для экспорта.";
                return;
            }
            if (!Current() || actor.Id != CurrentUser?.Id) return;
            var parameters = new DialogParameters<TerritoryExportDialog> { { d => d.Url, url } };
            var dialog = await Dialogs.ShowExAsync<TerritoryExportDialog>("Выполнить экспорт в 1С", parameters,
                new DialogOptionsEx { DragMode = MudDialogDragMode.Simple, MaxWidth = MaxWidth.Small,
                    FullWidth = true, BackdropClick = false, CloseOnEscapeKey = true });
            if (!Current())
                dialog.Close(DialogResult.Cancel());
            else
                await dialog.Result;
        }
        catch (OperationCanceledException) when (!Current()) { }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            if (Current()) Message = "Не удалось открыть экспорт территории.";
        }
        finally { _exportDialogOpen = false; }
    }

    private async Task OpenPhoneAsync()
    {
        if (_id <= 0 || !Access.PhoneInsert) return;
        var id = _id;
        var generation = EditorGeneration;
        bool Current() => generation == EditorGeneration && !Lifetime.IsCancellationRequested && _id == id && Access.PhoneInsert;
        try
        {
            if (_refreshReference is null)
            {
                var reference = DotNetObjectReference.Create(this);
                try
                {
                    await JS.InvokeVoidAsync("clayFormWindow.registerRefresh", Lifetime, _refreshRegistrationId, reference);
                    _refreshReference = reference;
                }
                catch
                {
                    reference.Dispose();
                    throw;
                }
            }
            if (Current() && !await WindowService.OpenAsync(Navigation.ToAbsoluteUri(TerritorialEntityRoutes.PhoneCreate(id)).AbsoluteUri,
                    "territory-phone-code", Lifetime, refreshRegistrationId: _refreshRegistrationId) && Current())
                Message = "Браузер заблокировал окно телефонного кода.";
        }
        catch (Exception e) when (e is JSException or InvalidOperationException or OperationCanceledException)
        {
            if (Current()) Message = "Не удалось открыть окно телефонного кода.";
        }
    }

    private readonly string _refreshRegistrationId = Guid.NewGuid().ToString("N");
    private DotNetObjectReference<TerritorialEntityForm>? _refreshReference;

    /// <summary>Перечитывает только телефонные коды после сохранения дочерней карточки.</summary>
    [JSInvokable]
    public async Task<bool> RefreshFromChildAsync()
    {
        var refreshed = false;
        await InvokeAsync(async () =>
        {
            var generation = EditorGeneration;
            if (_phoneGrid is { } grid)
                refreshed = await grid.RefreshFromChildAsync() &&
                    generation == EditorGeneration && ReferenceEquals(grid, _phoneGrid);
        });
        return refreshed;
    }

    /// <inheritdoc />
    public override async ValueTask DisposeAsync()
    {
        if (_refreshReference is not null)
        {
            try { await JS.InvokeVoidAsync("clayFormWindow.unregisterRefresh", _refreshRegistrationId); }
            catch (JSDisconnectedException) { }
            _refreshReference.Dispose();
        }
        await base.DisposeAsync();
    }
}
