using System;
using System.Collections.Generic;
using System.Linq;
using TeklaMcp.Core.Models;

namespace TeklaMcp.Core.Structure;

/// <summary>A part the clearance rays can hit: its box (pre-filter) and an exact hit test.</summary>
public sealed class RayPart
{
    public string Guid { get; set; } = "";
    public string Name { get; set; } = "";
    public Box3D? Box { get; set; }

    /// <summary>For group A: the centerline the rays start from (polyline, global mm).</summary>
    public List<Point3D> Centerline { get; set; } = new List<Point3D>();

    /// <summary>Distances t ≥ 0 where the ray origin + t·dir (dir unit, t ≤ max) crosses the part's surface.</summary>
    public Func<Point3D, Point3D, double, IReadOnlyList<double>> Hits { get; set; } =
        (o, d, m) => new double[0];
}

/// <summary>
/// Clearance by rays (lot 3c): from points every <c>StepMm</c> along each A part's centerline,
/// a ray in <c>Direction</c>; the clearance is the distance from where the ray leaves A to the
/// first B part it meets. Shared by the mock (box hits) and Tekla (Solid.Intersect).
/// </summary>
public static class ClearanceRunner
{
    public static ClearanceResult Run(IReadOnlyList<RayPart> groupA, IReadOnlyList<RayPart> groupB, ClearanceRequest request)
    {
        var result = new ClearanceResult { PartsA = groupA.Count, PartsB = groupB.Count };
        var dir = Vec.Unit(request.Direction);
        if (dir == null) throw new ArgumentException("direction is zero.");
        var step = Math.Max(1, request.StepMm);
        var max = Math.Max(1, request.MaxDistanceMm);

        var across = Math.Max(1, Math.Min(request.RaysAcross, 15));
        foreach (var a in groupA)
        {
            var summary = new ClearancePartSummary { Guid = a.Guid, Name = a.Name };
            result.PerPart.Add(summary);
            var line = a.Centerline;
            foreach (var sample in Samples(line, step))
            {
                if (result.Samples >= request.MaxSamples)
                {
                    result.Truncated = true;
                    break;
                }
                result.Samples++;
                summary.Samples++;
                var tangent = TangentAt(line, sample) ?? new Point3D(1, 0, 0);
                ClearanceHit? best = null;
                foreach (var origin in RayOrigins(a, sample, tangent, dir, across))
                {
                    var hit = Cast(a, groupB, origin, sample, dir, max, result);
                    if (hit != null && (best == null || hit.ClearanceMm < best.ClearanceMm)) best = hit;
                }
                if (best == null) continue;
                summary.SamplesWithHit++;
                if (summary.Minimum == null || best.ClearanceMm < summary.Minimum.ClearanceMm) summary.Minimum = best;
                if (summary.MaximumMm == null || best.ClearanceMm > summary.MaximumMm) summary.MaximumMm = best.ClearanceMm;
                if (result.Minimum == null || best.ClearanceMm < result.Minimum.ClearanceMm) result.Minimum = best;
            }
            if (summary.Samples == 0)
                result.Warnings.Add(a.Name + " " + a.Guid + ": no centerline to sample.");
        }
        if (result.Minimum != null && result.Minimum.ClearanceMm < 0)
            result.Warnings.Add("A negative clearance means B starts inside A along the ray: the parts overlap there.");
        if (result.Truncated)
            result.Warnings.Add("Stopped at maxSamples=" + request.MaxSamples + ": raise it or the step to cover every A part.");
        return result;
    }

    /// <summary>
    /// Ray origins for one centerline sample: the sample itself plus points spread across A's REAL
    /// width (perpendicular to the centerline and to the direction), edges included at
    /// <see cref="EdgeInsetMm"/> inside the section, each moved BACK along the direction until it is
    /// behind A's box. The width is measured on A itself with lateral lines through the station
    /// (<see cref="SectionSpan"/>), not taken from A's box: a box is axis-aligned, so on a part that
    /// is not parallel to X or Y it is wider than the section and the edge rays fell beside the
    /// flanges (kea.9: 88 mm from the web of a channel laid flat instead of ~30 mm from its flanges).
    /// </summary>
    private static IEnumerable<(Point3D Start, double Back)> RayOrigins(RayPart a, Point3D sample, Point3D tangent, Point3D dir, int across)
    {
        var back = 0.0;
        var lateral = Vec.Unit(Vec.Cross(dir, tangent));
        double lo = 0, hi = 0, dlo = 0, dhi = 0;
        var reach = 0.0;
        if (a.Box != null)
        {
            foreach (var c in Corners(a.Box))
            {
                var d = Vec.Sub(c, sample);
                var along = Vec.Dot(d, dir);
                back = Math.Max(back, -along);
                dlo = Math.Min(dlo, along);
                dhi = Math.Max(dhi, along);
                reach = Math.Max(reach, Vec.Distance(c, sample));
                if (lateral != null)
                {
                    var l = Vec.Dot(d, lateral);
                    lo = Math.Min(lo, l);
                    hi = Math.Max(hi, l);
                }
            }
        }
        back += 10;
        if (lateral != null && reach > 0)
        {
            var span = SectionSpan(a, sample, lateral, dir, dlo, dhi, reach + 10);
            if (span != null) { lo = span.Value.Lo; hi = span.Value.Hi; }
        }
        var offsets = new List<double> { 0 };
        if (lateral != null && across > 1 && hi - lo > 1)
        {
            var inset = Math.Min(EdgeInsetMm, (hi - lo) / 4);
            for (var i = 0; i < across; i++)
                offsets.Add(lo + inset + (hi - lo - 2 * inset) * i / (across - 1));
        }
        foreach (var o in offsets)
        {
            var p = lateral != null ? Vec.Add(sample, Vec.Scale(lateral, o)) : sample;
            yield return (Vec.Sub(p, Vec.Scale(dir, back)), back);
        }
    }

    /// <summary>How far inside the section's edges the edge rays run (Kamel: ±(width/2 − 3)).</summary>
    public const double EdgeInsetMm = 3;

    /// <summary>
    /// A's extent along <paramref name="lateral"/> at this station, from where lateral lines through
    /// the station (at the axis and at a quarter and three quarters of A's depth along the ray
    /// direction) cross A. Null when no line crosses A.
    /// </summary>
    private static (double Lo, double Hi)? SectionSpan(RayPart a, Point3D sample, Point3D lateral, Point3D dir,
        double dlo, double dhi, double reach)
    {
        double? lo = null, hi = null;
        foreach (var along in new[] { 0, dlo + (dhi - dlo) * 0.25, dlo + (dhi - dlo) * 0.75 })
        {
            var start = Vec.Sub(Vec.Add(sample, Vec.Scale(dir, along)), Vec.Scale(lateral, reach));
            IReadOnlyList<double> hits;
            try { hits = a.Hits(start, lateral, 2 * reach); }
            catch { continue; }
            foreach (var t in hits)
            {
                if (t < -1e-6 || t > 2 * reach + 1e-6) continue;
                var l = t - reach;
                lo = lo == null ? l : Math.Min(lo.Value, l);
                hi = hi == null ? l : Math.Max(hi.Value, l);
            }
        }
        return lo != null && hi != null && hi.Value - lo.Value > 1 ? (lo.Value, hi.Value) : ((double, double)?)null;
    }

    /// <summary>
    /// One ray: A's LAST exit along it is where the gap starts; the first B surface beyond A's
    /// first entry is where it ends (before the exit = overlap, a negative gap). A ray that does
    /// not cross A measures nothing.
    /// </summary>
    private static ClearanceHit? Cast(RayPart a, IReadOnlyList<RayPart> groupB, (Point3D Start, double Back) ray,
        Point3D sample, Point3D dir, double max, ClearanceResult result)
    {
        var length = max + ray.Back;
        var own = Safe(a, ray.Start, dir, length, result);
        if (own.Count == 0) return null;
        var entry = own.Min();
        var exit = own.Max();
        var end = Vec.Add(ray.Start, Vec.Scale(dir, length));
        var rayBox = new Box3D(Min(ray.Start, end), Max(ray.Start, end));
        ClearanceHit? best = null;
        foreach (var b in groupB)
        {
            if (string.Equals(b.Guid, a.Guid, StringComparison.OrdinalIgnoreCase)) continue;
            if (b.Box != null && (!Vec.Overlaps(b.Box, rayBox) || Vec.RayBox(ray.Start, dir, b.Box, length) == null)) continue;
            result.Rays++;
            var hits = Safe(b, ray.Start, dir, length, result).Where(t => t > entry + 1e-6).ToList();
            if (hits.Count == 0) continue;
            var first = hits.Min();
            var gap = first - exit;
            if (best != null && gap >= best.ClearanceMm) continue;
            best = new ClearanceHit
            {
                ClearanceMm = Math.Round(gap, 1),
                At = Vec.Round(sample, 1),
                FromPoint = Vec.Round(Vec.Add(ray.Start, Vec.Scale(dir, exit)), 1),
                ToPoint = Vec.Round(Vec.Add(ray.Start, Vec.Scale(dir, first)), 1),
                PartAGuid = a.Guid, PartAName = a.Name, PartBGuid = b.Guid, PartBName = b.Name,
            };
        }
        return best;
    }

    private static Point3D? TangentAt(IReadOnlyList<Point3D> line, Point3D p)
    {
        Point3D? best = null;
        var bestDistance = double.MaxValue;
        for (var i = 1; i < line.Count; i++)
        {
            var seg = Vec.Sub(line[i], line[i - 1]);
            var len2 = Vec.Dot(seg, seg);
            if (len2 < 1e-9) continue;
            var t = Math.Max(0, Math.Min(1, Vec.Dot(Vec.Sub(p, line[i - 1]), seg) / len2));
            var d = Vec.Distance(p, Vec.Add(line[i - 1], Vec.Scale(seg, t)));
            if (d < bestDistance) { bestDistance = d; best = Vec.Unit(seg); }
        }
        return best;
    }

    private static IEnumerable<Point3D> Corners(Box3D b)
    {
        foreach (var x in new[] { b.Min.X, b.Max.X })
        foreach (var y in new[] { b.Min.Y, b.Max.Y })
        foreach (var z in new[] { b.Min.Z, b.Max.Z })
            yield return new Point3D(x, y, z);
    }

    /// <summary>Points every <paramref name="step"/> along a polyline, both ends included.</summary>
    public static IEnumerable<Point3D> Samples(IReadOnlyList<Point3D> polyline, double step)
    {
        if (polyline.Count == 0) yield break;
        yield return polyline[0];
        var walked = 0.0;
        var next = step;
        for (var i = 1; i < polyline.Count; i++)
        {
            var a = polyline[i - 1];
            var b = polyline[i];
            var length = Vec.Distance(a, b);
            while (length > 1e-9 && next < walked + length - 1e-6)
            {
                yield return Vec.Add(a, Vec.Scale(Vec.Sub(b, a), (next - walked) / length));
                next += step;
            }
            walked += length;
        }
        if (polyline.Count > 1) yield return polyline[polyline.Count - 1];
    }

    private static IReadOnlyList<double> Safe(RayPart part, Point3D origin, Point3D dir, double max, ClearanceResult result)
    {
        try
        {
            return part.Hits(origin, dir, max).Where(t => t >= -1e-6 && t <= max).ToList();
        }
        catch (Exception ex)
        {
            if (result.Warnings.Count < 20) result.Warnings.Add(part.Name + " " + part.Guid + ": " + ex.Message);
            return new double[0];
        }
    }

    private static Point3D Min(Point3D a, Point3D b) => new Point3D(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Min(a.Z, b.Z));
    private static Point3D Max(Point3D a, Point3D b) => new Point3D(Math.Max(a.X, b.X), Math.Max(a.Y, b.Y), Math.Max(a.Z, b.Z));

    /// <summary>Box hits for the mock: where the ray enters and leaves the box.</summary>
    public static IReadOnlyList<double> BoxHits(Box3D box, Point3D origin, Point3D dir, double max)
    {
        var hit = Vec.RayBox(origin, dir, box, max);
        if (hit == null) return new double[0];
        var inside = Vec.Inside(box, origin, 0);
        return inside ? new[] { hit.Value.Exit } : new[] { hit.Value.Enter, hit.Value.Exit };
    }
}
