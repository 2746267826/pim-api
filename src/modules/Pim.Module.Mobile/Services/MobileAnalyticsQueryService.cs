using System.Globalization;
using Pim.Module.Mobile.DTOs;

namespace Pim.Module.Mobile.Services;

public sealed class MobileAnalyticsQueryService
{
    private static readonly HashSet<string> Granularities = new(StringComparer.OrdinalIgnoreCase)
    {
        "hour",
        "30m",
        "15m",
        "day"
    };

    private readonly TimeProvider _timeProvider;

    public MobileAnalyticsQueryService(TimeProvider timeProvider)
    {
        _timeProvider = timeProvider;
    }

    public MobileAnalyticsQueryContext Normalize(MobileAnalyticsQueryRequest request)
    {
        var timezone = string.IsNullOrWhiteSpace(request.Timezone)
            ? MobileAnalyticsDefaults.DefaultTimezone
            : request.Timezone.Trim();
        var timeZoneInfo = ResolveTimezone(timezone);

        var (rangeStartUtc, rangeEndUtc) = NormalizeRange(
            request.RangeStartUtc,
            request.RangeEndUtc,
            timeZoneInfo);

        if (rangeEndUtc < rangeStartUtc)
            throw new ArgumentException("start 不能晚于 end。");

        // Important 5：日期标签按上海 04:00 业务日归属（[D 04:00, D+1 04:00)），
        // 与 Web businessDay 及窗口逐刻一致；不得按自然日拆分单个业务日。
        var localStart = BusinessDayOf(rangeStartUtc, timeZoneInfo);
        var localEnd = BusinessDayOf(rangeEndUtc.AddTicks(-1), timeZoneInfo);
        var granularity = string.IsNullOrWhiteSpace(request.Granularity) || !Granularities.Contains(request.Granularity)
            ? "hour"
            : request.Granularity;
        var pageSize = request.PageSize.GetValueOrDefault(MobileAnalyticsDefaults.DefaultPageSize);
        pageSize = Math.Clamp(pageSize, 1, MobileAnalyticsDefaults.MaxPageSize);
        var page = Math.Max(1, request.Page.GetValueOrDefault(1));
        var minDurationSeconds = request.MinDurationSeconds.GetValueOrDefault(
            MobileAnalyticsDefaults.DefaultShortEventThresholdSeconds);
        minDurationSeconds = Math.Max(0, minDurationSeconds);

        return new MobileAnalyticsQueryContext(
            new MobileAnalyticsRangeDto(
                rangeStartUtc,
                rangeEndUtc,
                timezone,
                FormatDate(localStart),
                FormatDate(localEnd)),
            NormalizeString(request.DeviceId),
            NormalizeString(request.LifeCategory),
            NormalizeString(request.PackageName),
            NormalizeString(request.Source),
            request.IncludeSystemNoise.GetValueOrDefault(false),
            minDurationSeconds,
            granularity,
            NormalizeString(request.Cursor),
            page,
            pageSize);
    }

    public TimeZoneInfo ResolveTimezone(string timezone)
    {
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(timezone);
        }
        catch (TimeZoneNotFoundException) when (timezone == MobileAnalyticsDefaults.DefaultTimezone)
        {
            return TimeZoneInfo.FindSystemTimeZoneById("China Standard Time");
        }
        catch (InvalidTimeZoneException) when (timezone == MobileAnalyticsDefaults.DefaultTimezone)
        {
            return TimeZoneInfo.FindSystemTimeZoneById("China Standard Time");
        }
    }

    private (DateTimeOffset StartUtc, DateTimeOffset EndUtc) NormalizeRange(
        DateTimeOffset? startUtc,
        DateTimeOffset? endUtc,
        TimeZoneInfo timeZoneInfo)
    {
        if (startUtc is not null && endUtc is not null)
            return (startUtc.Value, endUtc.Value);

        if (startUtc is not null)
            return (startUtc.Value, startUtc.Value.AddDays(7));

        if (endUtc is not null)
            return (endUtc.Value.AddDays(-7), endUtc.Value);

        var nowLocal = TimeZoneInfo.ConvertTime(_timeProvider.GetUtcNow(), timeZoneInfo).Date;
        var startLocal = nowLocal.AddDays(-6);
        var endExclusiveLocal = nowLocal.AddDays(1);
        // 默认窗口同样落在业务日边界：业务日 D 起点为 D 04:00 本地时刻
        return (BusinessDayStartUtc(startLocal, timeZoneInfo), BusinessDayStartUtc(endExclusiveLocal, timeZoneInfo));
    }

    private static DateTimeOffset LocalDateStartUtc(DateTime localDate, TimeZoneInfo timeZoneInfo)
    {
        var unspecified = DateTime.SpecifyKind(localDate.Date, DateTimeKind.Unspecified);
        var utc = TimeZoneInfo.ConvertTimeToUtc(unspecified, timeZoneInfo);
        return new DateTimeOffset(utc, TimeSpan.Zero);
    }

    /// <summary>某时刻所属业务日（04:00 起算）的日期部分，与 Web businessDayOf 同口径。</summary>
    internal static DateTime BusinessDayOf(DateTimeOffset value, TimeZoneInfo timeZoneInfo)
    {
        var local = TimeZoneInfo.ConvertTime(value, timeZoneInfo);
        var date = local.Date;
        return local.Hour < 4 ? date.AddDays(-1) : date;
    }

    internal static string BusinessDayString(DateTimeOffset value, TimeZoneInfo timeZoneInfo)
        => BusinessDayOf(value, timeZoneInfo).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>业务日 D 的起点 UTC（D 04:00 本地时刻）。</summary>
    internal static DateTimeOffset BusinessDayStartUtc(DateTime businessDay, TimeZoneInfo timeZoneInfo)
    {
        var unspecified = DateTime.SpecifyKind(businessDay.Date.AddHours(4), DateTimeKind.Unspecified);
        var utc = TimeZoneInfo.ConvertTimeToUtc(unspecified, timeZoneInfo);
        return new DateTimeOffset(utc, TimeSpan.Zero);
    }

    private static string FormatDate(DateTime date)
        => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static string? NormalizeString(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
