using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using RenderServer.Domain.Enums;
using RenderServer.Domain.Exceptions;

namespace RenderServer.Domain.Scheduling;

public sealed record ScheduleWindowConfig(
    IReadOnlyList<DayOfWeek> DaysOfWeek,
    string StartTime,
    string EndTime);

public sealed record WorkerScheduleConfig(
    bool Enabled,
    string TimeZoneId,
    ScheduleCutoffPolicy CutoffPolicy,
    IReadOnlyList<ScheduleWindowConfig> Windows)
{
    public static WorkerScheduleConfig Default => new(
        Enabled: false,
        TimeZoneId: TimeZoneInfo.Local.Id,
        CutoffPolicy: ScheduleCutoffPolicy.SoftStop,
        Windows: []);
}

public sealed record WorkerScheduleEvaluation(
    bool IsAllowedNow,
    string EffectiveStatus,
    string Summary,
    DateTime? NextTransitionUtc);

/// <summary>
/// Evaluates weekly local-timezone render schedules (including overnight wrap-around windows such as 19:00-07:00
/// and full-day 00:00-24:00 windows) combined with manual worker SchedulingMode (Enabled / Draining / Disabled).
/// </summary>
public static class WorkerScheduleEvaluator
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private static readonly Dictionary<DayOfWeek, string> ShortDayNamesDe = new()
    {
        [DayOfWeek.Monday] = "Mo",
        [DayOfWeek.Tuesday] = "Di",
        [DayOfWeek.Wednesday] = "Mi",
        [DayOfWeek.Thursday] = "Do",
        [DayOfWeek.Friday] = "Fr",
        [DayOfWeek.Saturday] = "Sa",
        [DayOfWeek.Sunday] = "So"
    };

    public static WorkerScheduleConfig ParseJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return WorkerScheduleConfig.Default;
        }

        try
        {
            var parsed = JsonSerializer.Deserialize<WorkerScheduleConfig>(json, JsonOptions);
            if (parsed is null)
            {
                return WorkerScheduleConfig.Default;
            }

            return parsed with
            {
                TimeZoneId = string.IsNullOrWhiteSpace(parsed.TimeZoneId) ? TimeZoneInfo.Local.Id : parsed.TimeZoneId.Trim(),
                Windows = parsed.Windows ?? []
            };
        }
        catch
        {
            return WorkerScheduleConfig.Default;
        }
    }

    public static string SerializeJson(WorkerScheduleConfig schedule)
    {
        var normalized = ValidateAndNormalize(schedule);
        return JsonSerializer.Serialize(normalized, JsonOptions);
    }

    public static WorkerScheduleConfig ValidateAndNormalize(WorkerScheduleConfig schedule)
    {
        var tzId = string.IsNullOrWhiteSpace(schedule.TimeZoneId)
            ? TimeZoneInfo.Local.Id
            : schedule.TimeZoneId.Trim();

        if (!TimeZoneInfo.TryFindSystemTimeZoneById(tzId, out _))
        {
            throw new DomainValidationException($"Unbekannte Zeitzone '{tzId}'.");
        }

        var rawWindows = schedule.Windows ?? [];
        if (rawWindows.Count > 32)
        {
            throw new DomainValidationException("Es dürfen höchstens 32 Zeitfenster pro Worker konfiguriert werden.");
        }

        var normalizedWindows = new List<ScheduleWindowConfig>(rawWindows.Count);
        for (var i = 0; i < rawWindows.Count; i++)
        {
            var w = rawWindows[i];
            var days = (w.DaysOfWeek ?? []).Distinct().OrderBy(d => d == DayOfWeek.Sunday ? 7 : (int)d).ToList();
            if (days.Count == 0)
            {
                throw new DomainValidationException($"Zeitfenster #{i + 1}: Mindestens ein Wochentag muss ausgewählt sein.");
            }

            if (!TryParseTimeMinutes(w.StartTime, allow2400: false, out var startMin, out var normStart))
            {
                throw new DomainValidationException($"Zeitfenster #{i + 1}: Ungültige Startzeit '{w.StartTime}' (Format HH:mm, 00:00–23:59).");
            }

            if (!TryParseTimeMinutes(w.EndTime, allow2400: true, out var endMin, out var normEnd))
            {
                throw new DomainValidationException($"Zeitfenster #{i + 1}: Ungültige Endzeit '{w.EndTime}' (Format HH:mm, 00:01–24:00).");
            }

            if (endMin == 0 || startMin == endMin)
            {
                throw new DomainValidationException($"Zeitfenster #{i + 1}: Start- und Endzeit dürfen nicht identisch sein (für ganztägig 00:00 bis 24:00 verwenden).");
            }

            normalizedWindows.Add(new ScheduleWindowConfig(days, normStart, normEnd));
        }

        return new WorkerScheduleConfig(
            schedule.Enabled,
            tzId,
            schedule.CutoffPolicy,
            normalizedWindows);
    }

    public static bool IsWorkerAllowedAt(NodeSchedulingMode mode, string? scheduleJson, DateTime utcNow)
        => Evaluate(mode, ParseJson(scheduleJson), utcNow).IsAllowedNow;

    public static bool ShouldHardStopNow(NodeSchedulingMode mode, string? scheduleJson, DateTime utcNow)
    {
        var schedule = ParseJson(scheduleJson);
        if (schedule.CutoffPolicy != ScheduleCutoffPolicy.HardStop)
        {
            return false;
        }

        // Draining ALWAYS finishes the currently running frame cleanly!
        if (mode == NodeSchedulingMode.Draining)
        {
            return false;
        }

        if (mode == NodeSchedulingMode.Disabled)
        {
            return true;
        }

        return !Evaluate(mode, schedule, utcNow).IsAllowedNow;
    }

    public static WorkerScheduleEvaluation Evaluate(
        NodeSchedulingMode mode,
        WorkerScheduleConfig schedule,
        DateTime utcNow,
        bool isOnline = true)
    {
        var utc = DateTime.SpecifyKind(utcNow, DateTimeKind.Utc);

        if (!isOnline)
        {
            return new WorkerScheduleEvaluation(
                IsAllowedNow: false,
                EffectiveStatus: "Offline",
                Summary: "Offline",
                NextTransitionUtc: null);
        }

        if (mode == NodeSchedulingMode.Disabled)
        {
            return new WorkerScheduleEvaluation(
                IsAllowedNow: false,
                EffectiveStatus: "Disabled",
                Summary: "Vollständig deaktiviert",
                NextTransitionUtc: null);
        }

        if (mode == NodeSchedulingMode.Draining)
        {
            return new WorkerScheduleEvaluation(
                IsAllowedNow: false,
                EffectiveStatus: "Draining",
                Summary: "Draining (beendet laufende Tasks)",
                NextTransitionUtc: null);
        }

        if (!schedule.Enabled)
        {
            return new WorkerScheduleEvaluation(
                IsAllowedNow: true,
                EffectiveStatus: "Active",
                Summary: "Aktiv (24/7)",
                NextTransitionUtc: null);
        }

        if (schedule.Windows is null || schedule.Windows.Count == 0)
        {
            return new WorkerScheduleEvaluation(
                IsAllowedNow: false,
                EffectiveStatus: "PausedBySchedule",
                Summary: "Pausiert (keine Zeitfenster definiert)",
                NextTransitionUtc: null);
        }

        var tz = ResolveTimeZone(schedule.TimeZoneId);
        var parsedWindows = ParseWindowsInternal(schedule.Windows);
        if (parsedWindows.Count == 0)
        {
            return new WorkerScheduleEvaluation(
                IsAllowedNow: false,
                EffectiveStatus: "PausedBySchedule",
                Summary: "Pausiert (keine gültigen Zeitfenster)",
                NextTransitionUtc: null);
        }

        var localNow = TimeZoneInfo.ConvertTimeFromUtc(utc, tz);
        var activeNow = IsActiveAtLocalTime(localNow, parsedWindows);
        var nextTransitionUtc = FindNextTransitionUtc(utc, tz, parsedWindows, activeNow);

        if (activeNow)
        {
            var summary = nextTransitionUtc.HasValue
                ? $"Aktiv (bis {FormatLocalTransition(localNow, TimeZoneInfo.ConvertTimeFromUtc(nextTransitionUtc.Value, tz))})"
                : "Aktiv (24/7 laut Zeitplan)";

            return new WorkerScheduleEvaluation(
                IsAllowedNow: true,
                EffectiveStatus: "Active",
                Summary: summary,
                NextTransitionUtc: nextTransitionUtc);
        }
        else
        {
            var summary = nextTransitionUtc.HasValue
                ? $"Pausiert (nächstes Fenster {FormatLocalTransition(localNow, TimeZoneInfo.ConvertTimeFromUtc(nextTransitionUtc.Value, tz))})"
                : "Pausiert (außerhalb Zeitfenster)";

            return new WorkerScheduleEvaluation(
                IsAllowedNow: false,
                EffectiveStatus: "PausedBySchedule",
                Summary: summary,
                NextTransitionUtc: nextTransitionUtc);
        }
    }

    private sealed record ParsedWindow(HashSet<DayOfWeek> Days, int StartMinute, int EndMinute)
    {
        public bool IsOvernight => EndMinute < StartMinute;
    }

    private static List<ParsedWindow> ParseWindowsInternal(IReadOnlyList<ScheduleWindowConfig> windows)
    {
        var list = new List<ParsedWindow>(windows.Count);
        foreach (var w in windows)
        {
            if (w.DaysOfWeek is null || w.DaysOfWeek.Count == 0)
            {
                continue;
            }

            if (!TryParseTimeMinutes(w.StartTime, allow2400: false, out var startMin, out _))
            {
                continue;
            }

            if (!TryParseTimeMinutes(w.EndTime, allow2400: true, out var endMin, out _))
            {
                continue;
            }

            if (endMin == 0 || startMin == endMin)
            {
                continue;
            }

            list.Add(new ParsedWindow(w.DaysOfWeek.ToHashSet(), startMin, endMin));
        }

        return list;
    }

    private static bool IsActiveAtLocalTime(DateTime localTime, List<ParsedWindow> windows)
    {
        var day = localTime.DayOfWeek;
        var prevDay = (DayOfWeek)(((int)day + 6) % 7);
        var minuteOfDay = (localTime.Hour * 60) + localTime.Minute;

        foreach (var w in windows)
        {
            if (!w.IsOvernight)
            {
                // Standard same-day window [StartMinute, EndMinute), including 00:00..24:00 (0..1440)
                if (w.Days.Contains(day) && minuteOfDay >= w.StartMinute && minuteOfDay < w.EndMinute)
                {
                    return true;
                }
            }
            else
            {
                // Overnight window: [StartMinute, 1440) on day D OR [0, EndMinute) on day D+1
                if (w.Days.Contains(day) && minuteOfDay >= w.StartMinute)
                {
                    return true;
                }

                if (w.Days.Contains(prevDay) && minuteOfDay < w.EndMinute)
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static DateTime? FindNextTransitionUtc(
        DateTime utcNow,
        TimeZoneInfo tz,
        List<ParsedWindow> windows,
        bool currentState)
    {
        // Step through the next 8 days at exact minute boundaries (all candidate window starts/ends + midnight)
        // to find the exact UTC instant when IsActiveAtLocalTime flips from currentState to !currentState.
        var localNow = TimeZoneInfo.ConvertTimeFromUtc(utcNow, tz);
        var baseDate = localNow.Date;

        var candidateMinutes = new SortedSet<int> { 0 };
        foreach (var w in windows)
        {
            candidateMinutes.Add(w.StartMinute);
            if (w.EndMinute < 1440)
            {
                candidateMinutes.Add(w.EndMinute);
            }
        }

        for (var dayOffset = 0; dayOffset <= 8; dayOffset++)
        {
            var date = baseDate.AddDays(dayOffset);
            foreach (var minute in candidateMinutes)
            {
                var candidateLocal = date.AddMinutes(minute);
                if (candidateLocal <= localNow)
                {
                    continue;
                }

                var stateAtCandidate = IsActiveAtLocalTime(candidateLocal, windows);
                if (stateAtCandidate != currentState)
                {
                    return ConvertLocalToUtcSafe(candidateLocal, tz);
                }
            }
        }

        return null;
    }

    private static DateTime ConvertLocalToUtcSafe(DateTime localTime, TimeZoneInfo tz)
    {
        var unspecified = DateTime.SpecifyKind(localTime, DateTimeKind.Unspecified);
        if (tz.IsInvalidTime(unspecified))
        {
            // During spring-forward DST gap, advance by 1 hour into valid local time
            unspecified = unspecified.AddHours(1);
        }

        if (tz.IsAmbiguousTime(unspecified))
        {
            var offsets = tz.GetAmbiguousTimeOffsets(unspecified);
            var earlierOffset = offsets.Max();
            return new DateTimeOffset(unspecified, earlierOffset).UtcDateTime;
        }

        return TimeZoneInfo.ConvertTimeToUtc(unspecified, tz);
    }

    private static string FormatLocalTransition(DateTime localNow, DateTime localTarget)
    {
        var timePart = localTarget.ToString("HH:mm", CultureInfo.InvariantCulture);
        if (localTarget.Date == localNow.Date)
        {
            return $"heute {timePart}";
        }

        if (localTarget.Date == localNow.Date.AddDays(1))
        {
            return $"morgen {timePart}";
        }

        return $"{ShortDayNamesDe[localTarget.DayOfWeek]} {timePart}";
    }

    private static TimeZoneInfo ResolveTimeZone(string? tzId)
    {
        if (!string.IsNullOrWhiteSpace(tzId) && TimeZoneInfo.TryFindSystemTimeZoneById(tzId.Trim(), out var tz))
        {
            return tz;
        }

        return TimeZoneInfo.Local;
    }

    public static bool TryParseTimeMinutes(string? raw, bool allow2400, out int totalMinutes, out string normalized)
    {
        totalMinutes = 0;
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        var trimmed = raw.Trim();
        if (allow2400 && trimmed == "24:00")
        {
            totalMinutes = 1440;
            normalized = "24:00";
            return true;
        }

        var parts = trimmed.Split(':');
        if (parts.Length != 2 ||
            !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var hours) ||
            !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var minutes))
        {
            return false;
        }

        if (hours == 24 && minutes == 0 && allow2400)
        {
            totalMinutes = 1440;
            normalized = "24:00";
            return true;
        }

        if (hours is < 0 or > 23 || minutes is < 0 or > 59)
        {
            return false;
        }

        totalMinutes = (hours * 60) + minutes;
        normalized = $"{hours:D2}:{minutes:D2}";
        return true;
    }
}
