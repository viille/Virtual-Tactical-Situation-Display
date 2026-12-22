using System.Globalization;

namespace TacticalDisplay.Core.Models;

/// <summary>A release version compared by semantic-versioning precedence: 0.16.4-rc.2 is older than 0.16.4.</summary>
public sealed class SemanticVersion : IComparable<SemanticVersion>
{
    private readonly Version _core;
    private readonly string[] _prerelease;

    private SemanticVersion(Version core, string[] prerelease)
    {
        _core = core;
        _prerelease = prerelease;
    }

    public bool IsPrerelease => _prerelease.Length > 0;

    public static SemanticVersion? Parse(string? value)
    {
        var text = value?.Trim() ?? string.Empty;
        if (text.StartsWith('v') || text.StartsWith('V')) text = text[1..];
        // Build metadata does not affect precedence.
        text = text.Split('+', 2)[0];
        var parts = text.Split('-', 2);
        if (!Version.TryParse(parts[0], out var version)) return null;
        var prerelease = parts.Length == 2 ? parts[1].Split('.') : [];
        if (prerelease.Any(string.IsNullOrWhiteSpace)) return null;
        return new SemanticVersion(
            new Version(version.Major, version.Minor, System.Math.Max(version.Build, 0), System.Math.Max(version.Revision, 0)), prerelease);
    }

    public int CompareTo(SemanticVersion? other)
    {
        if (other is null) return 1;
        var core = _core.CompareTo(other._core);
        if (core != 0) return core;
        if (IsPrerelease != other.IsPrerelease) return IsPrerelease ? -1 : 1;
        for (var index = 0; index < System.Math.Min(_prerelease.Length, other._prerelease.Length); index++)
        {
            var result = CompareIdentifiers(_prerelease[index], other._prerelease[index]);
            if (result != 0) return result;
        }
        return _prerelease.Length.CompareTo(other._prerelease.Length);
    }

    public override string ToString() =>
        (_core.Revision > 0 ? _core.ToString(4) : _core.ToString(3)) + (IsPrerelease ? "-" + string.Join('.', _prerelease) : string.Empty);

    private static int CompareIdentifiers(string left, string right)
    {
        var leftIsNumber = ulong.TryParse(left, NumberStyles.None, CultureInfo.InvariantCulture, out var leftNumber);
        var rightIsNumber = ulong.TryParse(right, NumberStyles.None, CultureInfo.InvariantCulture, out var rightNumber);
        if (leftIsNumber && rightIsNumber) return leftNumber.CompareTo(rightNumber);
        if (leftIsNumber != rightIsNumber) return leftIsNumber ? -1 : 1;
        return string.CompareOrdinal(left, right);
    }
}
