using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using TeklaMcp.Core.Geometry;
using TeklaMcp.Core.Models;

namespace TeklaMcp.Core.Checks;

/// <summary>A part as the checks see it: identity, reference line and prepared solid.</summary>
public sealed class CheckPart
{
    public string Guid { get; set; } = "";
    public string Name { get; set; } = "";
    public string Profile { get; set; } = "";
    public string Type { get; set; } = "";
    public string? AssemblyPos { get; set; }
    public Point3D? Start { get; set; }
    public Point3D? End { get; set; }
    public SolidShape Shape { get; set; } = null!;
}

public sealed class MemberEndOptions
{
    public double ToleranceMm { get; set; } = 1.0;
    public double SearchDistanceMm { get; set; } = 300.0;
    public double PlumbToleranceMm { get; set; } = 2.0;
    public bool CheckCrossings { get; set; } = true;
    public bool IncludeOkEnds { get; set; }

    /// <summary>Sample grid per end face for the void share.</summary>
    public int FaceSamples { get; set; } = 24;
}

/// <summary>
/// The "contrôle d'épure" on solids, Tekla-free. For each END of each member (a part with a
/// reference line):
/// <list type="bullet">
/// <item>end faces = faces of the member solid in that half whose outward normal points along the
/// member (n·d &gt; 0.5); the largest is the bearing (about) face;</item>
/// <item>support = the support solid nearest to the about-face centre (within SearchDistance);</item>
/// <item>gap / overlap = smallest signed distance from the end-face vertices to the support solid;</item>
/// <item>bearing face = the support face facing the about face (normals opposed) nearest to it;
/// out of plumb = spread of the about-face vertices across that plane, plus the angle;</item>
/// <item>void = share of the about face whose projection on the bearing face (and faces coplanar
/// with it) lands outside it, and the largest overhang in mm;</item>
/// <item>crossings = member solid overlapping a support or another member beyond contact.</item>
/// </list>
/// </summary>
public static class MemberEndAnalyzer
{
    private static readonly string[] SeverityOrder = { "high", "medium", "low" };

    public static string Severity(double valueMm) => valueMm >= 20 ? "high" : valueMm >= 5 ? "medium" : "low";

    private static string F(double v) => v.ToString("0.#", CultureInfo.InvariantCulture);

    public static MemberEndCheckResult Analyze(
        IReadOnlyList<CheckPart> members, IReadOnlyList<CheckPart> supports, MemberEndOptions options)
    {
        options ??= new MemberEndOptions();
        var result = new MemberEndCheckResult
        {
            MembersFound = members.Count,
            SupportsFound = supports.Count,
            Ends = options.IncludeOkEnds ? new List<MemberEndReport>() : null,
        };
        var tol = Math.Max(0.01, options.ToleranceMm);

        // Pairs (member guid, support guid) whose overlap the end check already reported.
        var reportedOverlap = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var member in members)
        {
            if (member.Start == null || member.End == null)
            {
                result.Skipped.Add(member.Guid + " (" + member.Name + "): no reference line (" + member.Type + "), ends not checked.");
                continue;
            }
            var s = SolidVec.From(member.Start);
            var e = SolidVec.From(member.End);
            if ((e - s).Length < 1e-6)
            {
                result.Skipped.Add(member.Guid + " (" + member.Name + "): zero-length reference line.");
                continue;
            }
            result.MembersChecked++;
            var mid = (s + e) * 0.5;
            var axis = (e - s).Normalized();

            foreach (var (label, dir) in new[] { ("start", axis * -1), ("end", axis) })
            {
                result.EndsChecked++;
                var defects = CheckEnd(member, label, dir, mid, supports, options, tol, out var report, out var support);
                if (support != null)
                {
                    if (defects.Any(d => d.Kind == "overlap")) reportedOverlap.Add(member.Guid + "|" + support.Guid);
                }
                if (defects.Count == 0) result.EndsOk++;
                report.Ok = defects.Count == 0;
                result.Defects.AddRange(defects);
                result.Ends?.Add(report);
            }
        }

        if (options.CheckCrossings)
            AddCrossings(members, supports, tol, reportedOverlap, result);

        result.Defects = result.Defects
            .OrderBy(d => Array.IndexOf(SeverityOrder, d.Severity))
            .ThenByDescending(d => d.ValueMm ?? 0)
            .ThenBy(d => d.MemberName, StringComparer.OrdinalIgnoreCase)
            .ToList();
        return result;
    }

    private static MemberEndDefect Defect(CheckPart member, string? end, string kind, double? value, Point3D? where) =>
        new MemberEndDefect
        {
            Kind = kind,
            ValueMm = value.HasValue ? Math.Round(value.Value, 1) : (double?)null,
            Severity = Severity(value ?? 0),
            MemberGuid = member.Guid,
            MemberName = member.Name,
            MemberProfile = member.Profile,
            MemberAssemblyPos = member.AssemblyPos,
            End = end,
            Location = where,
        };

    private static List<MemberEndDefect> CheckEnd(
        CheckPart member, string label, SolidVec dir, SolidVec mid, IReadOnlyList<CheckPart> supports,
        MemberEndOptions options, double tol, out MemberEndReport report, out CheckPart? chosen)
    {
        var defects = new List<MemberEndDefect>();
        chosen = null;
        var endPoint = SolidVec.From(label == "start" ? member.Start! : member.End!);
        report = new MemberEndReport
        {
            MemberGuid = member.Guid,
            MemberName = member.Name,
            End = label,
            Location = SolidMath.Round(endPoint.ToPoint(), 0),
        };

        var endFaces = member.Shape.Faces
            .Where(f => f.Normal.Dot(dir) > 0.5 && (f.Centroid - mid).Dot(dir) > 0)
            .ToList();
        if (endFaces.Count == 0)
        {
            var d = Defect(member, label, "no_end_face", null, report.Location);
            d.Severity = "low";
            d.Text = $"{member.Name} {label}: no end face found on the solid (curved or unusual end) — not checked.";
            defects.Add(d);
            return defects;
        }
        var about = endFaces.OrderByDescending(f => f.Area).First();
        var centre = about.Centroid;
        var where = SolidMath.Round(centre.ToPoint(), 0);
        report.Location = where;
        var endVertices = endFaces.SelectMany(f => f.Outer).ToList();

        // Nearest support to the about face.
        double best = double.MaxValue;
        foreach (var support in supports)
        {
            if (support.Guid.Equals(member.Guid, StringComparison.OrdinalIgnoreCase)) continue;
            if (support.Shape.BoxDistance(centre) > Math.Max(best, options.SearchDistanceMm)) continue;
            var dist = Math.Max(0, support.Shape.SignedDistance(centre));
            if (dist < best) { best = dist; chosen = support; }
        }
        if (chosen == null || best > options.SearchDistanceMm)
        {
            var nearest = supports.Where(x => !x.Guid.Equals(member.Guid, StringComparison.OrdinalIgnoreCase))
                .Select(x => (Part: x, Dist: x.Shape.BoxDistance(centre)))
                .OrderBy(x => x.Dist).FirstOrDefault();
            var d = Defect(member, label, "no_support", nearest.Part != null ? nearest.Dist : (double?)null, where);
            d.Severity = "medium";
            d.OtherGuid = nearest.Part?.Guid;
            d.OtherName = nearest.Part?.Name;
            d.Text = nearest.Part != null
                ? $"{member.Name} {label}: no support within {F(options.SearchDistanceMm)} mm (nearest {nearest.Part.Name} at ≈{F(nearest.Dist)} mm)."
                : $"{member.Name} {label}: no support found.";
            defects.Add(d);
            chosen = null;
            return defects;
        }
        report.SupportGuid = chosen.Guid;
        report.SupportName = chosen.Name;
        var sup = chosen.Shape;

        // Gap / overlap: the end-face vertex nearest to (or deepest in) the support.
        var minD = endVertices.Min(v => sup.SignedDistance(v));
        report.ClearanceMm = Math.Round(minD, 1);
        if (minD > tol)
        {
            var d = Defect(member, label, "gap", minD, where);
            d.OtherGuid = chosen.Guid; d.OtherName = chosen.Name;
            d.Text = $"{member.Name} {label}: gap of {F(minD)} mm to {chosen.Name}.";
            defects.Add(d);
        }
        else if (minD < -tol)
        {
            var d = Defect(member, label, "overlap", -minD, where);
            d.OtherGuid = chosen.Guid; d.OtherName = chosen.Name;
            d.Text = $"{member.Name} {label}: runs {F(-minD)} mm into {chosen.Name}.";
            defects.Add(d);
        }

        // Bearing face: a support face looking back at the about face, the nearest one.
        var bearing = sup.Faces
            .Where(f => f.Normal.Dot(about.Normal) < -0.5)
            .OrderBy(f => f.Distance(centre))
            .FirstOrDefault();
        if (bearing == null) return defects;

        // Out of plumb: spread of the about face across the bearing plane.
        var heights = about.Outer.Select(v => bearing.PlaneDistance(v)).ToList();
        var spread = heights.Max() - heights.Min();
        var cos = Math.Max(-1, Math.Min(1, -bearing.Normal.Dot(about.Normal)));
        var angle = Math.Acos(cos) * 180 / Math.PI;
        report.OutOfPlumbMm = Math.Round(spread, 1);
        report.AngleDegrees = Math.Round(angle, 1);
        if (spread > Math.Max(tol, options.PlumbToleranceMm))
        {
            var d = Defect(member, label, "not_plumb", spread, where);
            d.Degrees = Math.Round(angle, 1);
            d.OtherGuid = chosen.Guid; d.OtherName = chosen.Name;
            d.Text = $"{member.Name} {label}: end face out of plumb by {F(spread)} mm ({F(angle)}°) against {chosen.Name}.";
            defects.Add(d);
        }

        // Void: project the about face on the bearing plane; the part landing off the bearing
        // face (and faces coplanar with it) bears on nothing.
        var coplanar = sup.Faces
            .Where(f => f.Normal.Dot(bearing.Normal) > 0.9998 && Math.Abs(bearing.PlaneDistance(f.Origin)) < 1.0)
            .ToList();
        SolidVec Project(SolidVec p) => p - bearing.Normal * bearing.PlaneDistance(p);
        double Off(SolidVec p)
        {
            var q = Project(p);
            return coplanar.Min(f => f.InPlaneDistance(q));
        }
        var samples = about.Sample(Math.Max(4, options.FaceSamples));
        if (samples.Count == 0) samples = about.Outer.ToList();
        var outside = samples.Count(p => Off(p) > 0);
        var percent = 100.0 * outside / samples.Count;
        var overhang = about.Outer.Select(Off).Concat(samples.Select(Off)).Max();
        report.OverhangMm = Math.Round(overhang, 1);
        report.VoidPercent = Math.Round(percent, 1);
        if (overhang > tol && percent > 0)
        {
            var d = Defect(member, label, "void", overhang, where);
            d.Percent = Math.Round(percent, 1);
            d.OtherGuid = chosen.Guid; d.OtherName = chosen.Name;
            d.Text = $"{member.Name} {label}: {F(overhang)} mm of the end ({F(percent)} % of its face) bears on nothing beyond {chosen.Name}.";
            defects.Add(d);
        }
        return defects;
    }

    private static void AddCrossings(
        IReadOnlyList<CheckPart> members, IReadOnlyList<CheckPart> supports, double tol,
        HashSet<string> reportedOverlap, MemberEndCheckResult result)
    {
        var memberGuids = new HashSet<string>(members.Select(m => m.Guid), StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < members.Count; i++)
        {
            var m = members[i];
            var others = supports.Where(x => !memberGuids.Contains(x.Guid))
                .Concat(members.Skip(i + 1)); // member pairs once
            foreach (var o in others)
            {
                if (o.Guid.Equals(m.Guid, StringComparison.OrdinalIgnoreCase)) continue;
                if (!m.Shape.BoxOverlaps(o.Shape, tol * 0.5)) continue;
                if (reportedOverlap.Contains(m.Guid + "|" + o.Guid) || reportedOverlap.Contains(o.Guid + "|" + m.Guid)) continue;
                var clash = ClashMath.Measure(m.Shape, o.Shape, tol);
                if (!clash.Clash) continue;
                var d = Defect(m, null, "crosses", clash.DepthMm, clash.Location);
                d.VolumeCm3 = Math.Round(clash.VolumeMm3 / 1000.0, 1);
                d.OtherGuid = o.Guid;
                d.OtherName = o.Name;
                d.Text = $"{m.Name} passes through {o.Name}: about {F(clash.DepthMm)} mm deep, ≈{F(d.VolumeCm3.Value)} cm³.";
                result.Defects.Add(d);
            }
        }
    }
}
