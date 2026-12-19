using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using TeklaMcp.Core.Geometry;
using TeklaMcp.Core.Models;

namespace TeklaMcp.Core.Checks;

/// <summary>
/// Reads the parts of a <see cref="PartFilter"/> with their solids through the ordinary backend
/// primitives (<see cref="ITeklaModelService.FindObjects"/> + <see cref="ITeklaModelService.GetPartSolids"/>),
/// so the checks are identical on the mock and on live Tekla. Read-only.
/// </summary>
public static class CheckPartLoader
{
    private const int SolidBatch = 50;

    public static List<CheckPart> Load(
        ITeklaModelService model, PartFilter filter, int maxParts, List<string> skipped, out bool truncated)
    {
        truncated = false;
        maxParts = Math.Max(1, Math.Min(maxParts, 2000));
        // Several comma-separated names: one backend read per name (each pre-filtered by its
        // longest literal piece), then exact/wildcard matching here.
        var names = PartFilter.SplitNames(filter.Name);
        var fragments = names.Count == 0 ? new List<string?> { null } : names.Select(PartFilter.NameFragment).ToList();
        var scanLimit = Math.Min(maxParts * 4 + 50, 8000);
        var found = new List<ModelObjectInfo>();
        foreach (var fragment in fragments.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var query = new ObjectQuery
            {
                NameContains = fragment,
                Class = string.IsNullOrWhiteSpace(filter.Class) ? null : filter.Class!.Trim(),
                Profile = string.IsNullOrWhiteSpace(filter.Profile) ? null : filter.Profile!.Trim(),
                GuidIn = filter.Guids.Where(g => !string.IsNullOrWhiteSpace(g)).Select(g => g.Trim()).ToList(),
                UseSelection = filter.UseSelection,
            };
            found.AddRange(model.FindObjects(query, scanLimit));
        }
        found = found
            .Where(o => PartFilter.NameMatches(filter.Name, o.Name))
            .Where(o => o.Type != "Connection" && o.Type != "Component" && o.Type != "Detail")
            .GroupBy(o => o.Guid, StringComparer.OrdinalIgnoreCase).Select(g => g.First())
            .ToList();
        if (found.Count > maxParts)
        {
            truncated = true;
            found = found.Take(maxParts).ToList();
        }

        var parts = new List<CheckPart>();
        for (var i = 0; i < found.Count; i += SolidBatch)
        {
            var batch = found.Skip(i).Take(SolidBatch).ToList();
            var solids = model.GetPartSolids(new PartSolidRequest
            {
                Guids = batch.Select(o => o.Guid).ToList(),
                MaxFaces = 2000,
                MaxPoints = 20000,
            });
            var byGuid = solids.GroupBy(s => s.Guid, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
            foreach (var o in batch)
            {
                byGuid.TryGetValue(o.Guid, out var solid);
                var shape = solid == null ? null : SolidShape.FromSolid(solid);
                if (shape == null)
                {
                    skipped.Add(o.Guid + " (" + o.Name + "): no solid — " + (solid?.Message ?? "not returned") + ".");
                    continue;
                }
                if (shape.Truncated)
                    skipped.Add(o.Guid + " (" + o.Name + "): solid truncated (" + solid!.TruncatedReason + "); checked on the faces read.");
                parts.Add(new CheckPart
                {
                    Guid = o.Guid,
                    Name = o.Name ?? "",
                    Profile = o.Profile ?? "",
                    Type = o.Type ?? "",
                    AssemblyPos = o.AssemblyPos,
                    Start = HasEnds(o) ? new Point3D(o.StartX!.Value, o.StartY!.Value, o.StartZ!.Value) : null,
                    End = HasEnds(o) ? new Point3D(o.EndX!.Value, o.EndY!.Value, o.EndZ!.Value) : null,
                    Shape = shape,
                });
            }
        }
        return parts;
    }

    /// <summary>"Mock" or "Tekla" — the checks compose interface calls and have no backend name of their own.</summary>
    public static string BackendOf(ITeklaModelService model) =>
        model.GetType().Name.StartsWith("Mock", StringComparison.Ordinal) ? "Mock" : "Tekla";

    private static bool HasEnds(ModelObjectInfo o) =>
        o.StartX.HasValue && o.StartY.HasValue && o.StartZ.HasValue &&
        o.EndX.HasValue && o.EndY.HasValue && o.EndZ.HasValue;
}

/// <summary><c>tekla_check_member_ends</c>: load both families, then <see cref="MemberEndAnalyzer"/>.</summary>
public static class MemberEndChecker
{
    public static MemberEndCheckResult Run(ITeklaModelService model, MemberEndCheckRequest request)
    {
        request ??= new MemberEndCheckRequest();
        var watch = Stopwatch.StartNew();
        var members = request.Members ?? new PartFilter();
        var supports = request.Supports ?? new PartFilter();
        if (members.IsEmpty || supports.IsEmpty)
        {
            return new MemberEndCheckResult
            {
                Members = members.ToString(),
                Supports = supports.ToString(),
                Message = "Both the member filter and the support filter are required (name, class, profile, GUIDs or selection) — " +
                          "without one the check would read the whole model.",
            };
        }

        var skipped = new List<string>();
        var memberParts = CheckPartLoader.Load(model, members, request.MaxParts, skipped, out var membersCut);
        var supportParts = CheckPartLoader.Load(model, supports, request.MaxParts, skipped, out var supportsCut);
        // A part in both families is a member; it cannot support itself.
        var memberGuids = new HashSet<string>(memberParts.Select(p => p.Guid), StringComparer.OrdinalIgnoreCase);
        supportParts = supportParts.Where(p => !memberGuids.Contains(p.Guid)).ToList();

        var result = MemberEndAnalyzer.Analyze(memberParts, supportParts, new MemberEndOptions
        {
            ToleranceMm = request.ToleranceMm,
            SearchDistanceMm = request.SearchDistanceMm,
            PlumbToleranceMm = request.PlumbToleranceMm,
            CheckCrossings = request.CheckCrossings,
            LevelCheck = request.LevelCheck,
            IncludeOkEnds = request.IncludeOkEnds,
        });
        result.Backend = CheckPartLoader.BackendOf(model);
        result.Members = members.ToString();
        result.Supports = supports.ToString();
        result.Skipped.InsertRange(0, skipped);
        result.Truncated = membersCut || supportsCut;
        if (memberParts.Count == 0)
            result.Message = Aggregation.Append(result.Message, "No member matched " + members + ".");
        if (supportParts.Count == 0)
            result.Message = Aggregation.Append(result.Message, "No support matched " + supports + ".");
        if (result.Truncated)
            result.Message = Aggregation.Append(result.Message,
                $"Only the first {request.MaxParts} parts of a family were read (maxParts): the check is NOT complete.");
        result.Message = Aggregation.Append(result.Message,
            "Geometry from the part solids (cuts and fittings included); values in mm. A gap is the smallest distance from the " +
            "end face to the support; void = part of the end face whose projection misses the support face it bears on.");
        result.Seconds = Math.Round(watch.Elapsed.TotalSeconds, 1);
        return result;
    }
}

/// <summary><c>tekla_check_clashes</c>: A against B (or A among itself), boxes first, then <see cref="ClashMath"/>.</summary>
public static class ClashChecker
{
    public static ClashCheckResult Run(ITeklaModelService model, ClashCheckRequest request)
    {
        request ??= new ClashCheckRequest();
        var watch = Stopwatch.StartNew();
        var result = new ClashCheckResult { Backend = CheckPartLoader.BackendOf(model) };
        var a = request.A ?? new PartFilter();
        var bFilter = request.B != null && !request.B.IsEmpty ? request.B : null;
        if (a.IsEmpty)
        {
            result.Message = "Filter A is required (name, class, profile, GUIDs or selection) — without one the check would read the whole model.";
            return result;
        }

        var partsA = CheckPartLoader.Load(model, a, request.MaxParts, result.Skipped, out var cutA);
        var cutB = false;
        var partsB = bFilter == null ? partsA : CheckPartLoader.Load(model, bFilter, request.MaxParts, result.Skipped, out cutB);
        result.Truncated = cutA || cutB;
        result.PartsA = partsA.Count;
        result.PartsB = bFilter == null ? partsA.Count : partsB.Count;

        var tol = Math.Max(0.01, request.ToleranceMm);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var clashes = new List<ClashInfo>();
        for (var i = 0; i < partsA.Count; i++)
        {
            var pa = partsA[i];
            var candidates = bFilter == null ? partsA.Skip(i + 1) : partsB;
            foreach (var pb in candidates)
            {
                if (pa.Guid.Equals(pb.Guid, StringComparison.OrdinalIgnoreCase)) continue;
                var key = string.CompareOrdinal(pa.Guid, pb.Guid) < 0 ? pa.Guid + "|" + pb.Guid : pb.Guid + "|" + pa.Guid;
                if (!seen.Add(key)) continue;
                if (!pa.Shape.BoxOverlaps(pb.Shape, tol * 0.5)) continue;
                result.PairsTested++;
                var m = ClashMath.Measure(pa.Shape, pb.Shape, tol);
                if (!m.Clash) continue;
                clashes.Add(new ClashInfo
                {
                    GuidA = pa.Guid, NameA = pa.Name, ProfileA = pa.Profile,
                    GuidB = pb.Guid, NameB = pb.Name, ProfileB = pb.Profile,
                    DepthMm = m.DepthMm,
                    VolumeCm3 = Math.Round(m.VolumeMm3 / 1000.0, 1),
                    Location = m.Location,
                });
            }
        }

        result.ClashCount = clashes.Count;
        result.Clashes = clashes.OrderByDescending(c => c.DepthMm).ThenByDescending(c => c.VolumeCm3)
            .Take(Math.Max(1, request.MaxResults)).ToList();
        if (clashes.Count > result.Clashes.Count)
            result.Message = Aggregation.Append(result.Message,
                $"{clashes.Count} clashes, the {result.Clashes.Count} deepest listed (maxResults).");
        if (result.Truncated)
            result.Message = Aggregation.Append(result.Message,
                $"Only the first {request.MaxParts} parts of a filter were read (maxParts): the check is NOT complete.");
        result.Message = Aggregation.Append(result.Message,
            "Solid overlap estimated by sampling (vertices + a grid over the shared box); faces that only touch are not clashes. " +
            "Depth and volume are estimates, in mm and cm³.");
        result.Seconds = Math.Round(watch.Elapsed.TotalSeconds, 1);
        return result;
    }
}
