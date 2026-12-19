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

        foreach (var a in groupA)
        {
            var summary = new ClearancePartSummary { Guid = a.Guid, Name = a.Name };
            result.PerPart.Add(summary);
            foreach (var sample in Samples(a.Centerline, step))
            {
                if (result.Samples >= request.MaxSamples)
                {
                    result.Truncated = true;
                    break;
                }
                result.Samples++;
                summary.Samples++;

                var own = Safe(a, sample, dir, max, result);
                var exit = own.Count > 0 ? own.Max() : 0;
                var rayBox = new Box3D(Min(sample, Vec.Add(sample, Vec.Scale(dir, max))), Max(sample, Vec.Add(sample, Vec.Scale(dir, max))));

                ClearanceHit? best = null;
                foreach (var b in groupB)
                {
                    if (string.Equals(b.Guid, a.Guid, StringComparison.OrdinalIgnoreCase)) continue;
                    if (b.Box != null && (!Vec.Overlaps(b.Box, rayBox) || Vec.RayBox(sample, dir, b.Box, max) == null)) continue;
                    result.Rays++;
                    var hits = Safe(b, sample, dir, max, result);
                    if (hits.Count == 0) continue;
                    var first = hits.Min();
                    var gap = first - exit;
                    if (best != null && gap >= best.ClearanceMm) continue;
                    best = new ClearanceHit
                    {
                        ClearanceMm = Math.Round(gap, 1),
                        At = Vec.Round(sample, 1),
                        FromPoint = Vec.Round(Vec.Add(sample, Vec.Scale(dir, exit)), 1),
                        ToPoint = Vec.Round(Vec.Add(sample, Vec.Scale(dir, first)), 1),
                        PartAGuid = a.Guid, PartAName = a.Name, PartBGuid = b.Guid, PartBName = b.Name,
                    };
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
