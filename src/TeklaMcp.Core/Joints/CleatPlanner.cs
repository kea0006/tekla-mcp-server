using System;
using System.Collections.Generic;
using System.Linq;
using TeklaMcp.Core.Models;
using TeklaMcp.Core.Structure;

namespace TeklaMcp.Core.Joints;

public sealed class CleatOptions
{
    public double Thickness = 10;
    /// <summary>Play between the cleat and the carried part's web.</summary>
    public double WebGap = 1;
    /// <summary>Clearance to the support's flanges.</summary>
    public double FlangeGap = 5;
    public double Bolt = 16;
    public string Standard = BoltGroupSpec.DefaultStandard;
    /// <summary>Bolts across the depth, and along the carried part.</summary>
    public int Rows = 2, Columns = 1;
    /// <summary>0 = chosen.</summary>
    public double PitchV, PitchAlong, EndDistance, Height, Weld;
    /// <summary>+1 / -1: side of the web; 0 = the side given by the caller's choice.</summary>
    public int Side = 1;
    public string Material = "S275JR", Name = "ECLISSE PANNE", Class = "3";
}

/// <summary>
/// tekla_cleat_connection: a plate welded in the shop on the support, lying against the carried part's web and
/// bolted to it. Local frame: s along the carried part's axis (out of its end, towards the support), v along its web.
/// </summary>
public static class CleatPlanner
{
    public static JointResult Plan(JointEnd support, JointEnd carried, CleatOptions o)
    {
        var r = new JointResult { Tool = "tekla_cleat_connection" };
        var t = carried.Out;
        var section = PlateMath.EndSection(carried.Solid, carried.End, t);
        var own = PlateMath.SectionFrame(section, t);
        // The web runs along the deeper direction, whatever the slope of the part.
        var pts = section.Select(own.To).ToList();
        var (lo, hi) = PlateMath.Bounds(pts);
        var up = own.Y;
        if (hi.X - lo.X > 1.05 * (hi.Y - lo.Y) || WebAt(pts, (lo.Y + hi.Y) / 2) > 0.5 * (hi.X - lo.X))
        {
            var turned = Frame2.Create(own.O, own.Y, t);
            var tp = section.Select(turned.To).ToList();
            var (tl, th) = PlateMath.Bounds(tp);
            if (WebAt(tp, (tl.Y + th.Y) / 2) < WebAt(pts, (lo.Y + hi.Y) / 2)) { own = turned; pts = tp; lo = tl; hi = th; up = own.Y; }
        }
        var midY = (lo.Y + hi.Y) / 2;
        var web = Crossings(pts, midY);
        if (web.Count < 2) throw new ArgumentException("The carried part's web was not found in its section.");
        double webLo = web[0], webHi = web[1], tw = webHi - webLo;
        if (tw > 60) throw new ArgumentException("The carried part has no thin web to bolt on (" + Math.Round(tw) + " mm of material at mid depth).");
        var side = o.Side >= 0 ? 1 : -1;
        var plateX = side > 0 ? webHi + o.WebGap + o.Thickness / 2 : webLo - o.WebGap - o.Thickness / 2;
        double nearX = side > 0 ? webHi + o.WebGap : webLo - o.WebGap - o.Thickness, farX = nearX + o.Thickness;

        // Free depth between the carried part's flanges over the plate's thickness.
        double freeLo = lo.Y, freeHi = hi.Y;
        foreach (var x in new[] { nearX + 0.05, (nearX + farX) / 2, farX - 0.05 })
        {
            var ys = Crossings(pts.Select(p => new P2(p.Y, p.X)).ToList(), x);
            foreach (var y in ys)
            {
                if (y <= midY) freeLo = Math.Max(freeLo, y);
                if (y >= midY) freeHi = Math.Min(freeHi, y);
            }
        }
        double vLo = freeLo + (freeLo > lo.Y + 0.5 ? 5 : 0), vHi = freeHi - (freeHi < hi.Y - 0.5 ? 5 : 0);
        if (o.Height > 0)
        {
            if (o.Height > vHi - vLo + 0.01)
                throw new ArgumentException("height " + o.Height + " does not fit between the carried part's flanges (" + Math.Round(vHi - vLo) + " mm free).");
            vLo = midY - o.Height / 2;
            vHi = midY + o.Height / 2;
        }

        // Frame of the plate's mid plane: x = s along the axis, y = v along the web; origin at the carried part's end.
        var tip = carried.Solid.Vertices.Select(v => Vec.Dot(Vec.Sub(v, carried.End), t)).Where(d => d < 500).DefaultIfEmpty(0).Max();
        var z = Vec.Cross(t, up);
        var origin = Vec.Add(own.From(new P2(plateX, 0)), Vec.Scale(t, Vec.Dot(Vec.Sub(carried.End, own.O), t)));
        var frame = Frame2.Create(origin, t, z);

        // Support seen by the plate: first steel met at each level, over the plate's thickness.
        const double start = 600;
        double? Face(double v)
        {
            double? best = null;
            foreach (var dz in new[] { -o.Thickness / 2 + 0.05, 0, o.Thickness / 2 - 0.05 })
            {
                var from = frame.From(new P2(tip - start, v), dz);
                foreach (var h in support.Solid.Hits(from, t, 2 * start))
                    if (best == null || h < best) best = h;
            }
            return best == null ? (double?)null : best + tip - start;
        }
        var levels = new List<(double V, double? S)>();
        for (var v = vLo; v <= vHi + 1e-6; v += Math.Max(0.5, (vHi - vLo) / 400)) levels.Add((v, Face(v)));
        var hits = levels.Where(l => l.S != null).ToList();
        if (hits.Count < levels.Count / 3)
            throw new ArgumentException("The cleat does not meet the support: the carried part's end does not point at it at this level.");
        // Weld face: the deepest steel around the middle of the common height (the web between two flanges).
        double hLo = hits.First().V, hHi = hits.Last().V;
        var central = hits.Where(l => l.V >= hLo + 0.3 * (hHi - hLo) && l.V <= hHi - 0.3 * (hHi - hLo)).ToList();
        if (central.Count < 2) throw new ArgumentException("The support's face was not found in front of the cleat.");
        // The face may be skew: straight line through the central levels.
        double v1 = central.First().V, v2 = central.Last().V, s1 = central.First().S!.Value, s2 = central.Last().S!.Value;
        double Line(double v) => s1 + (s2 - s1) * (v - v1) / Math.Max(1e-6, v2 - v1);
        var residual = central.Max(l => Math.Abs(l.S!.Value - Line(l.V)));
        if (residual > 3) throw new ArgumentException("The support's face in front of the cleat is not flat (" + Math.Round(residual) + " mm).");
        // Notches: levels where the support stands in front of that face (flange, fillet) or offers nothing to weld on.
        bool Clear(double v, double? s) => s != null && s.Value > Line(v) - 1;
        double wLo = v1, wHi = v2;
        foreach (var l in levels.Where(l => l.V >= v2)) { if (!Clear(l.V, l.S)) break; wHi = l.V; }
        foreach (var l in levels.Where(l => l.V <= v1).Reverse()) { if (!Clear(l.V, l.S)) break; wLo = l.V; }
        var topCut = wHi < vHi - 0.6;
        var bottomCut = wLo > vLo + 0.6;
        double topS = double.MaxValue, bottomS = double.MaxValue;
        if (topCut)
        {
            wHi -= o.FlangeGap;
            topS = levels.Where(l => l.V > wHi && l.S != null).Select(l => l.S!.Value).DefaultIfEmpty(Line(wHi)).Min() - o.FlangeGap;
        }
        if (bottomCut)
        {
            wLo += o.FlangeGap;
            bottomS = levels.Where(l => l.V < wLo && l.S != null).Select(l => l.S!.Value).DefaultIfEmpty(Line(wLo)).Min() - o.FlangeGap;
        }
        if (wHi - wLo < 30) throw new ArgumentException("Only " + Math.Round(wHi - wLo) + " mm of weld would be left on the support's web.");

        double minEdge = PlateMath.MinEdge(o.Bolt), minPitch = PlateMath.MinPitch(o.Bolt), hole = PlateMath.Hole(o.Bolt);
        var comfort = Math.Ceiling(2 * hole / 5 - 1e-9) * 5;
        var e1 = o.EndDistance > 0 ? o.EndDistance : comfort;
        if (e1 < minEdge) throw new ArgumentException("endDistance " + e1 + " is under the smallest edge distance for M" + o.Bolt + " (" + minEdge + " mm).");
        var pitchAlong = o.PitchAlong > 0 ? o.PitchAlong : Math.Max(minPitch, Math.Ceiling(3 * hole / 5) * 5);
        // Bolts start behind the carried part's real end, measured where the bolts are.
        var endS = CarriedEnd(carried, frame, side, o, tip, (vLo + vHi) / 2, tw);
        var firstS = Math.Min(endS, tip) - e1;
        var lastS = firstS - (o.Columns - 1) * pitchAlong;
        var back = lastS - e1;
        var contour = new List<P2> { new P2(back, vLo) };
        if (bottomCut) { contour.Add(new P2(bottomS, vLo)); contour.Add(new P2(bottomS, wLo)); }
        contour.Add(new P2(Line(wLo), wLo));
        contour.Add(new P2(Line(wHi), wHi));
        if (topCut) { contour.Add(new P2(topS, wHi)); contour.Add(new P2(topS, vHi)); }
        contour.Add(new P2(back, vHi));
        if ((bottomCut && bottomS <= back + 1) || (topCut && topS <= back + 1) || !PlateMath.IsSimple(contour))
            throw new ArgumentException("The support's flanges leave no room for the cleat: the carried part's end is too deep in the support, or too far.");

        var pitchV = o.PitchV;
        if (o.Rows > 1 && pitchV <= 0)
        {
            pitchV = Math.Floor((vHi - vLo - 2 * comfort) / (o.Rows - 1) / 5) * 5;
            if (pitchV < minPitch) pitchV = Math.Floor((vHi - vLo - 2 * minEdge) / (o.Rows - 1) / 5) * 5;
            pitchV = Math.Min(pitchV, 5 * Math.Round(4 * o.Bolt / 5));
        }
        var bolts = new List<P2>();
        for (var c = 0; c < o.Columns; c++)
        for (var i = 0; i < o.Rows; i++)
            bolts.Add(new P2(firstS - c * pitchAlong, (vLo + vHi) / 2 + (i - (o.Rows - 1) / 2.0) * pitchV));
        var edge = bolts.Min(p => PlateMath.EdgeDistance(p, contour));
        if (edge < minEdge - 0.01 || (o.Rows > 1 && pitchV < minPitch))
            throw new ArgumentException("The bolts do not fit: M" + o.Bolt + " needs " + minEdge + " mm to the edge (found " + Math.Round(edge, 1) + ") and a pitch of " +
                                        minPitch + " mm (found " + Math.Round(pitchV) + ") on a cleat " + Math.Round(vHi - vLo) + " mm high. Use a smaller bolt or rows=1 with columns=2.");

        var weld = o.Weld > 0 ? o.Weld : o.Thickness <= 12 ? 5 : 6;
        var spec = r.Plan;
        spec.Origin = "mcp:cleat_connection";
        spec.Plates.Add(new JointPlate
        {
            Key = "cleat", Name = o.Name, Class = o.Class, Material = o.Material, ThicknessMm = o.Thickness,
            Contour = contour.Select(p => Vec.Round(frame.From(p), 3)).ToList(), WeightKg = Math.Round(PlateMath.WeightKg(contour, o.Thickness), 2),
        });
        spec.Welds.Add(new JointWeld { Main = support.Guid, Secondary = "cleat", SizeAbove = weld, SizeBelow = weld });
        // Head on the web's far side, nut and washer on the cleat's side.
        spec.Bolts.Add(new BoltGroupSpec
        {
            Positions = bolts.Select(p => Vec.Round(frame.From(p, -SideOf(frame, own, side) * o.Thickness / 2), 3)).ToList(),
            Axis = Vec.Round(Vec.Scale(own.X, side), 7), PartToBoltToGuid = "cleat", PartToBeBoltedGuid = carried.Guid,
            BoltSize = o.Bolt, BoltStandard = o.Standard, CutLength = 2 * (o.Thickness + tw + o.WebGap) + 20,
            Washer1 = false, Washer2 = false, Washer3 = true, Nut1 = true,
        });
        var gap = Line((wLo + wHi) / 2) - Math.Min(endS, tip);
        if (gap < 1) r.Warnings.Add("Le bout de la pièce portée touche ou dépasse la face du support (" + Math.Round(gap, 1) + " mm) : recoupe-le d'abord (tekla_fit_to_part avec un jeu).");
        r.Summary.Add("1 éclisse " + o.Thickness + " mm, " + Math.Round(contour.Max(p => p.X) - back) + " x " + Math.Round(vHi - vLo) + " mm, " + o.Material +
                      ", soudée atelier (a" + weld + " deux côtés) sur " + support.Name + (topCut || bottomCut ? ", découpée autour des ailes du support" : ""));
        r.Summary.Add(bolts.Count + " boulon(s) M" + o.Bolt + " " + o.Standard + " chantier, pince mini " + Math.Round(edge, 1) + " mm" + (o.Rows > 1 ? ", pas " + pitchV : "") + (o.Columns > 1 ? ", entraxe " + pitchAlong : ""));
        r.Figures["webThicknessMm"] = Math.Round(tw, 1);
        r.Figures["cleatOffsetFromWebAxisMm"] = Math.Round(tw / 2 + o.WebGap, 1);
        r.Figures["carriedEndToSupportMm"] = Math.Round(gap, 1);
        r.Figures["minEdgeMm"] = Math.Round(edge, 1);
        r.Figures["requiredEdgeMm"] = minEdge;
        r.Figures["weldHeightMm"] = Math.Round(wHi - wLo, 1);
        r.Figures["platesKg"] = spec.Plates[0].WeightKg;
        return r;
    }

    private static double SideOf(Frame2 frame, Frame2 own, int side) => Vec.Dot(frame.Z, own.X) * side >= 0 ? 1 : -1;

    /// <summary>Where the carried part's web stops (s), probed through the web across the bolted height.</summary>
    private static double CarriedEnd(JointEnd carried, Frame2 plate, int side, CleatOptions o, double tip, double mid, double tw)
    {
        // From the plate's mid plane to the middle of the web, on either z side: the one that holds steel.
        var found = double.MaxValue;
        foreach (var sign in new[] { 1.0, -1.0 })
        foreach (var dv in new[] { -15.0, 0, 15 })
        {
            var from = plate.From(new P2(tip + 50, mid + dv), sign * (o.Thickness / 2 + o.WebGap + tw / 2));
            var hits = carried.Solid.Hits(from, Vec.Scale(plate.X, -1), 1000);
            if (hits.Count > 0) found = Math.Min(found, tip + 50 - hits.Min());
        }
        return found == double.MaxValue ? tip : found;
    }

    /// <summary>x where the outline crosses the level y (sorted).</summary>
    private static List<double> Crossings(IReadOnlyList<P2> poly, double y)
    {
        var list = new List<double>();
        for (int i = 0, j = poly.Count - 1; i < poly.Count; j = i++)
            if ((poly[i].Y > y) != (poly[j].Y > y))
                list.Add((poly[j].X - poly[i].X) * (y - poly[i].Y) / (poly[j].Y - poly[i].Y) + poly[i].X);
        list.Sort();
        return list;
    }

    private static double WebAt(IReadOnlyList<P2> poly, double y)
    {
        var c = Crossings(poly, y);
        return c.Count < 2 ? double.MaxValue : c[1] - c[0];
    }
}
