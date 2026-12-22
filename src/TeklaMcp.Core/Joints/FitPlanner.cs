using System;
using System.Collections.Generic;
using System.Linq;
using TeklaMcp.Core.Models;
using TeklaMcp.Core.Structure;

namespace TeklaMcp.Core.Joints;

/// <summary>
/// tekla_fit_to_part (lot 7): where to cut part A so that its end stops against a face of part B.
/// Pure geometry, shared by the mock and Tekla: A's centerline end and tangent, A's solid vertices near
/// that end (its section), B's faces. Square = the cut is perpendicular to A's axis, placed where the
/// first point of A's section reaches the face; parallel = the cut is B's face moved by the gap. The gap
/// is always measured perpendicular to B's face.
/// </summary>
public static class FitPlanner
{
    /// <summary>A face of B: outward normal and outer loop (global).</summary>
    public sealed class Face
    {
        public Point3D Normal { get; set; } = new Point3D();
        public List<Point3D> Loop { get; set; } = new List<Point3D>();
    }

    /// <summary>The two ends of a centerline with their outward tangents (start: pointing back, end: forward).</summary>
    public static (Point3D Start, Point3D StartOut, Point3D End, Point3D EndOut)? Ends(PartCurveGeometry g)
    {
        if (g.Segments.Count > 0)
        {
            var first = g.Segments[0];
            var last = g.Segments[g.Segments.Count - 1];
            var startTravel = Travel(first, atStart: true);
            var endTravel = Travel(last, atStart: false);
            if (startTravel == null || endTravel == null) return null;
            return (first.Start, Vec.Scale(startTravel, -1), last.End, endTravel);
        }
        var pts = g.Contour.Select(c => c.Point).ToList();
        if (pts.Count < 2) return null;
        var s = Vec.Unit(Vec.Sub(pts[1], pts[0]));
        var e = Vec.Unit(Vec.Sub(pts[pts.Count - 1], pts[pts.Count - 2]));
        if (s == null || e == null) return null;
        return (pts[0], Vec.Scale(s, -1), pts[pts.Count - 1], e);
    }

    /// <summary>Direction of travel along a segment at its start or its end (unit).</summary>
    public static Point3D? Travel(CurveSegmentInfo segment, bool atStart)
    {
        if (segment.Kind == "arc" && segment.Center != null && segment.Normal != null && segment.Mid != null)
        {
            var p = atStart ? segment.Start : segment.End;
            var t = Vec.Unit(Vec.Cross(segment.Normal, Vec.Sub(p, segment.Center)));
            if (t == null) return null;
            // Orient by the arc itself: at the start towards the mid point, at the end away from it.
            var along = atStart ? Vec.Sub(segment.Mid, segment.Start) : Vec.Sub(segment.End, segment.Mid);
            return Vec.Dot(t, along) < 0 ? Vec.Scale(t, -1) : t;
        }
        return Vec.Unit(Vec.Sub(segment.End, segment.Start));
    }

    /// <summary>Distance from a point to a box (0 inside).</summary>
    public static double DistanceToBox(Point3D p, Box3D box)
    {
        var dx = Math.Max(0, Math.Max(box.Min.X - p.X, p.X - box.Max.X));
        var dy = Math.Max(0, Math.Max(box.Min.Y - p.Y, p.Y - box.Max.Y));
        var dz = Math.Max(0, Math.Max(box.Min.Z - p.Z, p.Z - box.Max.Z));
        return Math.Sqrt(dx * dx + dy * dy + dz * dz);
    }

    /// <summary>
    /// A's section at its end: offsets of A's solid vertices from the axis, perpendicular to the tangent, taken
    /// from the vertices within twice the section size of the end (so a curved part contributes its end only).
    /// </summary>
    public static List<Point3D> SectionOffsets(IEnumerable<Point3D> vertices, Point3D end, Point3D tangent) =>
        NearEnd(vertices, end, tangent).Select(v =>
        {
            var d = Vec.Sub(v, end);
            return Vec.Sub(d, Vec.Scale(tangent, Vec.Dot(d, tangent)));
        }).ToList();

    /// <summary>The point of the centerline at a distance from one end, and the direction out of the part there; null past the other end.</summary>
    public static (Point3D Point, Point3D Out)? Along(IReadOnlyList<CurveSegmentInfo> segments, bool fromEnd, double distance)
    {
        foreach (var s in fromEnd ? segments.Reverse() : segments)
        {
            if (distance > s.Length) { distance -= s.Length; continue; }
            var k = fromEnd ? 1 - distance / s.Length : distance / s.Length;
            var d = Vec.Unit(Vec.Sub(CurveSplit.PointAt(s, k + 1e-4), CurveSplit.PointAt(s, k - 1e-4)));
            return d == null ? ((Point3D, Point3D)?)null : (CurveSplit.PointAt(s, k), Vec.Scale(d, fromEnd ? 1 : -1));
        }
        return null;
    }

    /// <summary>The vertices within twice the section size of the end (the end zone of a long or curved part).</summary>
    public static List<Point3D> NearEnd(IEnumerable<Point3D> vertices, Point3D end, Point3D tangent)
    {
        var all = vertices.Select(v =>
        {
            var d = Vec.Sub(v, end);
            var along = Vec.Dot(d, tangent);
            return (Vertex: v, Along: along, Offset: Vec.Sub(d, Vec.Scale(tangent, along)));
        }).ToList();
        if (all.Count == 0) return new List<Point3D>();
        // Measured from the solid's real end: an existing fitting may already have shortened the part.
        var anchor = Math.Min(0, all.Max(x => x.Along));
        var near = all.Where(x => x.Along >= anchor - 1000).ToList();
        var size = near.Max(x => Vec.Norm(x.Offset));
        var zone = Math.Max(50, 2 * size);
        return all.Where(x => x.Along >= anchor - zone).Select(x => x.Vertex).ToList();
    }

    public static FitPlan Plan(Point3D end, Point3D tangent, IReadOnlyList<Point3D> section, IReadOnlyList<Face> faces,
        string mode, double gap)
    {
        var plan = new FitPlan { Mode = mode, GapMm = gap, EndPoint = Vec.Round(end, 2), Tangent = Vec.Round(tangent, 5) };
        var hit = PickFace(end, tangent, section, faces, out var foundBy);
        if (hit == null)
            throw new ArgumentException("The end of A does not point at any face of B (no face of B is crossed by A's axis or " +
                                        "section extended past the end, facing A). Check the GUIDs and which end is fitted (end='start'/'end').");
        var (normal, point) = hit.Value;
        plan.FaceFoundBy = foundBy;
        plan.FaceNormal = Vec.Round(normal, 5);
        plan.FacePoint = Vec.Round(point, 2);
        var cos = -Vec.Dot(normal, tangent); // > 0: the face looks back at A
        plan.AngleDeg = Math.Round(Math.Acos(Math.Max(-1, Math.Min(1, cos))) * 180 / Math.PI, 2);
        if (cos < 0.17)
            plan.Warnings.Add("A's axis is within " + Math.Round(90 - plan.AngleDeg, 1) + "° of B's face plane: the cut is very long.");

        Point3D cutNormal;
        Point3D origin;
        if (mode == "parallel")
        {
            origin = Vec.Add(point, Vec.Scale(normal, gap));
            cutNormal = Vec.Scale(normal, -1);
            plan.EndMoveMm = Vec.Dot(normal, Vec.Sub(origin, end)) / Vec.Dot(normal, tangent);
        }
        else
        {
            // Square: each section point reaches the face plane after s_i along the axis; the first one decides.
            var offsets = section.Count > 0 ? section : new List<Point3D> { new Point3D() };
            var first = offsets.Min(o => Vec.Dot(normal, Vec.Sub(point, Vec.Add(end, o))) / Vec.Dot(normal, tangent));
            var s = first - gap / cos;
            origin = Vec.Add(end, Vec.Scale(tangent, s));
            cutNormal = tangent;
            plan.EndMoveMm = s;
        }
        plan.SectionPoints = section.Count;
        if (section.Count == 0) plan.Warnings.Add("A's solid was not read: the square cut is placed from A's axis only.");
        var (ax, ay) = InPlaneAxes(cutNormal);
        plan.CutOrigin = Vec.Round(origin, 2);
        plan.CutNormal = Vec.Round(cutNormal, 6);
        plan.AxisX = Vec.Round(ax, 6);
        plan.AxisY = Vec.Round(ay, 6);
        plan.EndMoveMm = Math.Round(plan.EndMoveMm, 2);
        return plan;
    }

    /// <summary>The face of B that A's end runs into: crossed by A's axis, else by a point of A's section, nearest first.</summary>
    public static (Point3D Normal, Point3D Point)? PickFace(Point3D end, Point3D tangent, IReadOnlyList<Point3D> section,
        IReadOnlyList<Face> faces, out string foundBy)
    {
        foundBy = "axis";
        var axis = Hit(end, tangent, faces);
        if (axis != null) return axis;
        foundBy = "section";
        (Point3D, Point3D, double)? best = null;
        foreach (var o in section)
        {
            var h = HitWithDistance(Vec.Add(end, o), tangent, faces);
            if (h == null) continue;
            if (best == null || h.Value.S < best.Value.Item3) best = (h.Value.Normal, Vec.Sub(h.Value.Point, o), h.Value.S);
        }
        return best == null ? null : (best.Value.Item1, best.Value.Item2);
    }

    private static (Point3D Normal, Point3D Point)? Hit(Point3D from, Point3D dir, IReadOnlyList<Face> faces)
    {
        var h = HitWithDistance(from, dir, faces);
        return h == null ? null : (h.Value.Normal, h.Value.Point);
    }

    /// <summary>
    /// Faces looking back at A whose polygon the line from + s·dir crosses; the nearest in front of A's
    /// section (s ≥ −limit, the end may already be inside B or short of it).
    /// </summary>
    private static (Point3D Normal, Point3D Point, double S)? HitWithDistance(Point3D from, Point3D dir, IReadOnlyList<Face> faces)
    {
        (Point3D, Point3D, double)? best = null;
        foreach (var face in faces)
        {
            var n = Vec.Unit(face.Normal);
            if (n == null || face.Loop.Count < 3) continue;
            var dn = Vec.Dot(n, dir);
            if (dn > -0.05) continue; // must look back at A
            var s = Vec.Dot(n, Vec.Sub(face.Loop[0], from)) / dn;
            var p = Vec.Add(from, Vec.Scale(dir, s));
            if (!Inside(p, n, face.Loop, 1.0)) continue;
            // Prefer the first face met when travelling from deep inside A outwards.
            if (best == null || s < best.Value.Item3) best = (n, p, s);
        }
        return best;
    }

    /// <summary>Point in polygon (the point lies in the polygon's plane), with a tolerance on the edges.</summary>
    public static bool Inside(Point3D p, Point3D normal, IReadOnlyList<Point3D> loop, double tol)
    {
        var (u, v) = InPlaneAxes(normal);
        var o = loop[0];
        double X(Point3D q) => Vec.Dot(Vec.Sub(q, o), u);
        double Y(Point3D q) => Vec.Dot(Vec.Sub(q, o), v);
        double px = X(p), py = Y(p);
        var inside = false;
        for (int i = 0, j = loop.Count - 1; i < loop.Count; j = i++)
        {
            double xi = X(loop[i]), yi = Y(loop[i]), xj = X(loop[j]), yj = Y(loop[j]);
            if (SegmentDistance(px, py, xi, yi, xj, yj) <= tol) return true;
            if ((yi > py) != (yj > py) && px < (xj - xi) * (py - yi) / (yj - yi) + xi) inside = !inside;
        }
        return inside;
    }

    private static double SegmentDistance(double px, double py, double ax, double ay, double bx, double by)
    {
        double dx = bx - ax, dy = by - ay;
        var len = dx * dx + dy * dy;
        var t = len < 1e-12 ? 0 : Math.Max(0, Math.Min(1, ((px - ax) * dx + (py - ay) * dy) / len));
        double cx = ax + t * dx - px, cy = ay + t * dy - py;
        return Math.Sqrt(cx * cx + cy * cy);
    }

    /// <summary>Two unit axes spanning the plane of normal <paramref name="n"/> (x horizontal when possible).</summary>
    public static (Point3D X, Point3D Y) InPlaneAxes(Point3D n)
    {
        var unit = Vec.Unit(n) ?? new Point3D(0, 0, 1);
        var x = Vec.Unit(Vec.Cross(new Point3D(0, 0, 1), unit)) ?? Vec.Unit(Vec.Cross(new Point3D(0, 1, 0), unit))!;
        var y = Vec.Cross(unit, x);
        return (x, y);
    }

    /// <summary>Smallest signed distance of vertices to a plane (positive on the normal's side).</summary>
    public static double? MinDistance(IEnumerable<Point3D> vertices, Point3D point, Point3D normal)
    {
        var n = Vec.Unit(normal);
        if (n == null) return null;
        double? min = null;
        foreach (var v in vertices)
        {
            var d = Vec.Dot(Vec.Sub(v, point), n);
            if (min == null || d < min) min = d;
        }
        return min;
    }
}
