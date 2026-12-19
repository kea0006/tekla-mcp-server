using System;
using System.Collections.Generic;
using System.Globalization;
using TeklaMcp.Core.Models;

namespace TeklaMcp.Core.Checkpoints;

/// <summary>Before/after comparison of two model balances (fork lot 5).</summary>
public static class Balance
{
    public static BalanceDelta Compare(ModelBalance before, ModelBalance after)
    {
        var delta = new BalanceDelta
        {
            Parts = after.Parts - before.Parts,
            BoltGroups = after.BoltGroups - before.BoltGroups,
            Welds = after.Welds - before.Welds,
        };
        if (before.WeightComplete && after.WeightComplete && before.WeightKg.HasValue && after.WeightKg.HasValue)
            delta.WeightKg = Math.Round(after.WeightKg.Value - before.WeightKg.Value, 1);
        delta.Changed = delta.Parts != 0 || delta.BoltGroups != 0 || delta.Welds != 0 ||
                        (delta.WeightKg.HasValue && Math.Abs(delta.WeightKg.Value) >= 0.05);
        var parts = new List<string>
        {
            "parts " + Signed(delta.Parts),
            "bolt groups " + Signed(delta.BoltGroups),
            "welds " + Signed(delta.Welds),
            delta.WeightKg.HasValue
                ? "weight " + (delta.WeightKg.Value > 0 ? "+" : "") + delta.WeightKg.Value.ToString("0.0", CultureInfo.InvariantCulture) + " kg"
                : "weight not compared (incomplete)",
        };
        delta.Summary = (delta.Changed ? "" : "no change: ") + string.Join(", ", parts);
        return delta;
    }

    private static string Signed(int v) => v > 0 ? "+" + v : v.ToString(CultureInfo.InvariantCulture);
}
