using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using TeklaMcp.Core.Models;
using TeklaMcp.Core.Structure;

namespace TeklaMcp.Core.Joints;

/// <summary>
/// Turns a joint read from the model (<see cref="JointSource"/>) into a description with the measures a checker
/// needs: plate sizes, bolt pitches, edge distances in each plate, welds. Geometry only, shared by both backends.
/// Edge distances are measured in the plates of the joint; in a rolled profile they are not (no outline is read).
/// </summary>
public static class JointReader
{
    private static string Mm(double v) => Math.Round(v, 1).ToString("0.#", CultureInfo.InvariantCulture);

    public static JointReading Describe(JointSource source)
    {
        if (source == null) throw new ArgumentNullException(nameof(source));
        var r = new JointReading
        {
            A = new JointReadMember { Guid = source.A.Guid, Name = source.A.Name, Profile = source.A.Profile, FlangeWidthMm = source.A.FlangeWidthMm > 0 ? source.A.FlangeWidthMm : (double?)null },
            B = new JointReadMember { Guid = source.B.Guid, Name = source.B.Name, Profile = source.B.Profile, FlangeWidthMm = source.B.FlangeWidthMm > 0 ? source.B.FlangeWidthMm : (double?)null },
            EndCuts = source.Joint.Fits.Count,
        };
        r.Warnings.AddRange(source.Warnings);
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [source.A.Guid] = source.A.Name, [source.B.Guid] = source.B.Name };
        var frames = new Dictionary<string, (Frame2 Frame, List<P2> Outline)>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in source.Joint.Plates)
        {
            names[p.Key] = p.Name;
            var plate = new JointReadPlate
            {
                Guid = p.Key, Name = p.Name, Material = p.Material, Class = p.Class, ThicknessMm = p.ThicknessMm,
                OutlinePoints = p.Contour.Count, WeightKg = p.WeightKg,
            };
            var frame = PlaneOf(p.Contour);
            if (frame != null)
            {
                var outline = p.Contour.Select(frame.To).ToList();
                frames[p.Key] = (frame, outline);
                var (min, max) = PlateMath.Bounds(outline);
                double a = max.X - min.X, b = max.Y - min.Y;
                plate.LengthMm = Math.Round(Math.Max(a, b), 1);
                plate.WidthMm = Math.Round(Math.Min(a, b), 1);
            }
            else r.Warnings.Add("Contour du plat " + p.Name + " illisible : dimensions et pinces non mesurées.");
            if (GradeAbove(p.Material, 275)) r.Findings.Add("Plat " + p.Name + " : nuance " + p.Material + " au-dessus de S275 (règle TDA).");
            if (plate.LengthMm > 4000 + 0.05 || plate.WidthMm > 2000 + 0.05)
                r.Findings.Add("Plat " + p.Name + " : " + Mm(plate.LengthMm) + " x " + Mm(plate.WidthMm) + " mm dépasse le format de tôle 2000 x 4000 (règle TDA).");
            r.Plates.Add(plate);
        }
        string Name(string guid) => names.TryGetValue(guid, out var n) ? n : "";

        var index = 0;
        foreach (var g in source.Joint.Bolts)
        {
            index++;
            var hole = g.BoltSize + g.Tolerance;
            var bg = new JointReadBoltGroup
            {
                Index = index, BoltSize = g.BoltSize, BoltStandard = g.BoltStandard, Count = g.Positions.Count, HoleMm = hole, HolesOnly = g.HolesOnly,
                WasherHead = g.Washer1, WashersNut = (g.Washer2 ? 1 : 0) + (g.Washer3 ? 1 : 0), Nuts = (g.Nut1 ? 1 : 0) + (g.Nut2 ? 1 : 0),
                PitchLimitMm = Math.Round(2.2 * hole, 1), EdgeLimitMm = Math.Round(1.2 * hole, 1), Positions = g.Positions.ToList(),
            };
            var guids = new[] { g.PartToBoltToGuid, g.PartToBeBoltedGuid }.Concat(g.OtherPartGuids).Where(x => !string.IsNullOrEmpty(x)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            foreach (var guid in guids) bg.Parts.Add(new JointReadMember { Guid = guid, Name = Name(guid) });
            var label = "Groupe " + index + " (" + g.Positions.Count + " M" + Mm(g.BoltSize) + ")";
            if (g.Positions.Count > 1)
            {
                var min = double.MaxValue;
                for (var i = 0; i < g.Positions.Count; i++)
                    for (var j = i + 1; j < g.Positions.Count; j++)
                        min = Math.Min(min, Vec.Distance(g.Positions[i], g.Positions[j]));
                bg.MinPitchMm = Math.Round(min, 1);
                if (min < 2.2 * hole - 0.05) r.Findings.Add(label + " : entraxe " + Mm(min) + " mm sous 2,2 d0 = " + Mm(2.2 * hole) + " mm.");
            }
            foreach (var guid in guids)
            {
                if (!frames.TryGetValue(guid, out var f)) continue;
                var pts = g.Positions.Select(f.Frame.To).ToList();
                if (pts.Count == 0) continue;
                var edge = new JointReadEdge
                {
                    PlateGuid = guid, PlateName = Name(guid),
                    MinEdgeMm = Math.Round(pts.Min(p => PlateMath.EdgeDistance(p, f.Outline)), 1),
                    AllInside = pts.All(p => PlateMath.Inside(p, f.Outline)),
                };
                bg.Edges.Add(edge);
                if (!edge.AllInside) r.Findings.Add(label + " : un boulon est hors du contour du plat " + edge.PlateName + ".");
                else if (edge.MinEdgeMm < 1.2 * hole - 0.05)
                    r.Findings.Add(label + " : pince " + Mm(edge.MinEdgeMm) + " mm dans " + edge.PlateName + " sous 1,2 d0 = " + Mm(1.2 * hole) + " mm.");
            }
            if (!g.HolesOnly && (bg.WasherHead || bg.WashersNut != 1))
                r.Findings.Add(label + " : rondelles " + (bg.WasherHead ? "1" : "0") + " côté tête et " + bg.WashersNut + " côté écrou (règle TDA : une seule, côté écrou).");
            if (!g.HolesOnly && BoltClassAbove88(g.BoltStandard))
                r.Findings.Add(label + " : boulons " + g.BoltStandard + " au-dessus de la classe 8.8 (règle TDA).");
            r.BoltGroups.Add(bg);
        }
        foreach (var w in source.Joint.Welds)
            r.Welds.Add(new JointReadWeld
            {
                Main = w.Main, MainName = Name(w.Main), Secondary = w.Secondary, SecondaryName = Name(w.Secondary),
                SizeAbove = w.SizeAbove, SizeBelow = w.SizeBelow, Around = w.Around,
            });

        EndPlateWidths(source, r);
        r.Summary.Add(source.A.Name + " (" + source.A.Profile + ") / " + source.B.Name + " (" + source.B.Profile + ") : " + r.Plates.Count + " plat(s), " +
                      r.BoltGroups.Sum(b => b.Count) + " boulon(s) en " + r.BoltGroups.Count + " groupe(s), " + r.Welds.Count + " soudure(s), " + r.EndCuts + " recoupe(s).");
        foreach (var p in r.Plates)
            r.Summary.Add("Plat " + p.Name + " : " + Mm(p.LengthMm) + " x " + Mm(p.WidthMm) + " x " + Mm(p.ThicknessMm) + " " + p.Material + ", " + Mm(p.WeightKg) + " kg.");
        foreach (var b in r.BoltGroups)
            r.Summary.Add("Groupe " + b.Index + " : " + b.Count + " M" + Mm(b.BoltSize) + " " + b.BoltStandard + ", trou " + Mm(b.HoleMm) +
                          (b.MinPitchMm.HasValue ? ", entraxe mini " + Mm(b.MinPitchMm.Value) : "") +
                          string.Concat(b.Edges.Select(e => ", pince mini " + Mm(e.MinEdgeMm) + " dans " + e.PlateName)) + ".");
        foreach (var w in r.Welds)
            r.Summary.Add("Soudure " + w.MainName + " / " + w.SecondaryName + " : a = " + Mm(w.SizeAbove) + (w.SizeBelow > 0 ? " et " + Mm(w.SizeBelow) : "") + (w.Around ? ", périphérique." : "."));
        return r;
    }

    /// <summary>
    /// TDA rule: an end plate is as wide as the flange of its member. An end plate here is a plate welded to A or B
    /// and standing square to that member's axis (within 20°); a gusset, lying along the member, is not concerned.
    /// Silent when the flange width was not read.
    /// </summary>
    private static void EndPlateWidths(JointSource source, JointReading r)
    {
        foreach (var member in new[] { source.A, source.B })
        {
            if (member.FlangeWidthMm <= 0) continue;
            var axis = Vec.Unit(Vec.Sub(member.End, member.Start));
            if (axis == null) continue;
            foreach (var p in source.Joint.Plates)
            {
                if (!source.Joint.Welds.Any(w => (Same(w.Main, member.Guid) && Same(w.Secondary, p.Key)) || (Same(w.Main, p.Key) && Same(w.Secondary, member.Guid)))) continue;
                var read = r.Plates.FirstOrDefault(x => Same(x.Guid, p.Key));
                var normal = Newell(p.Contour);
                if (read == null || normal == null || Math.Abs(Vec.Dot(normal, axis)) < 0.94) continue;
                if (Math.Abs(read.WidthMm - member.FlangeWidthMm) <= 1 || Math.Abs(read.LengthMm - member.FlangeWidthMm) <= 1) continue;
                r.Findings.Add("Platine " + p.Name + " : " + Mm(read.LengthMm) + " x " + Mm(read.WidthMm) + " mm, aucune dimension égale à l'aile de " + member.Name +
                               " (" + member.Profile + ", b = " + Mm(member.FlangeWidthMm) + " mm) (règle TDA : platine à la largeur d'aile).");
            }
        }
    }

    private static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static Point3D? Newell(IReadOnlyList<Point3D> pts)
    {
        double x = 0, y = 0, z = 0;
        for (var i = 0; i < pts.Count; i++)
        {
            Point3D a = pts[i], b = pts[(i + 1) % pts.Count];
            x += (a.Y - b.Y) * (a.Z + b.Z); y += (a.Z - b.Z) * (a.X + b.X); z += (a.X - b.X) * (a.Y + b.Y);
        }
        return Vec.Unit(new Point3D(x, y, z));
    }

    /// <summary>True when a steel grade name carries a yield above the limit: "S355J2" against 275.</summary>
    public static bool GradeAbove(string? material, int limit)
    {
        var m = System.Text.RegularExpressions.Regex.Match(material ?? "", @"^\s*S\s*(\d{3})", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return m.Success && int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) > limit;
    }

    /// <summary>True when a bolt standard name carries a class above 8.8 ("10.9", "12.9"); false when it names none.</summary>
    public static bool BoltClassAbove88(string? standard)
    {
        var m = System.Text.RegularExpressions.Regex.Match(standard ?? "", @"(?<!\d)(\d{1,2})[.,](\d)(?!\d)");
        return m.Success && int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) > 8;
    }

    /// <summary>Plane of an outline: x along its longest edge, normal by Newell's sum. Null for a degenerate outline.</summary>
    private static Frame2? PlaneOf(IReadOnlyList<Point3D> c)
    {
        if (c == null || c.Count < 3) return null;
        double nx = 0, ny = 0, nz = 0, best = 0;
        var x = new Point3D();
        for (var i = 0; i < c.Count; i++)
        {
            Point3D p = c[i], q = c[(i + 1) % c.Count];
            nx += (p.Y - q.Y) * (p.Z + q.Z);
            ny += (p.Z - q.Z) * (p.X + q.X);
            nz += (p.X - q.X) * (p.Y + q.Y);
            var d = Vec.Distance(p, q);
            if (d > best) { best = d; x = Vec.Sub(q, p); }
        }
        var n = new Point3D(nx, ny, nz);
        if (Vec.Unit(n) == null || best < 1e-6) return null;
        try { return Frame2.Create(c[0], x, n); } catch (ArgumentException) { return null; }
    }
}
