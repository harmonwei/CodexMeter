namespace CodexMeter.Core;

public enum UsagePeriod { Last24Hours, Today, Last7Days, Last14Days, Last30Days }

public static class UsagePeriods
{
    public const int RetentionDays = 30;

    public static string Label(this UsagePeriod period) => period switch
    {
        UsagePeriod.Last24Hours => "近 24 小时",
        UsagePeriod.Today => "当天",
        _ => $"近 {period.Days()} 天"
    };

    public static bool IsHourly(this UsagePeriod period) =>
        period is UsagePeriod.Last24Hours or UsagePeriod.Today;

    public static DateTimeOffset StartAt(this UsagePeriod period, DateTimeOffset now) =>
        period == UsagePeriod.Today
            ? new DateTimeOffset(now.ToLocalTime().Date)
            : now.AddDays(-period.Days());

    private static int Days(this UsagePeriod period) => period switch
    {
        UsagePeriod.Last24Hours => 1,
        UsagePeriod.Last7Days => 7,
        UsagePeriod.Last14Days => 14,
        UsagePeriod.Last30Days => RetentionDays,
        _ => throw new ArgumentOutOfRangeException(nameof(period))
    };
}
