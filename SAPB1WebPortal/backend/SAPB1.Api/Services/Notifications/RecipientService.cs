using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using SAPB1.Api.DTOs.Admin;
using SAPB1.Api.Interfaces;
using SAPB1.Api.Services.Email;

namespace SAPB1.Api.Services.Notifications;

/// <summary>
/// Safeguard settings, manager mapping, user addresses, recipient preview and the controlled test send. Production sending does not
/// exist: the only message that can leave is one test message to an address on the configured test list.
/// </summary>
public class RecipientService
{
    private const int TestsPerMinute = 5;
    private static readonly ConcurrentDictionary<string, Queue<DateTime>> RecentTests = new();
    private static readonly Regex Domain = new(@"^[A-Za-z0-9]([A-Za-z0-9-]*[A-Za-z0-9])?(\.[A-Za-z0-9]([A-Za-z0-9-]*[A-Za-z0-9])?)+$", RegexOptions.Compiled);

    private readonly RecipientStore _store;
    private readonly NotificationStore _rules;
    private readonly NotificationService _notifications;
    private readonly RecipientResolver _resolver;
    private readonly INotificationCatalog _catalog;
    private readonly IEmailStore _email;
    private readonly EmailConfigurationService _emailService;
    private readonly ISmtpSender _smtp;
    private readonly ISapEmailDirectory _sap;
    private readonly IAdminService _admin;
    private readonly ICompanyContext _company;
    private readonly ICompanyRegistry _companies;
    private readonly QueueStore _queue;

    public RecipientService(RecipientStore store, NotificationStore rules, NotificationService notifications, RecipientResolver resolver, INotificationCatalog catalog,
        IEmailStore email, EmailConfigurationService emailService, ISmtpSender smtp, ISapEmailDirectory sap, IAdminService admin, ICompanyContext company, ICompanyRegistry companies, QueueStore queue)
    {
        _store = store; _rules = rules; _notifications = notifications; _resolver = resolver; _catalog = catalog;
        _email = email; _emailService = emailService; _smtp = smtp; _sap = sap; _admin = admin; _company = company; _companies = companies; _queue = queue;
    }

    private string Company => _company.CompanyCode;
    private string User => string.IsNullOrWhiteSpace(_company.Username) ? "unknown" : _company.Username;
    private static DateOnly Today => DateOnly.FromDateTime(DateTime.UtcNow.AddMinutes(330));

    // ---- safeguard settings ---------------------------------------------------------------------

    public async Task<NotificationSettingsDto> GetSettingsAsync(bool mayChangeExternal, CancellationToken ct)
    {
        var s = await _store.GetSettingsAsync(Company, ct);
        var smtp = await _email.GetAsync(Company, ct);
        return new NotificationSettingsDto
        {
            AllowCustomerEmails = s.AllowCustomerEmails, AllowSupplierEmails = s.AllowSupplierEmails, AllowTypedExternal = s.AllowTypedExternal,
            AllowTestSend = s.AllowTestSend, ApprovedDomains = s.ApprovedDomains, TestRecipients = s.TestRecipients, AdministratorEmails = s.AdministratorEmails,
            EngineEnabled = s.EngineEnabled, ProductionSendingAvailable = NotificationDelivery.ProductionSendingAvailable, HourlyLimit = s.HourlyLimit,
            MaxHourlyLimit = NotificationDelivery.MaxPerHour, BodyRetentionDays = NotificationDelivery.BodyRetentionDays, SenderEmail = smtp?.SenderEmail,
            SmtpPasswordSet = smtp is not null && (!smtp.UseAuthentication || smtp.PasswordProtected is not null),
            SenderIsPersonalMailbox = smtp is not null && EmailConfigurationService.IsPublicMailAddress(smtp.SenderEmail), CanChangeExternal = mayChangeExternal
        };
    }

    public async Task<NotificationSettingsDto> SaveSettingsAsync(NotificationSettingsDto input, bool mayChangeExternal, CancellationToken ct)
    {
        var old = await _store.GetSettingsAsync(Company, ct);
        var domains = EmailValidation.SplitList(input.ApprovedDomains).Select(d => d.TrimStart('@').ToLowerInvariant()).Distinct().ToList();
        if (domains.Count > 50 || domains.Any(d => d.Length > 253 || !Domain.IsMatch(d))) throw new ArgumentException("Approved domains: enter names such as company.com, at most 50.");
        var tests = await InternalListAsync(input.TestRecipients, "Test recipients", ct);
        var administrators = await InternalListAsync(input.AdministratorEmails, "Administrator addresses", ct);

        var hourly = input.HourlyLimit ?? old.HourlyLimit;
        if (hourly is < 1 or > NotificationDelivery.MaxPerHour) throw new ArgumentException($"Emails per hour: enter a number from 1 to {NotificationDelivery.MaxPerHour}.");

        var next = new SettingsRecord
        {
            HourlyLimit = hourly,
            AllowCustomerEmails = input.AllowCustomerEmails, AllowSupplierEmails = input.AllowSupplierEmails, AllowTypedExternal = input.AllowTypedExternal,
            AllowTestSend = input.AllowTestSend, ApprovedDomains = domains.Count == 0 ? null : string.Join("; ", domains),
            TestRecipients = tests, AdministratorEmails = administrators
        };

        var opensExternal = (next.AllowCustomerEmails && !old.AllowCustomerEmails) || (next.AllowSupplierEmails && !old.AllowSupplierEmails)
                            || (next.AllowTypedExternal && !old.AllowTypedExternal);
        var domainsChanged = !string.Equals(next.ApprovedDomains ?? "", old.ApprovedDomains ?? "", StringComparison.OrdinalIgnoreCase);
        // switching something off never needs the extra permission; opening it, or changing which domains are accepted, does
        if ((opensExternal || domainsChanged) && !mayChangeExternal) throw new UnauthorizedAccessException("Changing who outside the company may receive mail needs the External Enable permission.");
        if ((opensExternal || (next.AllowTestSend && !old.AllowTestSend)) && !input.Confirm) throw new ArgumentException("Confirm that you want to switch this on.");
        if (next.AllowTestSend && next.TestRecipients is null) throw new ArgumentException("Add at least one test recipient before switching test sending on.");

        await _store.SaveSettingsAsync(Company, next, User, JsonSerializer.Serialize(new { before = old, after = next }), ct);
        return await GetSettingsAsync(mayChangeExternal, ct);
    }

    /// <summary>A short list of the company's own addresses: valid, and not a customer's, supplier's or inactive salesperson's.</summary>
    private async Task<string?> InternalListAsync(string? value, string label, CancellationToken ct)
    {
        var list = EmailValidation.SplitList(value).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (list.Count == 0) return null;
        if (list.Count > 10) throw new ArgumentException($"{label}: at most 10 addresses.");
        var bad = list.FirstOrDefault(a => !EmailValidation.IsAddress(a));
        if (bad is not null) throw new ArgumentException($"{label}: '{(bad.Length > 60 ? bad[..60] : bad)}' is not a valid email address.");
        await RejectOutsidersAsync(list, label, ct);
        return string.Join("; ", list);
    }

    private async Task RejectOutsidersAsync(IReadOnlyCollection<string> addresses, string label, CancellationToken ct)
    {
        if (addresses.Count == 0) return;
        var oc = StringComparer.OrdinalIgnoreCase;
        if ((await _sap.FindCustomerAddressesAsync(addresses, ct)).Count > 0) throw new ArgumentException($"{label}: an address belongs to a SAP customer.");
        if ((await _sap.FindSupplierAddressesAsync(addresses, ct)).Count > 0) throw new ArgumentException($"{label}: an address belongs to a SAP supplier.");
        var inactive = RecipientResolver.InactiveAddresses(await _sap.GetSalespersonsAsync(ct), (await _email.GetMappingsAsync(Company, ct)).ToDictionary(m => m.SapSlpCode));
        if (addresses.Any(a => inactive.Contains(a, oc))) throw new ArgumentException($"{label}: an address belongs to a salesperson who is inactive in SAP.");
    }

    // ---- manager mapping ------------------------------------------------------------------------

    public async Task<List<ManagerRowDto>> GetManagersAsync(CancellationToken ct)
    {
        var mapped = (await _store.GetManagersAsync(Company, ct)).ToDictionary(m => m.SapSlpCode);
        return (await _sap.GetSalespersonsAsync(ct)).Select(s =>
        {
            mapped.TryGetValue(s.SlpCode, out var m);
            return new ManagerRowDto
            {
                SlpCode = s.SlpCode, SalespersonName = s.Name, SalespersonActive = s.Active, ManagerName = m?.ManagerName, ManagerEmail = m?.ManagerEmail,
                ManagerUsername = m?.ManagerUsername, MappingActive = m?.IsActive ?? false, UpdatedBy = m?.UpdatedBy,
                UpdatedAtUtc = m is null ? null : DateTime.SpecifyKind(m.UpdatedAtUtc, DateTimeKind.Utc)
            };
        }).ToList();
    }

    public async Task<List<ManagerRowDto>> SaveManagersAsync(List<ManagerChangeDto>? items, CancellationToken ct)
    {
        if (items is null || items.Count == 0) throw new ArgumentException("Nothing to save.");
        if (items.Count > 2000) throw new ArgumentException("Too many rows in one save.");
        if (items.Any(i => i is null)) throw new ArgumentException("An empty row was sent.");
        var duplicate = items.GroupBy(i => i.SlpCode).FirstOrDefault(g => g.Count() > 1);
        if (duplicate is not null) throw new ArgumentException($"Salesperson code {duplicate.Key} appears more than once.");

        var salespersons = (await _sap.GetSalespersonsAsync(ct)).ToDictionary(s => s.SlpCode);
        var existing = (await _store.GetManagersAsync(Company, ct)).ToDictionary(m => m.SapSlpCode);
        var mappings = (await _email.GetMappingsAsync(Company, ct)).ToDictionary(m => m.SapSlpCode);
        var users = await _admin.GetUsersAsync(ct);
        var rows = new List<ManagerRecord>();
        var errors = new List<string>();

        foreach (var i in items)
        {
            if (!salespersons.TryGetValue(i.SlpCode, out var sp)) { errors.Add($"Code {i.SlpCode}: no such salesperson in SAP."); continue; }
            existing.TryGetValue(i.SlpCode, out var old);
            if (!i.Active)
            {
                if (old is null) errors.Add($"{sp.Name}: there is no mapping to deactivate.");
                else rows.Add(new ManagerRecord { SapSlpCode = i.SlpCode, ManagerName = old.ManagerName, ManagerEmail = old.ManagerEmail, ManagerUsername = old.ManagerUsername, IsActive = false });
                continue;
            }
            if (!sp.Active) { errors.Add($"{sp.Name}: is inactive in SAP; no manager can be assigned."); continue; }
            var name = (i.ManagerName ?? "").Trim();
            var email = (i.ManagerEmail ?? "").Trim();
            var username = string.IsNullOrWhiteSpace(i.ManagerUsername) ? null : i.ManagerUsername.Trim();
            if (name.Length is 0 or > 200 || name.Any(char.IsControl)) errors.Add($"{sp.Name}: enter the manager's name.");
            if (!EmailValidation.IsAddress(email)) errors.Add($"{sp.Name}: enter one valid manager email address.");
            if (mappings.TryGetValue(i.SlpCode, out var own) && own.Email.Equals(email, StringComparison.OrdinalIgnoreCase)) errors.Add($"{sp.Name}: the manager's address is the salesperson's own.");
            if (username is not null && !users.Any(u => u.IsActive && u.Username.Trim().Equals(username, StringComparison.OrdinalIgnoreCase)))
                errors.Add($"{sp.Name}: '{username}' is not an active portal user.");
            rows.Add(new ManagerRecord { SapSlpCode = i.SlpCode, ManagerName = name, ManagerEmail = email, ManagerUsername = username, IsActive = true });
        }
        if (errors.Count > 0) throw new ArgumentException(string.Join(" ", errors.Take(10)) + (errors.Count > 10 ? $" And {errors.Count - 10} more." : ""));

        await RejectOutsidersAsync(rows.Where(r => r.IsActive).Select(r => r.ManagerEmail).Distinct(StringComparer.OrdinalIgnoreCase).ToList(), "Manager addresses", ct);
        await _store.SaveManagersAsync(Company, rows, User, ct);
        return await GetManagersAsync(ct);
    }

    public Task<List<NotificationAuditDto>> ManagerAuditAsync(int? slpCode, CancellationToken ct) =>
        _store.GetAuditAsync(Company, "Manager", slpCode?.ToString(CultureInfo.InvariantCulture), ct);

    // ---- user addresses -------------------------------------------------------------------------

    public async Task<List<UserEmailRowDto>> GetUserEmailsAsync(CancellationToken ct)
    {
        var saved = (await _store.GetUserEmailsAsync(Company, ct)).ToDictionary(u => u.Username.Trim(), u => u.Email, StringComparer.OrdinalIgnoreCase);
        return (await _admin.GetUsersAsync(ct)).Select(u => new UserEmailRowDto
        {
            Username = u.Username.Trim(), RoleName = u.RoleName, IsActive = u.IsActive, Email = saved.GetValueOrDefault(u.Username.Trim())
        }).ToList();
    }

    public async Task<List<UserEmailRowDto>> SaveUserEmailsAsync(List<UserEmailRowDto>? items, CancellationToken ct)
    {
        if (items is null || items.Count == 0) throw new ArgumentException("Nothing to save.");
        if (items.Count > 2000 || items.Any(i => i is null)) throw new ArgumentException("The list is not valid.");
        var users = (await _admin.GetUsersAsync(ct)).Select(u => u.Username.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var rows = new List<UserEmailRecord>();
        foreach (var i in items)
        {
            var name = (i.Username ?? "").Trim();
            var email = (i.Email ?? "").Trim();
            if (!users.Contains(name)) throw new ArgumentException($"'{name}' is not a portal user.");
            if (email.Length > 0 && !EmailValidation.IsAddress(email)) throw new ArgumentException($"{name}: enter one valid email address.");
            rows.Add(new UserEmailRecord { Username = name, Email = email });
        }
        if (rows.GroupBy(r => r.Username, StringComparer.OrdinalIgnoreCase).Any(g => g.Count() > 1)) throw new ArgumentException("A user appears more than once.");
        await RejectOutsidersAsync(rows.Where(r => r.Email.Length > 0).Select(r => r.Email).Distinct(StringComparer.OrdinalIgnoreCase).ToList(), "User addresses", ct);
        await _store.SaveUserEmailsAsync(Company, rows, User, ct);
        return await GetUserEmailsAsync(ct);
    }

    // ---- preview ----------------------------------------------------------------------------------

    private sealed record Sample(NotificationEvent Event, int? RuleId, ConditionNode? Conditions, List<RecipientEntry> Recipients, TemplateRecord? Template,
        RecipientContext Context, Dictionary<string, object?> RenderData);

    private async Task<Sample> BuildSampleAsync(NotificationSampleDto input, CancellationToken ct)
    {
        NotificationEvent ev;
        ConditionNode? conditions = null;
        List<RecipientEntry> recipients;
        int? templateId = input.TemplateId;
        if (input.RuleId is { } ruleId)
        {
            var rule = await _notifications.GetRuleAsync(ruleId, ct);
            ev = _catalog.Find(rule.EventId) ?? throw new ArgumentException("The rule's event no longer exists.");
            conditions = rule.Conditions;
            recipients = rule.Recipients.Select(r => new RecipientEntry(r.Kind, r.Type, r.Value, r.Conditions)).ToList();
            templateId = rule.TemplateId;
        }
        else
        {
            ev = _catalog.Find(input.EventId) ?? throw new ArgumentException("Choose a rule or an event.");
            recipients = (await _notifications.ValidateRecipientsAsync(ev, input.Recipients ?? new(), ct))
                .Select(r => new RecipientEntry(r.Kind, r.RecipientType, r.Value, NotificationService.FromJson(r.ConditionsJson))).ToList();
        }

        TemplateRecord? template = null;
        if (templateId is { } id)
        {
            template = await _rules.GetTemplateAsync(Company, id, ct) ?? throw new ArgumentException("The template does not exist.");
            if (template.EventId != ev.Id) throw new ArgumentException("The template was written for a different event.");
        }

        // only what was really provided is used to judge conditions; invented sample values fill the message only
        var data = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (key, value) in input.Data ?? new())
        {
            var field = ev.Fields.FirstOrDefault(f => f.Name == key) ?? throw new ArgumentException($"'{key}' is not a field of {ev.Name}.");
            if (string.IsNullOrWhiteSpace(value)) continue;
            if (value.Length > Conditions.MaxValueLength) throw new ArgumentException($"{field.Label}: the value is too long.");
            data[key] = field.Type switch
            {
                FieldType.Number => decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var n) ? n : throw new ArgumentException($"{field.Label}: enter a number."),
                FieldType.Date => DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : throw new ArgumentException($"{field.Label}: enter a date as yyyy-mm-dd."),
                _ => value.Trim()
            };
        }
        if (input.SalespersonCode is { } code)
        {
            var person = (await _sap.GetSalespersonsAsync(ct)).FirstOrDefault(s => s.SlpCode == code) ?? throw new ArgumentException("That salesperson does not exist in SAP.");
            if (ev.Fields.Any(f => f.Name == "SalespersonCode")) data["SalespersonCode"] = (decimal)code;
            if (ev.Fields.Any(f => f.Name == "SalespersonName")) data["SalespersonName"] = person.Name;
        }

        var render = new Dictionary<string, object?>(data, StringComparer.Ordinal);
        foreach (var f in ev.Fields.Where(f => !render.ContainsKey(f.Name)))
            render[f.Name] = f.Type switch { FieldType.Number => 12345.50m, FieldType.Date => Today, _ => $"Sample {f.Label.ToLowerInvariant()}" };
        render["CompanyName"] = _companies.FindByCode(Company)?.Name ?? Company;
        render["EventDate"] = Today;
        render["PortalLink"] = "https://portal.example.com";

        var context = new RecipientContext
        {
            Data = data, SalespersonCode = input.SalespersonCode, CustomerEmail = input.CustomerEmail, SupplierEmail = input.SupplierEmail,
            DocumentOwnerEmail = input.DocumentOwnerEmail, DocumentCreatorEmail = input.DocumentCreatorEmail
        };
        return new Sample(ev, input.RuleId, conditions, recipients, template, context, render);
    }

    private static RenderedMessage Render(Sample s) => s.Template is { } t
        ? Templates.Render(t.Subject, t.BodyHtml, t.BodyText, s.Event, s.RenderData, SampleLines)
        : Templates.Render(s.Event.Name, $"<p>Sample message for <b>{WebUtility.HtmlEncode(s.Event.Name)}</b>. No template was chosen.</p>", null, s.Event, s.RenderData);

    private static readonly ItemLine[] SampleLines = { new("ITEM-1", "Sample item", 10, 1500), new("ITEM-2", "Another sample item", 2.5m, 845.75m) };

    private async Task<(Sample Sample, List<ResolvedRecipient> Recipients, bool Met)> ResolveAsync(NotificationSampleDto input, CancellationToken ct)
    {
        var sample = await BuildSampleAsync(input, ct);
        var met = Conditions.Evaluate(sample.Conditions, sample.Event, sample.Context.Data, Today);
        var resolved = await _resolver.ResolveAsync(Company, sample.Event, sample.Recipients, sample.Context, Today, ct);

        // the log names the source and the outcome; addresses are always masked there
        await _store.LogAsync(Company, "Resolve", sample.RuleId, resolved.Select(r => (r.Eligible ? "Info" : "Warning",
            $"{(r.Eligible ? "Eligible" : "Excluded")}: {r.Kind} {r.Source} {(r.Kind == "Bcc" ? "" : RecipientResolver.Mask(r.Address))} {r.Reason} (preview by {User})".Replace("  ", " ")))
            .DefaultIfEmpty(("Warning", $"No recipient entries. (preview by {User})")), ct);
        return (sample, resolved, met);
    }

    public async Task<NotificationPreviewDto> PreviewAsync(NotificationSampleDto input, bool maySeeAddresses, CancellationToken ct)
    {
        var (sample, resolved, met) = await ResolveAsync(input, ct);
        var message = Render(sample);
        return new NotificationPreviewDto
        {
            EventName = sample.Event.Name, ConditionsText = Conditions.Describe(sample.Conditions, sample.Event), ConditionsMet = met,
            Recipients = resolved.Select(r => new PreviewRecipientDto
            {
                Kind = r.Kind, Source = r.Source, Name = r.Name, Address = maySeeAddresses ? r.Address : RecipientResolver.Mask(r.Address), Eligible = r.Eligible, Reason = r.Reason
            }).ToList(),
            EligibleCount = met ? resolved.Count(r => r.Eligible) : 0, AddressesMasked = !maySeeAddresses,
            Subject = message.Subject, Html = message.Html, Text = message.Text
        };
    }

    // ---- test send --------------------------------------------------------------------------------

    /// <summary>
    /// Sends ONE message, to ONE address from the configured test list - never to the rule's resolved recipients, and with no CC or BCC.
    /// Off until an administrator switches it on.
    /// </summary>
    public async Task<NotificationTestResultDto> TestSendAsync(NotificationTestSendDto input, CancellationToken ct)
    {
        var recipient = (input.TestRecipient ?? "").Trim();
        async Task<ArgumentException> Refuse(string why)
        {
            await _store.LogAsync(Company, "TestSend", input.RuleId, new[] { ("Warning", $"Refused: {RecipientResolver.Mask(recipient)} - {why} (requested by {User})") }, ct);
            return new ArgumentException(why);
        }

        var settings = await _store.GetSettingsAsync(Company, ct);
        if (!settings.AllowTestSend) throw await Refuse("Test sending is switched off. An administrator can switch it on under Safeguard settings.");
        if (!input.Confirm) throw await Refuse("Confirm that you want to send a real test message.");
        if (!EmailValidation.IsAddress(recipient)) throw await Refuse("Choose one test recipient.");
        if (!EmailValidation.SplitList(settings.TestRecipients).Contains(recipient, StringComparer.OrdinalIgnoreCase))
            throw await Refuse("That address is not on the test recipient list.");
        try { await RejectOutsidersAsync(new[] { recipient }, "Test recipient", ct); }
        catch (ArgumentException ex) { throw await Refuse(ex.Message); } // re-checked: SAP data may have changed since the list was saved

        var (sample, resolved, _) = await ResolveAsync(input, ct);
        var message = Render(sample);
        SmtpSettings session;
        try { session = await _emailService.SendSettingsAsync(ct); }
        catch (ArgumentException ex) { throw await Refuse(ex.Message); } // no SMTP settings or password yet
        try { Throttle(); }
        catch (ArgumentException ex) { throw await Refuse(ex.Message); }
        // a test message uses the same mailbox, so it counts against the same hourly limit as queued ones
        var attempt = await _queue.ReserveTestAsync(Company, User, ct)
                      ?? throw await Refuse("The hourly sending limit has been reached. Try again later.");

        await _queue.AuditAsync(Company, User, "TestSend", "TestSend", attempt.ToString(CultureInfo.InvariantCulture),
            $"Test message to {RecipientResolver.Mask(recipient)}" + (input.RuleId is { } id ? $" for rule {id}" : ""), ct);

        var note = $"TEST MESSAGE from the SAP B1 Business Hub, requested by {User}. Sent only to the test address. A real run would have {resolved.Count(r => r.Eligible)} recipient(s). Values are samples.";
        var subject = "[TEST] " + message.Subject;
        var result = await _smtp.SendHtmlAsync(session, recipient, subject.Length > Templates.MaxSubject ? subject[..Templates.MaxSubject] : subject,
            note + "\n\n" + message.Text, $"<p style=\"background-color: #fff3cd; padding: 8px\"><b>{WebUtility.HtmlEncode(note)}</b></p>{message.Html}", CancellationToken.None); // the SMTP session has its own time limit

        // a server's reply often quotes the address: masked before it is stored or returned (the password is already removed)
        var reply = RecipientResolver.MaskText(result.Message);
        await _queue.FinishAttemptAsync(attempt, result.Success ? "Accepted" : "Failed", result.Success ? null : reply, CancellationToken.None);
        await _store.LogAsync(Company, "TestSend", input.RuleId, new[] { (result.Success ? "Info" : "Error",
            $"{(result.Success ? "Sent" : "Failed")}: test to {RecipientResolver.Mask(recipient)} (requested by {User}){(result.Success ? "" : " - " + reply)}") }, CancellationToken.None);
        return new NotificationTestResultDto { Success = result.Success, Message = reply };
    }

    private void Throttle()
    {
        var queue = RecentTests.GetOrAdd($"{Company}|{User}", _ => new Queue<DateTime>());
        lock (queue)
        {
            var now = DateTime.UtcNow;
            while (queue.Count > 0 && now - queue.Peek() > TimeSpan.FromMinutes(1)) queue.Dequeue();
            if (queue.Count >= TestsPerMinute) throw new ArgumentException("Too many tests in a minute. Wait a moment and try again.");
            queue.Enqueue(now);
        }
    }

    public Task<List<LogRecord>> LogsAsync(LogFilter filter, CancellationToken ct) => _store.GetLogsAsync(Company, filter, ct);

    /// <summary>What the preview screen offers: active salespersons, rules, events and the allowed test addresses.</summary>
    public async Task<object> SampleOptionsAsync(CancellationToken ct)
    {
        var settings = await _store.GetSettingsAsync(Company, ct);
        var (rules, _) = await _rules.ListRulesAsync(Company, null, null, null, 0, 200, ct);
        var roles = await _admin.GetRolesAsync(ct);
        return new
        {
            salespersons = (await _sap.GetSalespersonsAsync(ct)).Where(s => s.Active).Select(s => new { code = s.SlpCode, name = s.Name }),
            rules = rules.Select(r => new { r.Id, r.Name, r.EventId, r.Status }),
            events = _catalog.All.Select(e => new { e.Id, e.Name, e.Category, e.RecipientTypes }),
            roles = roles.Select(r => r.Name),
            testSendOn = settings.AllowTestSend,
            testRecipients = EmailValidation.SplitList(settings.TestRecipients)
        };
    }
}
