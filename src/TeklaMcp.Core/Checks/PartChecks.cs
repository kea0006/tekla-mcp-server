using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using TeklaMcp.Core.Geometry;
using TeklaMcp.Core.Models;

namespace TeklaMcp.Core.Checks;

/// <summary>
/// Reads the parts of a <see cref="CheckPartFilter"/> with their solids through the ordinary backend
/// primitives (<see cref="ITeklaModelService.FindObjects"/> + <see cref="ITeklaModelService.GetPartSolids"/>),
/// so the checks are identical on the mock and on live Tekla. Read-only.
/// </summary>
public static class CheckPartLoader
{
    private const int SolidBatch = 50;

    public static List<CheckPart> Load(
        ITeklaModelService model, CheckPartFilter filter, int maxParts, List<string> skipped, out bool truncated)
    {
        truncated = false;
        maxParts = Math.Max(1, Math.Min(maxParts, 2000));
        // Several comma-separated names: one backend read per name (each pre-filtered by its
        // longest literal piece), then exact/wildcard matching here.
        var names = CheckPartFilter.SplitNames(filter.Name);
        var fragments = names.Count == 0 ? new List<string?> { null } : names.Select(CheckPartFilter.NameFragment).ToList();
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
            .Where(o => CheckPartFilter.NameMatches(filter.Name, o.Name))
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
        var members = request.Members ?? new CheckPartFilter();
        var supports = request.Supports ?? new CheckPartFilter();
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
