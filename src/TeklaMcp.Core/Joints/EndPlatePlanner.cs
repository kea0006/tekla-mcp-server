using System;
using System.Collections.Generic;
using System.Linq;
using TeklaMcp.Core.Geometry;
using TeklaMcp.Core.Models;
using TeklaMcp.Core.Structure;

namespace TeklaMcp.Core.Joints;

/// <summary>One end of a part entering a joint.</summary>
public sealed class JointEnd
{
    public string Guid = "";
    public string Name = "";
    public Point3D End = new Point3D();
    public Point3D Other = new Point3D();
    /// <summary>Axis at that end, pointing out of the part.</summary>
    public Point3D Out = new Point3D();
    public FaceSolid Solid = new FaceSolid();
}

public sealed class EndPlateOptions
{
    public double Thickness = 20;
    /// <summary>"section" (outline of the profile) or "rect" (rectangle + overhang).</summary>
    public string Shape = "section";
    public double OverhangX, OverhangY;
    public double Bolt = 20;
    public string Standard = BoltGroupSpec.DefaultStandard;
    /// <summary>0 = chosen by the tool.</summary>
    public int Rows, Columns;
    public double PitchY, GaugeX, OffsetX, OffsetY;
    public double Weld;
    public string Material = "S275JR", Name = "PLATINE ABOUT", Class = "4";
}

/// <summary>
/// tekla_end_plate_joint: two parts end to end (straight or curved) through a pair of end plates in the
/// bisecting plane. Each part is cut back by the plate thickness; bolts are laid out in the plate's own frame.
/// </summary>
public static class EndPlatePlanner
{
    public static JointResult Plan(JointEnd a, JointEnd b, EndPlateOptions o)
    {
        var r = new JointResult { Tool = "tekla_end_plate_joint" };
        var cos = -Vec.Dot(a.Out, b.Out);
        if (cos < 0.5)
            throw new ArgumentException("The two parts do not run end to end: their axes make " + Deg(cos) +
                                        "° at these ends (0 = in line, 60 at most).");
        var n = Vec.Unit(Vec.Sub(a.Out, b.Out))!; // bisecting plane, pointing from A to B
        var joint = Meet(a, b, cos);
        double moveA = Vec.Dot(Vec.Sub(joint, a.End), n) / Vec.Dot(a.Out, n), moveB = -Vec.Dot(Vec.Sub(joint, b.End), n) / -Vec.Dot(b.Out, n);
        if (Math.Max(Math.Abs(moveA), Math.Abs(moveB)) > 1000)
            throw new ArgumentException("The ends are too far from their meeting point (" + Math.Round(moveA) + " and " + Math.Round(moveB) + " mm).");
        if (Math.Max(Math.Abs(moveA), Math.Abs(moveB)) > 100)
            r.Warnings.Add("Une extrémité bouge de plus de 100 mm (A " + Math.Round(moveA) + ", B " + Math.Round(moveB) + ").");

        var sectionA = PlateMath.EndSection(a.Solid, a.End, a.Out);
        var sectionB = PlateMath.EndSection(b.Solid, b.End, b.Out);
        var own = PlateMath.SectionFrame(sectionA, a.Out);
        var frame = Frame2.Create(joint, own.X, n);
        List<P2> Project(List<Point3D> loop, Point3D dir) => loop.Select(p =>
            frame.To(Vec.Add(p, Vec.Scale(dir, Vec.Dot(Vec.Sub(joint, p), n) / Vec.Dot(dir, n))))).ToList();
        var pa = Project(sectionA, a.Out);
        var pb = Project(sectionB, b.Out);
        var hull = PlateMath.Hull(pa.Concat(pb));
        var (lo, hi) = PlateMath.Bounds(hull);
        var (la, ha) = PlateMath.Bounds(pa);
        var (lb, hb) = PlateMath.Bounds(pb);
        var step = new[] { la.X - lb.X, la.Y - lb.Y, ha.X - hb.X, ha.Y - hb.Y }.Max(v => Math.Abs(v));
        if (step > 5) r.Warnings.Add("Les deux profils ne sont pas face à face dans le plan du joint : désaffleurement jusqu'à " + Math.Round(step) + " mm.");
        var contour = o.Shape == "rect"
            ? PlateMath.Rect(new P2(lo.X - o.OverhangX, lo.Y - o.OverhangY), new P2(hi.X + o.OverhangX, hi.Y + o.OverhangY))
            : hull;

        var bolts = BoltPattern.Choose(contour, new[] { pa, pb }, o.Bolt, o.Rows, o.Columns, o.PitchY, o.GaugeX, o.OffsetX, o.OffsetY);
        var weld = o.Weld > 0 ? o.Weld : o.Thickness <= 12 ? 5 : o.Thickness <= 20 ? 6 : 8;
        var spec = r.Plan;
        spec.Origin = "mcp:end_plate_joint";
        foreach (var (part, key, side) in new[] { (a, "A", -1.0), (b, "B", 1.0) })
        {
            spec.Plates.Add(new JointPlate
            {
                Key = "plate" + key, Name = o.Name, Class = o.Class, Material = o.Material, ThicknessMm = o.Thickness,
                Contour = contour.Select(p => Vec.Round(frame.From(p, side * o.Thickness / 2), 3)).ToList(),
                WeightKg = Math.Round(PlateMath.WeightKg(contour, o.Thickness), 2),
            });
            spec.Fits.Add(new FitPartEndSpec
            {
                PartGuid = part.Guid, EndPoint = part.End, OtherEndPoint = part.Other, Origin = spec.Origin,
                Plane = new FittingSpec { Origin = Vec.Round(frame.From(new P2(0, 0), side * o.Thickness), 3), AxisX = Vec.Round(frame.X, 7), AxisY = Vec.Round(frame.Y, 7) },
            });
            spec.Welds.Add(new JointWeld { Main = part.Guid, Secondary = "plate" + key, SizeAbove = weld });
        }
        spec.Bolts.Add(new BoltGroupSpec
        {
            Positions = bolts.Points.Select(p => Vec.Round(frame.From(p), 3)).ToList(), Axis = Vec.Round(n, 7),
            PartToBoltToGuid = "plateA", PartToBeBoltedGuid = "plateB", BoltSize = o.Bolt, BoltStandard = o.Standard,
            CutLength = 2 * o.Thickness + 60, Washer1 = false, Washer2 = false, Washer3 = true, Nut1 = true,
        });
        var (cl, ch) = PlateMath.Bounds(contour);
        r.Summary.Add("2 platines " + o.Thickness + " mm, " + Math.Round(ch.X - cl.X) + " x " + Math.Round(ch.Y - cl.Y) + " mm, " + o.Material + ", soudées atelier (a" + weld + ")");
        r.Summary.Add(bolts.Points.Count + " boulons M" + o.Bolt + " " + o.Standard + " chantier, " + bolts.Describe());
        r.Summary.Add("Pièce A : bout déplacé de " + Math.Round(moveA - o.Thickness, 1) + " mm ; pièce B : " + Math.Round(moveB - o.Thickness, 1) + " mm (épaisseur de platine comprise)");
        r.Figures["angleDeg"] = Deg(cos);
        r.Figures["minEdgeMm"] = Math.Round(bolts.Edge, 1);
        r.Figures["requiredEdgeMm"] = PlateMath.MinEdge(o.Bolt);
        r.Figures["boltToProfileMm"] = Math.Round(bolts.Clearance, 1);
        r.Figures["platesKg"] = Math.Round(spec.Plates.Sum(p => p.WeightKg), 2);
        return r;
    }

    /// <summary>Where the two axes meet; for (nearly) parallel axes, halfway between the ends.</summary>
    private static Point3D Meet(JointEnd a, JointEnd b, double cos)
    {
        var middle = Vec.Scale(Vec.Add(a.End, b.End), 0.5);
        var den = 1 - cos * cos;
        if (den < 0.0076) return middle; // under 5°: the crossing point is badly placed
        var w = Vec.Sub(a.End, b.End);
        double dot = Vec.Dot(a.Out, b.Out), d = Vec.Dot(a.Out, w), e = Vec.Dot(b.Out, w);
        double s = (dot * e - d) / den, t = (e - dot * d) / den;
        if (Math.Abs(s) > 1000 || Math.Abs(t) > 1000) return middle;
        return Vec.Scale(Vec.Add(Vec.Add(a.End, Vec.Scale(a.Out, s)), Vec.Add(b.End, Vec.Scale(b.Out, t))), 0.5);
    }

    private static double Deg(double cos) => Math.Round(Math.Acos(Math.Max(-1, Math.Min(1, cos))) * 180 / Math.PI, 2);
}

/// <summary>Bolt positions on a plate: given by the user (checked) or chosen.</summary>
public sealed class BoltPattern
{
    public List<P2> Points = new List<P2>();
    public int Rows, Columns;
    public double Pitch, Gauge;
    /// <summary>Smallest distance from a hole axis to the plate's edge, and to the profiles welded on it.</summary>
    public double Edge, Clearance;

    public string Describe() => Columns + " file(s) x " + Rows + " rang(s)" + (Columns > 1 ? ", entraxe " + Gauge : "") +
                                (Rows > 1 ? ", pas " + Pitch : "") + ", pince mini " + Math.Round(Edge, 1) + " mm";

    /// <param name="sections">Profiles standing on the plate: a bolt stays clear of them.</param>
    public static BoltPattern Choose(IReadOnlyList<P2> plate, IReadOnlyList<IReadOnlyList<P2>> sections, double bolt,
        int rows, int columns, double pitch, double gauge, double offsetX, double offsetY)
    {
        double minEdge = PlateMath.MinEdge(bolt), minPitch = PlateMath.MinPitch(bolt), clear = PlateMath.ToolClearance(bolt);
        var (lo, hi) = PlateMath.Bounds(plate);
        double cx = (lo.X + hi.X) / 2, cy = (lo.Y + hi.Y) / 2, w = hi.X - lo.X, h = hi.Y - lo.Y;
        BoltPattern Make(int r, int c, double p, double g, double dx, double dy)
        {
            var b = new BoltPattern { Rows = r, Columns = c, Pitch = p, Gauge = g, Edge = double.MaxValue, Clearance = double.MaxValue };
            for (var i = 0; i < c; i++)
            for (var j = 0; j < r; j++)
            {
                var q = new P2(cx + dx + (i - (c - 1) / 2.0) * g, cy + dy + (j - (r - 1) / 2.0) * p);
                b.Points.Add(q);
                b.Edge = Math.Min(b.Edge, PlateMath.EdgeDistance(q, plate));
                foreach (var s in sections) b.Clearance = Math.Min(b.Clearance, PlateMath.Inside(q, s) ? 0 : -PlateMath.EdgeDistance(q, s));
            }
            return b;
        }
        bool Good(BoltPattern b) => b.Edge >= minEdge - 0.01 && b.Clearance >= clear - 0.01;

        BoltPattern? best = null;
        var score = 0.0;
        // Two files on the axis first, then two files off the axis, then a single file.
        foreach (var c in columns > 0 ? new[] { columns } : new[] { 2, 1 })
        {
            foreach (var free in new[] { false, true })
            {
                foreach (var r in rows > 0 ? new[] { rows } : new[] { 2 })
                foreach (var g in c < 2 ? new[] { 0.0 } : gauge > 0 ? new[] { gauge } : Steps(minPitch, w / (c - 1)))
                foreach (var p in r < 2 ? new[] { 0.0 } : pitch > 0 ? new[] { pitch } : Steps(minPitch, h / (r - 1)))
                foreach (var dx in free && offsetX == 0 ? Offsets(w / 2) : new[] { offsetX })
                {
                    var b = Make(r, c, p, g, dx, offsetY);
                    if (!Good(b)) continue;
                    // Wide pattern, but 1.5 × d0 to the edges when there is room.
                    var comfort = Math.Min(b.Edge, 1.5 * PlateMath.Hole(bolt));
                    var s = Math.Max(1, g) * Math.Max(1, p) * comfort / (1 + Math.Abs(dx) / 50);
                    if (s > score) { score = s; best = b; }
                }
                if (best != null) return best;
            }
        }
        var tried = Make(rows > 0 ? rows : 2, columns > 0 ? columns : 2, pitch > 0 ? pitch : minPitch, gauge > 0 ? gauge : minPitch, offsetX, offsetY);
        throw new ArgumentException("No bolt layout fits: M" + bolt + " needs " + minEdge + " mm to the plate edge (found " + Math.Round(tried.Edge, 1) + "), " +
                                    clear + " mm to the profile (found " + Math.Round(tried.Clearance, 1) + ") and a pitch of " + minPitch +
                                    " mm on a plate of " + Math.Round(w) + " x " + Math.Round(h) + " mm. Use a smaller bolt, shape='rect' with an overhang, or give rows/columns/pitch/gauge/offset.");
    }

    private static IEnumerable<double> Steps(double from, double to)
    {
        for (var v = from; v <= to; v += 5) yield return v;
    }

    private static IEnumerable<double> Offsets(double half)
    {
        for (var v = 0.0; v <= half; v += 5) { yield return v; if (v > 0) yield return -v; }
    }
}
