using System.Globalization;
using System.Text.Json;
using SAPB1.Api.DTOs.Admin;
using SAPB1.Api.Interfaces;
using SAPB1.Api.Services.Email;

namespace SAPB1.Api.Services.Notifications;

/// <summary>The events the application offers. A seam so tests can offer an implemented event before a real detector exists.</summary>
public interface INotificationCatalog
{
    IReadOnlyList<NotificationEvent> All { get; }
    NotificationEvent? Find(string? id);
}

/// <summary>
/// The events whose detector the application has registered. Only these are offered as available, so a rule can be activated only
/// when something can actually detect its event.
/// </summary>
public sealed record ConnectedEvents(IReadOnlyList<string> EventIds);

public sealed class DefaultNotificationCatalog : INotificationCatalog
{
    private readonly Dictionary<string, NotificationEvent> _byId;

    public DefaultNotificationCatalog(IEnumerable<ConnectedEvents> connected)
    {
        var ids = connected.SelectMany(c => c.EventIds).ToHashSet(StringComparer.Ordinal);
        All = EventCatalog.All.Select(e => ids.Contains(e.Id) && e.Status == EventStatus.PendingIntegration
            ? e with { Status = EventStatus.Implemented, StatusNote = null } : e).ToList();
        _byId = All.ToDictionary(e => e.Id, StringComparer.Ordinal);
    }

    public IReadOnlyList<NotificationEvent> All { get; }
    public NotificationEvent? Find(string? id) => id is not null && _byId.TryGetValue(id, out var e) ? e : null;
}

/// <summary>Rules and templates: validation, lifecycle and audit. Nothing here sends anything.</summary>
public class NotificationService
{
    public const int MaxRecipients = 20;
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };
    private static readonly string[] ValueRecipients = { "UsersWithRole", "SelectedUser", "SelectedAddress", "Salesperson" };

    private readonly NotificationStore _store;
    private readonly INotificationCatalog _catalog;
    private readonly ICompanyContext _company;
    private readonly IAdminService _admin;
    private readonly ISapEmailDirectory _sap;
    private readonly RecipientStore _settings;
    private readonly RecipientResolver _resolver;

    public NotificationService(NotificationStore store, INotificationCatalog catalog, ICompanyContext company, IAdminService admin,
        ISapEmailDirectory sap, RecipientStore settings, RecipientResolver resolver)
    {
        _store = store; _catalog = catalog; _company = company; _admin = admin; _sap = sap; _settings = settings; _resolver = resolver;
    }

    private string Company => _company.CompanyCode;
    private string User => string.IsNullOrWhiteSpace(_company.Username) ? "unknown" : _company.Username;

    private NotificationEvent Event(string? id) => _catalog.Find(id) ?? throw new ArgumentException("Choose an event from the list.");

    // ---- rules ----------------------------------------------------------------------------------

    public async Task<(List<NotificationRuleSummaryDto> Items, int Total)> ListRulesAsync(string? status, string? eventId, string? search, int page, int pageSize, CancellationToken ct)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 100);
        var (items, total) = await _store.ListRulesAsync(Company, status, eventId, search, (page - 1) * pageSize, pageSize, ct);
        return (items.Select(r => Summary(r, new NotificationRuleSummaryDto())).ToList(), total);
    }

    public async Task<NotificationRuleDto> GetRuleAsync(int id, CancellationToken ct) =>
        await ToDtoAsync(await RuleAsync(id, ct), ct);

    private async Task<RuleRecord> RuleAsync(int id, CancellationToken ct) =>
        await _store.GetRuleAsync(Company, id, ct) ?? throw new KeyNotFoundException("Rule not found.");

    public async Task<NotificationRuleDto> SaveRuleAsync(int id, NotificationRuleInput input, bool mayActivate, CancellationToken ct)
    {
        var existing = id == 0 ? null : await RuleAsync(id, ct);
        // saving takes an active rule out of service, so it needs the same right as switching it off
        if (existing?.Status == "Active" && !mayActivate) throw new UnauthorizedAccessException("This rule is active. Changing it needs the Activate permission.");
        if (existing is not null && input.Version is null) throw new ArgumentException("The version of the rule is missing. Reload and try again.");

        var record = await ValidateRuleAsync(input, ct);
        record.Id = id;
        record.CompanyCode = Company;
        var saved = await _store.SaveRuleAsync(record, input.Version, User, JsonSerializer.Serialize(new
        {
            record.Name, record.EventId, record.TriggerType, record.Priority, record.TemplateId,
            conditions = record.ConditionsJson, record.Description, recipients = record.Recipients.Select(r => new { r.Kind, r.RecipientType, r.Value, conditions = r.ConditionsJson }),
            schedule = record.Schedule, wasActive = existing?.Status == "Active"
        }, Json), ct);
        return await GetRuleAsync(saved, ct);
    }

    public async Task<NotificationRuleDto> ActivateAsync(int id, long version, CancellationToken ct)
    {
        var rule = await RuleAsync(id, ct);
        if (rule.Status == "Active") throw new ArgumentException("The rule is already active.");
        var blockers = await BlockersAsync(rule, ct);
        if (blockers.Count > 0) throw new ArgumentException("The rule cannot be activated: " + string.Join(" ", blockers));
        var next = rule.Schedule is null ? null : ScheduleCalculator.NextUtc(ToSchedule(rule.Schedule), DateTime.UtcNow);
        await _store.SetRuleStatusAsync(Company, id, "Active", next, version, User, "Activate", ct);
        return await GetRuleAsync(id, ct);
    }

    public async Task<NotificationRuleDto> DisableAsync(int id, long version, CancellationToken ct)
    {
        var rule = await RuleAsync(id, ct);
        if (rule.Status is "Draft" or "Disabled") throw new ArgumentException("The rule is not active.");
        await _store.SetRuleStatusAsync(Company, id, "Disabled", null, version, User, "Disable", ct);
        return await GetRuleAsync(id, ct);
    }

    public async Task DeleteAsync(int id, long version, CancellationToken ct)
    {
        var rule = await RuleAsync(id, ct);
        if (rule.Status == "Active") throw new ArgumentException("Disable the rule before deleting it.");
        await _store.DeleteRuleAsync(Company, id, version, User, ct);
    }

    private async Task<RuleRecord> ValidateRuleAsync(NotificationRuleInput input, CancellationToken ct)
    {
        var name = (input.Name ?? "").Trim();
        if (name.Length is 0 or > 150) throw new ArgumentException("Enter a rule name of at most 150 characters.");
        if (input.Description?.Length > 1000) throw new ArgumentException("The description is too long.");
        var ev = Event(input.EventId);
        var scheduled = input.TriggerType is "Scheduled" or "Recurring";
        if (input.TriggerType is not ("Event" or "Conditional" or "Scheduled" or "Recurring")) throw new ArgumentException("Choose a trigger type.");
        if (scheduled != (ev.TriggerType == "Scheduled"))
            throw new ArgumentException(ev.TriggerType == "Scheduled" ? $"{ev.Name} runs on a schedule." : $"{ev.Name} is triggered by the event, not by a schedule.");
        if (input.Priority is not ("Low" or "Normal" or "High")) throw new ArgumentException("Choose a priority.");
        ThrowIf(Conditions.Validate(input.Conditions, ev));
        if (input.TriggerType == "Conditional" && input.Conditions is null) throw new ArgumentException("A conditional rule needs at least one condition.");

        if (input.TemplateId is { } templateId)
        {
            var template = await _store.GetTemplateAsync(Company, templateId, ct) ?? throw new ArgumentException("The template does not exist.");
            if (template.EventId != ev.Id) throw new ArgumentException("The template was written for a different event.");
        }

        var records = await ValidateRecipientsAsync(ev, input.Recipients ?? new(), ct);

        ScheduleRecord? schedule = null;
        if (scheduled)
        {
            var s = ParseSchedule(input.Schedule ?? throw new ArgumentException("Set the schedule."));
            ThrowIf(ScheduleCalculator.Validate(s));
            schedule = new ScheduleRecord
            {
                Frequency = s.Frequency, TimeOfDay = s.TimeOfDay?.ToTimeSpan(), DaysOfWeek = s.DaysOfWeek is { Count: > 0 } d ? string.Join(",", d) : null,
                DayOfMonth = s.DayOfMonth, IntervalMinutes = s.IntervalMinutes, TimeZoneId = s.TimeZoneId,
                StartDate = s.StartDate.ToDateTime(TimeOnly.MinValue), EndDate = s.EndDate?.ToDateTime(TimeOnly.MinValue)
            };
        }
        else if (input.Schedule is not null) throw new ArgumentException("This rule is not scheduled; remove the schedule.");

        return new RuleRecord
        {
            Name = name, Description = string.IsNullOrWhiteSpace(input.Description) ? null : input.Description.Trim(), Category = ev.Category, EventId = ev.Id,
            TriggerType = input.TriggerType, Priority = input.Priority, ConditionsJson = ToJson(input.Conditions), TemplateId = input.TemplateId,
            Recipients = records, Schedule = schedule
        };
    }

    /// <summary>Recipient entries as they may be stored. Whether each address may actually receive is decided later by RecipientResolver.</summary>
    public async Task<List<RecipientRecord>> ValidateRecipientsAsync(NotificationEvent ev, List<NotificationRecipientDto> recipients, CancellationToken ct)
    {
        if (recipients.Count > MaxRecipients) throw new ArgumentException($"At most {MaxRecipients} recipient entries are allowed.");
        var records = new List<RecipientRecord>();
        List<RoleListItemDto>? roles = null;
        List<UserListItemDto>? users = null;
        List<SapSalesperson>? salespersons = null;
        foreach (var r in recipients)
        {
            if (r is null || r.Kind is not ("To" or "Cc" or "Bcc")) throw new ArgumentException("Each recipient must be To, Cc or Bcc.");
            if (!ev.RecipientTypes.Contains(r.Type)) throw new ArgumentException($"'{r.Type}' is not a recipient available for {ev.Name}.");
            var value = string.IsNullOrWhiteSpace(r.Value) ? null : r.Value.Trim();
            if (ValueRecipients.Contains(r.Type) != (value is not null)) throw new ArgumentException($"{r.Type}: {(value is null ? "choose a value." : "takes no value.")}");
            if (r.Type == "UsersWithRole")
            {
                roles ??= await _admin.GetRolesAsync(ct);
                if (!roles.Any(x => x.Name.Equals(value, StringComparison.OrdinalIgnoreCase))) throw new ArgumentException($"The role '{value}' does not exist.");
            }
            if (r.Type == "SelectedUser")
            {
                users ??= await _admin.GetUsersAsync(ct);
                if (!users.Any(x => x.Username.Trim().Equals(value, StringComparison.OrdinalIgnoreCase))) throw new ArgumentException($"The user '{value}' does not exist.");
            }
            if (r.Type == "Salesperson")
            {
                salespersons ??= await _sap.GetSalespersonsAsync(ct);
                var person = int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var code) ? salespersons.FirstOrDefault(s => s.SlpCode == code) : null;
                if (person is null) throw new ArgumentException("Choose a salesperson from the list.");
                if (!person.Active) throw new ArgumentException($"{person.Name} is inactive in SAP and can never receive notifications.");
            }
            if (r.Type == "SelectedAddress" && !EmailValidation.IsAddress(value!)) throw new ArgumentException($"'{value}' is not one valid email address.");
            ThrowIf(Conditions.Validate(r.Conditions, ev));
            records.Add(new RecipientRecord { Kind = r.Kind, RecipientType = r.Type, Value = value, ConditionsJson = ToJson(r.Conditions) });
        }
        if (records.GroupBy(x => (x.Kind, x.RecipientType, x.Value?.ToLowerInvariant(), x.ConditionsJson)).Any(g => g.Count() > 1))
            throw new ArgumentException("The same recipient is listed twice.");
        return records;
    }

    /// <summary>Everything that must be true before a rule may run. Re-checked at activation, not taken from the screen.</summary>
    private async Task<List<string>> BlockersAsync(RuleRecord rule, CancellationToken ct)
    {
        var blockers = new List<string>();
        var ev = _catalog.Find(rule.EventId);
        if (ev is null) return new List<string> { "Its event no longer exists." };
        if (ev.Status != EventStatus.Implemented) blockers.Add($"{ev.Name} is not available yet ({ev.StatusNote})");
        if (rule.TemplateId is not { } templateId) blockers.Add("Choose a template.");
        else
        {
            var template = await _store.GetTemplateAsync(Company, templateId, ct);
            if (template is null || !template.IsEnabled || template.EventId != ev.Id) blockers.Add("The template is missing, disabled or for another event.");
        }
        if (!rule.Recipients.Any(r => r.Kind == "To")) blockers.Add("Add at least one To recipient.");
        // what was saved is checked again against the event as it is now
        blockers.AddRange(Conditions.Validate(FromJson(rule.ConditionsJson), ev));
        foreach (var recipient in rule.Recipients)
        {
            if (!ev.RecipientTypes.Contains(recipient.RecipientType)) blockers.Add($"'{recipient.RecipientType}' is not a recipient available for {ev.Name}.");
            blockers.AddRange(Conditions.Validate(FromJson(recipient.ConditionsJson), ev));
        }
        if (rule.TemplateId is { } textId && await _store.GetTemplateAsync(Company, textId, ct) is { } text && text.EventId == ev.Id)
            blockers.AddRange(Templates.Validate(text.Subject, text.BodyHtml, text.BodyText, ev));
        if (await SameAsActiveAsync(rule, ct) is { } twin)
            blockers.Add($"The active rule \"{twin}\" already does exactly this (same event, conditions, recipients, message and schedule).");
        var settings = await _settings.GetSettingsAsync(Company, ct);
        if (!settings.AllowCustomerEmails && rule.Recipients.Any(r => r.RecipientType == "Customer")) blockers.Add("Sending to customers is switched off.");
        if (!settings.AllowSupplierEmails && rule.Recipients.Any(r => r.RecipientType == "Supplier")) blockers.Add("Sending to suppliers is switched off.");
        // entries whose address is already known are put through the same safeguards a real run would apply
        var fixedEntries = rule.Recipients.Where(r => r.RecipientType is "SelectedAddress" or "Salesperson").Select(r => new RecipientEntry(r.Kind, r.RecipientType, r.Value, null)).ToList();
        if (fixedEntries.Count > 0)
            foreach (var refused in (await _resolver.ResolveAsync(Company, ev, fixedEntries, new RecipientContext(), DateOnly.FromDateTime(DateTime.UtcNow.AddMinutes(330)), ct))
                         .Where(x => !x.Eligible && x.Reason?.StartsWith("Duplicate", StringComparison.Ordinal) != true))
                blockers.Add($"{refused.Source}{(refused.Name is null ? "" : " " + refused.Name)}: {refused.Reason}");
        if (rule.TriggerType is "Scheduled" or "Recurring")
        {
            if (rule.Schedule is null) blockers.Add("Set the schedule.");
            else if (ScheduleCalculator.NextUtc(ToSchedule(rule.Schedule), DateTime.UtcNow) is null) blockers.Add("The schedule has no future run.");
        }
        return blockers;
    }

    /// <summary>An active rule that would send the very same messages a second time.</summary>
    private async Task<string?> SameAsActiveAsync(RuleRecord rule, CancellationToken ct)
    {
        // the message is compared by what it says: two copies of one text are the same message
        async Task<string> Shape(RuleRecord r)
        {
            var text = r.TemplateId is { } id ? await _store.GetTemplateAsync(Company, id, ct) : null;
            return string.Join("\u0001", r.ConditionsJson, text?.Subject, text?.BodyHtml, text?.BodyText,
                string.Join(";", r.Recipients.Select(x => $"{x.Kind}:{x.RecipientType}:{x.Value?.ToLowerInvariant()}:{x.ConditionsJson}").Order(StringComparer.Ordinal)),
                r.Schedule is { } s ? $"{s.Frequency},{s.TimeOfDay},{s.DaysOfWeek},{s.DayOfMonth},{s.IntervalMinutes},{s.TimeZoneId}" : "");
        }
        var shape = await Shape(rule);
        var (others, _) = await _store.ListRulesAsync(Company, "Active", rule.EventId, null, 0, 200, ct);
        foreach (var other in others.Where(o => o.Id != rule.Id))
            if (await _store.GetRuleAsync(Company, other.Id, ct) is { } full && await Shape(full) == shape) return full.Name;
        return null;
    }

    private static Schedule ParseSchedule(NotificationScheduleDto s)
    {
        TimeOnly? time = null;
        if (!string.IsNullOrWhiteSpace(s.TimeOfDay))
            time = TimeOnly.TryParseExact(s.TimeOfDay, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var t) ? t : throw new ArgumentException("Enter the time as HH:mm.");
        var days = s.DaysOfWeek?.Select(d => Enum.TryParse<DayOfWeek>(d, true, out var v) && !int.TryParse(d, out _) ? v : throw new ArgumentException($"'{d}' is not a weekday.")).Distinct().ToList();
        DateOnly Date(string? v) => DateOnly.TryParseExact(v, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : throw new ArgumentException("Enter dates as yyyy-mm-dd.");
        return new Schedule(s.Frequency, time, days, s.DayOfMonth, s.IntervalMinutes, s.TimeZoneId ?? "", Date(s.StartDate), string.IsNullOrWhiteSpace(s.EndDate) ? null : Date(s.EndDate));
    }

    private static Schedule ToSchedule(ScheduleRecord s) => new(s.Frequency, s.TimeOfDay is { } t ? TimeOnly.FromTimeSpan(t) : null,
        s.DaysOfWeek?.Split(',').Select(Enum.Parse<DayOfWeek>).ToList(), s.DayOfMonth, s.IntervalMinutes, s.TimeZoneId,
        DateOnly.FromDateTime(s.StartDate), s.EndDate is { } e ? DateOnly.FromDateTime(e) : null);

    private static T Summary<T>(RuleRecord r, T dto) where T : NotificationRuleSummaryDto
    {
        dto.Id = r.Id; dto.Name = r.Name; dto.Category = r.Category; dto.EventId = r.EventId; dto.TriggerType = r.TriggerType; dto.Priority = r.Priority;
        dto.Status = r.Status; dto.Owner = r.Owner; dto.UpdatedBy = r.UpdatedBy; dto.UpdatedAtUtc = DateTime.SpecifyKind(r.UpdatedAtUtc, DateTimeKind.Utc);
        return dto;
    }

    private async Task<NotificationRuleDto> ToDtoAsync(RuleRecord r, CancellationToken ct)
    {
        var dto = Summary(r, new NotificationRuleDto());
        var ev = _catalog.Find(r.EventId);
        dto.Description = r.Description;
        dto.Conditions = FromJson(r.ConditionsJson);
        dto.ConditionsText = ev is null ? "" : Conditions.Describe(dto.Conditions, ev);
        dto.TemplateId = r.TemplateId;
        dto.Recipients = r.Recipients.Select(x => new NotificationRecipientDto { Kind = x.Kind, Type = x.RecipientType, Value = x.Value, Conditions = FromJson(x.ConditionsJson) }).ToList();
        if (r.Schedule is { } s)
            dto.Schedule = new NotificationScheduleDto
            {
                Frequency = s.Frequency, TimeOfDay = s.TimeOfDay?.ToString(@"hh\:mm"), DaysOfWeek = s.DaysOfWeek?.Split(',').ToList(), DayOfMonth = s.DayOfMonth,
                IntervalMinutes = s.IntervalMinutes, TimeZoneId = s.TimeZoneId, StartDate = s.StartDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                EndDate = s.EndDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), NextRunAtUtc = s.NextRunAtUtc is { } n ? DateTime.SpecifyKind(n, DateTimeKind.Utc) : null
            };
        dto.CreatedBy = r.CreatedBy;
        dto.CreatedAtUtc = DateTime.SpecifyKind(r.CreatedAtUtc, DateTimeKind.Utc);
        dto.LastError = r.LastError;
        dto.Version = r.UpdatedAtUtc.Ticks;
        dto.ActivationBlockers = r.Status == "Active" ? new List<string>() : await BlockersAsync(r, ct);
        return dto;
    }

    // ---- templates ------------------------------------------------------------------------------

    public async Task<List<NotificationTemplateDto>> ListTemplatesAsync(string? eventId, CancellationToken ct) =>
        (await _store.ListTemplatesAsync(Company, eventId, ct)).Select(ToDto).ToList();

    public async Task<NotificationTemplateDto> GetTemplateAsync(int id, CancellationToken ct) =>
        ToDto(await _store.GetTemplateAsync(Company, id, ct) ?? throw new KeyNotFoundException("Template not found."));

    public async Task<NotificationTemplateDto> SaveTemplateAsync(int id, NotificationTemplateInput input, bool mayActivate, CancellationToken ct)
    {
        var existing = id == 0 ? null : await _store.GetTemplateAsync(Company, id, ct) ?? throw new KeyNotFoundException("Template not found.");
        if (existing is not null && input.Version is null) throw new ArgumentException("The version of the template is missing. Reload and try again.");
        var name = (input.Name ?? "").Trim();
        if (name.Length is 0 or > 150) throw new ArgumentException("Enter a template name of at most 150 characters.");
        var ev = Event(input.EventId);
        ThrowIf(Templates.Validate(input.Subject, input.BodyHtml, input.BodyText, ev));
        if (existing is not null && existing.EventId != ev.Id && existing.UsedByRules > 0) throw new ArgumentException("Rules use this template, so its event cannot change.");
        // changing what an active rule sends is as consequential as switching a rule on
        if (existing?.UsedByActiveRules > 0 && !mayActivate) throw new UnauthorizedAccessException("An active rule uses this template. Changing it needs the Activate permission.");

        var record = new TemplateRecord
        {
            Id = id, CompanyCode = Company, Name = name, Category = ev.Category, EventId = ev.Id, Subject = input.Subject.Trim(),
            BodyHtml = input.BodyHtml, BodyText = string.IsNullOrWhiteSpace(input.BodyText) ? null : input.BodyText, IsEnabled = input.IsEnabled
        };
        var saved = await _store.SaveTemplateAsync(record, input.Version, User, JsonSerializer.Serialize(new { record.Name, record.EventId, record.Subject, record.IsEnabled, record.BodyHtml, record.BodyText }, Json), ct);
        return await GetTemplateAsync(saved, ct);
    }

    /// <summary>Renders what was typed with invented values; no SAP or customer data is read.</summary>
    public RenderedMessage Preview(NotificationTemplateInput input)
    {
        var ev = Event(input.EventId);
        ThrowIf(Templates.Validate(input.Subject, input.BodyHtml, input.BodyText, ev));
        var today = DateOnly.FromDateTime(DateTime.UtcNow.AddMinutes(330));
        var data = ev.Fields.ToDictionary(f => f.Name, f => (object?)(f.Type switch { FieldType.Number => 12345.50m, FieldType.Date => today, _ => $"Sample {f.Label.ToLowerInvariant()}" }));
        foreach (var extra in ev.ExtraVariables ?? Array.Empty<string>()) data[extra] = extra == "InvoiceCount" ? 2m : "INR 20,845.75";
        data["CompanyName"] = "Sample company";
        data["EventDate"] = today;
        data["PortalLink"] = "https://portal.example.com";
        return Templates.Render(input.Subject, input.BodyHtml, input.BodyText, ev, data,
            new[] { new ItemLine("ITEM-1", "Sample item", 10, 1500), new ItemLine("ITEM-2", "Another sample item", 2.5m, 845.75m) }, SampleTable(ev, today));
    }

    /// <summary>Invented rows for the preview of a message whose table is not document lines.</summary>
    private static MessageTable? SampleTable(NotificationEvent ev, DateOnly today)
    {
        if (ev.DocumentType == "Payment")
            return new MessageTable(new[] { new TableColumn("Invoice"), new TableColumn("Invoice total", true), new TableColumn("Paid now", true), new TableColumn("Still outstanding", true) },
                new[] { new object?[] { "1001", 15000m, 10000m, 5000m } });
        if (!ev.Id.StartsWith("payment.invoice.", StringComparison.Ordinal)) return null;
        return new MessageTable(
            new[] { new TableColumn("Customer"), new TableColumn("Invoice"), new TableColumn("Invoice date"), new TableColumn("Due date"), new TableColumn("Currency"),
                new TableColumn("Amount", true), new TableColumn("Outstanding", true), new TableColumn("Status") },
            new[]
            {
                new object?[] { "Sample customer A", "1001", today.AddDays(-40), today.AddDays(-10), "INR", 15000m, 15000m, "Overdue by 10 day(s)" },
                new object?[] { "Sample customer B", "1002", today.AddDays(-35), today.AddDays(-5), "INR", 5845.75m, 5845.75m, "Overdue by 5 day(s)" }
            },
            new[] { "Total outstanding, INR: 20,845.75 (2 invoice(s))" });
    }

    public Task<List<NotificationAuditDto>> AuditAsync(string entity, int id, CancellationToken ct) => _store.AuditAsync(Company, entity, id, ct);

    private static NotificationTemplateDto ToDto(TemplateRecord t) => new()
    {
        Id = t.Id, Name = t.Name, Category = t.Category, EventId = t.EventId, Subject = t.Subject, BodyHtml = t.BodyHtml, BodyText = t.BodyText, IsEnabled = t.IsEnabled,
        UpdatedBy = t.UpdatedBy, UpdatedAtUtc = DateTime.SpecifyKind(t.UpdatedAtUtc, DateTimeKind.Utc), Version = t.UpdatedAtUtc.Ticks, UsedByRules = t.UsedByRules
    };

    private static string? ToJson(ConditionNode? node) => node is null ? null : JsonSerializer.Serialize(node, Json);
    internal static ConditionNode? FromJson(string? json) => string.IsNullOrWhiteSpace(json) ? null : JsonSerializer.Deserialize<ConditionNode>(json, Json);

    private static void ThrowIf(IReadOnlyList<string> errors)
    {
        if (errors.Count > 0) throw new ArgumentException(string.Join(" ", errors));
    }
}
