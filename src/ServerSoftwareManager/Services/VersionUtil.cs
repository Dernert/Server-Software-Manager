using System.Text.RegularExpressions;

namespace ServerSoftwareManager.Services;

/// <summary>Vergleicht Versionsstrings tolerant: nur die Zahlenblöcke zählen ("24.09", "8.0.4310.11", "v1.2-beta3").</summary>
public static class VersionUtil
{
    private static readonly Regex Numbers = new(@"\d+", RegexOptions.Compiled);

    public static readonly IComparer<string?> Comparer = Comparer<string?>.Create((a, b) => Compare(a, b));

    /// <param name="parts">Nur die ersten N Zahlenblöcke vergleichen (null = alle).</param>
    public static int Compare(string? a, string? b, int? parts = null)
    {
        if (a == null || b == null) return string.Compare(a, b, StringComparison.OrdinalIgnoreCase);

        var x = Numbers.Matches(a).Select(m => ParseOrMax(m.Value)).ToList();
        var y = Numbers.Matches(b).Select(m => ParseOrMax(m.Value)).ToList();
        if (x.Count == 0 || y.Count == 0) return string.Compare(a, b, StringComparison.OrdinalIgnoreCase);

        var n = Math.Max(x.Count, y.Count);
        if (parts is int p && p > 0) n = Math.Min(n, p);

        for (var i = 0; i < n; i++)
        {
            var xi = i < x.Count ? x[i] : 0;
            var yi = i < y.Count ? y[i] : 0;
            if (xi != yi) return xi.CompareTo(yi);
        }
        return 0;
    }

    private static long ParseOrMax(string s) => long.TryParse(s, out var v) ? v : long.MaxValue;
}
