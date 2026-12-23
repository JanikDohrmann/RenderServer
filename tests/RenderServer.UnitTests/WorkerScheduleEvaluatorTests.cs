using RenderServer.Domain.Enums;
using RenderServer.Domain.Exceptions;
using RenderServer.Domain.Scheduling;

namespace RenderServer.UnitTests;

public sealed class WorkerScheduleEvaluatorTests
{
    [Fact]
    public void DisabledSchedule_Allows24x7WhenModeEnabled_AndRespectsManualOverrides()
    {
        var schedule = new WorkerScheduleConfig(false, "UTC", ScheduleCutoffPolicy.SoftStop, []);
        var utc = new DateTime(2026, 12, 23, 14, 0, 0, DateTimeKind.Utc);

        var enabled = WorkerScheduleEvaluator.Evaluate(NodeSchedulingMode.Enabled, schedule, utc);
        Assert.True(enabled.IsAllowedNow);
        Assert.Equal("Active", enabled.EffectiveStatus);

        var draining = WorkerScheduleEvaluator.Evaluate(NodeSchedulingMode.Draining, schedule, utc);
        Assert.False(draining.IsAllowedNow);
        Assert.Equal("Draining", draining.EffectiveStatus);

        var disabled = WorkerScheduleEvaluator.Evaluate(NodeSchedulingMode.Disabled, schedule, utc);
        Assert.False(disabled.IsAllowedNow);
        Assert.Equal("Disabled", disabled.EffectiveStatus);
    }

    [Fact]
    public void OvernightAndWeekendSchedule_HandlesWrapAroundAndContinuousTransitionsAccurately()
    {
        // Mon-Fri 19:00-07:00 + Sat-Sun 00:00-24:00 in UTC
        var schedule = new WorkerScheduleConfig(
            Enabled: true,
            TimeZoneId: "UTC",
            CutoffPolicy: ScheduleCutoffPolicy.SoftStop,
            Windows:
            [
                new ScheduleWindowConfig(
                    [DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday],
                    "19:00",
                    "07:00"),
                new ScheduleWindowConfig([DayOfWeek.Saturday, DayOfWeek.Sunday], "00:00", "24:00")
            ]);

        // Monday 06:30 UTC (Sunday wasn't in the Mon-Fri overnight rule, Sunday ended at 24:00) -> Paused until Monday 19:00
        var monMorning = new DateTime(2026, 12, 21, 6, 30, 0, DateTimeKind.Utc);
        var monMorningEval = WorkerScheduleEvaluator.Evaluate(NodeSchedulingMode.Enabled, schedule, monMorning);
        Assert.False(monMorningEval.IsAllowedNow);
        Assert.Equal("PausedBySchedule", monMorningEval.EffectiveStatus);
        Assert.Equal(new DateTime(2026, 12, 21, 19, 0, 0, DateTimeKind.Utc), monMorningEval.NextTransitionUtc);

        // Monday 19:00 UTC -> Active until Tuesday 07:00 UTC
        var monEvening = new DateTime(2026, 12, 21, 19, 0, 0, DateTimeKind.Utc);
        var monEveningEval = WorkerScheduleEvaluator.Evaluate(NodeSchedulingMode.Enabled, schedule, monEvening);
        Assert.True(monEveningEval.IsAllowedNow);
        Assert.Equal(new DateTime(2026, 12, 22, 7, 0, 0, DateTimeKind.Utc), monEveningEval.NextTransitionUtc);

        // Tuesday 03:15 UTC (overnight spill-over from Monday!) -> Active until Tuesday 07:00 UTC
        var tueEarly = new DateTime(2026, 12, 22, 3, 15, 0, DateTimeKind.Utc);
        var tueEarlyEval = WorkerScheduleEvaluator.Evaluate(NodeSchedulingMode.Enabled, schedule, tueEarly);
        Assert.True(tueEarlyEval.IsAllowedNow);
        Assert.Equal(new DateTime(2026, 12, 22, 7, 0, 0, DateTimeKind.Utc), tueEarlyEval.NextTransitionUtc);

        // Friday 20:00 UTC -> Continuous through Sat + Sun until Monday 00:00 UTC!
        var friEvening = new DateTime(2026, 12, 25, 20, 0, 0, DateTimeKind.Utc);
        var friEval = WorkerScheduleEvaluator.Evaluate(NodeSchedulingMode.Enabled, schedule, friEvening);
        Assert.True(friEval.IsAllowedNow);
        Assert.Equal(new DateTime(2026, 12, 28, 0, 0, 0, DateTimeKind.Utc), friEval.NextTransitionUtc);
    }

    [Fact]
    public void ShouldHardStopNow_RespectsCutoffPolicyAndNeverHardStopsDraining()
    {
        var softJson = WorkerScheduleEvaluator.SerializeJson(new WorkerScheduleConfig(
            true, "UTC", ScheduleCutoffPolicy.SoftStop,
            [new ScheduleWindowConfig([DayOfWeek.Monday], "00:00", "01:00")]));

        var hardJson = WorkerScheduleEvaluator.SerializeJson(new WorkerScheduleConfig(
            true, "UTC", ScheduleCutoffPolicy.HardStop,
            [new ScheduleWindowConfig([DayOfWeek.Monday], "00:00", "01:00")]));

        var wedNoon = new DateTime(2026, 12, 23, 12, 0, 0, DateTimeKind.Utc);
        var monEarly = new DateTime(2026, 12, 21, 0, 30, 0, DateTimeKind.Utc);

        // SoftStop never triggers hard stop
        Assert.False(WorkerScheduleEvaluator.ShouldHardStopNow(NodeSchedulingMode.Enabled, softJson, wedNoon));
        Assert.False(WorkerScheduleEvaluator.ShouldHardStopNow(NodeSchedulingMode.Disabled, softJson, monEarly));

        // HardStop triggers when outside window or Disabled, NEVER when inside window or Draining
        Assert.False(WorkerScheduleEvaluator.ShouldHardStopNow(NodeSchedulingMode.Enabled, hardJson, monEarly));
        Assert.True(WorkerScheduleEvaluator.ShouldHardStopNow(NodeSchedulingMode.Enabled, hardJson, wedNoon));
        Assert.True(WorkerScheduleEvaluator.ShouldHardStopNow(NodeSchedulingMode.Disabled, hardJson, monEarly));
        Assert.False(WorkerScheduleEvaluator.ShouldHardStopNow(NodeSchedulingMode.Draining, hardJson, wedNoon));
    }

    [Fact]
    public void ValidateAndNormalize_RejectsInvalidWindowsAndTimeZones()
    {
        Assert.Throws<DomainValidationException>(() => WorkerScheduleEvaluator.ValidateAndNormalize(
            new WorkerScheduleConfig(true, "Invalid/Timezone_XYZ", ScheduleCutoffPolicy.SoftStop, [])));

        Assert.Throws<DomainValidationException>(() => WorkerScheduleEvaluator.ValidateAndNormalize(
            new WorkerScheduleConfig(true, "UTC", ScheduleCutoffPolicy.SoftStop,
                [new ScheduleWindowConfig([], "19:00", "07:00")])));

        Assert.Throws<DomainValidationException>(() => WorkerScheduleEvaluator.ValidateAndNormalize(
            new WorkerScheduleConfig(true, "UTC", ScheduleCutoffPolicy.SoftStop,
                [new ScheduleWindowConfig([DayOfWeek.Monday], "08:00", "08:00")])));

        Assert.Throws<DomainValidationException>(() => WorkerScheduleEvaluator.ValidateAndNormalize(
            new WorkerScheduleConfig(true, "UTC", ScheduleCutoffPolicy.SoftStop,
                [new ScheduleWindowConfig([DayOfWeek.Monday], "25:00", "07:00")])));
    }
}
