using System.Globalization;

namespace StrongholdLauncher.Services;

public static class PersianDateHelper
{
    private static readonly PersianCalendar Calendar = new();

    /// <summary>
    /// Converts a UTC ISO-8601 timestamp string from the server into a Persian (Shamsi)
    /// date/time string in the user's local system timezone.
    /// </summary>
    public static string FormatUtcToLocalShamsi(string? utcRaw, bool includeTime = true)
    {
        if (string.IsNullOrWhiteSpace(utcRaw)) return "—";

        if (!DateTimeOffset.TryParse(
                utcRaw,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var dto))
        {
            return utcRaw;
        }

        var local = dto.ToLocalTime().DateTime;
        var year = Calendar.GetYear(local);
        var month = Calendar.GetMonth(local);
        var day = Calendar.GetDayOfMonth(local);

        var datePart = $"{year:0000}/{month:00}/{day:00}";
        var result = includeTime ? $"{datePart} • {local:HH:mm}" : datePart;
        return ToPersianDigits(result);
    }

    public static string NormalizeStatus(string? status)
        => (status ?? "open").Trim().ToLowerInvariant();

    public static string TranslateTicketStatus(string? status) => NormalizeStatus(status) switch
    {
        "open" => "باز",
        "in_progress" => "در حال بررسی",
        "answered" => "پاسخ داده‌شده",
        "closed" => "بسته‌شده",
        _ => "باز"
    };

    private static string ToPersianDigits(string input)
    {
        var chars = input.ToCharArray();
        for (int i = 0; i < chars.Length; i++)
        {
            if (chars[i] is >= '0' and <= '9')
                chars[i] = (char)('۰' + (chars[i] - '0'));
        }
        return new string(chars);
    }
}
