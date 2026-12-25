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

    /// <summary>above (default) | both | off — see <see cref="MemberEndCheckRequest.LevelCheck"/>.</summary>
    public string LevelCheck { get; set; } = "above";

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
/// <item>bearing face = the support face facing the about face (normals opposed) nearest to it;
/// out of plumb = spread of the about-face vertices across that plane, plus the angle;</item>
/// <item>envelope = the support's profile bounding rectangle swept along its reference line (axis,
/// bearing normal, third axis). An H/U section is open between its flanges: the envelope, not the
/// steel, is what the end meets;</item>
/// <item>gap = smallest distance from the end-face vertices to the envelope; overlap = deepest
/// end-face vertex inside the support STEEL;</item>
/// <item>open_flank (info) = the end touches the envelope but no steel: plan a web connection;</item>
/// <item>void = share of the about face whose projection on the bearing plane lands outside the
/// envelope, and the largest overhang in mm;</item>
/// <item>level = member top against support top, square to the support top, when the end meets
/// a support side;</item>
/// <item>crossings = member solid overlapping a support or another member beyond contact.</item>
/// </list>
/// </summary>
public static class MemberEndAnalyzer
{
    private static readonly string[] SeverityOrder = { "high", "medium", "low", "info" };

    public static string Severity(double valueMm) => valueMm >= 20 ? "high" : valueMm >= 5 ? "medium" : "low";

    private static string F(double v) => v.ToString("0.#", CultureInfo.InvariantCulture);

    private static readonly string[] FixOrder = { "overlap", "gap", "void", "not_plumb" };

    /// <summary>
    /// Keeps the defects at or above <paramref name="minSeverity"/> (high | medium | low | info) and gathers them
    /// per end in <see cref="MemberEndCheckResult.ToFix"/>: an end has several defects (too long AND not parallel),
    /// but it is cut once, so one row and one proposed cut — the one for an overlap first, then a gap, a void,
    /// a face that is not parallel. Crossings carry no end and stay in Defects only.
    /// </summary>
    public static void Summarize(MemberEndCheckResult result, string? minSeverity)
    {
        var limit = Array.IndexOf(SeverityOrder, (minSeverity ?? "").Trim().ToLowerInvariant());
        if (limit < 0) limit = SeverityOrder.Length - 1;
        var kept = result.Defects.Where(d => { var i = Array.IndexOf(SeverityOrder, d.Severity); return i >= 0 && i <= limit; }).ToList();
        result.DefectsBelowSeverity = result.Defects.Count - kept.Count;
        result.Defects = kept;
        result.ToFix = kept
            .Where(d => d.End == "start" || d.End == "end")
            .GroupBy(d => d.MemberGuid + "|" + d.End)
            .Select(g =>
            {
                var first = g.First();
                var withFix = g.Where(d => d.Fix != null).OrderBy(d => Array.IndexOf(FixOrder, d.Kind)).FirstOrDefault();
                var support = withFix ?? g.FirstOrDefault(d => !string.IsNullOrEmpty(d.OtherGuid)) ?? first;
                return new MemberEndAction
                {
                    MemberGuid = first.MemberGuid, MemberName = first.MemberName, AssemblyPos = first.MemberAssemblyPos, End = first.End!,
                    SupportGuid = support.OtherGuid, SupportName = support.OtherName,
                    Severity = g.Select(d => d.Severity).OrderBy(s => Array.IndexOf(SeverityOrder, s)).First(),
                    Findings = g.Select(d => d.Text).ToList(),
                    Fix = withFix?.Fix,
                };
            })
            .OrderBy(a => Array.IndexOf(SeverityOrder, a.Severity)).ToList();
    }

    /// <summary>
    /// The cut that would cure a defect of an end against its support: a square cut for an end too long,
    /// too short or partly beyond the support (TDA: square ends first), a cut along the support face for an end
    /// that is not parallel to it (one angle, in one plane). Nothing for a level, an open flank, a crossing or a
    /// missing support: those need a decision, not a cut.
    /// </summary>
    public static MemberEndFix? ProposeFix(MemberEndDefect d)
    {
        if (d == null || string.IsNullOrEmpty(d.MemberGuid) || string.IsNullOrEmpty(d.OtherGuid) || (d.End != "start" && d.End != "end")) return null;
        string mode, why;
        switch (d.Kind)
        {
            case "gap": mode = "square"; why = "about trop court de " + F(d.ValueMm ?? 0) + " mm : recoupe d'équerre amenée au contact"; break;
            case "overlap": mode = "square"; why = "about entrant de " + F(d.ValueMm ?? 0) + " mm dans l'appui : recoupe d'équerre au contact"; break;
            case "void": mode = "square"; why = "about dépassant l'appui de " + F(d.ValueMm ?? 0) + " mm : recoupe d'équerre au contact, à vérifier sur l'aperçu"; break;
            case "not_plumb": mode = "parallel"; why = "about non parallèle à l'appui (" + F(d.Degrees ?? 0) + "°) : recoupe suivant la face d'appui, un seul angle"; break;
            default: return null;
        }
        return new MemberEndFix
        {
            PartGuid = d.MemberGuid, AgainstGuid = d.OtherGuid!, End = d.End!, Mode = mode, GapMm = 0,
            Text = "Proposition : tekla_fit_to_part partGuid=" + d.MemberGuid + " againstGuid=" + d.OtherGuid + " end=" + d.End + " mode=" + mode + " gapMm=0 (aperçu d'abord) — " + why + ".",
        };
    }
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
                // An info remark (open flank) is not a fault: the end is still OK.
                var faults = defects.Count(d => d.Severity != "info");
                if (faults == 0) result.EndsOk++;
                report.Ok = faults == 0;
                result.Defects.AddRange(defects);
                result.Ends?.Add(report);
            }
        }

        if (options.CheckCrossings)
            AddCrossings(members, supports, tol, reportedOverlap, result);

        foreach (var defect in result.Defects) defect.Fix = ProposeFix(defect);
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

        // Bearing face: a support face looking back at the about face, the nearest one.
        var bearing = sup.Faces
            .Where(f => f.Normal.Dot(about.Normal) < -0.5)
            .OrderBy(f => f.Distance(centre))
            .FirstOrDefault();
        var envelope = bearing == null ? null : Envelope.Of(chosen, bearing.Normal);

        // Gap to the envelope (the profile's outline), overlap into the steel.
        var steel = endVertices.Min(v => sup.SignedDistance(v));
        var outline = envelope == null ? steel : endVertices.Min(v => envelope.SignedDistance(v));
        report.ClearanceMm = Math.Round(Math.Min(steel, outline > tol ? outline : steel), 1);
        if (outline > tol)
        {
            var d = Defect(member, label, "gap", outline, where);
            d.OtherGuid = chosen.Guid; d.OtherName = chosen.Name;
            d.Text = $"{member.Name} {label}: gap of {F(outline)} mm to {chosen.Name}.";
            defects.Add(d);
        }
        else if (steel < -tol)
        {
            var d = Defect(member, label, "overlap", -steel, where);
            d.OtherGuid = chosen.Guid; d.OtherName = chosen.Name;
            d.Text = $"{member.Name} {label}: runs {F(-steel)} mm into {chosen.Name}.";
            defects.Add(d);
        }
        else if (steel > tol)
        {
            // At the outline, but the nearest steel is further: the open flank of an H/U section.
            report.OpenFlank = true;
            var d = Defect(member, label, "open_flank", steel, where);
            d.Severity = "info";
            d.OtherGuid = chosen.Guid; d.OtherName = chosen.Name;
            d.Text = $"{member.Name} {label}: end on the open flank of {chosen.Name} (between the flanges, nearest steel " +
                     $"{F(steel)} mm behind) — plan a connection to the web.";
            defects.Add(d);
        }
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

        // Level: member top against support top, when the end meets a support SIDE.
        var mode = (options.LevelCheck ?? "above").Trim().ToLowerInvariant();
        SolidVec? risesAbove = null;
        if (envelope != null && mode != "off" && envelope.TryTop(out var up, out var supportTop))
        {
            var level = endVertices.Max(v => v.Dot(up)) - supportTop;
            report.LevelMm = Math.Round(level, 1);
            if (level > tol || (mode == "both" && level < -tol))
            {
                var d = Defect(member, label, "level", Math.Abs(level), where);
                d.LevelMm = Math.Round(level, 1);
                d.OtherGuid = chosen.Guid; d.OtherName = chosen.Name;
                d.Text = $"{member.Name} {label}: top is {F(Math.Abs(level))} mm {(level > 0 ? "above" : "below")} the top of " +
                         $"{chosen.Name} (square to the support top).";
                defects.Add(d);
                if (level > tol) risesAbove = up;
            }
        }

        // Void: project the about face on the bearing plane; what lands outside the envelope
        // (or, for a support without a reference line, outside the bearing face and the faces
        // coplanar with it) bears on nothing. What rises above the support top is already the
        // level defect: it is not counted again here (user decision, kea.4).
        Func<SolidVec, double> off;
        if (envelope != null)
        {
            var above = risesAbove;
            off = above is SolidVec u ? p => envelope.OutsideAcross(p, u) : p => envelope.OutsideAcross(p, null);
        }
        else
        {
            var coplanar = sup.Faces
                .Where(f => f.Normal.Dot(bearing.Normal) > 0.9998 && Math.Abs(bearing.PlaneDistance(f.Origin)) < 1.0)
                .ToList();
            off = p =>
            {
                var q = p - bearing.Normal * bearing.PlaneDistance(p);
                return coplanar.Min(f => f.InPlaneDistance(q));
            };
        }
        var samples = about.Sample(Math.Max(4, options.FaceSamples));
        if (samples.Count == 0) samples = about.Outer.ToList();
        var outside = samples.Count(p => off(p) > 0);
        var percent = 100.0 * outside / samples.Count;
        var overhang = about.Outer.Select(off).Concat(samples.Select(off)).Max();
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

    /// <summary>
    /// A support's envelope: the box around its solid in the frame (reference-line axis A, bearing
    /// normal N made square to A, T = A × N) — for a straight member, its profile's bounding
    /// rectangle swept along it. Null without a reference line.
    /// </summary>
    private sealed class Envelope
    {
        private readonly SolidVec _a, _n, _t;
        private readonly (double Min, double Max)[] _ext;

        private Envelope(SolidVec a, SolidVec n, SolidVec t, (double Min, double Max)[] ext)
        {
            _a = a; _n = n; _t = t; _ext = ext;
        }

        public static Envelope? Of(CheckPart support, SolidVec bearingNormal)
        {
            if (support.Start == null || support.End == null) return null;
            var a = (SolidVec.From(support.End) - SolidVec.From(support.Start)).Normalized();
            if (a.Length < 0.5) return null;
            var n = (bearingNormal - a * bearingNormal.Dot(a)).Normalized();
            if (n.Length < 0.5) return null; // bearing on the support's end: no side envelope
            var t = a.Cross(n);
            return new Envelope(a, n, t, support.Shape.Extents(a, n, t));
        }

        private static double Out(double v, (double Min, double Max) r) => Math.Max(0, Math.Max(r.Min - v, v - r.Max));

        /// <summary>Signed distance to the box: negative inside (depth), positive outside.</summary>
        public double SignedDistance(SolidVec p)
        {
            var c = new[] { p.Dot(_a), p.Dot(_n), p.Dot(_t) };
            double sum = 0, depth = double.MaxValue;
            for (var k = 0; k < 3; k++)
            {
                var o = Out(c[k], _ext[k]);
                sum += o * o;
                depth = Math.Min(depth, Math.Min(c[k] - _ext[k].Min, _ext[k].Max - c[k]));
            }
            return sum > 0 ? Math.Sqrt(sum) : -depth;
        }

        /// <summary>
        /// How far p lies outside the envelope ACROSS the bearing plane (along A and T), mm. With
        /// <paramref name="ignoreAbove"/> (the support's up direction), overshoot past the top side
        /// does not count — it is reported as the level defect instead.
        /// </summary>
        public double OutsideAcross(SolidVec p, SolidVec? ignoreAbove)
        {
            var oa = Out(p.Dot(_a), _ext[0]);
            var v = p.Dot(_t);
            var range = _ext[2];
            if (ignoreAbove is SolidVec up)
            {
                if (up.Dot(_t) > 0) range = (range.Min, double.MaxValue);
                else range = (double.MinValue, range.Max);
            }
            var ot = Out(v, range);
            return Math.Sqrt(oa * oa + ot * ot);
        }

        /// <summary>
        /// The support's top: the side axis (±T) pointing most upward, and the envelope's extent
        /// along it. False when the bearing normal itself is the most upward axis (the end sits on
        /// or under the support) or nothing points clearly up.
        /// </summary>
        public bool TryTop(out SolidVec up, out double top)
        {
            var candidates = new[] { _n, _n * -1, _t, _t * -1 };
            up = candidates.OrderByDescending(v => v.Z).First();
            top = 0;
            if (up.Z < 0.3 || Math.Abs(up.Dot(_n)) > 0.5) return false;
            top = up.Dot(_t) > 0 ? _ext[2].Max : -_ext[2].Min;
            return true;
        }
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
