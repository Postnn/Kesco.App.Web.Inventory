using Clayzor.Lib.DALC;
using Clayzor.Lib.Entities.Inventory;
using Clayzor.Lib.Web.Controls.Components.Navigation;
using Kesco.App.Web.Inventory.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;

namespace Kesco.App.Web.Inventory.Components;

/// <summary>Тонкая Inventory-композиция: загрузка Запросы, права и URL для общей ClayNavigationMenu.</summary>
public partial class InventoryMainMenu : IDisposable
{
    private static readonly string[] SettingsRoles =
    [
        @"BUILTIN\Administrators", @"TEST\Programists", @"EURO\Programists", @"TEST\SupportTeam",
    ];
    private readonly ClayNavigationMenuOptions _options = new() { AriaLabel = "Меню инвентаризации" };
    private IReadOnlyList<ClayNavigationMenuItem> _items = [];
    private InventoryMenuLoadResult? _menuData;
    private int? _loadedQueryId;
    private bool _loadAttempted;
    private bool _loading;
    private string? _error;
    private string? _reportError;
    private string? _errorDetails;

    /// <summary>Текущий код запроса для активного пункта и контекстного отчёта.</summary>
    [Parameter] public int? CurrentQueryId { get; set; }

    /// <summary>Дополнительные действия внутри полосы меню.</summary>
    [Parameter] public RenderFragment? Actions { get; set; }

    [Inject] private Clayzor.Lib.Web.Controls.ClayErrorService ErrorService { get; set; } = default!;
    [Inject] private DbManager Db { get; set; } = default!;
    [Inject] private IConfiguration Configuration { get; set; } = default!;
    [Inject] private NavigationManager Navigation { get; set; } = default!;
    [Inject] private AuthenticationStateProvider AuthenticationStateProvider { get; set; } = default!;
    [Inject] private ILogger<InventoryMainMenu> Logger { get; set; } = default!;

    /// <inheritdoc />
    protected override void OnInitialized() =>
        AuthenticationStateProvider.AuthenticationStateChanged += OnAuthenticationStateChanged;

    /// <inheritdoc />
    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (_loading || (_loadAttempted && _loadedQueryId == CurrentQueryId)) return;
        await LoadAsync();
    }

    internal static bool CanOpenSettings(System.Security.Claims.ClaimsPrincipal? user)
    {
        var name = user?.Identity?.Name;
        var isDevadmin = string.Equals(name, "devadmin", StringComparison.OrdinalIgnoreCase)
            || name?.EndsWith(@"\devadmin", StringComparison.OrdinalIgnoreCase) == true;
        return isDevadmin || SettingsRoles.Any(role => user?.IsInRole(role) == true);
    }

    private async Task LoadAsync()
    {
        _loadAttempted = true;
        _loading = true;
        var queryId = CurrentQueryId;
        _loadedQueryId = queryId;
        _error = null;
        _errorDetails = null;
        _reportError = null;
        _menuData = null;
        _items = [];
        try
        {
            var data = await InventoryMenuData.LoadAsync(Db, queryId);
            var authState = await AuthenticationStateProvider.GetAuthenticationStateAsync();
            if (queryId != CurrentQueryId) return;

            _menuData = data;
            ApplyMenu(authState.User);
            if (data.ContextQueryLoadError is { } failure)
            {
                _error = "Не удалось загрузить сведения о контекстном отчёте. Повторите попытку.";
                _errorDetails = ErrorService.PresentInline(failure);
            }
        }
        catch (Microsoft.Data.SqlClient.SqlException exception) when (DbManager.IsConnectivityError(exception))
        {
            if (queryId == CurrentQueryId)
            {
                _error = "Не удалось загрузить меню из таблицы Запросы. Проверьте соединение и повторите попытку.";
                _errorDetails = ErrorService.PresentInline(exception);
            }
        }
        catch (Exception exception) when (exception is Microsoft.Data.SqlClient.SqlException or InvalidOperationException)
        {
            if (queryId == CurrentQueryId)
            {
                _error = "Не удалось загрузить меню из таблицы Запросы. Повторите попытку.";
                _errorDetails = ErrorService.PresentInline(exception);
            }
        }
        finally
        {
            _loading = false;
            await InvokeAsync(StateHasChanged);
        }
    }

    private async void OnAuthenticationStateChanged(Task<AuthenticationState> authenticationStateTask)
    {
        try
        {
            var authState = await authenticationStateTask;
            if (_menuData is null || _loading) return;
            ApplyMenu(authState.User);
            await InvokeAsync(StateHasChanged);
        }
        catch (Exception exception)
        {
            Logger.LogError(exception, "Не удалось обновить права меню Inventory после изменения состояния аутентификации");
        }
    }

    private void ApplyMenu(System.Security.Claims.ClaimsPrincipal user)
    {
        _items = InventoryMainMenuComposer.Build(
            _menuData!, CurrentQueryId, Configuration, Navigation.Uri, CanOpenSettings(user), Navigation.BaseUri, ShowReportErrorAsync);
        LogDisabledLinks(_items);
    }

    private Task ShowReportErrorAsync(string message)
    {
        _reportError = message;
        return InvokeAsync(StateHasChanged);
    }

    private async Task RetryAsync()
    {
        if (_loading) return;
        await LoadAsync();
    }

    private void LogDisabledLinks(IEnumerable<ClayNavigationMenuItem> items)
    {
        foreach (var item in items)
        {
            if (item.Disabled && item.Title is not null)
                Logger.LogWarning("Пункт меню Inventory недоступен: {Reason}", item.Title);
            LogDisabledLinks(item.Children);
        }
    }

    /// <summary>Отписывается от изменений состояния аутентификации.</summary>
    public void Dispose() => AuthenticationStateProvider.AuthenticationStateChanged -= OnAuthenticationStateChanged;
}
