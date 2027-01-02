using System.Globalization;
using System.Text.RegularExpressions;
using TacticalDisplay.Core.Math;
using TacticalDisplay.Core.Models;

namespace TacticalDisplay.Core.Services;

/// <summary>The QNH of the airports nearby. Only airports with a weather report have one, which leaves out small airfields.</summary>
public static partial class QnhList
{
    public const double DefaultRangeNm = 100;
    public const double MinimumRangeNm = 20;
    public const double MaximumRangeNm = 300;

    /// <summary>Most airports report at least once an hour. An old QNH is worse than none.</summary>
    private static readonly TimeSpan ReportMaxAge = TimeSpan.FromHours(2);

    /// <param name="metars">One METAR on each line.</param>
    public static IReadOnlyList<QnhReport> Parse(string metars, AtcSectorCatalog catalog, DateTimeOffset now)
    {
        var reports = new List<QnhReport>();
        foreach (var line in metars.Split('\n'))
        {
            var match = Report().Match(line);
            if (!match.Success || catalog.FindAirport(match.Groups["id"].Value) is not { } airport || FindTime(match, now) is not { } time) continue;
            reports.Add(new QnhReport(airport, match.Groups["qnh"].Value, time));
        }
        return reports;
    }

    /// <summary>The airports in range from the nearest, or null without one.</summary>
    public static AtcListGroup? List(IReadOnlyList<QnhReport> reports, double latitudeDeg, double longitudeDeg, double rangeNm, bool inInches, DateTimeOffset now)
    {
        var rows = reports.Where(report => now - report.Time <= ReportMaxAge)
            .Select(report => (Report: report, Distance: GeoMath.DistanceNm(latitudeDeg, longitudeDeg, report.Airport.Location.LatitudeDeg, report.Airport.Location.LongitudeDeg)))
            .Where(item => item.Distance <= rangeNm)
            .OrderBy(item => item.Distance)
            .Select(item => new AtcPosition($"{item.Report.Airport.Id} {item.Distance:0} NM", Format(item.Report.Qnh, inInches)))
            .ToArray();
        return rows.Length == 0 ? null : new(inInches ? "QNH inHg" : "QNH hPa", rows);
    }

    /// <summary>Q 1013 or A 2992. A converted value in hPa is rounded down, as in a METAR.</summary>
    public static string Format(string reported, bool inInches)
    {
        const double HpaPerInch = 33.8639;
        var value = int.Parse(reported.AsSpan(1), CultureInfo.InvariantCulture);
        if (reported[0] == 'Q' && inInches) value = (int)System.Math.Round(value / HpaPerInch * 100);
        else if (reported[0] == 'A' && !inInches) value = (int)(value * HpaPerInch / 100);
        return $"{(inInches ? 'A' : 'Q')} {value:0000}";
    }

    /// <summary>A report has only the day of the month. The hour allows for a computer clock that is late.</summary>
    private static DateTimeOffset? FindTime(Match match, DateTimeOffset now)
    {
        var day = now.ToUniversalTime().AddHours(1);
        if (day.Day != Number("day")) day = day.AddDays(-1);
        return day.Day == Number("day") ? new DateTimeOffset(day.Year, day.Month, day.Day, Number("hour"), Number("minute"), 0, TimeSpan.Zero) : null;

        int Number(string name) => int.Parse(match.Groups[name].Value, CultureInfo.InvariantCulture);
    }

    [GeneratedRegex(@"^(?:METAR |SPECI )?(?<id>[A-Z][A-Z0-9]{3}) (?<day>[0-3][0-9])(?<hour>[01][0-9]|2[0-3])(?<minute>[0-5][0-9])Z .*?\b(?<qnh>Q(?:0[89]|1[01])[0-9]{2}|A(?:2[5-9]|3[01])[0-9]{2})\b", RegexOptions.CultureInvariant)]
    private static partial Regex Report();
}
