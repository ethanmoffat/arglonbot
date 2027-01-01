using System.Numerics;

using arglonbot.Configuration;

using CosineKitty;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace arglonbot;

public class MessageSelector : IMessageSelector
{
    private readonly ILogger<MessageSelector> _logger;
    private readonly IOptionsMonitor<ArglonBotConfiguration> _arglonBotConfiguration;
    private readonly IEclipseResolver _eclipseResolver;

    public MessageSelector(ILoggerFactory loggerFactory,
                           IOptionsMonitor<ArglonBotConfiguration> arglonBotConfiguration,
                           IEclipseResolver eclipseResolver)
    {
        _logger = loggerFactory.CreateLogger<MessageSelector>();
        _arglonBotConfiguration = arglonBotConfiguration;
        _eclipseResolver = eclipseResolver;
    }

    public string FindMessageForDateTime(ChannelInfo channelInfo, DateTime time)
    {
        var overrideRules = new List<MessageInfo>(_arglonBotConfiguration.CurrentValue.PeriodicOpenMouthSettings.ExtraMessages);
        overrideRules.AddRange(channelInfo.Messages);

        var messageRules = new List<MessageInfo>(_arglonBotConfiguration.CurrentValue.PeriodicOpenMouthSettings.Messages);
        messageRules.AddRange(channelInfo.Messages);

        try
        {
            var message = GetMessage(overrideRules, time, shouldThrow: false);
            if (string.IsNullOrEmpty(message))
            {
                message = GetMessage(messageRules, time, shouldThrow: true)!;
            }
            return message;
        }
        catch (InvalidOperationException)
        {
            _logger.LogError("No matching message rule found for date {date}", time);
            throw;
        }
    }

    private string? GetMessage(List<MessageInfo> messageRules, DateTime time, bool shouldThrow)
    {
        var orderedRules = messageRules
            .OrderBy(x => x.Date ?? DateTime.MaxValue)
            .ThenBy(x => x.DateStart ?? DateTime.MaxValue)
            .ThenBy(x => ((int?)x?.Month ?? short.MaxValue) + ((int?)x?.WeekOfMonth ?? short.MaxValue) + ((int?)x?.DayOfWeek ?? short.MaxValue));

        if (shouldThrow)
        {
            var message = orderedRules.First(x => EvaluateRule(x, time));
            return FormatMessage(message, time);
        }
        else
        {
            var message = orderedRules.FirstOrDefault(x => EvaluateRule(x, time));
            return message == null ? null : FormatMessage(message, time);
        }
    }

    private bool EvaluateRule(MessageInfo info, DateTime time)
    {
        // if all filters are unset, this message matches the time (for default message)
        if (info.Date == null && info.DateStart == null && info.DateEnd == null
            && info.Month == null && info.DayOfWeek == null && info.WeekOfMonth == null
            && info.After == null && info.Season == null && info.Eclipse == null
            && info.Easter == null)
            return true;

        if (info.Easter != null)
        {
            return DoesEasterMatch(info.Easter.Value, time);
        }

        if (info.Eclipse != null)
        {
            return _eclipseResolver.Resolve(info.Eclipse.Value, time) != null;
        }

        if (info.Season != null)
        {
            return DoesSeasonMatch(info.Season.Value, time);
        }

        if (info.Date != null)
        {
            return IsSameMonthAndDay(time, info.Date.Value);
        }

        if (info.DateStart != null && info.DateEnd != null)
        {
            var (start, end) = ResolveRecurringRangeForYear(time, info.DateStart.Value, info.DateEnd.Value);
            var isInRange = time.Date >= start.Date && time.Date <= end.Date;
            if (isInRange && info.After != null)
            {
                return EvaluateAter(time, start, end, info.After);
            }
            else
            {
                return isInRange;
            }
        }

        if (info.Month != null && info.DayOfWeek != null && info.WeekOfMonth != null)
        {
            return (Month)time.Month == info.Month.Value
                && time.DayOfWeek == info.DayOfWeek.Value
                && DoesWeekOfMonthMatch(info.WeekOfMonth.Value, time);
        }

        return false;
    }

    private bool EvaluateAter(DateTime time, DateTime start, DateTime end, MessageInfo.AfterInfo afterInfo)
    {
        switch (afterInfo.Type)
        {
            case MessageInfo.AfterType.MoonPhase:
                {
                    var astroTime = new AstroTime(start);
                    var firstMatch = Astronomy.MoonQuartersAfter(astroTime).Take(10)
                        .OrderBy(x => x.time.ToUtcDateTime())
                        .FirstOrDefault(x => PhaseName(x.quarter) == afterInfo.Value);

                    if (firstMatch.Equals(default(MoonQuarterInfo)))
                    {
                        _logger.LogWarning("Phase {value} was not found when calculating moon phases in interval [{start}, {end}]", afterInfo.Value, start, end);
                        return false;
                    }

                    var moonEventTime = firstMatch.time.ToUtcDateTime();
                    if (time > moonEventTime)
                    {
                        var searchFromTime = moonEventTime.DayOfWeek == time.DayOfWeek
                            ? moonEventTime.AddDays(7)
                            : moonEventTime;

                        return afterInfo.DayOfWeek == time.DayOfWeek && DoesWeekOfIntervalMatch(afterInfo.WeekOfInterval, time.Date - searchFromTime.Date);
                    }

                    return false;
                }
            default: return false;
        }
    }

    private static bool DoesEasterMatch(MessageInfo.EasterObservance observance, DateTime time)
    {
        var western = PaschalFullMoon.GregorianEaster(time.Year);
        var orthodox = PaschalFullMoon.OrthodoxEaster(time.Year);

        return observance switch
        {
            MessageInfo.EasterObservance.Western => time.Date == western,
            MessageInfo.EasterObservance.Orthodox => time.Date == orthodox,
            MessageInfo.EasterObservance.Both => time.Date == western && western == orthodox,
            _ => throw new ArgumentOutOfRangeException(nameof(observance)),
        };
    }

    private static bool DoesSeasonMatch(MessageInfo.SeasonEvent season, DateTime time)
    {
        var seasons = Astronomy.Seasons(time.Year);
        var eventTime = season switch
        {
            MessageInfo.SeasonEvent.MarchEquinox => seasons.mar_equinox,
            MessageInfo.SeasonEvent.JuneSolstice => seasons.jun_solstice,
            MessageInfo.SeasonEvent.SeptemberEquinox => seasons.sep_equinox,
            MessageInfo.SeasonEvent.DecemberSolstice => seasons.dec_solstice,
            _ => throw new ArgumentOutOfRangeException(nameof(season)),
        };

        return time.Date == eventTime.ToUtcDateTime().Date;
    }

    private string FormatMessage(MessageInfo inputMessage, DateTime time)
    {
        // Only resolved when a message actually uses an eclipse token.
        var eclipse = new Lazy<EclipseDetails?>(() => inputMessage.Eclipse == null
            ? null
            : _eclipseResolver.Resolve(inputMessage.Eclipse.Value, time));

        var ret = inputMessage.Message;
        foreach (var replacement in inputMessage.TokenReplacements)
        {
            ret = ret.Replace(
                replacement.Token,
                (replacement.ReplacementType, inputMessage.DateStart.HasValue) switch
                {
                    (MessageInfo.ReplacementType.YearsSinceStart, true) => FormatNth(inputMessage.DateStart!.Value.YearsSince(time)),
                    (MessageInfo.ReplacementType.MonthsSinceStart, true) => FormatNth(inputMessage.DateStart!.Value.MonthsSince(time)),
                    (MessageInfo.ReplacementType.EclipseLocation, _) => eclipse.Value?.Location ?? replacement.Value,
                    (MessageInfo.ReplacementType.EclipseType, _) => eclipse.Value?.Kind.ToString().ToLowerInvariant() ?? replacement.Value,
                    (MessageInfo.ReplacementType.EclipseTime, _) => eclipse.Value == null
                        ? replacement.Value
                        : $"{eclipse.Value.PeakUtc:HH:mm} UTC",
                    (MessageInfo.ReplacementType.EclipseMap, _) => string.IsNullOrEmpty(eclipse.Value?.MapUrl)
                        ? replacement.Value
                        : eclipse.Value.MapUrl,
                    (_, _) => replacement.Value
                });
        }
        return ret;

        static string FormatNth(int interval) => (interval % 10) switch
        {
            1 => $"{interval}st",
            2 => $"{interval}nd",
            3 => $"{interval}rd",
            _ => $"{interval}th"
        };
    }

    private static bool IsSameMonthAndDay(DateTime left, DateTime right) =>
        MonthDayKey(left) == MonthDayKey(right);

    private static int MonthDayKey(DateTime value) => (value.Month * 100) + value.Day;

    private static (DateTime Start, DateTime End) ResolveRecurringRangeForYear(DateTime time, DateTime start, DateTime end)
    {
        var currentKey = MonthDayKey(time);
        var startKey = MonthDayKey(start);
        var endKey = MonthDayKey(end);

        var startYear = time.Year;
        var endYear = time.Year;

        // A range such as December 20 - February 29 wraps across the new year.
        if (startKey > endKey)
        {
            if (currentKey >= startKey)
            {
                endYear++;
            }
            else
            {
                startYear--;
            }
        }

        return (ResolveRangeEndpoint(startYear, start), ResolveRangeEndpoint(endYear, end));
    }

    private static DateTime ResolveRangeEndpoint(int year, DateTime endpoint)
    {
        // February 29 endpoints are observed on February 28 in non-leap years.
        if (endpoint.Month == 2 && endpoint.Day == 29 && !DateTime.IsLeapYear(year))
        {
            return new DateTime(year, 2, 28);
        }

        return new DateTime(year, endpoint.Month, endpoint.Day);
    }

    private static bool DoesWeekOfMonthMatch(WeekdayOccurrence weekOfMonth, DateTime time) => weekOfMonth switch
    {
        WeekdayOccurrence.Last => DateTime.DaysInMonth(time.Year, time.Month) - time.Day < 7,
        _ => (WeekdayOccurrence)((time.Day - 1) / 7) == weekOfMonth,
    };

    private static bool DoesWeekOfIntervalMatch(WeekdayOccurrence weekOfMonth, TimeSpan howManyDays) =>
        weekOfMonth != WeekdayOccurrence.Last && (int)weekOfMonth == (int)(howManyDays.TotalDays / 7);

    private static string PhaseName(int quarter) => quarter switch
    {
        0 => "NewMoon",
        1 => "FirstQuarter",
        2 => "FullMoon",
        3 => "ThirdQuarter",
        _ => throw new ArgumentOutOfRangeException(nameof(quarter)),
    };
}

public interface IMessageSelector
{
    string FindMessageForDateTime(ChannelInfo channelInfo, DateTime time);
}