using System.Globalization;
using Clayzor.Lib.DALC;
using Clayzor.Lib.Entities.Inventory;
using Clayzor.Lib.Entities;
using Clayzor.Lib.Entities.TerritorialEntity;
using Clayzor.Lib.Entities.Tree;
using Clayzor.Lib.Web.Controls.Components.Grid;
using Clayzor.Lib.Web.Controls.Components.Tree;
using Clayzor.Lib.Web.Controls.Components.Tree.Models;
using Clayzor.Lib.Web.Controls.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.JSInterop;
using MudBlazor;

namespace Kesco.App.Web.Inventory.Components.Pages.TerritorialEntity;

/// <summary>Ленивая навигация по территориям с metadata-списками выбранного узла.</summary>
public partial class TerritorialEntitySearch : IAsyncDisposable, Clayzor.Lib.Web.Controls.Components.Tree.State.IClayTreeStateStore
{
    /// <summary>Режим вызова поиска.</summary>
    [SupplyParameterFromQuery(Name = "return")] public string? ReturnMode { get; set; }
    /// <summary>Один или несколько ограничивающих корней.</summary>
    [SupplyParameterFromQuery(Name = "rootids")] public string? RootIds { get; set; }
    /// <summary>Один ограничивающий корень.</summary>
    [SupplyParameterFromQuery(Name = "root")] public string? Root { get; set; }
    /// <summary>Старый псевдоним корня.</summary>
    [SupplyParameterFromQuery(Name = "parent")] public string? Parent { get; set; }
    /// <summary>Корреляция с ожидающим общим окном выбора.</summary>
    [SupplyParameterFromQuery(Name = "requestId")] public string? RequestId { get; set; }
    /// <summary>Origin ожидающего окна. Принимается только точный origin данного приложения.</summary>
    [SupplyParameterFromQuery(Name = "returnOrigin")] public string? ReturnOrigin { get; set; }

    /// <summary>Код территории из общей ссылки вложенного грида.</summary>
    [SupplyParameterFromQuery(Name = "sharedArea")] public string? SharedArea { get; set; }
    /// <summary>Вкладка вложенного грида из общей ссылки.</summary>
    [SupplyParameterFromQuery(Name = "sharedPane")] public string? SharedPane { get; set; }

    [Inject] private DbManager Db { get; set; } = null!;
    [Inject] private AuthenticationStateProvider Authentication { get; set; } = null!;
    [Inject] private IConfiguration Configuration { get; set; } = null!;
    [Inject] private NavigationManager Navigation { get; set; } = null!;
    [Inject] private ClayFormWindowService WindowService { get; set; } = null!;
    [Inject] private IJSRuntime JS { get; set; } = null!;

    private readonly CancellationTokenSource _lifetime = new();
    private readonly SemaphoreSlim _viewRefresh = new(1, 1);
    private readonly string _registrationId = Guid.NewGuid().ToString("N");
    private DotNetObjectReference<TerritorialEntitySearch>? _reference;
    private Employee? CurrentUser { get; set; }
    private ClayTreeOptions? _treeOptions;
    private ClayTreeView? _tree;
    private TerritorialEntityTreeSource? _source;
    private ClayTreeNode? _active;
    private string? _gridKey;
    private ClayGridOptions? _gridOptions;
    private ClayGrid<IClayGridRow>? _metadataGrid;
    private bool _refreshRegistered;
    private string? _message;
    private string? _failureMessage;
    private bool _initialLoadFailed;
    private string? _treeRefreshError;
    private string? _paneRefreshError;
    private int? _total;
    private bool _loading = true;
    private bool _phoneCodes;
    private bool _canAddTerritory;
    private bool _disposed;
    private bool _loadPending;
    [SupplyParameterFromQuery(Name = "selectedids")] public string? SelectedIdsQuery { get; set; }
    private bool _items;
    private readonly SortedSet<int> _checked = [];
    private string? _selectionStorageKey;
    private bool _changingSelection;
    private TerritoryViewState? _viewState;
    private int _clid;
    private bool _persistView;
    private string? _windowViewKey;
    private long _generation;
    private string? _context;
    private bool _focusPending, _focusReady;

    /// <inheritdoc />
    protected override void OnParametersSet()
    {
        var context = Navigation.Uri;
        if (_context == context) return;
        _context = context;
        ResetContext();
    }

    private void ResetContext()
    {
        _generation++;
        _windowViewKey = null;
        _persistView = false;
        _clid = 0;
        _viewState = null;
        _checked.Clear();
        _selectionStorageKey = null;
        _loadPending = true;
        _focusReady = false;
        _focusPending = true;
        _loading = true;
        _message = null;
        _failureMessage = null;
        _initialLoadFailed = false;
        _treeRefreshError = null;
        _paneRefreshError = null;
        _total = null;
        _canAddTerritory = false;
        _treeOptions = null;
        _source = null;
        ResetNode();
    }

    private void ShowFailure(string message) => _message = _failureMessage = message;

    /// <inheritdoc />
    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (!_loadPending)
        {
            if (_focusPending && _tree != null && !_loading)
            {
                // Первый рендер QuickSearch получает ещё пустой @ref дерева.
                if (!_focusReady)
                {
                    _focusReady = true;
                    StateHasChanged();
                    return;
                }
                _focusPending = false;
                await JS.InvokeAsync<bool>("clayGridInline.focusFirst", ".territorial-search-tree-actions .clay-tree-quick-search input");
            }
            if (ReturnMode is null && _treeOptions is not null)
            {
                try { await EnsureRefreshRegistrationAsync(); }
                catch (Exception ex) when (ex is JSException or InvalidOperationException or OperationCanceledException) { }
            }
            return;
        }
        _loadPending = false;
        var generation = _generation;
        if (!IsCurrent(generation)) return;
        try
        {
            if (!TerritorialEntityRoutes.TryRoots(RootIds, Root, Parent, out var roots))
            {
                _message = "Некорректное ограничение корней дерева.";
                return;
            }
            if (ReturnMode is not (null or "1" or "2"))
            {
                _message = "Неизвестный режим выбора территории.";
                return;
            }
            var identity = (await Authentication.GetAuthenticationStateAsync()).User.Identity;
            var user = await Employee.GetCurrentWithRolesAsync(Db, identity?.IsAuthenticated == true ? identity.Name : null, _lifetime.Token);
            if (!IsCurrent(generation)) return;
            CurrentUser = user;
            if (CurrentUser is null)
            {
                _message = "Не удалось подтвердить текущего сотрудника.";
                return;
            }
            var access = await TerritorialEntityData.ReadAccessAsync(Db, CurrentUser, _lifetime.Token);
            if (_disposed || generation != _generation) return;
            if (ReturnMode == "2")
            {
                if (!TerritorialEntityRoutes.IsAllowedReturn(RequestId, ReturnOrigin, Navigation.BaseUri, Configuration) ||
                    !TerritorialEntityRoutes.TrySelectedIds(SelectedIdsQuery, out var initial))
                {
                    _message = "Некорректный запрос множественного выбора.";
                    return;
                }
                var storageKey = $"territory-selection:{CurrentUser.Id}:{RequestId}:{string.Join(',', roots ?? [])}";
                var stored = await JS.InvokeAsync<string?>("sessionStorage.getItem", _lifetime.Token, storageKey);
                if (!IsCurrent(generation)) return;
                var invalidStorage = stored is not null && !TerritorialEntityRoutes.TrySelectedIds(stored, out initial);
                var available = !invalidStorage && await TerritorialEntityData.SelectionInScopeAsync(Db, initial, roots, _lifetime.Token);
                if (!IsCurrent(generation)) return;
                if (!available)
                {
                    _message = "Сохранённый выбор содержит недоступную территорию.";
                    return;
                }
                _checked.UnionWith(initial);
                _selectionStorageKey = storageKey;
            }
            List<ClayTreeMenuItem> actions = [];
            if (ReturnMode is null && roots is null && access.TerritoryInsert)
            {
                _canAddTerritory = true;
                actions.Add(new()
                {
                    Label = "Добавить дочернюю",
                    Icon = Icons.Material.Filled.Add,
                    OnExecute = node => node.RawId is int id && id > 0 ? OpenNewTerritoryAsync(id) : Task.CompletedTask,
                });
            }
            if (ReturnMode is null && (access.TerritoryUpdate || access.TerritoryDelete))
                actions.Add(new() { Label = access.TerritoryUpdate ? "Редактировать" : "Карточка",
                    Icon = Icons.Material.Filled.Edit, OnExecute = OpenTerritoryAsync });
            if (ReturnMode == "1" && TerritorialEntityRoutes.IsAllowedReturn(RequestId, ReturnOrigin, Navigation.BaseUri, Configuration))
                actions.Add(new() { Label = "Выбрать значение", Icon = Icons.Material.Filled.Check,
                    OnExecute = node => IsCurrent(generation) ? ReturnAsync(node) : Task.CompletedTask });
            else if (ReturnMode == "1") _message = "Не подтверждён запрос окна выбора. Вернитесь в вызывающую форму.";

            _source = new(Db, roots, total => _ = InvokeAsync(() =>
            {
                if (_disposed || generation != _generation) return;
                _total = total;
                _treeRefreshError = null;
                if (total is not null) ResetNode();
                StateHasChanged();
            }));
            if (_disposed || generation != _generation) return;
            var query = Clayzor.Lib.Web.Controls.Services.ClayPageQuery.Parse(new Uri(Navigation.Uri),
                "CLID", "return", "rootids", "root", "parent", "requestId", "returnOrigin", "sharedArea", "sharedPane", "selectedids", "returnFormat", "returnAck");
            _items = query.TryGetValue("returnFormat", out var format) && format == "items";
            if (format.Count != 0 && !_items && format != "ids") throw new FormatException("Неверный формат возврата.");
            _persistView = ReturnMode is null && roots is null && query.Keys.All(key => key == "CLID") &&
                (!query.TryGetValue("CLID", out var clid) || int.TryParse(clid, out _clid) && _clid >= 0);
            if (!_persistView)
            {
                var contextHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                    System.Text.Encoding.UTF8.GetBytes(new Uri(Navigation.Uri).GetLeftPart(UriPartial.Path) +
                        Microsoft.AspNetCore.Http.QueryString.Create(query))));
                _windowViewKey = $"territory-view:{CurrentUser.Id}:{contextHash}";
            }
            if (ReturnMode is null && (SharedArea is not null || SharedPane is not null))
            {
                await RestoreSharedPaneAsync(roots, generation);
            }
            else
            {
                var state = _windowViewKey is null ? await TerritorialEntityData.LoadViewStateAsync(Db, _clid, _lifetime.Token)
                    : TerritoryViewState.Read(await JS.InvokeAsync<string?>("sessionStorage.getItem", _lifetime.Token, _windowViewKey));
                if (_disposed || generation != _generation) return;
                var ids = new[] { state?.Anchor, state?.Selected }.OfType<int>().Distinct().ToArray();
                if (state is not null && await TerritorialEntityData.SelectionInScopeAsync(Db, ids, roots, _lifetime.Token))
                {
                    var item = state.Selected is int key ? await TerritorialEntityData.FindTerritoryAsync(Db, key, _lifetime.Token) : null;
                    if (_disposed || generation != _generation) return;
                    _viewState = state;
                    if (item is not null)
                    {
                        _active = ToPaneNode(item);
                        _phoneCodes = IsCity(_active) || state.PhoneCodes;
                        UpdateGrid(item.Id);
                    }
                }
            }
            if (_disposed || generation != _generation) return;
            _treeOptions = new()
            {
                SelectionMode = ReturnMode == "2" ? ClayTreeSelectionMode.Multiple : ClayTreeSelectionMode.Single,
                IsChecked = node => node.RawId is int key && _checked.Contains(key),
                ToggleCheckedAsync = node => IsCurrent(generation) ? ToggleCheckedAsync(node) : Task.CompletedTask,
                EnableDragDrop = ReturnMode is null && roots is null && access.TerritoryUpdate,
                ReparentNodeAsync = ReparentNodeAsync,
                TreeId = "territorial-search", SelectSql = TerritorialEntityData.TreeSource,
                HierarchyMode = ClayTreeHierarchyMode.ParentKey,
                Schema = new() { IdColumn = "Id", TextColumn = "Text", ParentColumn = "ParentId", LeftColumn = "Left", RightColumn = "Right" },
                LoadStatePathAsync = key => TerritorialEntityRoutes.TryPositiveId(key, out var id)
                    ? TerritorialEntityData.ReadPathAsync(Db, id, roots, _lifetime.Token)
                    : Task.FromResult<IReadOnlyList<string>>([]),
                PersistExpandedState = true, OrderBy = "[Text], [Id]", ShowLines = true, ShowFilterToolbar = false, CustomMenuItems = actions,
                FilterColumns =
                [
                    new() { SqlName = "Id", DisplayName = "Код территории", ColumnType = ColumnType.Number, UrlKey = "codearea" },
                    new() { SqlName = "Text", DisplayName = "Территория", ColumnType = ColumnType.Text, UrlKey = "search" },
                ],
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (IsCurrent(generation))
            {
                _initialLoadFailed = true;
                ShowFailure("Не удалось загрузить дерево территорий.");
            }
        }
        finally
        {
            if (!_disposed && generation == _generation)
            {
                _loading = false;
                StateHasChanged();
            }
        }
    }

    private static bool IsCity(ClayTreeNode node) => node.Raw.TryGetValue("Type", out var type) &&
        type is ТипыТерриитории.Населённые_пункты;

    private static ClayTreeNode ToPaneNode(TerritorialEntityLookup item) => new()
    {
        Id = item.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
        RawId = item.Id,
        Text = item.Name,
        Raw = new Dictionary<string, object?> { ["Type"] = item.Type },
    };

    private Task OpenTreeFilterAsync() => _tree?.OpenFilterDialogAsync() ?? Task.CompletedTask;

    private Task ClearTreeFilterAsync() => _tree?.ClearFilterAsync() ?? Task.CompletedTask;

    private Task SelectNodeAsync(ClayTreeNode node)
    {
        if (node.RawId is not int id || id <= 0) return Task.CompletedTask;
        _active = node;
        _paneRefreshError = null;
        if (IsCity(node)) _phoneCodes = true;
        UpdateGrid(id);
        return SavePaneAsync();
    }

    private void ResetNode()
    {
        _active = null;
        _gridKey = null;
        _gridOptions = null;
        _metadataGrid = null;
        _phoneCodes = false;
        _paneRefreshError = null;
    }

    private async Task ShowPhoneCodes(bool enabled)
    {
        if (_active?.RawId is not int id) return;
        _phoneCodes = enabled;
        _paneRefreshError = null;
        UpdateGrid(id);
        await SavePaneAsync();
    }

    private async Task RestoreSharedPaneAsync(IReadOnlyList<int>? roots, long generation)
    {
        if (!int.TryParse(SharedArea, NumberStyles.None, CultureInfo.InvariantCulture, out var id) ||
            id <= 0 || SharedPane is not ("phone" or "children"))
        {
            _message = "Некорректная область общей ссылки.";
            return;
        }
        var allowed = await TerritorialEntityData.SelectionInScopeAsync(Db, [id], roots, _lifetime.Token);
        if (!IsCurrent(generation)) return;
        var row = allowed ? await TerritorialEntityData.FindTerritoryAsync(Db, id, _lifetime.Token) : null;
        if (!IsCurrent(generation)) return;
        if (row is null)
        {
            _message = "Территория из общей ссылки недоступна.";
            return;
        }
        _active = ToPaneNode(row);
        _phoneCodes = SharedPane == "phone";
        if (IsCity(_active) && !_phoneCodes)
        {
            ResetNode();
            _message = "Список дочерних территорий для выбранной территории недоступен.";
            return;
        }
        _viewState = new(null, id, _phoneCodes);
        UpdateGrid(id);
    }

    private void UpdateGrid(int id)
    {
        var query = _phoneCodes ? Запросы.Телефонные_коды : Запросы.Территории;
        var key = $"{(int)query}:{id}";
        if (_gridKey == key) return;
        _gridKey = key;
        var shareContext = new Dictionary<string, string>
        {
            ["sharedArea"] = id.ToString(CultureInfo.InvariantCulture),
            ["sharedPane"] = _phoneCodes ? "phone" : "children",
        };
        if (TerritorialEntityRoutes.TryRoots(RootIds, Root, Parent, out var roots) && roots is not null)
            shareContext["rootids"] = string.Join(',', roots.Select(root => root.ToString(CultureInfo.InvariantCulture)));
        _gridOptions = new ClayGridOptions
        {
            Id = _phoneCodes ? "territorial-phone-code-list" : "territorial-entity-list",
            Dynamic = true,
            DynamicGridId = (int)query,
            DynamicContext = _phoneCodes
                ? new(TerritorialEntityRoutes.PhoneListContext, "КодТерритории", id, "areaid")
                : new(0, "Parent", id, "parent"),
            SharedHostContext = shareContext,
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
            RegisterChildRefresh = false,
        };
    }

    private Task OpenRootTerritoryAsync() => OpenNewTerritoryAsync(null);

    private async Task EnsureRefreshRegistrationAsync()
    {
        if (_refreshRegistered || _disposed) return;
        await JS.InvokeVoidAsync("clayFormWindow.registerRefresh", _lifetime.Token, _registrationId,
            _reference ??= DotNetObjectReference.Create(this));
        _refreshRegistered = true;
    }

    private async Task OpenNewTerritoryAsync(int? parent)
    {
        if (!_canAddTerritory || _loading || _disposed) return;
        var route = TerritorialEntityRoutes.TerritoryEdit(parent ?? 0, addChild: parent.HasValue);
        await OpenTerritoryWindowAsync(route, $"territory-create-{parent ?? 0}");
    }

    private async Task OpenTerritoryAsync(ClayTreeNode node)
    {
        if (node.RawId is not int id || id <= 0) return;
        await OpenTerritoryWindowAsync(TerritorialEntityRoutes.TerritoryEdit(id), "territory-form");
    }

    private async Task OpenTerritoryWindowAsync(string route, string window)
    {
        if (ReturnMode is not null || _loading || _disposed || _moving) return;
        var generation = _generation;
        try
        {
            await EnsureRefreshRegistrationAsync();
            if (!IsCurrent(generation)) return;
            if (!await WindowService.OpenAsync(Navigation.ToAbsoluteUri(route).AbsoluteUri, window, _lifetime.Token,
                    refreshRegistrationId: _registrationId) && IsCurrent(generation)) _message = "Браузер заблокировал окно территории.";
        }
        catch (OperationCanceledException) when (!IsCurrent(generation)) { }
        catch (Exception ex) when (ex is JSException or InvalidOperationException)
        {
            if (IsCurrent(generation)) ShowFailure("Не удалось открыть карточку территории.");
        }
    }

    private async Task ToggleCheckedAsync(ClayTreeNode node)
    {
        if (_returning || _changingSelection || ReturnMode != "2" || _selectionStorageKey is not { } storageKey ||
            node.RawId is not int id || id <= 0) return;
        var generation = _generation;
        _changingSelection = true;
        try
        {
            if (!_checked.Remove(id))
            {
                if (!TerritorialEntityRoutes.TryRoots(RootIds, Root, Parent, out var roots)) return;
                var selected = await TerritorialEntityData.SelectTreeBranchAsync(Db, id, _checked.ToArray(), roots, _lifetime.Token);
                if (!IsCurrent(generation)) return;
                if (selected is null) { _message = "Выбранная территория больше недоступна."; return; }
                if (selected.Count > 1000) { _message = "Можно выбрать до 1000 территорий."; return; }
                _checked.Clear();
                _checked.UnionWith(selected);
            }
            _message = null;
            await JS.InvokeVoidAsync("sessionStorage.setItem", _lifetime.Token, storageKey, string.Join(',', _checked));
        }
        catch (OperationCanceledException) when (!IsCurrent(generation)) { }
        catch (JSException)
        {
            if (IsCurrent(generation)) _message = "Выбор доступен в окне, но сохранить его в браузере не удалось.";
        }
        catch (Exception)
        {
            if (IsCurrent(generation)) ShowFailure("Не удалось проверить связанные территории. Выбор не изменён.");
        }
        finally
        {
            _changingSelection = false;
            if (IsCurrent(generation)) StateHasChanged();
        }
    }

    private async Task ReturnMultipleAsync()
    {
        if (_returning || _changingSelection || _selectionStorageKey is null || ReturnMode != "2" ||
            !TerritorialEntityRoutes.IsAllowedReturn(RequestId, ReturnOrigin, Navigation.BaseUri, Configuration)) return;
        var ids = _checked.ToArray();
        var generation = _generation;
        _returning = true;
        try
        {
            if (!TerritorialEntityRoutes.TryRoots(RootIds, Root, Parent, out var roots) ||
                !await TerritorialEntityData.SelectionInScopeAsync(Db, ids, roots, _lifetime.Token))
            {
                if (IsCurrent(generation)) _message = "Одна из выбранных территорий больше недоступна.";
                return;
            }
            if (!IsCurrent(generation)) return;
            object payload = _items ? await TerritorialEntityData.SelectionItemsAsync(Db, ids, roots, _lifetime.Token) : ids;
            if (!IsCurrent(generation)) return;
            if (!await JS.InvokeAsync<bool>("claySelectAdvancedSearch.returnValue", _lifetime.Token, RequestId, payload) &&
                IsCurrent(generation)) ShowFailure("Не удалось вернуть выбор в вызывающее окно.");
        }
        catch (Exception)
        {
            if (IsCurrent(generation)) ShowFailure("Не удалось проверить или передать выбранные территории.");
        }
        finally { _returning = false; }
    }

    Task<ClayTreeState?> Clayzor.Lib.Web.Controls.Components.Tree.State.IClayTreeStateStore.LoadAsync(string treeId, CancellationToken ct) =>
        Task.FromResult(_viewState is null ? null : new ClayTreeState
        {
            LastExpandedId = _viewState.Anchor?.ToString(),
            SelectedIds = _viewState.Selected is int selected ? [selected.ToString()] : [],
        });

    async Task Clayzor.Lib.Web.Controls.Components.Tree.State.IClayTreeStateStore.SaveAsync(string treeId, ClayTreeState state, CancellationToken ct)
    {
        if ((!_persistView && _windowViewKey is null) || _total.HasValue || _disposed) return;
        _viewState = new(int.TryParse(state.LastExpandedId, out var anchor) ? anchor : null,
            int.TryParse(state.SelectedIds.FirstOrDefault(), out var selected) ? selected : null, _phoneCodes);
        await PersistViewAsync(_viewState);
    }

    private async Task SavePaneAsync()
    {
        if ((!_persistView && _windowViewKey is null) || _total.HasValue || _disposed) return;
        _viewState = new(_viewState?.Anchor, _active?.RawId as int?, _phoneCodes);
        await PersistViewAsync(_viewState);
    }

    private async Task PersistViewAsync(TerritoryViewState state)
    {
        var generation = _generation;
        try
        {
            if (_windowViewKey is { } key) await JS.InvokeVoidAsync("sessionStorage.setItem", _lifetime.Token, key, state.Serialize());
            else await TerritorialEntityData.SaveViewStateAsync(Db, _clid, state, _lifetime.Token);
        }
        catch (Exception)
        {
            if (IsCurrent(generation)) _message = "Не удалось сохранить состояние дерева.";
        }
    }

    private async Task ResetViewAsync()
    {
        ResetNode();
        _viewState = null;
        await SavePaneAsync();
    }

    private bool _returning;

    private async Task ReturnAsync(ClayTreeNode node)
    {
        if (_returning || ReturnMode != "1" || node.RawId is not int id || id <= 0 ||
            !TerritorialEntityRoutes.IsAllowedReturn(RequestId, ReturnOrigin, Navigation.BaseUri, Configuration)) return;
        var generation = _generation;
        _returning = true;
        try
        {
            if (!TerritorialEntityRoutes.TryRoots(RootIds, Root, Parent, out var roots) ||
                !await TerritorialEntityData.SelectionInScopeAsync(Db, [id], roots, _lifetime.Token))
            {
                if (!_disposed && generation == _generation) _message = "Выбранная территория больше недоступна.";
                return;
            }
            if (_disposed || generation != _generation) return;
            object payload = _items ? await TerritorialEntityData.SelectionItemsAsync(Db, [id], roots, _lifetime.Token) : id;
            if (!IsCurrent(generation)) return;
            if (!await JS.InvokeAsync<bool>("claySelectAdvancedSearch.returnValue", _lifetime.Token, RequestId, payload) &&
                IsCurrent(generation)) ShowFailure("Не удалось передать выбранную территорию в вызывающее окно.");
        }
        catch (OperationCanceledException) when (_disposed) { }
        catch (Exception)
        {
            if (IsCurrent(generation)) ShowFailure("Не удалось проверить или передать выбранную территорию.");
        }
        finally { _returning = false; }
    }

    private async Task CloseAsync()
    {
        if (_returning || _changingSelection) return;
        var generation = _generation;
        _returning = true;
        try
        {
            if (ReturnMode == "2" && _selectionStorageKey is { } storageKey)
            {
                _checked.Clear();
                try { await JS.InvokeVoidAsync("sessionStorage.removeItem", _lifetime.Token, storageKey); }
                catch (JSException) { }
            }
            if (IsCurrent(generation)) await JS.InvokeVoidAsync("clayModelEquipmentForm.close", _lifetime.Token);
        }
        catch (Exception ex) when (ex is JSException or InvalidOperationException or OperationCanceledException)
        {
            if (IsCurrent(generation)) ShowFailure("Не удалось закрыть окно выбора.");
        }
        finally { _returning = false; }
    }

    private async Task ReloadTreeAsync() =>
        await RefreshViewAsync(_generation, reloadTree: true);

    private bool IsCurrent(long generation) => !_disposed && generation == _generation;

    private async Task RefreshViewAsync(long generation, bool reloadTree)
    {
        await _viewRefresh.WaitAsync();
        try
        {
            if (!IsCurrent(generation)) return;
            await RefreshActivePaneAsync(generation);
            if (!reloadTree || !IsCurrent(generation) || _tree is not IClayTreeView tree) return;

            // ReloadAsync reloads roots and would replace the current filtered projection.
            _treeRefreshError = _total.HasValue
                ? "Чтобы обновить отфильтрованное дерево, примените фильтр повторно."
                : null;
            if (_treeRefreshError is not null) return;
            try { await tree.ReloadAsync(); }
            catch (Exception)
            {
                if (IsCurrent(generation)) _treeRefreshError = "Не удалось обновить дерево территорий. Повторите обновление.";
            }
        }
        finally { _viewRefresh.Release(); }
    }

    private async Task RefreshActivePaneAsync(long generation)
    {
        var active = _active;
        if (active?.RawId is not int id) return;
        string? expectedGridKey = null;
        try
        {
            if (!TerritorialEntityRoutes.TryRoots(RootIds, Root, Parent, out var roots)) return;
            var item = await TerritorialEntityData.SelectionInScopeAsync(Db, [id], roots, _lifetime.Token)
                ? await TerritorialEntityData.FindTerritoryAsync(Db, id, _lifetime.Token)
                : null;
            if (!IsCurrent(generation) || !ReferenceEquals(active, _active)) return;

            if (item is null)
            {
                ResetNode();
                if (_viewState?.Selected == id)
                    _viewState = _viewState with { Selected = null, PhoneCodes = false };
                return;
            }

            var previousGridKey = _gridKey;
            active = _active = ToPaneNode(item);
            if (IsCity(active)) _phoneCodes = true;
            UpdateGrid(id);
            _paneRefreshError = null;
            if (_gridKey is not { } gridKey || gridKey != previousGridKey) return;
            expectedGridKey = gridKey;
            if (!IsCurrent(generation) || !ReferenceEquals(active, _active) || _gridKey != gridKey) return;
            if (_metadataGrid is null || !await _metadataGrid.RefreshFromChildAsync())
                SetPaneRefreshError(generation, active, gridKey);
        }
        catch (Exception)
        {
            SetPaneRefreshError(generation, active, expectedGridKey);
        }
    }

    private void SetPaneRefreshError(long generation, ClayTreeNode active, string? expectedGridKey)
    {
        if (IsCurrent(generation) && ReferenceEquals(active, _active) &&
            (expectedGridKey is null || _gridKey == expectedGridKey))
            _paneRefreshError = "Не удалось обновить список и сведения о территории. Повторите обновление.";
    }

    /// <summary>Обновляет дерево и данные выбранной территории в вызвавшем окне после сохранения карточки.</summary>
    [JSInvokable]
    public async Task<bool> RefreshFromChildAsync()
    {
        var refreshed = false;
        await InvokeAsync(async () =>
        {
            var generation = _generation;
            await RefreshViewAsync(generation, reloadTree: true);
            if (!IsCurrent(generation)) return;
            refreshed = _tree is not null && _treeRefreshError is null && _paneRefreshError is null;
            StateHasChanged();
        });
        return refreshed;
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        await _lifetime.CancelAsync();
        if (_reference is not null)
        {
            try { await JS.InvokeVoidAsync("clayFormWindow.unregisterRefresh", _registrationId); }
            catch (JSDisconnectedException) { }
            _reference.Dispose();
        }
        _lifetime.Dispose();
    }
}
