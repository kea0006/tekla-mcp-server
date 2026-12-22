using System;
using System.Collections.Generic;
using System.Linq;
using TeklaMcp.Core.Geometry;
using TeklaMcp.Core.Models;
using TeklaMcp.Core.Structure;

namespace TeklaMcp.Core.Joints;

/// <summary>A point in a plate's plane.</summary>
public struct P2
{
    public double X, Y;
    public P2(double x, double y) { X = x; Y = y; }
}

/// <summary>A plane frame: origin, x and y in the plane, z = x × y.</summary>
public sealed class Frame2
{
    public Point3D O = new Point3D(), X = new Point3D(1, 0, 0), Y = new Point3D(0, 1, 0), Z = new Point3D(0, 0, 1);

    public static Frame2 Create(Point3D o, Point3D x, Point3D z)
    {
        var uz = Vec.Unit(z) ?? throw new ArgumentException("The plane has no normal.");
        var ux = Vec.Unit(Vec.Sub(x, Vec.Scale(uz, Vec.Dot(x, uz)))) ?? throw new ArgumentException("The plane's x axis is parallel to its normal.");
        return new Frame2 { O = o, X = ux, Z = uz, Y = Vec.Cross(uz, ux) };
    }

    public P2 To(Point3D p)
    {
        var d = Vec.Sub(p, O);
        return new P2(Vec.Dot(d, X), Vec.Dot(d, Y));
    }

    public Point3D From(P2 p, double z = 0) => Vec.Add(O, Vec.Add(Vec.Scale(X, p.X), Vec.Add(Vec.Scale(Y, p.Y), Vec.Scale(Z, z))));
}

/// <summary>2D work on plate outlines, and TDA's edge distance rule.</summary>
public static class PlateMath
{
    /// <summary>Hole diameter: bolt + 2 mm (+3 from M27).</summary>
    public static double Hole(double bolt, double tolerance = 2) => bolt + (bolt >= 27 && tolerance == 2 ? 3 : tolerance);

    /// <summary>Smallest edge distance: 1.2 × d0 rounded up to 5 mm (25 mm for an M16).</summary>
    public static double MinEdge(double bolt, double tolerance = 2) => Math.Ceiling(1.2 * Hole(bolt, tolerance) / 5 - 1e-9) * 5;

    /// <summary>Smallest pitch: 2.2 × d0 rounded up to 5 mm.</summary>
    public static double MinPitch(double bolt, double tolerance = 2) => Math.Ceiling(2.2 * Hole(bolt, tolerance) / 5 - 1e-9) * 5;

    /// <summary>Washer radius plus the tool's clearance: how far a bolt axis stays from steel standing on the plate.</summary>
    public static double ToolClearance(double bolt) => bolt + 5;

    public static double Area(IReadOnlyList<P2> p)
    {
        var a = 0.0;
        for (var i = 0; i < p.Count; i++)
        {
            var q = p[(i + 1) % p.Count];
            a += p[i].X * q.Y - q.X * p[i].Y;
        }
        return a / 2;
    }

    public static bool Inside(P2 p, IReadOnlyList<P2> poly)
    {
        var inside = false;
        for (int i = 0, j = poly.Count - 1; i < poly.Count; j = i++)
            if ((poly[i].Y > p.Y) != (poly[j].Y > p.Y) &&
                p.X < (poly[j].X - poly[i].X) * (p.Y - poly[i].Y) / (poly[j].Y - poly[i].Y) + poly[i].X) inside = !inside;
        return inside;
    }

    /// <summary>Distance from a point to a polygon's boundary, negative outside.</summary>
    public static double EdgeDistance(P2 p, IReadOnlyList<P2> poly)
    {
        var d = double.MaxValue;
        for (var i = 0; i < poly.Count; i++) d = Math.Min(d, SegmentDistance(p, poly[i], poly[(i + 1) % poly.Count]));
        return Inside(p, poly) ? d : -d;
    }

    public static double SegmentDistance(P2 p, P2 a, P2 b)
    {
        double dx = b.X - a.X, dy = b.Y - a.Y;
        var len = dx * dx + dy * dy;
        var t = len < 1e-12 ? 0 : Math.Max(0, Math.Min(1, ((p.X - a.X) * dx + (p.Y - a.Y) * dy) / len));
        double cx = a.X + t * dx - p.X, cy = a.Y + t * dy - p.Y;
        return Math.Sqrt(cx * cx + cy * cy);
    }

    public static (P2 Min, P2 Max) Bounds(IEnumerable<P2> pts)
    {
        var l = pts.ToList();
        return (new P2(l.Min(p => p.X), l.Min(p => p.Y)), new P2(l.Max(p => p.X), l.Max(p => p.Y)));
    }

    public static List<P2> Rect(P2 lo, P2 hi) => new List<P2> { new P2(lo.X, lo.Y), new P2(hi.X, lo.Y), new P2(hi.X, hi.Y), new P2(lo.X, hi.Y) };

    /// <summary>Convex outline of points (counter-clockwise); a rectangle when it fills 97% of one.</summary>
    public static List<P2> Hull(IEnumerable<P2> points)
    {
        var pts = points.OrderBy(p => p.X).ThenBy(p => p.Y).ToList();
        double Cross(P2 o, P2 a, P2 b) => (a.X - o.X) * (b.Y - o.Y) - (a.Y - o.Y) * (b.X - o.X);
        var hull = new List<P2>();
        for (var pass = 0; pass < 2; pass++)
        {
            var start = hull.Count;
            foreach (var p in pass == 0 ? pts : Enumerable.Reverse(pts))
            {
                while (hull.Count >= start + 2 && Cross(hull[hull.Count - 2], hull[hull.Count - 1], p) <= 1e-6) hull.RemoveAt(hull.Count - 1);
                hull.Add(p);
            }
            hull.RemoveAt(hull.Count - 1);
        }
        var (lo, hi) = Bounds(hull);
        return Math.Abs(Area(hull)) >= 0.97 * (hi.X - lo.X) * (hi.Y - lo.Y) ? Rect(lo, hi) : Simplify(hull, 1);
    }

    /// <summary>Drops vertices closer than <paramref name="tol"/> to the line of their neighbours.</summary>
    public static List<P2> Simplify(IReadOnlyList<P2> poly, double tol)
    {
        var l = poly.ToList();
        for (var i = 0; i < l.Count && l.Count > 3;)
        {
            var a = l[(i + l.Count - 1) % l.Count];
            var b = l[(i + 1) % l.Count];
            if (SegmentDistance(l[i], a, b) < tol) l.RemoveAt(i); else i++;
        }
        return l;
    }

    /// <summary>The outline moved outwards by <paramref name="gap"/> (mitred); null when it folds over itself.</summary>
    public static List<P2>? Offset(IReadOnlyList<P2> poly, double gap)
    {
        var p = Area(poly) >= 0 ? poly.ToList() : Enumerable.Reverse(poly).ToList();
        var lines = new List<(P2 A, P2 D)>();
        for (var i = 0; i < p.Count; i++)
        {
            var q = p[(i + 1) % p.Count];
            double dx = q.X - p[i].X, dy = q.Y - p[i].Y, len = Math.Sqrt(dx * dx + dy * dy);
            if (len < 1e-6) continue;
            dx /= len; dy /= len;
            lines.Add((new P2(p[i].X + dy * gap, p[i].Y - dx * gap), new P2(dx, dy)));
        }
        var r = new List<P2>();
        for (var i = 0; i < lines.Count; i++)
        {
            var (a, d) = lines[(i + lines.Count - 1) % lines.Count];
            var (b, e) = lines[i];
            var den = d.X * e.Y - d.Y * e.X;
            if (Math.Abs(den) < 1e-6) { r.Add(b); continue; }
            var t = ((b.X - a.X) * e.Y - (b.Y - a.Y) * e.X) / den;
            r.Add(new P2(a.X + t * d.X, a.Y + t * d.Y));
        }
        return r.Count >= 3 && IsSimple(r) && Area(r) > Area(p) ? r : null;
    }

    public static bool IsSimple(IReadOnlyList<P2> p)
    {
        double C(P2 o, P2 a, P2 b) => (a.X - o.X) * (b.Y - o.Y) - (a.Y - o.Y) * (b.X - o.X);
        for (var i = 0; i < p.Count; i++)
        for (var j = i + 2; j < p.Count; j++)
        {
            if (i == 0 && j == p.Count - 1) continue;
            P2 a = p[i], b = p[i + 1], c = p[j], d = p[(j + 1) % p.Count];
            if (C(a, b, c) * C(a, b, d) < 0 && C(c, d, a) * C(c, d, b) < 0) return false;
        }
        return true;
    }

    /// <summary>Steel weight of a flat plate, kg.</summary>
    public static double WeightKg(IReadOnlyList<P2> contour, double thickness) => Math.Abs(Area(contour)) * thickness * 7.85e-6;

    /// <summary>
    /// The part's full section near its end, seen along its axis: the largest of a few cuts taken behind the end,
    /// so an existing notch or skew cut does not hide part of it.
    /// </summary>
    public static List<Point3D> EndSection(FaceSolid solid, Point3D end, Point3D outward)
    {
        var tip = solid.Vertices.Select(v => Vec.Dot(Vec.Sub(v, end), outward)).DefaultIfEmpty(0).Max();
        // A curved part's far side may reach further along the tangent than its end: stay near the end itself.
        if (tip > 500) tip = 0;
        List<Point3D>? best = null;
        var area = 0.0;
        foreach (var back in new[] { 60.0, 110, 170, 260, 400 })
        {
            var at = Vec.Add(end, Vec.Scale(outward, tip - back));
            var frame = Frame2.Create(at, FitPlanner.InPlaneAxes(outward).X, outward);
            foreach (var loop in solid.Section(at, outward))
            {
                // The loop around (or next to) the axis, not another stretch of a curved part.
                if (loop.Min(p => Vec.Distance(p, at)) > 600) continue;
                var (lo, hi) = Bounds(loop.Select(frame.To));
                var a = (hi.X - lo.X) * (hi.Y - lo.Y);
                if (a > area * 1.02) { area = a; best = loop; }
            }
        }
        return best ?? throw new ArgumentException("No section could be read near the part's end.");
    }

    /// <summary>
    /// The section's own directions in the plane of normal <paramref name="axis"/>: along the longest total edge
    /// length. Y is the one nearest to vertical (else the deeper one).
    /// </summary>
    public static Frame2 SectionFrame(IReadOnlyList<Point3D> loop, Point3D axis)
    {
        var f = Frame2.Create(loop[0], FitPlanner.InPlaneAxes(axis).X, axis);
        var pts = loop.Select(f.To).ToList();
        double bestLength = 0, angle = 0;
        double Angle(int i) { var a = pts[i]; var b = pts[(i + 1) % pts.Count]; return Math.Atan2(b.Y - a.Y, b.X - a.X); }
        double Length(int i) { var a = pts[i]; var b = pts[(i + 1) % pts.Count]; return Math.Sqrt((b.X - a.X) * (b.X - a.X) + (b.Y - a.Y) * (b.Y - a.Y)); }
        for (var i = 0; i < pts.Count; i++)
        {
            var sum = 0.0;
            for (var j = 0; j < pts.Count; j++)
                if (Math.Abs(Math.Sin(2 * (Angle(j) - Angle(i)))) < 0.02) sum += Length(j);
            if (sum > bestLength) { bestLength = sum; angle = Angle(i); }
        }
        var x = Vec.Add(Vec.Scale(f.X, Math.Cos(angle)), Vec.Scale(f.Y, Math.Sin(angle)));
        var y = Vec.Cross(f.Z, x);
        bool swap;
        if (Math.Abs(Math.Abs(x.Z) - Math.Abs(y.Z)) > 0.05) swap = Math.Abs(x.Z) > Math.Abs(y.Z);
        else
        {
            var g = Frame2.Create(loop[0], x, axis);
            var (lo, hi) = Bounds(loop.Select(g.To));
            swap = hi.X - lo.X > hi.Y - lo.Y;
        }
        if (swap) x = y;
        y = Vec.Cross(f.Z, x);
        if (y.Z < -1e-6 || (Math.Abs(y.Z) <= 1e-6 && (y.Y < -1e-6 || (Math.Abs(y.Y) <= 1e-6 && y.X < 0)))) x = Vec.Scale(x, -1);
        return Frame2.Create(loop[0], x, axis);
    }
}
