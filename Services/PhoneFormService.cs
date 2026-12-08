using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Clayzor.Lib.DALC;
using Clayzor.Lib.Entities;
using Clayzor.Lib.Entities.Inventory;
using Dapper;

namespace Kesco.App.Web.Inventory.Services;

/// <summary>Чтение, серверная валидация, сохранение, удаление и синхронизация телефонных номеров.</summary>
public partial class PhoneFormService
{
    private readonly DbManager _db;
    private const Роли WriteRole = Роли.Специалист_по_инвентаризации_оборудования;

    /// <summary>Создаёт сервис с подключением текущего Blazor circuit.</summary>
    public PhoneFormService(DbManager db) => _db = db;

    /// <summary>Загружает основную запись и связанные наборы одним batch.</summary>
    public virtual async Task<PhoneFormData?> GetAsync(int id, bool copy = false, Employee? currentUser = null)
    {
        var canEdit = currentUser?.HasRole(WriteRole) == true;
        var sql = string.Join("\n", SQLQueries.SELECT_ТелефонДляФормы,
            SQLQueries.SELECT_ТелефонЧленыГруппы, SQLQueries.SELECT_ТелефонВходитВГруппы,
            SQLQueries.SELECT_ТелефонПараллельныеВызовы, SQLQueries.SELECT_ТелефонОборудование,
            SQLQueries.SELECT_ТелефонДругиеНомераОборудования);
        var parameters = new { Id = id };
        var result = await _db.RunAsync(sql, parameters, async connection =>
        {
            using var reader = await connection.QueryMultipleAsync(sql, parameters);
            var phone = await reader.ReadFirstOrDefaultAsync<Phone>();
            if (phone is null) return null;
            var members = (await reader.ReadAsync<PhoneGroupMember>()).ToList();
            var memberships = (await reader.ReadAsync<PhoneGroupMembership>()).ToList();
            var calls = (await reader.ReadAsync<PhoneParallelCall>()).ToList();
            var equipment = (await reader.ReadAsync<PhoneEquipmentLink>()).ToList();
            var otherPhones = (await reader.ReadAsync<(int EquipmentId, string ДругиеНомера)>())
                .ToDictionary(item => item.EquipmentId, item => item.ДругиеНомера);
            foreach (var item in equipment)
                item.OtherPhones = otherPhones.GetValueOrDefault(item.EquipmentId, string.Empty);
            if (copy)
            {
                phone = phone.CopyForNew();
                members.Clear();
                equipment.Clear();
                memberships.Clear();
            }
            return new PhoneFormData
            {
                Phone = phone,
                Relations = new PhoneRelationsSnapshot { GroupMembers = members, Equipment = equipment, ParallelCalls = calls },
                Memberships = memberships,
                CanEdit = canEdit,
            };
        });
        return result;
    }

    /// <summary>Перечитывает сохранённые телефон, станцию и связи непосредственно перед удалением.</summary>
    public virtual async Task<PhoneDeleteSnapshot?> GetDeleteSnapshotAsync(int id)
    {
        var data = await GetAsync(id);
        if (data is null) return null;
        if (data.Phone.StationId is null)
            throw new InvalidOperationException("Удаление невозможно: у телефонного номера не указана станция.");
        var stations = await _db.QueryAsync<PhoneStationLookup>(SQLQueries.SELECT_ТелефонСтанцияПоИдентификатору,
            new { Id = data.Phone.StationId.Value });
        var station = stations.FirstOrDefault()
            ?? throw new InvalidOperationException("Сохранённая телефонная станция не найдена. Удаление отменено.");
        return new PhoneDeleteSnapshot { Phone = data.Phone, Station = station, Relations = data.Relations };
    }

    /// <summary>Подтверждает Windows/SQL principal и получает единый снимок действующих ролей.</summary>
    public virtual Task<Employee?> GetCurrentUserAsync(string? windowsPrincipal, CancellationToken cancellationToken = default) =>
        Employee.GetCurrentWithRolesAsync(_db, windowsPrincipal, cancellationToken);

    /// <summary>Вычисляет порты и автонабор без запросов при рендере.</summary>
    public virtual async Task<PhoneCapabilities> GetCapabilitiesAsync(int? stationId, int? phoneTypeId, int phoneId)
    {
        if (stationId is null || phoneTypeId is null) return new PhoneCapabilities();
        var parameters = new { StationId = stationId.Value, PhoneTypeId = phoneTypeId.Value, PhoneId = phoneId };
        var sql = string.Join("\n", SQLQueries.SELECT_ТелефонСуществуютПорты,
            SQLQueries.SELECT_ТелефонАвтонаборДоступен, SQLQueries.SELECT_ТелефонСвободныеПорты);
        return await _db.RunAsync(sql, parameters, async connection =>
        {
            using var reader = await connection.QueryMultipleAsync(sql, parameters);
            var hasPorts = await reader.ReadFirstOrDefaultAsync<int>() != 0;
            var autoDial = await reader.ReadFirstOrDefaultAsync<int>() != 0;
            var ports = (await reader.ReadAsync<string>()).ToList();
            return new PhoneCapabilities { HasPorts = hasPorts, AutoDialAvailable = autoDial, AvailablePorts = ports };
        });
    }

    /// <summary>Возвращает организацию сотрудника для бизнес-подстановки заказчика.</summary>
    public virtual async Task<int?> GetEmployeeOrganizationAsync(int employeeId) =>
        await _db.ExecuteScalarAsync<int?>(SQLQueries.SELECT_ТелефонОрганизацияСотрудника,
            new { EmployeeId = employeeId }, commandType: CommandType.Text);

    /// <summary>Строит описание АТС английским именем либо подтверждённой fn_TransLit.</summary>
    public virtual async Task<string> GetAtsDescriptionAsync(int employeeId, bool upperCase)
    {
        var value = await _db.ExecuteScalarAsync<string>(SQLQueries.SELECT_ТелефонОписаниеАТССотрудника,
            new { EmployeeId = employeeId }, commandType: CommandType.Text) ?? string.Empty;
        return upperCase ? value.ToUpperInvariant() : value;
    }

    /// <summary>Возвращает текущий основной номер сотрудника для информационной ссылки.</summary>
    public virtual async Task<(int Id, string Number)?> GetDefaultEmployeePhoneAsync(int employeeId)
    {
        var rows = await _db.QueryAsync<PhoneDirectoryItem>(SQLQueries.SELECT_ТелефонОсновнойНомерСотрудника,
            new { EmployeeId = employeeId });
        var item = rows.FirstOrDefault();
        return item is null ? null : (item.Id, item.Number);
    }

    /// <summary>Повторно выполняет локальную и серверную валидацию, затем атомарно сохраняет diff.</summary>
    public virtual async Task<PhoneSaveResult> SaveAsync(PhoneSaveRequest request, string? windowsPrincipal, int employeeId,
        Guid attemptId, TelSqlBoundary? boundary = null)
    {
        await EnsureWriteAccessAsync(windowsPrincipal, employeeId, CancellationToken.None);
        var issues = PhoneFormValidator.Validate(request).ToList();
        issues.AddRange(await ValidateServerAsync(request));
        if (issues.Any(item => item.Severity == PhoneValidationSeverity.Blocking))
            return new PhoneSaveResult { PhoneId = request.Phone.Id, Issues = issues };
        var command = PhoneSaveBuilder.BuildEnlisted(request);
        if (boundary is not null)
            await boundary.Prepare();
        try
        {
            var savedId = await TelSqlWrite.SaveAsync(_db, windowsPrincipal, employeeId, request.Phone.Id,
                request.OriginalPhone.ChangedAtUtc, attemptId, command.Sql, command.Parameters, boundary?.Dispatch,
                CancellationToken.None);
            return new PhoneSaveResult { PhoneId = savedId, Saved = true, Issues = issues };
        }
        catch (TelSqlRejectedException error) when (error.VersionConflict)
        {
            return new PhoneSaveResult
            {
                PhoneId = request.Phone.Id,
                VersionConflict = true,
                Issues = [new PhoneValidationIssue("OriginalPhone", error.Message)],
            };
        }
    }

    /// <summary>Выполняет параметризованные проверки номера, типа, порта, зависимостей и legacy-предупреждений.</summary>
    public virtual async Task<IReadOnlyList<PhoneValidationIssue>> ValidateServerAsync(PhoneSaveRequest request)
    {
        var phone = request.Phone;
        var issues = new List<PhoneValidationIssue>();
        if (phone.PhoneTypeId is null || phone.StationId is null || string.IsNullOrEmpty(phone.Number)) return issues;
        phone.FullNumber = await _db.ExecuteWriteScalarAsync<string>(SQLQueries.SELECT_ТелефонАвторитетныйПолныйНомер,
            new { phone.Number, phone.StationId, phone.DrivenById, phone.DisplayedFromId })
            ?? throw new InvalidOperationException("База данных не вернула полный номер. Сохранение отменено.");
        var statements = new List<string>
        {
            SQLQueries.SELECT_ТелефонТипДоступенНаСтанции,
            SQLQueries.SELECT_ТелефонДубликатНаСтанции,
            SQLQueries.SELECT_ТелефонСуществуютПорты,
            SQLQueries.SELECT_ТелефонПортДоступен,
        };
        if (phone.DrivenById is null && phone.DisplayedFromId is null)
            statements.Add(SQLQueries.SELECT_ТелефонДубликатПолногоНомера);
        statements.Add(SQLQueries.SELECT_ТелефонПересеченияПолногоНомера);
        if (phone.DrivenById is not null || phone.DisplayedFromId is not null)
            statements.Add(SQLQueries.SELECT_ТелефонНедопустимыеЗависимости);
        if (phone.PhoneTypeId == (int)ТипыТелефонныхНомеров.ГруппаИлиФиктивный && phone.EmployeeId is not null)
            statements.Add(SQLQueries.SELECT_ТелефонСотрудникГрупповойРаботы);
        if (phone.PhoneTypeId == (int)ТипыТелефонныхНомеров.Короткий_номер_мобильного && phone.CustomerId is not null && !string.IsNullOrEmpty(phone.QuickCall))
            statements.Add(SQLQueries.SELECT_ТелефонЗаказчикиКороткогоМобильного);
        if (phone.CustomerId is not null)
            statements.Add(SQLQueries.SELECT_ТелефонЗаказчикиНаРасположенииСтанции);
        if (phone.EmployeeId is not null) statements.Add(SQLQueries.SELECT_ТелефонРаботодателиСотрудника);
        if (!string.IsNullOrEmpty(phone.QuickCall)) statements.Add(SQLQueries.SELECT_ТелефонПереадресацияДругогоСотрудника);
        if (phone.Id > 0 && request.Relations.ParallelCalls.Count == 0 && phone.ViewInDirectory != 0)
            statements.Add(SQLQueries.SELECT_ТелефонУчастникПараллельногоВызова);
        var parameters = new DynamicParameters();
        parameters.Add("@Id", phone.Id);
        parameters.Add("@PhoneId", phone.Id);
        parameters.Add("@Number", phone.Number);
        parameters.Add("@StationId", phone.StationId.Value);
        parameters.Add("@PhoneTypeId", phone.PhoneTypeId.Value);
        parameters.Add("@FullNumber", phone.FullNumber);
        parameters.Add("@FullNumberEscaped", PhoneFormValidator.EscapeLike(phone.FullNumber));
        parameters.Add("@AtsPort", phone.AtsPort);
        parameters.Add("@DrivenById", phone.DrivenById);
        parameters.Add("@DisplayedFromId", phone.DisplayedFromId);
        parameters.Add("@EmployeeId", phone.EmployeeId);
        parameters.Add("@CustomerId", phone.CustomerId);
        parameters.Add("@QuickCall", phone.QuickCall);
        parameters.Add("@CallNumber", phone.Number);
        parameters.Add("@SocketId", phone.SocketId);
        var relationChecks = new List<Action<int>>();
        var relationIndex = 0;
        foreach (var member in request.Relations.GroupMembers)
        {
            var parameter = $"@MemberPhoneId{relationIndex++}";
            parameters.Add(parameter, member.PhoneId);
            statements.Add(SQLQueries.SELECT_ТелефонЧленГруппыНедопустим.Replace("@MemberPhoneId", parameter));
            relationChecks.Add(result =>
            {
                if (result > 0) issues.Add(new PhoneValidationIssue("GroupMembers",
                    $"Номер #{member.PhoneId} отсутствует или принадлежит другой станции."));
            });
        }
        relationIndex = 0;
        foreach (var link in request.Relations.Equipment)
        {
            var equipmentParameter = $"@EquipmentId{relationIndex}";
            var connectionParameter = $"@ConnectionEquipmentId{relationIndex++}";
            parameters.Add(equipmentParameter, link.Key.EquipmentId);
            parameters.Add(connectionParameter, link.Key.ConnectionEquipmentId);
            statements.Add(SQLQueries.SELECT_ТелефонОборудованиеДопустимо
                .Replace("@EquipmentId", equipmentParameter).Replace("@ConnectionEquipmentId", connectionParameter));
            relationChecks.Add(result =>
            {
                if (result == 0) issues.Add(new PhoneValidationIssue("Equipment",
                    $"Связь оборудования #{link.EquipmentId} недопустима для текущих типа, станции, сотрудника или розетки."));
            });
        }
        if (phone.SocketId is not null)
        {
            var locationIds = request.Relations.Equipment.Select(item => item.LocationId).Where(id => id > 0).Distinct().ToList();
            if (request.Relations.Equipment.Count > 0 && locationIds.Count == 0)
                issues.Add(new PhoneValidationIssue("SocketId", "Нельзя проверить розетку: у выбранного оборудования не указано расположение."));
            else
            {
                var socketSql = SQLQueries.SELECT_ТелефонРозеткаДопустимаВОфисе;
                if (locationIds.Count > 0)
                {
                    var names = locationIds.Select((id, index) =>
                    {
                        var name = $"@LocationId{index}";
                        parameters.Add(name, id);
                        return name;
                    });
                    socketSql = SQLQueries.SELECT_ТелефонРозеткаДопустимаОборудования
                        .Replace("@LocationIds", string.Join(",", names));
                }
                statements.Add(socketSql);
                relationChecks.Add(result =>
                {
                    if (result == 0) issues.Add(new PhoneValidationIssue("SocketId",
                        "Розетка занята, не работает или недоступна для текущего расположения."));
                });
            }
        }
        await _db.RunAsync<bool>(async connection =>
        {
            using var reader = await connection.QueryMultipleAsync(string.Join("\n", statements), parameters);
            if (await reader.ReadFirstOrDefaultAsync<int>() == 0)
                issues.Add(new PhoneValidationIssue("PhoneTypeId", "Тип телефонного номера не доступен на выбранной телефонной станции"));
            var duplicateId = await reader.ReadFirstOrDefaultAsync<int?>();
            if (duplicateId is not null)
                issues.Add(new PhoneValidationIssue("Number", $"Номер уже используется на станции (запись #{duplicateId})."));
            var hasPorts = await reader.ReadFirstOrDefaultAsync<int>() != 0;
            var portAvailable = await reader.ReadFirstOrDefaultAsync<int>() != 0;
            if (hasPorts && string.IsNullOrEmpty(phone.AtsPort))
                issues.Add(new PhoneValidationIssue("AtsPort", "Необходимо указать ПортАТС"));
            if (hasPorts && !string.IsNullOrEmpty(phone.AtsPort) && !portAvailable)
                issues.Add(new PhoneValidationIssue("AtsPort", "Указанное значение отсутствует в списке возможных"));
            if (phone.DrivenById is null && phone.DisplayedFromId is null &&
                await reader.ReadFirstOrDefaultAsync<int>() > 0)
                issues.Add(new PhoneValidationIssue("Number", "Дублирование полных номеров"));
            if (await reader.ReadFirstOrDefaultAsync<int>() > 0)
                issues.Add(new PhoneValidationIssue("Number", "Недопустимое пересечение полных номеров"));
            if (phone.DrivenById is not null || phone.DisplayedFromId is not null)
            {
                if (await reader.ReadFirstOrDefaultAsync<int>() > 0)
                    issues.Add(new PhoneValidationIssue("DrivenById", "Зависимые номера содержат ссылку на себя, цикл или другую станцию."));
            }
            if (phone.PhoneTypeId == (int)ТипыТелефонныхНомеров.ГруппаИлиФиктивный && phone.EmployeeId is not null && await reader.ReadFirstOrDefaultAsync<int>() == 0)
                issues.Add(new PhoneValidationIssue("EmployeeId", "Для типа телефонного номера «PBX группа / Фиктивный» сотрудник, если указан, должен входить в группу посменной работы", PhoneValidationSeverity.WarningAllowed));
            if (phone.PhoneTypeId == (int)ТипыТелефонныхНомеров.Короткий_номер_мобильного && phone.CustomerId is not null && !string.IsNullOrEmpty(phone.QuickCall))
            {
                var customers = (await reader.ReadAsync<string>()).ToList();
                if (customers.Count > 0)
                    issues.Add(new PhoneValidationIssue("CustomerId", "Компания заказчик не соответствует заказчику в договоре связи: " + string.Join(", ", customers), PhoneValidationSeverity.WarningAllowed));
            }
            if (phone.CustomerId is not null)
            {
                var customers = (await reader.ReadAsync<(int КодЛица, string Кличка)>()).ToList();
                if (customers.Count > 0)
                    issues.Add(new PhoneValidationIssue("CustomerId", "На расположении телефонной станции отсутствует компания заказчик. Допустимые компании: " + string.Join(", ", customers.Select(item => item.Кличка)), PhoneValidationSeverity.WarningAllowed));
            }
            if (phone.EmployeeId is not null)
            {
                var employers = (await reader.ReadAsync<(int КодЛица, string Работодатель)>()).ToList();
                if (employers.Count > 0 && phone.CustomerId is not null && employers.All(item => item.КодЛица != phone.CustomerId.Value))
                    issues.Add(new PhoneValidationIssue("CustomerId",
                        "Компания заказчик не соответствует ни одному работодателю сотрудника: " + string.Join(", ", employers.Select(item => item.Работодатель)),
                        PhoneValidationSeverity.WarningAllowed));
            }
            if (!string.IsNullOrEmpty(phone.QuickCall))
            {
                var employees = (await reader.ReadAsync<string>()).ToList();
                if (employees.Count > 0)
                    issues.Add(new PhoneValidationIssue("QuickCall",
                        "Телефонный номер, указанный для переадресации, выдан другому сотруднику: " + string.Join(", ", employees),
                        PhoneValidationSeverity.WarningAllowed));
            }
            if (phone.Id > 0 && request.Relations.ParallelCalls.Count == 0 && phone.ViewInDirectory != 0 &&
                await reader.ReadFirstOrDefaultAsync<int>() > 0)
                issues.Add(new PhoneValidationIssue("ViewInDirectory", "Этот номер звонит параллельно с основным, отображение в справочнике не обязательно", PhoneValidationSeverity.Info));
            foreach (var check in relationChecks)
                check(await reader.ReadFirstOrDefaultAsync<int>());
            return true;
        });
        return issues;
    }

    /// <summary>Проверяет зависимости и удаляет телефон со связями в короткой транзакции.</summary>
    public virtual async Task DeleteAsync(Phone original, string? windowsPrincipal, int employeeId,
        Guid attemptId, TelSqlBoundary? boundary = null)
    {
        await EnsureWriteAccessAsync(windowsPrincipal, employeeId, CancellationToken.None);
        if (original.Id <= 0)
            throw new TelSqlRejectedException("Недопустимый идентификатор удаляемого телефонного номера.");
        if (boundary is not null)
            await boundary.Prepare();
        await TelSqlWrite.DeleteAsync(_db, windowsPrincipal, employeeId, original, attemptId, boundary?.Dispatch,
            CancellationToken.None);
    }

    /// <summary>Проверяет удаление до предварительных команд АТС.</summary>
    public virtual Task ValidateDeleteProposalAsync(Phone original, string? principal, int employeeId, CancellationToken ct) =>
        TelSqlWrite.ValidateDeleteAsync(_db, principal, employeeId, original, ct);

    internal virtual async Task<PhoneSyncOperationResult> SynchronizeWorkflowStepAsync(Guid attemptId,
        string? principal, int employeeId, int phoneId, bool beforeSql, int stepIndex, PhoneSyncOperation operation,
        CancellationToken ct, Func<PhoneSyncOperation, Task>? prepareDispatch = null)
    {
        var identity = attemptId.ToString("N");
        var assessingStep = false;
        try
        {
            if (attemptId == Guid.Empty || stepIndex < 0 || phoneId <= 0 ||
                beforeSql && operation is not { Kind: PhoneSyncKind.Xorcom, Deleting: true })
                throw new UnauthorizedAccessException("Не удалось подтвердить контекст команды АТС.");

            var (procedure, fill) = await PreparePhoneSyncAsync(phoneId, operation, ct, requireExplicitDelete: true);
            if (prepareDispatch is not null)
                await prepareDispatch(operation);
            await AuthorizeWorkflowTargetAsync(principal, employeeId, phoneId, beforeSql, operation, ct);

            ct.ThrowIfCancellationRequested();
            await ExecuteReturnCodeAsync(procedure, new DynamicParameters(), fill, () =>
            {
                ct.ThrowIfCancellationRequested();
                assessingStep = true;
            });
            return new PhoneSyncOperationResult(identity, operation, PhoneSyncPhase.Succeeded);
        }
        catch (Exception error) when (error is InvalidOperationException or UnauthorizedAccessException or
            System.Data.Common.DbException or TimeoutException or OperationCanceledException or Microsoft.JSInterop.JSException)
        {
            if (assessingStep)
                return new PhoneSyncOperationResult(identity, operation, PhoneSyncPhase.Unknown,
                    error is PhoneSyncReturnCodeException
                        ? $"{error.Message} Исход команды АТС не подтверждён. Повтор заблокирован."
                        : "Исход команды АТС не подтверждён. Повтор заблокирован.");
            var phase = error is UnauthorizedAccessException or InvalidOperationException
                ? PhoneSyncPhase.Rejected : PhoneSyncPhase.NotSent;
            return new PhoneSyncOperationResult(identity, operation, phase,
                "Не удалось проверить цель или подготовить команду АТС. Команда не отправлена.");
        }
    }

    /// <summary>Выполняет процедуры АТС и возвращает совместимый результат каждой операции.</summary>
    public virtual async Task<IReadOnlyList<PhoneSyncResult>> SynchronizeAsync(int phoneId, IEnumerable<PhoneSyncOperation> operations)
    {
        var results = await SynchronizePhasedAsync(Guid.NewGuid().ToString("N"), phoneId, operations);
        return ToSyncResults(results);
    }

    /// <summary>Выполняет запланированные сервером команды Tel только после свежей проверки сотрудника и цели.</summary>
    internal virtual async Task<IReadOnlyList<PhoneSyncResult>> SynchronizeTelAsync(
        string? windowsPrincipal, int employeeId, int phoneId, IEnumerable<PhoneSyncOperation> operations,
        CancellationToken cancellationToken)
    {
        var results = await SynchronizeTelPhasedAsync(Guid.NewGuid().ToString("N"), windowsPrincipal, employeeId, phoneId, operations, cancellationToken);
        return ToSyncResults(results);
    }

    /// <summary>Оставляет вызывающей форме фактическую фазу каждого ATS вызова.</summary>
    internal virtual Task<IReadOnlyList<PhoneSyncOperationResult>> SynchronizeTelPhasedAsync(
        string attemptId, string? windowsPrincipal, int employeeId, int phoneId, IEnumerable<PhoneSyncOperation> operations,
        CancellationToken cancellationToken, Func<PhoneSyncOperation, Task>? prepareDispatch = null) =>
        SynchronizeCoreAsync(attemptId, phoneId, operations,
            operation => AuthorizeTelDispatchAsync(windowsPrincipal, employeeId, phoneId, operation, cancellationToken),
            prepareDispatch);

    /// <summary>Различает catalog/preflight до dispatch и неизвестный ответ после фактического Execute.</summary>
    public virtual Task<IReadOnlyList<PhoneSyncOperationResult>> SynchronizePhasedAsync(
        string attemptId,
        int phoneId,
        IEnumerable<PhoneSyncOperation> operations) =>
        SynchronizeCoreAsync(attemptId, phoneId, operations, null);

    private async Task<IReadOnlyList<PhoneSyncOperationResult>> SynchronizeCoreAsync(
        string attemptId, int phoneId, IEnumerable<PhoneSyncOperation> operations,
        Func<PhoneSyncOperation, Task>? authorize, Func<PhoneSyncOperation, Task>? prepareDispatch = null)
    {
        var results = new List<PhoneSyncOperationResult>();
        foreach (var operation in operations.Distinct())
        {
            var dispatched = false;
            try
            {
                var (procedure, fill) = await PreparePhoneSyncAsync(phoneId, operation, CancellationToken.None);
                if (prepareDispatch is not null)
                    await prepareDispatch(operation);
                if (authorize is not null)
                    await authorize(operation);
                await ExecuteReturnCodeAsync(procedure, new DynamicParameters(), fill, () => dispatched = true);
                results.Add(new PhoneSyncOperationResult(attemptId, operation, PhoneSyncPhase.Succeeded));
            }
            catch (Microsoft.Data.SqlClient.SqlException ex)
            {
                results.Add(new PhoneSyncOperationResult(attemptId, operation,
                    dispatched ? PhoneSyncPhase.Unknown : PhoneSyncPhase.NotSent, ex.Message));
            }
            catch (UnauthorizedAccessException ex) when (authorize is not null && !dispatched)
            {
                results.Add(new PhoneSyncOperationResult(attemptId, operation, PhoneSyncPhase.Rejected, ex.Message));
            }
            catch (InvalidOperationException ex)
            {
                results.Add(new PhoneSyncOperationResult(attemptId, operation,
                    dispatched ? PhoneSyncPhase.Failed : PhoneSyncPhase.Rejected, ex.Message));
            }
        }
        return results;
    }

    private async Task<(string Procedure, Action<DynamicParameters> Fill)> PreparePhoneSyncAsync(
        int phoneId, PhoneSyncOperation operation, CancellationToken ct, bool requireExplicitDelete = false)
    {
        switch (operation.Kind)
        {
            case PhoneSyncKind.Meridian:
                return (SQLQueries.SP_ТелефонСинхронизацияMeridian, parameters =>
                {
                    parameters.Add("@ПортАТС", operation.Key);
                    parameters.Add("@ОткрытьСоединение", 1);
                    parameters.Add("@ЗакрытьСоединение", 1);
                    parameters.Add("@showTrace", 2);
                });
            case PhoneSyncKind.Xorcom:
                var hasDelete = (await _db.QueryRequiredAsync<int>(SQLQueries.SELECT_ПроцедураИмеетПараметр,
                    new { ProcedureName = SQLQueries.SP_PhoneSync_Xorcom, ParameterName = "@Удаление" }, ct)).SingleOrDefault() > 0;
                if (requireExplicitDelete && operation.Deleting && !hasDelete)
                    throw new InvalidOperationException("Процедура Xorcom не подтверждает возможность удаления.");
                return (SQLQueries.SP_PhoneSync_Xorcom, parameters =>
                {
                    parameters.Add("@КодТелефонногоНомера", phoneId);
                    if (hasDelete) parameters.Add("@Удаление", operation.Deleting);
                });
            case PhoneSyncKind.Ccm:
                return (SQLQueries.SP_PhoneSync_Ccm, parameters => parameters.Add("@КодОборудования", int.Parse(operation.Key)));
            default:
                throw new InvalidOperationException("Неизвестный вид синхронизации АТС.");
        }
    }

    private async Task AuthorizeWorkflowTargetAsync(string? principal, int employeeId, int phoneId,
        bool beforeSql, PhoneSyncOperation operation, CancellationToken ct)
    {
        if (beforeSql || operation.Kind == PhoneSyncKind.Xorcom)
        {
            await AuthorizeTelDispatchAsync(principal, employeeId, phoneId, operation, ct);
            return;
        }

        if (string.IsNullOrWhiteSpace(operation.Key) || operation.Key.Any(char.IsControl) ||
            operation.Kind == PhoneSyncKind.Ccm && (operation.Deleting ||
                !int.TryParse(operation.Key, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0 ||
                id.ToString(CultureInfo.InvariantCulture) != operation.Key))
            throw new UnauthorizedAccessException("Цель команды АТС не подтверждена.");

        // Meridian и CCM могут обслуживать прежний порт или оборудование, уже снятое со связи.
        // Их точная цель сверяется с серверным планом SQL операции в BeginStepAsync.
        await EnsureWriteAccessAsync(principal, employeeId, ct);
    }

    private async Task ExecuteReturnCodeAsync(
        string procedure,
        DynamicParameters parameters,
        Action<DynamicParameters> fill,
        Action dispatch)
    {
        fill(parameters);
        parameters.Add("@RETURN_VALUE", dbType: DbType.Int32, direction: ParameterDirection.ReturnValue);
        dispatch();
        await _db.ExecuteAsync(procedure, parameters, commandType: CommandType.StoredProcedure);
        var code = parameters.Get<int>("@RETURN_VALUE");
        if (code != 0) throw new PhoneSyncReturnCodeException(code);
    }

    private sealed class PhoneSyncReturnCodeException(int code)
        : InvalidOperationException($"Процедура вернула код {code}.");

    private async Task AuthorizeTelDispatchAsync(string? windowsPrincipal, int employeeId, int phoneId,
        PhoneSyncOperation operation, CancellationToken cancellationToken)
    {
        if (phoneId <= 0 || string.IsNullOrWhiteSpace(operation.Key) ||
            (operation.Kind == PhoneSyncKind.Ccm && (operation.Deleting || !int.TryParse(operation.Key, out var equipmentId) || equipmentId <= 0)))
            throw new UnauthorizedAccessException("Цель команды АТС не подтверждена.");

        if (operation.Kind == PhoneSyncKind.Xorcom)
        {
            var stored = (await _db.QueryRequiredAsync<Phone>(SQLQueries.SELECT_ТелефонДляФормы,
                new { Id = phoneId }, cancellationToken)).SingleOrDefault();
            var station = stored?.StationId is { } stationId
                ? (await _db.QueryRequiredAsync<PhoneStationLookup>(SQLQueries.SELECT_ТелефонСтанцияПоИдентификатору,
                    new { Id = stationId }, cancellationToken)).SingleOrDefault()
                : null;
            if (!string.Equals(station?.XorcomName, operation.Key, StringComparison.Ordinal))
                throw new UnauthorizedAccessException("Сохранённая станция телефонного номера изменилась. Команда Xorcom не отправлена.");
        }

        await EnsureWriteAccessAsync(windowsPrincipal, employeeId, cancellationToken);
    }

    private async Task EnsureWriteAccessAsync(string? windowsPrincipal, int employeeId, CancellationToken cancellationToken)
    {
        var employee = await GetCurrentUserAsync(windowsPrincipal, cancellationToken);
        if (employee is null || employee.Id != employeeId || !employee.HasRole(WriteRole))
            throw new UnauthorizedAccessException("Не удалось подтвердить сотрудника и его право на изменение телефонного номера (роль 43).");
    }

    private static IReadOnlyList<PhoneSyncResult> ToSyncResults(IEnumerable<PhoneSyncOperationResult> results) =>
        results.Select(item => new PhoneSyncResult(item.Operation, item.Error,
            item.Phase == PhoneSyncPhase.Unknown ? PhoneSyncOutcome.Unknown :
            item.Phase == PhoneSyncPhase.Succeeded ? PhoneSyncOutcome.Succeeded : PhoneSyncOutcome.Failed)).ToList();
}
