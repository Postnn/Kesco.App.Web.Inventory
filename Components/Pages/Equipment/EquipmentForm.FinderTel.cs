using Clayzor.Lib.DALC;
using Clayzor.Lib.Entities.Inventory;
using Clayzor.Lib.Web.Controls.Components.Select;
using Clayzor.Lib.Web.Controls.Services;
using Kesco.App.Web.Inventory.Components.Pages.Default;
using Microsoft.JSInterop;

namespace Kesco.App.Web.Inventory.Components.Pages.Equipment;

public partial class EquipmentForm
{
    private FinderTelContext PhoneFinderContext() => new(_model?.LocationId, _model?.EmployeeId, _model?.EquipmentTypeId,
        _phones.FirstOrDefault(item => item.IsDefault)?.PhoneId, _model?.Id is > 0 ? _model.Id : null);

    private async Task<ClaySelectExternalResult<PhoneNumberLookup, int?>?> OpenPhoneFinderAsync(ClaySelectAdvancedSearchContext search)
    {
        if (!CanEditPhones || _saving || _model is not { } model || CurrentUser is not { } actor) return null;
        var opening = CaptureEditorOpening();
        var phoneVersion = _phoneVersion;
        var snapshot = PhoneFinderContext();
        var excluded = _phones.Select(item => item.PhoneId).Distinct().Order().ToArray();
        var address = PhoneFinderRoutes.Build(Configuration["URI_tel_finder"] ?? "Default/FinderTel", new Dictionary<string, string?>
        {
            ["fLocation"] = PhoneFinderRoutes.Id(snapshot.LocationId), ["fEmployee"] = PhoneFinderRoutes.Id(snapshot.EmployeeId),
            ["fTypeEquipment"] = PhoneFinderRoutes.Id(snapshot.EquipmentTypeId), ["fMainNumber"] = PhoneFinderRoutes.Id(snapshot.PhoneIdBase),
            ["fEquipment"] = PhoneFinderRoutes.Id(snapshot.EquipmentId),
        }, excluded, search.SearchText ?? "");
        var ct = _pageCts.Token;
        bool Current() => !ct.IsCancellationRequested && !_disposed && !_saving && CanEditPhones &&
            IsCurrentCore(opening) && CurrentUser?.Id == actor.Id && phoneVersion == _phoneVersion &&
            ReferenceEquals(model, _model) && snapshot == PhoneFinderContext() &&
            excluded.SequenceEqual(_phones.Select(item => item.PhoneId).Distinct().Order());
        try
        {
            var window = Services.GetRequiredService<ClaySelectAdvancedSearchService>();
            var db = Services.GetRequiredService<DbManager>();
            await window.OpenAcknowledgedAsync<PhoneNumberLookup, int?>(
                Navigation.ToAbsoluteUri(address).AbsoluteUri, async (result, token) =>
                {
                    if (!Current() || token.IsCancellationRequested) return ClaySelectReturnDecision.Stale;
                    if (result.Value is not int id || id <= 0) return ClaySelectReturnDecision.Rejected;
                    PhoneNumberLookup? phone;
                    int? connectionId = null;
                    try
                    {
                        phone = await PhoneFinderData.ResolveTelAsync(db, snapshot, excluded, id, token);
                        if (!Current() || token.IsCancellationRequested) return ClaySelectReturnDecision.Stale;
                        if (phone is not null && snapshot.LocationId is > 0)
                            connectionId = await Service.GetConnectionEquipmentIdAsync(id, snapshot.EmployeeId, snapshot.LocationId.Value);
                    }
                    catch (Exception error) when (error is Microsoft.Data.SqlClient.SqlException or TimeoutException or InvalidOperationException)
                    {
                        if (!Current() || token.IsCancellationRequested) return ClaySelectReturnDecision.Stale;
                        await InvokeAsync(() =>
                        {
                            if (!Current() || token.IsCancellationRequested) return;
                            _validationMessage = "Не удалось проверить телефонный номер. Повторите выбор в окне поиска.";
                            StateHasChanged();
                        });
                        return Current() && !token.IsCancellationRequested
                            ? ClaySelectReturnDecision.Rejected : ClaySelectReturnDecision.Stale;
                    }

                    var decision = ClaySelectReturnDecision.Stale;
                    await InvokeAsync(() =>
                    {
                        if (!Current() || token.IsCancellationRequested) return;
                        if (phone is null)
                        {
                            _validationMessage = "Выбранный номер больше недоступен. Повторите поиск.";
                            decision = ClaySelectReturnDecision.Rejected;
                        }
                        else if (AddResolvedPhone(model, phone, connectionId))
                        {
                            _phoneVersion++;
                            decision = ClaySelectReturnDecision.Accepted;
                        }
                        StateHasChanged();
                    });
                    return decision;
                }, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception error) when (error is JSException or System.Text.Json.JsonException or ArgumentException or
            InvalidOperationException or Microsoft.Data.SqlClient.SqlException)
        {
            if (Current()) _validationMessage = "Не удалось завершить расширенный выбор телефонного номера.";
        }
        return null;
    }

    private bool AddResolvedPhone(global::Clayzor.Lib.Entities.Inventory.Equipment model, PhoneNumberLookup phone, int? connectionId)
    {
        if (_phones.Any(item => item.PhoneId == phone.Id)) return false;
        _phones.Add(new EquipmentPhoneLink
        {
            PhoneId = phone.Id,
            EquipmentId = model.Id,
            Description = phone.Name,
            ConnectionEquipmentId = connectionId,
            AutoDialNumber = string.Empty,
            Notes = string.Empty,
        });
        _phoneToAdd = null;
        UpdatePhoneSourceFilters();
        return true;
    }
}
