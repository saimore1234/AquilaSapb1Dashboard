using System.Text.RegularExpressions;

namespace SAPB1.Api.Auth;

/// <summary>Rules for NEW passwords only (set by an administrator, or chosen by the user). Existing passwords are never re-checked, so nobody is locked out by this.</summary>
public static class PasswordPolicy
{
    public const int MinLength = 12;

    /// <summary>Returns the reason a password is not acceptable, or null when it is fine.</summary>
    public static string? Validate(string? password, string? username)
    {
        if (string.IsNullOrEmpty(password) || password.Length < MinLength) return $"Password must be at least {MinLength} characters.";
        if (password.Length > 128) return "Password is too long (128 characters at most).";
        if (!password.Any(char.IsLetter) || !password.Any(char.IsDigit)) return "Password must contain at least one letter and one number.";
        var lower = password.ToLowerInvariant();
        var user = (username ?? "").Trim().ToLowerInvariant();
        if (user.Length >= 3 && (lower.Contains(user) || Undisguise(lower).Contains(Undisguise(user)))) return "Password must not contain the username.";
        if (lower.Distinct().Count() < 6) return "Password repeats too few characters.";
        if (Regex.IsMatch(lower, @"(.)\1{3}")) return "Password must not repeat one character four times in a row.";
        if (HasSequence(lower)) return "Password must not contain a sequence such as 12345, abcde or qwerty.";
        if (MostlyCommonWords(lower)) return "Password is too easy to guess: it is mostly common words. Use several unrelated words.";
        return null;
    }

    // Longest first, so "password" is removed before "pass".
    private static readonly string[] CommonWords = new[]
    {
        "administrator", "password", "passw", "pass", "welcome", "letmein", "changeme", "qwerty", "admin", "salesperson", "sales", "manager",
        "login", "portal", "aquila", "aopl", "aoai", "sapb", "sap", "india", "mumbai", "pune", "test", "user", "abc", "iloveyou", "company", "secret"
    }.OrderByDescending(w => w.Length).ToArray();

    private static readonly string[] Rows = { "01234567890", "abcdefghijklmnopqrstuvwxyz", "qwertyuiop", "asdfghjkl", "zxcvbnm" };

    private static bool HasSequence(string lower) =>
        Rows.Any(row => Enumerable.Range(0, row.Length - 4).Any(i => lower.Contains(row.Substring(i, 5)) || lower.Contains(new string(row.Substring(i, 5).Reverse().ToArray()))));

    private static string Undisguise(string s) => s.Replace('@', 'a').Replace('0', 'o').Replace('$', 's').Replace('1', 'i').Replace('3', 'e').Replace('5', 's').Replace('7', 't');

    /// <summary>With common words removed fewer than six letters remain - checked as typed and with look-alike characters undone.</summary>
    private static bool MostlyCommonWords(string lower) => new[] { lower, Undisguise(lower) }.Any(form =>
    {
        var letters = new string(form.Where(char.IsLetter).ToArray());
        foreach (var word in CommonWords) letters = letters.Replace(word, "");
        return letters.Length < 6;
    });
}
