using Clayzor.Lib.Entities.Inventory;
using Kesco.App.Web.Inventory.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using System.Text.Json;

namespace Kesco.App.Web.Inventory.Components.Pages.Telefon;

public partial class Tel
{
    private IReadOnlyList<PhoneValidationIssue> _phonePreviewIssues = [];
    private (Phone Model, string Stamp, IReadOnlyList<PhoneValidationIssue> Issues)? _phoneSubmission;
    private (Phone Model, string Stamp)? _phonePreview;
    private bool _phonePreviewRunning;
    private (Phone Model, int Version, string Field)? _phoneFocusRequest;

    private string? PhoneValidationStamp()
    {
        if (!TelFocusReady || _model is not { PhoneTypeId: not null, StationId: not null } phone ||
            string.IsNullOrWhiteSpace(phone.Number)) return null;
        return PhoneServerValidationKey(phone);
    }

    private string PhoneServerValidationKey(Phone phone) => JsonSerializer.Serialize(new
    {
        phone.Id, phone.Number, phone.StationId, phone.PhoneTypeId, phone.AtsPort, phone.DrivenById,
        phone.DisplayedFromId, phone.EmployeeId, phone.CustomerId, phone.QuickCall, phone.ViewInDirectory,
        phone.SocketId, ParallelCount = _relations.ParallelCalls.Count,
        Group = _relations.GroupMembers.Select(item => item.PhoneId),
        Equipment = _relations.Equipment.Select(item => new { item.Key, item.LocationId }),
    });

    private async Task RefreshPhoneNotificationsAsync()
    {
        if (_phonePreviewRunning || _disposed || _model is not { } model) return;
        var stamp = PhoneValidationStamp();
        if (stamp is null || _phonePreview == (model, stamp)) return;
        var version = _operationVersion;
        _phonePreviewRunning = true;
        try
        {
            var request = BuildSaveRequest(normalizeIncompatible: false, _businessDay);
            var issues = await Service.ValidateServerAsync(request);
            if (IsCurrent(version) && ReferenceEquals(model, _model) && stamp == PhoneValidationStamp())
            {
                _phonePreview = (model, stamp);
                _phonePreviewIssues = issues;
            }
        }
        catch (Exception ex) when (ex is Microsoft.Data.SqlClient.SqlException or TimeoutException or InvalidOperationException)
        {
            if (IsCurrent(version) && ReferenceEquals(model, _model) && stamp == PhoneValidationStamp())
            {
                _phonePreview = (model, stamp);
                _phonePreviewIssues = [];
            }
        }
        finally
        {
            _phonePreviewRunning = false;
            if (!_disposed) StateHasChanged();
        }
    }

    private IReadOnlyList<PhoneValidationIssue> ReadPhoneFieldIssues()
    {
        if (!_canEdit || !_loaded || _model is not { } model) return [];
        var request = BuildSaveRequest(normalizeIncompatible: false, _businessDay);
        var local = PhoneFormValidator.Validate(request).ToList();
        if (_capabilities.HasPorts && _availability.Port.IsEditable)
        {
            if (string.IsNullOrEmpty(model.AtsPort))
                local.Add(new("AtsPort", "Необходимо указать ПортАТС"));
            else if (!_capabilities.AvailablePorts.Contains(model.AtsPort, StringComparer.Ordinal))
                local.Add(new("AtsPort", "Указанное значение отсутствует в списке возможных"));
        }
        if (model.StationId == (int)Clayzor.Lib.Entities.ТелефонныеСтанции.CCM &&
            _availability.PickupGroup.IsEditable && request.AvailablePickupGroups.Count == 0)
            local.Add(new("PickupGroup", "Список возможных групп перехвата отсутствует в конфигурации приложения!",
                PhoneValidationSeverity.WarningAllowed));
        var stamp = CurrentTelInputFingerprint();
        var live = _phonePreview == (model, PhoneServerValidationKey(model)) ? _phonePreviewIssues : [];
        var submitted = _phoneSubmission is { } submission && ReferenceEquals(submission.Model, model) &&
            submission.Stamp == stamp ? submission.Issues : [];
        var current = local.Where(item => item.Field switch
        {
            "Number" => !string.IsNullOrWhiteSpace(model.Number),
            "StationId" or "PhoneTypeId" or "CustomerId" => false,
            "AtsDescription" when model.Id <= 0 && string.IsNullOrWhiteSpace(model.Number) => false,
            _ => true,
        });
        return current.Concat(live).Concat(submitted).Distinct().ToArray();
    }

    private RenderFragment PhoneFieldNotices(IReadOnlyList<PhoneValidationIssue> issues, string field) => builder =>
    {
        foreach (var issue in issues.Where(item => item.Field == field))
        {
            builder.OpenElement(0, "div");
            builder.AddAttribute(1, "class", issue.Severity switch
            {
                PhoneValidationSeverity.Blocking => "phone-form-meta mud-error-text",
                PhoneValidationSeverity.WarningAllowed => "phone-form-meta mud-warning-text",
                _ => "phone-form-meta mud-info-text",
            });
            builder.AddAttribute(2, "data-tel-validation-field", field);
            var tooltip = (field, issue.Message) switch
            {
                ("AtsDescription", "Необходимо указать Описание АТС") =>
                    "Для сохранения информации о телефонном номере необходимо указать Описание АТС",
                ("AtsDescription", "Описание АТС не может содержать русские символы") =>
                    "Исключите русские символы из описания АТС, используйте только латинские",
                ("AtsPort", "Необходимо указать ПортАТС") => "Укажите значение",
                ("AtsPort" or "PickupGroup", "Указанное значение отсутствует в списке возможных") =>
                    "Выберите одно из доступных значений",
                ("PhoneTypeId", "Тип телефонного номера не доступен на выбранной телефонной станции") =>
                    "Выберите один из доступных типов телефонного номера",
                ("ReturnDate", _) => "Установите будущую дату, либо не указывайте срок возврата, либо удалите телефонный номер",
                ("EmployeeId", _) when issue.Severity == PhoneValidationSeverity.WarningAllowed =>
                    "В качестве сотрудника укажите одну из групп посменной работы либо выберите другой тип телефонного номера",
                _ => null,
            };
            if (tooltip is not null) builder.AddAttribute(3, "title", tooltip);
            builder.AddContent(4, issue.Message);
            builder.CloseElement();
        }
    };

    private void RequestPhoneValidationFocus(string field)
    {
        if (_model is { } model)
            _phoneFocusRequest = (model, _operationVersion, field);
    }

    private async Task FocusPhoneValidationAsync()
    {
        if (_loading || _saving || _phoneFocusRequest is not { } request) return;
        _phoneFocusRequest = null;
        if (!IsCurrent(request.Version) || !ReferenceEquals(_model, request.Model)) return;
        try
        {
            await JS.InvokeVoidAsync("clayPhoneValidation.focus", _pageCts.Token, _telJournalRoot, request.Field);
        }
        catch (Exception ex) when (ex is JSException or InvalidOperationException or OperationCanceledException) { }
    }
}
