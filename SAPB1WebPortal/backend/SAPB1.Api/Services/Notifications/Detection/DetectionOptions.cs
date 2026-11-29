namespace SAPB1.Api.Services.Notifications.Detection;

/// <summary>
/// Server configuration under Notifications:Detector. Detection is off unless Enabled is exactly "true". Any unreadable or out-of-range
/// value also keeps it off and is shown on the status screen: a mistake never widens what detection does.
/// </summary>
public sealed record DetectionOptions(bool Enabled, int PollSeconds, int Overlap, int CatchUpHours, int RunLimit, int PageSize, IReadOnlyList<string> Errors)
{
    public const int MaxCatchUpHours = 24, MaxRunLimit = 200, LeaseSeconds = 120, CallTimeoutSeconds = 60, MaxPages = 25;

    /// <summary>For recording what already exists when change detection starts: at most 200,000 documents.</summary>
    public const int StartPageSize = 500, MaxStartPages = 400;

    public bool Active => Enabled && Errors.Count == 0;

    public static DetectionOptions From(IConfiguration config)
    {
        var errors = new List<string>();
        const string section = "Notifications:Detector:";

        var raw = config[section + "Enabled"];
        var enabled = false;
        if (!string.IsNullOrWhiteSpace(raw) && !bool.TryParse(raw, out enabled)) errors.Add("Enabled must be true or false.");

        int Number(string key, int fallback, int min, int max)
        {
            var text = config[section + key];
            if (string.IsNullOrWhiteSpace(text)) return fallback;
            if (int.TryParse(text, out var value) && value >= min && value <= max) return value;
            errors.Add($"{key} must be a whole number from {min} to {max}.");
            return fallback;
        }

        return new DetectionOptions(enabled,
            Number("PollSeconds", 300, 30, 3600),
            Number("Overlap", 100, 0, 1000),
            Number("CatchUpHours", MaxCatchUpHours, 1, MaxCatchUpHours), // can be shortened, never lengthened
            Number("RunLimit", MaxRunLimit, 1, MaxRunLimit),
            Number("PageSize", 200, 1, 200),
            errors);
    }
}
