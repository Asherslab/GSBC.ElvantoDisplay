using System.Globalization;

namespace GSBC.ElvantoDisplay.Web.Services;

/// <summary>Times as the desk says them, in this browser's time zone: "9:30 am", "Sunday 14 December", "3 min ago".</summary>
public static class When
{
    static readonly CultureInfo Au = CultureInfo.GetCultureInfo("en-AU");

    public static string Time(DateTimeOffset t) => t.ToLocalTime().ToString("h:mm tt", Au).ToLowerInvariant();

    public static string Day(DateTimeOffset t) => t.ToLocalTime().ToString("dddd d MMMM", Au);

    public static string DayAndTime(DateTimeOffset t) => $"{Day(t)} · {Time(t)}";

    /// <summary>"just now", "4 min ago", "3 h ago", "2 days ago".</summary>
    public static string Ago(DateTimeOffset t, DateTimeOffset now)
    {
        TimeSpan d = now - t;
        if (d < TimeSpan.FromMinutes(1)) return "just now";
        if (d < TimeSpan.FromHours(1)) return $"{(int)d.TotalMinutes} min ago";
        if (d < TimeSpan.FromDays(1)) return $"{(int)d.TotalHours} h ago";
        int days = (int)d.TotalDays;
        return days == 1 ? "yesterday" : $"{days} days ago";
    }

    /// <summary>"Starts in 42 min", "Starts in 2 h 5 min", "Started 12 min ago".</summary>
    public static (string Lead, string Amount) Countdown(DateTimeOffset start, DateTimeOffset now)
    {
        TimeSpan d = start - now;
        string Span(TimeSpan s) => s.TotalMinutes < 60 ? $"{Math.Max(1, (int)Math.Ceiling(s.TotalMinutes))} min"
            : s.TotalHours < 48 ? $"{(int)s.TotalHours} h {s.Minutes} min" : $"{(int)s.TotalDays} days";
        return d > TimeSpan.Zero ? ("Starts in", Span(d)) : ("Started", Span(-d) + " ago");
    }
}
