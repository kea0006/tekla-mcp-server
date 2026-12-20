using System;
using System.Collections.Generic;
using System.Linq;
using TeklaMcp.Core.Models;

namespace TeklaMcp.Core.Structure;

/// <summary>A part for the clash check: its box (fast filter) and an exact ray test.</summary>
public sealed class ClashPart
{
    public string Guid { get; set; } = "";
    public string Name { get; set; } = "";
    public string Profile { get; set; } = "";
    public Box3D Box { get; set; } = new Box3D();

    /// <summary>Distances t where origin + t·dir (dir unit, 0 ≤ t ≤ length) crosses the part's surface.</summary>
    public Func<Point3D, Point3D, double, IReadOnlyList<double>> Hits { get; set; } = (o, d, m) => new double[0];
}

/// <summary>
/// Clash check (lot 6). Field report: a sampled estimate gave 378–433 mm between a curved beam and
/// an oblique rafter where a vertical ray found no steel, and plates bearing on a flange came out as
/// clashes. Here the box overlap is only the first filter; every candidate pair is then tested
/// with rays parallel to X, Y and Z through the boxes' intersection, on both real solids, and
/// classified: overlap (common steel deeper than the tolerance), contact (touching within it),
/// clear (the boxes overlapped, the solids do not), linked (joined by a bolt group or a weld:
/// skipped by default). Shared by the mock (box hits) and Tekla (Solid.Intersect).
/// </summary>
public static class ClashRunner
{
    public static ClashResult Run(IReadOnlyList<ClashPart> groupA, IReadOnlyList<ClashPart>? groupB, ClashRequest request,
        Func<ClashPart, ClashPart, string?>? linkOf = null)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var result = new ClashResult();
        var tol = Math.Max(0, request.ToleranceMm);
        var side = Math.Max(1, Math.Min(request.RaysPerSide, 15));
        var self = groupB == null || groupB.Count == 0;
        result.Parts = self ? groupA.Count : groupA.Concat(groupB!).Select(p => p.Guid).Distinct(StringComparer.OrdinalIgnoreCase).Count();

        var candidates = Candidates(groupA, self ? groupA : groupB!, self, tol);
        result.CandidatePairs = candidates.Count;
        var tested = 0;
        foreach (var (a, b, boxOverlap) in candidates.OrderByDescending(c => c.BoxOverlap))
        {
            var finding = new ClashFinding
            {
                PartAGuid = a.Guid, PartAName = a.Name, PartAProfile = a.Profile,
                PartBGuid = b.Guid, PartBName = b.Name, PartBProfile = b.Profile,
                BoxOverlapMm = Math.Round(boxOverlap, 1),
            };
            string? link = null;
            try { link = linkOf?.Invoke(a, b); }
            catch (Exception ex) { Warn(result, "links of " + a.Name + "/" + b.Name + ": " + ex.Message); }
            if (link != null)
            {
                finding.Kind = "linked";
                finding.Link = link;
                result.Linked++;
                if (request.IncludeLinked) Add(result, finding, request);
                continue;
            }
            if (tested >= request.MaxPairs || clock.Elapsed.TotalSeconds > request.MaxSeconds)
            {
                finding.Kind = "unchecked";
                result.Unchecked++;
                Add(result, finding, request);
                continue;
            }
            tested++;
            Probe(a, b, tol, side, finding, result);
            switch (finding.Kind)
            {
                case "overlap": result.Overlaps++; Add(result, finding, request); break;
                case "contact": result.Contacts++; Add(result, finding, request); break;
                default:
                    result.Clear++;
                    if (request.IncludeClear) Add(result, finding, request);
                    break;
            }
        }
        if (result.Unchecked > 0)
        {
            result.Truncated = true;
            result.Warnings.Add(result.Unchecked + " box overlap(s) were not tested exactly (maxPairs=" + request.MaxPairs +
                                " or maxSeconds=" + request.MaxSeconds + "): they are listed as 'unchecked', narrow the groups.");
        }
        // Overlaps first, deepest first; then contacts; then the rest.
        result.Findings = result.Findings
            .OrderBy(f => f.Kind == "overlap" ? 0 : f.Kind == "contact" ? 1 : f.Kind == "unchecked" ? 2 : 3)
            .ThenByDescending(f => f.DepthMm ?? f.BoxOverlapMm).ToList();
        return result;
    }

    /// <summary>Pairs whose boxes, grown by the tolerance, overlap (sweep along X).</summary>
    public static List<(ClashPart A, ClashPart B, double BoxOverlap)> Candidates(
        IReadOnlyList<ClashPart> a, IReadOnlyList<ClashPart> b, bool self, double tol)
    {
        var pairs = new List<(ClashPart, ClashPart, double)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var sortedB = b.OrderBy(p => p.Box.Min.X).ToList();
        var minX = sortedB.Select(p => p.Box.Min.X).ToList();
        foreach (var pa in a)
        {
            // Every B with Min.X ≤ A.Max.X + tol; the rest cannot overlap.
            var end = UpperBound(minX, pa.Box.Max.X + tol);
            for (var i = 0; i < end; i++)
            {
                var pb = sortedB[i];
                if (string.Equals(pa.Guid, pb.Guid, StringComparison.OrdinalIgnoreCase)) continue;
                var overlap = BoxOverlap(pa.Box, pb.Box, tol);
                if (overlap == null) continue;
                var key = string.CompareOrdinal(pa.Guid, pb.Guid) < 0 ? pa.Guid + "|" + pb.Guid : pb.Guid + "|" + pa.Guid;
                if (!seen.Add(key)) continue;
                pairs.Add((pa, pb, overlap.Value));
            }
        }
        return pairs;
    }

    /// <summary>Smallest extent of the boxes' intersection (negative down to −tol for boxes that only come close); null when apart.</summary>
    public static double? BoxOverlap(Box3D a, Box3D b, double tol)
    {
        var dx = Math.Min(a.Max.X, b.Max.X) - Math.Max(a.Min.X, b.Min.X);
        var dy = Math.Min(a.Max.Y, b.Max.Y) - Math.Max(a.Min.Y, b.Min.Y);
        var dz = Math.Min(a.Max.Z, b.Max.Z) - Math.Max(a.Min.Z, b.Min.Z);
        var min = Math.Min(dx, Math.Min(dy, dz));
        return min < -tol ? (double?)null : min;
    }

    private static void Probe(ClashPart a, ClashPart b, double tol, int side, ClashFinding finding, ClashResult result)
    {
        var lo = new[] { Math.Max(a.Box.Min.X, b.Box.Min.X) - tol, Math.Max(a.Box.Min.Y, b.Box.Min.Y) - tol, Math.Max(a.Box.Min.Z, b.Box.Min.Z) - tol };
        var hi = new[] { Math.Min(a.Box.Max.X, b.Box.Max.X) + tol, Math.Min(a.Box.Max.Y, b.Box.Max.Y) + tol, Math.Min(a.Box.Max.Z, b.Box.Max.Z) + tol };
        var ulo = new[] { Math.Min(a.Box.Min.X, b.Box.Min.X) - 10, Math.Min(a.Box.Min.Y, b.Box.Min.Y) - 10, Math.Min(a.Box.Min.Z, b.Box.Min.Z) - 10 };
        var uhi = new[] { Math.Max(a.Box.Max.X, b.Box.Max.X) + 10, Math.Max(a.Box.Max.Y, b.Box.Max.Y) + 10, Math.Max(a.Box.Max.Z, b.Box.Max.Z) + 10 };
        var depth = new double[3];
        var bothOnAxis = new int[3];
        Point3D? deepestAt = null;
        var deepest = 0.0;
        double? gap = null;
        Point3D? gapAt = null;
        var both = 0;
        for (var k = 0; k < 3; k++)
        {
            var u = (k + 1) % 3;
            var v = (k + 2) % 3;
            var dir = Axis(k);
            var length = uhi[k] - ulo[k];
            for (var i = 0; i < side; i++)
            for (var j = 0; j < side; j++)
            {
                var c = new double[3];
                c[k] = ulo[k];
                c[u] = lo[u] + (hi[u] - lo[u]) * (i + 0.5) / side;
                c[v] = lo[v] + (hi[v] - lo[v]) * (j + 0.5) / side;
                var origin = new Point3D(c[0], c[1], c[2]);
                result.Rays++;
                var ia = Intervals(Safe(a, origin, dir, length, result));
                if (ia.Count == 0) continue;
                var ib = Intervals(Safe(b, origin, dir, length, result));
                if (ib.Count == 0) continue;
                both++;
                bothOnAxis[k]++;
                foreach (var x in ia)
                foreach (var y in ib)
                {
                    var s = Math.Max(x.In, y.In);
                    var e = Math.Min(x.Out, y.Out);
                    if (e - s > 0)
                    {
                        if (e - s > depth[k]) depth[k] = e - s;
                        if (e - s > deepest)
                        {
                            deepest = e - s;
                            deepestAt = Vec.Add(origin, Vec.Scale(dir, (s + e) / 2));
                        }
                    }
                    else
                    {
                        var g = s - e; // distance between the two stretches along the ray
                        if (gap == null || g < gap)
                        {
                            gap = g;
                            gapAt = Vec.Add(origin, Vec.Scale(dir, (s + e) / 2));
                        }
                    }
                }
            }
        }
        finding.RaysThroughBoth = both;
        finding.DepthByAxis = new Point3D(Math.Round(depth[0], 1), Math.Round(depth[1], 1), Math.Round(depth[2], 1));
        // Common steel along EVERY axis that saw both parts: a real volume overlap shows on all three;
        // two parts touching on a face show steel "in common" only along rays lying in that face.
        var seen = Enumerable.Range(0, 3).Where(k => bothOnAxis[k] > 0).Select(k => depth[k]).ToList();
        if (seen.Count > 0 && seen.Min() > tol)
        {
            finding.Kind = "overlap";
            finding.DepthMm = Math.Round(seen.Min(), 1);
            finding.At = Vec.Round(deepestAt!, 1);
            return;
        }
        if (deepest > 0 || (gap != null && gap <= tol))
        {
            finding.Kind = "contact";
            finding.GapMm = deepest > 0 ? 0 : Math.Round(gap!.Value, 1);
            finding.At = Vec.Round(deepest > 0 ? deepestAt! : gapAt!, 1);
            return;
        }
        finding.Kind = "clear";
        if (gap != null)
        {
            finding.GapMm = Math.Round(gap.Value, 1);
            finding.At = Vec.Round(gapAt!, 1);
        }
    }

    /// <summary>Inside stretches of a ray from its surface crossings (the ray starts and ends outside the part); empty when ambiguous.</summary>
    public static List<(double In, double Out)> Intervals(IReadOnlyList<double> hits)
    {
        var clean = new List<double>();
        foreach (var t in hits.OrderBy(t => t))
            if (clean.Count == 0 || t - clean[clean.Count - 1] > 0.01) clean.Add(t); // an edge is reported by both its faces
        var list = new List<(double, double)>();
        // The ray starts and ends outside the part, so it crosses the surface an even number of times;
        // an odd count means a grazing touch somewhere, and the stretches cannot be told apart: skip the ray.
        if (clean.Count % 2 != 0) return list;
        for (var i = 0; i + 1 < clean.Count; i += 2) list.Add((clean[i], clean[i + 1]));
        return list;
    }

    private static Point3D Axis(int k) => k == 0 ? new Point3D(1, 0, 0) : k == 1 ? new Point3D(0, 1, 0) : new Point3D(0, 0, 1);

    private static int UpperBound(List<double> sorted, double value)
    {
        int lo = 0, hi = sorted.Count;
        while (lo < hi)
        {
            var mid = (lo + hi) / 2;
            if (sorted[mid] <= value) lo = mid + 1; else hi = mid;
        }
        return lo;
    }

    private static IReadOnlyList<double> Safe(ClashPart part, Point3D origin, Point3D dir, double length, ClashResult result)
    {
        try { return part.Hits(origin, dir, length); }
        catch (Exception ex)
        {
            Warn(result, part.Name + " " + part.Guid + ": " + ex.Message);
            return new double[0];
        }
    }

    private static void Warn(ClashResult result, string text)
    {
        if (result.Warnings.Count < 20) result.Warnings.Add(text);
    }

    private static void Add(ClashResult result, ClashFinding finding, ClashRequest request)
    {
        if (result.Findings.Count < request.MaxResults) result.Findings.Add(finding);
        else result.Truncated = true;
    }
}
