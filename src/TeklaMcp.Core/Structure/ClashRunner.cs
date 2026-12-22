using System;
using System.Collections.Generic;
using System.Linq;
using TeklaMcp.Core.Models;
using TeklaMcp.Core.Rendering;

namespace TeklaMcp.Core.Structure;

/// <summary>A part for the clash check: its box (fast filter), its oriented box and an exact ray test.</summary>
public sealed class ClashPart
{
    public string Guid { get; set; } = "";
    public string Name { get; set; } = "";
    public string Profile { get; set; } = "";
    public string Material { get; set; } = "";
    public string Class { get; set; } = "";
    public Box3D Box { get; set; } = new Box3D();

    /// <summary>The part's box in its own axes, read lazily (live: costs the solid); null = use the global box.</summary>
    public Func<Obb?>? Oriented { get; set; }

    /// <summary>Distances t where origin + t·dir (dir unit, 0 ≤ t ≤ length) crosses the part's surface.</summary>
    public Func<Point3D, Point3D, double, IReadOnlyList<double>> Hits { get; set; } = (o, d, m) => new double[0];
}

/// <summary>
/// Clash check (lot 6, reworked in kea.12). Three filters, cheapest first:
/// 1. global boxes (sweep along X) → candidate pairs, in a stable order so a cursor can page them;
/// 2. links (bolt group, weld) and oriented boxes (separating axis test): a long timber laid on a slope
///    has a huge global box but a tight oriented one, so most of its pairs end here without a ray;
/// 3. rays on both real solids, along the three axes of the SMALLER part, over the two oriented boxes'
///    common region, then again over the region where common steel was found (focused grid).
/// One rule classifies every pair: 'overlap' when every axis whose rays crossed both parts (on at least
/// MinConfirmingRays rays) also shows common steel deeper than the tolerance on at least MinConfirmingRays
/// rays; depth = the smallest of those axis depths. Touching parts show common steel only along rays lying
/// in the contact face, never along its normal: 'contact'. kea.11 judged on whatever axes happened to
/// see both parts, so one ray decided (field report: overlap with depths x=0 y=5.5 z=0, contact with z=8).
/// </summary>
public static class ClashRunner
{
    public static ClashResult Run(IReadOnlyList<ClashPart> groupA, IReadOnlyList<ClashPart>? groupB, ClashRequest request,
        Func<ClashPart, ClashPart, string?>? linkOf = null)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var result = new ClashResult();
        var tol = Math.Max(0, request.ToleranceMm);
        var side = Math.Max(2, Math.Min(request.RaysPerSide, 15));
        var minRays = Math.Max(1, request.MinConfirmingRays);
        var self = groupB == null || groupB.Count == 0;
        result.Parts = self ? groupA.Count : groupA.Concat(groupB!).Select(p => p.Guid).Distinct(StringComparer.OrdinalIgnoreCase).Count();

        var candidates = Order(Candidates(groupA, self ? groupA : groupB!, self, tol), request, result);
        result.CandidatePairs = candidates.Count;
        var start = Math.Max(0, Math.Min(request.Cursor, candidates.Count));
        result.Cursor = start;
        var obbs = new Dictionary<string, Obb?>(StringComparer.OrdinalIgnoreCase);
        var i = start;
        for (; i < candidates.Count; i++)
        {
            if (result.Tested >= request.MaxPairs || clock.Elapsed.TotalSeconds > request.MaxSeconds) break;
            var (a, b, boxOverlap) = candidates[i];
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
            var oa = OrientedOf(a, obbs, result);
            var ob = OrientedOf(b, obbs, result);
            if (oa != null && ob != null && Obb.Separated(oa, ob, tol))
            {
                finding.Kind = "clear";
                finding.Note = "oriented boxes apart (no ray needed)";
                result.Clear++;
                result.ClearByOrientedBoxes++;
                if (request.IncludeClear) Add(result, finding, request);
                continue;
            }
            result.Tested++;
            Probe(a, b, oa ?? Obb.FromBox(a.Box), ob ?? Obb.FromBox(b.Box), tol, side, minRays, finding, result);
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
        result.Unchecked = candidates.Count - i;
        if (result.Unchecked > 0)
        {
            result.NextCursor = i;
            result.Truncated = true;
            result.Warnings.Add(result.Unchecked + " candidate pair(s) remain after this page (maxPairs=" + request.MaxPairs +
                                " ray-tested or maxSeconds=" + request.MaxSeconds + " reached): call again with cursor=" + i +
                                " and the same groups to continue. Counts are for this page only.");
        }
        result.Findings = result.Findings
            .OrderBy(f => f.Kind == "overlap" ? 0 : f.Kind == "contact" ? 1 : 2)
            .ThenByDescending(f => f.DepthMm ?? f.BoxOverlapMm).ToList();
        return result;
    }

    /// <summary>
    /// Parses "material:C24*; class:12; name:LITEAU" for skipBetween/priority. Same syntax as the capture families,
    /// plus the kind "material" (matériau, mat).
    /// </summary>
    public static bool TryParseSelectors(string? text, out List<PartFamily> selectors, out string error)
    {
        selectors = new List<PartFamily>();
        error = "";
        if (string.IsNullOrWhiteSpace(text)) return true;
        var rest = new List<string>();
        foreach (var raw in text!.Split(new[] { ';', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var item = raw.Trim();
            var colon = item.IndexOf(':');
            var kind = colon > 0 ? item.Substring(0, colon).Trim().ToLowerInvariant() : "";
            if (kind == "material" || kind == "matériau" || kind == "materiau" || kind == "mat")
            {
                var pattern = item.Substring(colon + 1).Trim();
                if (pattern.Length == 0)
                {
                    error = "Selector '" + item + "' has an empty material.";
                    return false;
                }
                selectors.Add(new PartFamily { Kind = "material", Pattern = pattern });
            }
            else if (item.Length > 0) rest.Add(item);
        }
        if (!CaptureSetup.TryParseFamilies(string.Join(";", rest), false, out var families, out error))
        {
            error = error.Replace("use name:<part name> or class:<class number>", "use name:<part name>, class:<class number> or material:<material>");
            return false;
        }
        selectors.AddRange(families);
        return true;
    }

    public static bool Matches(IReadOnlyList<PartFamily> selectors, ClashPart part) =>
        selectors.Any(s => s.Kind == "material"
            ? CaptureSetup.Matches(new PartFamily { Kind = "name", Pattern = s.Pattern }, part.Material, null)
            : CaptureSetup.Matches(s, part.Name, part.Class));

    /// <summary>
    /// Drops the skipBetween pairs and orders the rest in a STABLE order (the cursor indexes it): priority pairs
    /// first, then the smaller part's box from small to large (connection plates before long timbers), then GUIDs.
    /// </summary>
    public static List<(ClashPart A, ClashPart B, double BoxOverlap)> Order(
        List<(ClashPart A, ClashPart B, double BoxOverlap)> pairs, ClashRequest request, ClashResult result)
    {
        var kept = pairs;
        if (request.SkipBetween.Count > 0)
        {
            kept = pairs.Where(p => !(Matches(request.SkipBetween, p.A) && Matches(request.SkipBetween, p.B))).ToList();
            result.Skipped = pairs.Count - kept.Count;
        }
        return kept
            .OrderBy(p => request.Priority.Count > 0 && (Matches(request.Priority, p.A) || Matches(request.Priority, p.B)) ? 0 : 1)
            .ThenBy(p => Math.Round(Math.Min(Diagonal(p.A.Box), Diagonal(p.B.Box)), 3))
            .ThenBy(p => Key(p.A, p.B), StringComparer.Ordinal)
            .ToList();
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
                if (!seen.Add(Key(pa, pb))) continue;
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

    // ---------------------------------------------------------------- exact test ----

    private sealed class Pass
    {
        public readonly int[] Through = new int[3];
        public readonly int[] Confirming = new int[3];
        public readonly double[] Depth = new double[3];
        public double Deepest;
        public Point3D? DeepestAt;
        public double? Gap;
        public Point3D? GapAt;
        public int Both;
        /// <summary>Local bounds of the common stretches found (null when none).</summary>
        public double[]? CommonLo, CommonHi;
    }

    private static void Probe(ClashPart a, ClashPart b, Obb oa, Obb ob, double tol, int side, int minRays,
        ClashFinding finding, ClashResult result)
    {
        // Rays follow the smaller part's own axes: the thin direction of a plate or of a batten is one of them.
        var aSmall = oa.Volume <= ob.Volume;
        var frame = aSmall ? oa : ob;
        finding.FramePartGuid = aSmall ? a.Guid : b.Guid;
        var la = frame.LocalBoxOf(oa);
        var lb = frame.LocalBoxOf(ob);
        var lo = new double[3];
        var hi = new double[3];
        var ulo = new double[3];
        var uhi = new double[3];
        for (var k = 0; k < 3; k++)
        {
            lo[k] = Math.Max(Get(la.Min, k), Get(lb.Min, k)) - tol;
            hi[k] = Math.Min(Get(la.Max, k), Get(lb.Max, k)) + tol;
            ulo[k] = Math.Min(Get(la.Min, k), Get(lb.Min, k)) - 10;
            uhi[k] = Math.Max(Get(la.Max, k), Get(lb.Max, k)) + 10;
            if (hi[k] < lo[k]) { var m = (lo[k] + hi[k]) / 2; lo[k] = m; hi[k] = m; }
        }
        var pass = Cast(a, b, frame, lo, hi, ulo, uhi, side, tol, result);
        var both = pass.Both;
        double? gap = pass.Gap;
        Point3D? gapAt = pass.GapAt;
        // Focus: cast again over the region where common steel was found, grown by one cell of the
        // previous grid (the common volume can reach that far between two rays). Twice at most.
        for (var refine = 0; refine < 2 && pass.CommonLo != null; refine++)
        {
            var nlo = new double[3];
            var nhi = new double[3];
            for (var k = 0; k < 3; k++)
            {
                var cell = (hi[k] - lo[k]) / side;
                nlo[k] = Math.Max(lo[k], pass.CommonLo[k] - cell);
                nhi[k] = Math.Min(hi[k], pass.CommonHi![k] + cell);
            }
            var next = Cast(a, b, frame, nlo, nhi, ulo, uhi, side, tol, result);
            both += next.Both;
            if (next.Gap != null && (gap == null || next.Gap < gap)) { gap = next.Gap; gapAt = next.GapAt; }
            if (next.CommonLo == null) break; // the focused grid missed it: keep the wider pass
            pass = next;
            lo = nlo;
            hi = nhi;
        }

        finding.RaysThroughBoth = both;
        finding.DepthByAxis = new Point3D(Math.Round(pass.Depth[0], 1), Math.Round(pass.Depth[1], 1), Math.Round(pass.Depth[2], 1));
        var seenAxes = Enumerable.Range(0, 3).Where(k => pass.Through[k] >= minRays).ToList();
        var confirmed = seenAxes.Where(k => pass.Confirming[k] >= minRays).ToList();
        if (seenAxes.Count > 0 && confirmed.Count == seenAxes.Count)
        {
            var k = confirmed.OrderBy(x => pass.Depth[x]).First();
            finding.Kind = "overlap";
            finding.DepthMm = Math.Round(pass.Depth[k], 1);
            finding.DepthDirection = Vec.Round(frame.Axes[k], 4);
            finding.ConfirmingRays = pass.Confirming[k];
            finding.At = Vec.Round(pass.DeepestAt!, 1);
            if (seenAxes.Count < 3)
                finding.Note = "confirmed on " + seenAxes.Count + " axis/axes; the other axes had fewer than " + minRays +
                               " ray(s) through both parts";
            return;
        }
        if (pass.Deepest > 0 || (gap != null && gap <= tol))
        {
            finding.Kind = "contact";
            finding.GapMm = pass.Deepest > 0 ? 0 : Math.Round(gap!.Value, 1);
            finding.At = Vec.Round(pass.Deepest > 0 ? pass.DeepestAt! : gapAt!, 1);
            var deep = Enumerable.Range(0, 3).Where(k => pass.Depth[k] > tol).ToList();
            if (deep.Count > 0)
                finding.Note = "common steel deeper than the tolerance along " + string.Join(", ", deep.Select(AxisName)) +
                               " only (" + string.Join(", ", deep.Select(k => pass.Confirming[k] + " ray(s)")) +
                               "): rays lying in a contact face; the other axes found none, so this is not a volume overlap";
            return;
        }
        finding.Kind = "clear";
        if (gap != null)
        {
            finding.GapMm = Math.Round(gap.Value, 1);
            finding.At = Vec.Round(gapAt!, 1);
        }
    }

    /// <summary>One grid of side×side rays along each local axis of <paramref name="frame"/> over [lo, hi].</summary>
    private static Pass Cast(ClashPart a, ClashPart b, Obb frame, double[] lo, double[] hi, double[] ulo, double[] uhi,
        int side, double tol, ClashResult result)
    {
        var pass = new Pass();
        for (var k = 0; k < 3; k++)
        {
            var u = (k + 1) % 3;
            var v = (k + 2) % 3;
            var dir = frame.Axes[k];
            var length = uhi[k] - ulo[k];
            for (var i = 0; i < side; i++)
            for (var j = 0; j < side; j++)
            {
                var c = new double[3];
                c[k] = ulo[k];
                c[u] = lo[u] + (hi[u] - lo[u]) * (i + 0.5) / side;
                c[v] = lo[v] + (hi[v] - lo[v]) * (j + 0.5) / side;
                var origin = frame.ToGlobal(new Point3D(c[0], c[1], c[2]));
                result.Rays++;
                var ia = Intervals(Safe(a, origin, dir, length, result));
                if (ia.Count == 0) continue;
                var ib = Intervals(Safe(b, origin, dir, length, result));
                if (ib.Count == 0) continue;
                pass.Both++;
                pass.Through[k]++;
                var rayCommon = 0.0;
                foreach (var x in ia)
                foreach (var y in ib)
                {
                    var s = Math.Max(x.In, y.In);
                    var e = Math.Min(x.Out, y.Out);
                    if (e - s > 0)
                    {
                        rayCommon = Math.Max(rayCommon, e - s);
                        if (e - s > pass.Depth[k]) pass.Depth[k] = e - s;
                        if (e - s > pass.Deepest)
                        {
                            pass.Deepest = e - s;
                            pass.DeepestAt = Vec.Add(origin, Vec.Scale(dir, (s + e) / 2));
                        }
                        foreach (var t in new[] { s, e })
                        {
                            var p = new double[3];
                            p[k] = ulo[k] + t;
                            p[u] = c[u];
                            p[v] = c[v];
                            Extend(pass, p);
                        }
                    }
                    else
                    {
                        var g = s - e; // distance between the two stretches along the ray
                        if (pass.Gap == null || g < pass.Gap)
                        {
                            pass.Gap = g;
                            pass.GapAt = Vec.Add(origin, Vec.Scale(dir, (s + e) / 2));
                        }
                    }
                }
                if (rayCommon > tol) pass.Confirming[k]++;
            }
        }
        return pass;
    }

    private static void Extend(Pass pass, double[] p)
    {
        if (pass.CommonLo == null)
        {
            pass.CommonLo = (double[])p.Clone();
            pass.CommonHi = (double[])p.Clone();
            return;
        }
        for (var k = 0; k < 3; k++)
        {
            pass.CommonLo[k] = Math.Min(pass.CommonLo[k], p[k]);
            pass.CommonHi![k] = Math.Max(pass.CommonHi[k], p[k]);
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

    private static Obb? OrientedOf(ClashPart part, Dictionary<string, Obb?> cache, ClashResult result)
    {
        if (part.Oriented == null) return null;
        if (cache.TryGetValue(part.Guid, out var known)) return known;
        Obb? obb = null;
        try { obb = part.Oriented(); }
        catch (Exception ex) { Warn(result, "oriented box of " + part.Name + " " + part.Guid + ": " + ex.Message); }
        cache[part.Guid] = obb;
        return obb;
    }

    private static double Get(Point3D p, int k) => k == 0 ? p.X : k == 1 ? p.Y : p.Z;

    private static string AxisName(int k) => k == 0 ? "x" : k == 1 ? "y" : "z";

    private static double Diagonal(Box3D box) => Vec.Distance(box.Min, box.Max);

    private static string Key(ClashPart a, ClashPart b) =>
        string.CompareOrdinal(a.Guid.ToUpperInvariant(), b.Guid.ToUpperInvariant()) < 0
            ? a.Guid.ToUpperInvariant() + "|" + b.Guid.ToUpperInvariant()
            : b.Guid.ToUpperInvariant() + "|" + a.Guid.ToUpperInvariant();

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
