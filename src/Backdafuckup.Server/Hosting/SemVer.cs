using System.Globalization;

namespace Backdafuckup.Server.Hosting;

/// <summary>
/// Orders versions as Semantic Versioning does: the numeric core first, then a prerelease ("0.4.0-rc1") below its
/// release. A leading "v" and build metadata ("+abc1234") are ignored.
/// </summary>
public static class SemVer
{
    /// <summary>Negative when <paramref name="left"/> is older, positive when newer; null when either is no version.</summary>
    public static int? Compare(string? left, string? right)
    {
        if (!TryParse(left, out var a) || !TryParse(right, out var b))
        {
            return null;
        }

        for (var i = 0; i < 3; i++)
        {
            if (a.Core[i] != b.Core[i])
            {
                return a.Core[i].CompareTo(b.Core[i]);
            }
        }

        // A release is newer than any of its prereleases.
        if (a.Pre.Length == 0 || b.Pre.Length == 0)
        {
            return Math.Sign(b.Pre.Length.CompareTo(a.Pre.Length));
        }

        for (var i = 0; i < Math.Min(a.Pre.Length, b.Pre.Length); i++)
        {
            var x = a.Pre[i];
            var y = b.Pre[i];
            var xNumber = long.TryParse(x, NumberStyles.None, CultureInfo.InvariantCulture, out var xn);
            var yNumber = long.TryParse(y, NumberStyles.None, CultureInfo.InvariantCulture, out var yn);
            var order = (xNumber, yNumber) switch
            {
                (true, true) => xn.CompareTo(yn),
                (true, false) => -1,
                (false, true) => 1,
                _ => string.CompareOrdinal(x, y),
            };
            if (order != 0)
            {
                return Math.Sign(order);
            }
        }

        return Math.Sign(a.Pre.Length.CompareTo(b.Pre.Length));
    }

    /// <summary>The numeric core (three parts; missing ones are 0) and the prerelease identifiers.</summary>
    public static bool TryParse(string? text, out (int[] Core, string[] Pre) version)
    {
        version = ([0, 0, 0], []);
        var value = (text ?? string.Empty).Trim();
        if (value.StartsWith('v') || value.StartsWith('V'))
        {
            value = value[1..];
        }

        var plus = value.IndexOf('+', StringComparison.Ordinal);
        if (plus >= 0)
        {
            value = value[..plus];
        }

        var dash = value.IndexOf('-', StringComparison.Ordinal);
        var core = dash < 0 ? value : value[..dash];
        var pre = dash < 0 ? [] : value[(dash + 1)..].Split('.');
        var parts = core.Split('.');
        if (core.Length == 0 || parts.Length > 3 || pre.Any(p => p.Length == 0))
        {
            return false;
        }

        var numbers = new int[3];
        for (var i = 0; i < parts.Length; i++)
        {
            if (!int.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out numbers[i]))
            {
                return false;
            }
        }

        version = (numbers, pre);
        return true;
    }
}
