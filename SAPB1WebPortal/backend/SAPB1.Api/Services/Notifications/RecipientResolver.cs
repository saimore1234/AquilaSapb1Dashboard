using System.Text.RegularExpressions;
using SAPB1.Api.Auth;
using SAPB1.Api.DTOs.Admin;
using SAPB1.Api.Interfaces;
using SAPB1.Api.Services.Email;

namespace SAPB1.Api.Services.Notifications;

/// <summary>What is known about the thing a message is about. Detectors will fill this; a preview fills it with sample values.</summary>
public sealed class RecipientContext
{
    public IReadOnlyDictionary<string, object?> Data { get; init; } = new Dictionary<string, object?>();
    public int? SalespersonCode { get; init; }
    public string? CustomerEmail { get; init; }
    public string? SupplierEmail { get; init; }
    public string? DocumentOwnerEmail { get; init; }
    public string? DocumentCreatorEmail { get; init; }
}

public sealed record RecipientEntry(string Kind, string Type, string? Value, ConditionNode? Conditions);

/// <summary>One line of the outcome: either an address that would receive the message, or why a source produced nothing.</summary>
public sealed record ResolvedRecipient(string Kind, string Source, string? Name, string? Address, bool Eligible, string? Reason);

/// <summary>
/// Turns a rule's recipient entries into addresses and applies every safeguard. This is the only way recipients are obtained:
/// preview, test and (later) production sending all go through it. Rules cannot override any of it.
///  - an inactive salesperson never receives anything, whichever entry produced the address;
///  - an address held on a SAP customer or supplier is treated as theirs whatever its domain, and needs that switch;
///  - a typed or document address that is not in a portal directory is external and needs its switch and, if domains are listed, an approved domain;
///  - a data-restricted portal user only receives messages about their own salespersons.
/// </summary>
public class RecipientResolver
{
    private readonly RecipientStore _store;
    private readonly IEmailStore _email;
    private readonly ISapEmailDirectory _sap;
    private readonly IAdminService _admin;
    private readonly IConfiguration _config;

    public RecipientResolver(RecipientStore store, IEmailStore email, ISapEmailDirectory sap, IAdminService admin, IConfiguration config)
    {
        _store = store; _email = email; _sap = sap; _admin = admin; _config = config;
    }

    private const string Internal = "internal", Typed = "typed", Customer = "customer", Supplier = "supplier", Document = "document";

    private sealed record Candidate(string Kind, string Source, string? Name, string? Address, string? Problem, string Origin);

    public async Task<List<ResolvedRecipient>> ResolveAsync(string company, NotificationEvent ev, IReadOnlyList<RecipientEntry> entries, RecipientContext context, DateOnly today, CancellationToken ct)
    {
        var settings = await _store.GetSettingsAsync(company, ct);
        var salespersons = (await _sap.GetSalespersonsAsync(ct)).ToDictionary(s => s.SlpCode);
        var mappings = (await _email.GetMappingsAsync(company, ct)).ToDictionary(m => m.SapSlpCode);
        var managers = (await _store.GetManagersAsync(company, ct)).ToDictionary(m => m.SapSlpCode);
        var userEmails = (await _store.GetUserEmailsAsync(company, ct)).ToDictionary(u => u.Username.Trim(), u => u.Email, StringComparer.OrdinalIgnoreCase);
        var users = await _admin.GetUsersAsync(ct);
        var links = await _admin.GetSalespersonLinksAsync(company, ct);
        var administrators = EmailValidation.SplitList(settings.AdministratorEmails);

        var candidates = new List<Candidate>();
        void Add(RecipientEntry e, string source, string? name, string? address, string? problem, string origin = Internal) =>
            candidates.Add(new Candidate(e.Kind, source, name, address?.Trim(), problem, origin));

        void Salesperson(RecipientEntry e, string source, int? code)
        {
            if (code is not { } c) { Add(e, source, null, null, "The document has no salesperson."); return; }
            if (!salespersons.TryGetValue(c, out var sp)) { Add(e, source, $"Code {c}", null, "The salesperson does not exist in SAP."); return; }
            if (!sp.Active) { Add(e, source, sp.Name, null, "The salesperson is inactive in SAP."); return; }
            if (!mappings.TryGetValue(c, out var m) || string.IsNullOrWhiteSpace(m.Email)) { Add(e, source, sp.Name, null, "No notification email is mapped for this salesperson."); return; }
            if (!m.IsEnabled) { Add(e, source, sp.Name, m.Email, "Notifications are switched off for this salesperson."); return; }
            Add(e, source, sp.Name, m.Email, null);
        }

        void User(RecipientEntry e, string source, UserListItemDto u)
        {
            var name = u.Username.Trim();
            if (!u.IsActive) { Add(e, source, name, null, "The portal user is disabled."); return; }
            var codes = links.TryGetValue(u.Id, out var l) ? l : new List<int>();
            if (codes.Count > 0 && codes.All(c => salespersons.TryGetValue(c, out var s) && !s.Active)) { Add(e, source, name, null, "The user's salesperson is inactive in SAP."); return; }
            // the same limit the user has when looking at the portal
            if (AdminPolicy.IsDataRestrictedRole(u.RoleName, _config) && (context.SalespersonCode is not { } about || !codes.Contains(about)))
            {
                Add(e, source, name, null, "This user may not see this salesperson's data.");
                return;
            }
            if (!userEmails.TryGetValue(name, out var address)) { Add(e, source, name, null, "No email address is recorded for this user."); return; }
            Add(e, source, name, address, null);
        }

        foreach (var e in entries)
        {
            if (e.Conditions is not null && !Conditions.Evaluate(e.Conditions, ev, context.Data, today))
            {
                // a typed address is itself the sensitive value: never show it as a name
                Add(e, e.Type, e.Type == "SelectedAddress" ? null : e.Value, null, "The recipient's condition is not met.");
                continue;
            }
            switch (e.Type)
            {
                case "AssignedSalesperson":
                    Salesperson(e, e.Type, context.SalespersonCode);
                    break;
                case "Salesperson":
                    Salesperson(e, e.Type, int.TryParse(e.Value, out var fixedCode) ? fixedCode : null);
                    break;
                case "SalespersonManager":
                    if (context.SalespersonCode is not { } code) Add(e, e.Type, null, null, "The document has no salesperson.");
                    else if (salespersons.TryGetValue(code, out var of) && !of.Active) Add(e, e.Type, of.Name, null, "The salesperson is inactive in SAP.");
                    else if (!managers.TryGetValue(code, out var m) || !m.IsActive) Add(e, e.Type, salespersons.GetValueOrDefault(code)?.Name, null, "No manager is mapped for this salesperson.");
                    else Add(e, e.Type, m.ManagerName, m.ManagerEmail, null);
                    break;
                case "PortalAdministrator":
                    if (administrators.Length == 0) Add(e, e.Type, null, null, "No administrator email address is set.");
                    foreach (var a in administrators) Add(e, e.Type, "Administrator", a, null);
                    break;
                case "UsersWithRole":
                    var inRole = users.Where(u => string.Equals(u.RoleName, e.Value, StringComparison.OrdinalIgnoreCase)).ToList();
                    if (inRole.Count == 0) Add(e, e.Type, e.Value, null, "No user has this role.");
                    foreach (var u in inRole) User(e, $"{e.Type}: {e.Value}", u);
                    break;
                case "SelectedUser":
                    var selected = users.FirstOrDefault(u => u.Username.Trim().Equals(e.Value, StringComparison.OrdinalIgnoreCase));
                    if (selected is null) Add(e, e.Type, e.Value, null, "The user no longer exists.");
                    else User(e, e.Type, selected);
                    break;
                case "SelectedAddress":
                    Add(e, e.Type, null, e.Value, null, Typed);
                    break;
                case "DocumentOwner":
                    Add(e, e.Type, null, context.DocumentOwnerEmail, string.IsNullOrWhiteSpace(context.DocumentOwnerEmail) ? "No email address for the document owner." : null, Document);
                    break;
                case "DocumentCreator":
                    Add(e, e.Type, null, context.DocumentCreatorEmail, string.IsNullOrWhiteSpace(context.DocumentCreatorEmail) ? "No email address for the user who created the document." : null, Document);
                    break;
                case "Customer":
                    Add(e, e.Type, null, context.CustomerEmail, string.IsNullOrWhiteSpace(context.CustomerEmail) ? "No customer email address." : null, Customer);
                    break;
                case "Supplier":
                    Add(e, e.Type, null, context.SupplierEmail, string.IsNullOrWhiteSpace(context.SupplierEmail) ? "No supplier email address." : null, Supplier);
                    break;
                default:
                    Add(e, e.Type, null, null, "Unknown recipient type.");
                    break;
            }
        }

        return await SafeguardAsync(candidates, settings, salespersons, mappings, managers, userEmails, administrators, ct);
    }

    private async Task<List<ResolvedRecipient>> SafeguardAsync(List<Candidate> candidates, SettingsRecord settings, Dictionary<int, SapSalesperson> salespersons,
        Dictionary<int, SalespersonEmailRecord> mappings, Dictionary<int, ManagerRecord> managers, Dictionary<string, string> userEmails, string[] administrators, CancellationToken ct)
    {
        var oc = StringComparer.OrdinalIgnoreCase;
        var inactive = InactiveAddresses(salespersons.Values, mappings);

        // addresses the company has entered itself
        var directory = mappings.Values.Select(m => m.Email)
            .Concat(managers.Values.Where(m => m.IsActive).Select(m => m.ManagerEmail))
            .Concat(userEmails.Values).Concat(administrators)
            .Where(a => !string.IsNullOrWhiteSpace(a)).Select(a => a.Trim()).ToHashSet(oc);

        var addresses = candidates.Where(c => c.Problem is null && c.Address is not null && EmailValidation.IsAddress(c.Address)).Select(c => c.Address!).Distinct(oc).ToList();
        var customers = (await _sap.FindCustomerAddressesAsync(addresses, ct)).ToHashSet(oc);
        var suppliers = (await _sap.FindSupplierAddressesAsync(addresses, ct)).ToHashSet(oc);
        var domains = EmailValidation.SplitList(settings.ApprovedDomains).ToHashSet(oc);

        string? Refusal(Candidate c)
        {
            if (c.Problem is not null) return c.Problem;
            if (c.Address is null || !EmailValidation.IsAddress(c.Address)) return "The email address is not valid.";
            if (inactive.Contains(c.Address)) return "The address belongs to a salesperson who is inactive in SAP.";
            var isCustomer = c.Origin == Customer || customers.Contains(c.Address);
            var isSupplier = c.Origin == Supplier || suppliers.Contains(c.Address);
            if (isCustomer && !settings.AllowCustomerEmails) return "Customer: sending to customers is switched off.";
            if (isSupplier && !settings.AllowSupplierEmails) return "Supplier: sending to suppliers is switched off.";
            var external = isCustomer || isSupplier;
            if (!external && c.Origin is Typed or Document && !directory.Contains(c.Address))
            {
                if (!settings.AllowTypedExternal) return "External address: not in the portal's directories, and external recipients are switched off.";
                external = true;
            }
            // the domain list only narrows what is already allowed; it never allows anything by itself
            if (external && domains.Count > 0 && !domains.Contains(c.Address[(c.Address.IndexOf('@') + 1)..])) return "External address: its domain is not in the approved list.";
            return null;
        }

        var judged = candidates.Select((c, i) => (c, i, refusal: Refusal(c))).ToList();
        // one address receives one copy: To wins over Cc, Cc over Bcc
        static int Rank(string kind) => kind == "To" ? 0 : kind == "Cc" ? 1 : 2;
        var keep = judged.Where(j => j.refusal is null).GroupBy(j => j.c.Address!, oc)
            .Select(g => g.OrderBy(j => Rank(j.c.Kind)).ThenBy(j => j.i).First().i).ToHashSet();

        return judged.Select(j => j.refusal is null && !keep.Contains(j.i)
            ? new ResolvedRecipient(j.c.Kind, j.c.Source, j.c.Name, j.c.Address, false, "Duplicate: this address is already included.")
            : new ResolvedRecipient(j.c.Kind, j.c.Source, j.c.Name, j.c.Address, j.refusal is null, j.refusal)).ToList();
    }

    /// <summary>Every address known to belong to a salesperson who is inactive, by the portal mapping or by SAP's own field.</summary>
    public static HashSet<string> InactiveAddresses(IEnumerable<SapSalesperson> salespersons, IReadOnlyDictionary<int, SalespersonEmailRecord> mappings) =>
        salespersons.Where(s => !s.Active)
            .SelectMany(s => new[] { mappings.TryGetValue(s.SlpCode, out var m) ? m.Email : null, s.Email })
            .Where(a => !string.IsNullOrWhiteSpace(a)).Select(a => a!.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// "name@company.com" → "n***@company.com". Used for logs and for people who may not see addresses. Anything that is not exactly one
    /// valid address (a list, free text) is hidden completely: part of it could be another address.
    /// </summary>
    public static string? Mask(string? address) =>
        string.IsNullOrEmpty(address) ? address : EmailValidation.IsAddress(address) ? address[0] + "***" + address[address.IndexOf('@')..] : "***";

    private static readonly Regex AddressInText = new(@"[^\s<>()\[\],;:""@]+@[^\s<>()\[\],;:""'=@]+", RegexOptions.Compiled);

    /// <summary>
    /// Masks every address inside free text, such as a mail server's reply, which often quotes the recipient. The domain stays;
    /// the part before the '@' keeps its first character only.
    /// </summary>
    public static string MaskText(string? text) => string.IsNullOrEmpty(text) ? "" :
        AddressInText.Replace(text, m => m.Value[0] == '@' ? m.Value : m.Value[0] + "***" + m.Value[m.Value.LastIndexOf('@')..]);
}
