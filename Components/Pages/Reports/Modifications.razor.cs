using System.Globalization;
using Clayzor.Lib.DALC;
using Clayzor.Lib.Entities.DynamicGrid;
using Clayzor.Lib.Entities.Inventory;
using Clayzor.Lib.Web.Controls.Components.Form;
using Clayzor.Lib.Web.Controls.Components.Grid;
using Clayzor.Lib.Web.Controls.Components.Select;
using Clayzor.Lib.Web.Controls.Services;
using Clayzor.Lib.Web.DBSelect.Employees;
using Kesco.App.Web.Inventory.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.JSInterop;
using MudBlazor;

namespace Kesco.App.Web.Inventory.Components.Pages.Reports;

/// <summary>Отчёт по изменениям, зафиксированным в базе Inventory.</summary>
public partial class Modifications : IDisposable
{
    private const int PageSize = 25;
    private static readonly ClaySelectOptions EmployeeOptions = new() { Label = "Изменил", AutoSelectSingle = true };
    private readonly CancellationTokenSource _lifetime = new();
    private readonly string _instance = Guid.NewGuid().ToString("N");
    private ClayPeriod _period = new(ClayPeriodKind.Day, DateTime.Today, DateTime.Today);
    private IReadOnlyList<KeyValuePair<int, string>> _options = [];
    private IReadOnlySet<int> _selected = new HashSet<int>();
    private IReadOnlyList<Section> _sections = [];
    private int? _employeeId;
    private Snapshot? _snapshot;
    private string? _message;
    private Severity _messageSeverity = Severity.Info;
    private bool _canReloadCatalog;
    private bool _previousResult;
    private bool _loading = true;
    private bool _ready;
    private bool _busy;
    private bool _disposed;
    private Employee? CurrentUser { get; set; }
    private bool FiltersChanged => _snapshot is { } snapshot &&
        (snapshot.Period != _period || snapshot.EmployeeId != _employeeId || !_selected.SetEquals(snapshot.Ids));
    private bool HasSectionErrors => _sections.Any(section => section.Error is not null);
    private bool AllSectionsFailed => _sections.Count != 0 && _sections.All(section => section.Error is not null && section.Result is null);

    [Inject] private DbManager Db { get; set; } = null!;
    [Inject] private AuthenticationStateProvider Authentication { get; set; } = null!;
    [Inject] private EmployeeSelectDataSource Employees { get; set; } = null!;
    [Inject] private IConfiguration Config { get; set; } = null!;
    [Inject] private NavigationManager Navigation { get; set; } = null!;
    [Inject] private ClayFormWindowService Windows { get; set; } = null!;

    /// <inheritdoc />
    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (!firstRender) return;
        await LoadCatalogAsync();
        if (!_disposed) StateHasChanged();
    }

    private async Task LoadCatalogAsync()
    {
        if (_busy || _disposed) return;
        _loading = true;
        _message = null;
        _canReloadCatalog = false;
        try
        {
            var definitions = (await LoadDefinitionsAsync()).ToArray();
            ForgetObsoleteReport(definitions);
            var oldSelection = _ready ? _selected : null;
            _options = definitions.Select(item => new KeyValuePair<int, string>(item.Id, item.Name)).ToList();
            _selected = _options.Select(item => item.Key).Where(id => oldSelection is null || oldSelection.Contains(id)).ToHashSet();
            _ready = true;
        }
        catch (Exception) when (!_disposed)
        {
            Report("Не удалось загрузить список разделов отчёта.", Severity.Error, preservePrevious: true);
            _canReloadCatalog = true;
        }
        catch (OperationCanceledException) when (_disposed) { }
        finally { _loading = false; }
    }

    private async Task GenerateAsync()
    {
        if (!_ready || _busy || _loading) return;
        _message = null;
        if (!_period.IsComplete) { Report("Не определен период.", Severity.Info); return; }
        if (_selected.Count == 0) { Report("Выберите разделы отчёта.", Severity.Info); return; }

        var snapshot = new Snapshot(_period, _employeeId, _selected.ToHashSet());
        _busy = true;
        try
        {
            var available = (await LoadDefinitionsAsync()).ToArray();
            ForgetObsoleteReport(available);
            var definitions = available.Where(item => snapshot.Ids.Contains(item.Id)).ToList();
            if (!_ready || definitions.Count != snapshot.Ids.Count)
            {
                Report("Состав выбранных разделов изменился. Перечитайте разделы отчёта.", Severity.Warning, preservePrevious: true);
                _canReloadCatalog = true;
                return;
            }
            List<Section> sections = [];
            foreach (var definition in definitions)
            {
                var section = new Section(definition, _instance);
                section.LinkError = InventoryMenuUrlBuilder.BuildCardLink(definition.FormReference, "0", Config, Navigation.Uri).Error;
                await ReadSectionAsync(section, snapshot, 1);
                sections.Add(section);
            }
            if (_disposed) return;
            if (_sections.Any(section => section.Result is not null) && sections.All(section => section.Result is null))
            {
                Report("Не удалось получить данные ни одного выбранного раздела.", Severity.Error, preservePrevious: true);
                return;
            }
            _snapshot = snapshot;
            _previousResult = false;
            _sections = sections.OrderBy(section => section.Result?.Total > 0 ? 0 : section.Error is null ? 2 : 1).ToList();
        }
        catch (Exception) when (!_disposed)
        {
            Report("Не удалось сформировать отчёт.", Severity.Error, preservePrevious: true);
            if (!_ready) _canReloadCatalog = true;
        }
        catch (OperationCanceledException) when (_disposed) { }
        finally { _busy = false; }
    }

    private Task PageAsync(Section section, int delta) => ReadPageAsync(section, section.Page + delta);

    private async Task ReadPageAsync(Section section, int page)
    {
        if (_busy || _loading || page < 1 || _snapshot is not { } snapshot || !_sections.Contains(section)) return;
        _busy = true;
        try
        {
            var current = (await LoadDefinitionsAsync()).SingleOrDefault(item => item.Id == section.Definition.Id);
            if (!_sections.Contains(section)) return;
            if (current != section.Definition)
            {
                section.Result = null;
                section.Error = "Определение раздела изменилось. Сформируйте отчёт заново.";
                section.FailedPage = null;
                return;
            }
            await ReadSectionAsync(section, snapshot, page);
        }
        catch (Exception) when (!_disposed)
        {
            section.Error = "Не удалось проверить права или перечитать раздел.";
            section.FailedPage = page;
            if (!_ready) _canReloadCatalog = true;
        }
        catch (OperationCanceledException) when (_disposed) { }
        finally { _busy = false; }
    }

    private async Task ReadSectionAsync(Section section, Snapshot snapshot, int page)
    {
        try
        {
            section.Result = await ModificationReportData.ReadAsync(Db, section.Definition, snapshot.Period.From!.Value,
                snapshot.Period.To!.Value, snapshot.EmployeeId, page, PageSize, _lifetime.Token);
            section.Page = page;
            section.Error = null;
            section.FailedPage = null;
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            if (IsAccessDenied(error))
            {
                MarkSectionDenied(section);
                foreach (var previous in _sections.Where(item => item.Definition.Id == section.Definition.Id))
                    MarkSectionDenied(previous);
            }
            else
            {
                section.Error = error is InvalidDataException ? error.Message : "Не удалось получить данные раздела.";
                section.FailedPage = page;
            }
        }
    }

    private async Task<IEnumerable<ModificationReportDefinition>> LoadDefinitionsAsync()
    {
        var identity = (await Authentication.GetAuthenticationStateAsync()).User.Identity;
        var actor = await Employee.GetCurrentAsync(Db, identity?.IsAuthenticated == true ? identity.Name : null, _lifetime.Token);
        if (_disposed) throw new OperationCanceledException();
        if (actor is null || CurrentUser is not null && CurrentUser.Id != actor.Id)
            ForgetCatalog();
        CurrentUser = actor;
        if (CurrentUser is null) throw new UnauthorizedAccessException();
        try { return await ModificationReportData.ListAsync(Db, _lifetime.Token); }
        catch (Exception error) when (IsAccessDenied(error))
        {
            ForgetCatalog();
            throw;
        }
    }

    private static bool IsAccessDenied(Exception error) => error is UnauthorizedAccessException or
        Microsoft.Data.SqlClient.SqlException { Number: 229 or 230 or 916 };

    private static void MarkSectionDenied(Section section)
    {
        section.Result = null;
        section.FailedPage = null;
        section.Error = "Нет доступа к данным раздела.";
    }

    private void ForgetCatalog()
    {
        ForgetReport();
        _options = [];
        _selected = new HashSet<int>();
        _ready = false;
    }

    private void ForgetObsoleteReport(IReadOnlyCollection<ModificationReportDefinition> definitions)
    {
        if (_sections.Any(section => !definitions.Contains(section.Definition))) ForgetReport();
    }

    private void ForgetReport()
    {
        _snapshot = null;
        _sections = [];
        _previousResult = false;
    }

    private void Report(string message, Severity severity, bool preservePrevious = false)
    {
        _message = message;
        _messageSeverity = severity;
        if (preservePrevious && _snapshot is not null) _previousResult = true;
    }

    private string? EntryLink(Section section, string first, string column, IReadOnlyDictionary<string, object?> row)
    {
        if (column == first && row[column] is { } key)
            return InventoryMenuUrlBuilder.BuildCardLink(section.Definition.FormReference, Convert.ToString(key, CultureInfo.InvariantCulture) ?? "", Config, Navigation.Uri).Href;
        if (column != first && ModificationReportData.IsAuthorColumn(column) && ModificationReportData.AuthorId(row) is int employee && section.Result?.Authors.ContainsKey(employee) == true)
            return InventoryMenuUrlBuilder.BuildCardLink("@URI_user_form", Convert.ToString(employee, CultureInfo.InvariantCulture) ?? "", Config, Navigation.Uri).Href;
        return null;
    }

    private static bool IsVisible(string name) => !name.Equals("Изменил", StringComparison.OrdinalIgnoreCase);
    private static bool IsChangedDate(string name) => name.Equals("Изменено", StringComparison.OrdinalIgnoreCase);
    private async Task OpenAsync(string url)
    {
        try
        {
            if (!await Windows.OpenAsync(url, "report:" + url, _lifetime.Token) && !_disposed)
                Report("Браузер заблокировал открытие карточки.", Severity.Warning);
        }
        catch (OperationCanceledException) when (_disposed) { }
        catch (Exception ex) when (ex is JSException or InvalidOperationException)
        {
            if (!_disposed) Report("Не удалось открыть карточку из отчёта.", Severity.Warning);
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _disposed = true;
        _lifetime.Cancel();
        _lifetime.Dispose();
    }

    private sealed record Snapshot(ClayPeriod Period, int? EmployeeId, IReadOnlySet<int> Ids);

    private sealed class Section(ModificationReportDefinition definition, string instance)
    {
        public ModificationReportDefinition Definition { get; } = definition;
        public ClayGridOptions Options { get; } = new()
        {
            Id = $"modifications-{instance}-{definition.Id}", ShowToolbar = false, ShowAddButton = false,
            ShowPagination = false, AllowSorting = false, AllowColumnReorder = false, EnableValueFilter = false,
            ColumnMenuMode = ColumnMenuMode.Hidden, EmptyText = "Ничего не найдено."
        };
        public ModificationReportPage? Result { get; set; }
        public int Page { get; set; } = 1;
        public string? Error { get; set; }
        public int? FailedPage { get; set; }
        public string? LinkError { get; set; }
    }
}
