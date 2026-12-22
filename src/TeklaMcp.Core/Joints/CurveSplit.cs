using System;
using System.Collections.Generic;
using System.Linq;
using TeklaMcp.Core.Geometry;
using TeklaMcp.Core.Models;
using TeklaMcp.Core.Structure;

namespace TeklaMcp.Core.Joints;

/// <summary>A reference line cut in two: the points of each piece, with the arc points marked.</summary>
public sealed class SplitLine
{
    public List<(Point3D Point, bool Arc)> First = new List<(Point3D, bool)>();
    public List<(Point3D Point, bool Arc)> Second = new List<(Point3D, bool)>();
    /// <summary>Crossing with the plane and direction of travel there.</summary>
    public Point3D At = new Point3D(), Direction = new Point3D();
    public double FirstLength, SecondLength;
}

/// <summary>
/// tekla_split_part: cuts the part's own reference line (points and arc points) at a plane. The arcs keep their
/// circle: each piece gets its own start, arc midpoint and end on it — Operation.Split deformed curved PolyBeams
/// on Tekla 2026 (zero-length pieces, 12–14 m arcs, +298 kg).
/// </summary>
public static class CurveSplit
{
    private sealed class Piece
    {
        public CurveSegmentInfo Segment = new CurveSegmentInfo();
        public int From, To;
    }

    public static Point3D PointAt(CurveSegmentInfo s, double k)
    {
        if (s.Kind != "arc" || s.Center == null || s.Normal == null || s.SweepAngle == null)
            return Vec.Add(s.Start, Vec.Scale(Vec.Sub(s.End, s.Start), k));
        var a = s.SweepAngle.Value * Math.PI / 180 * k;
        var r = Vec.Sub(s.Start, s.Center);
        return Vec.Add(s.Center, Vec.Add(Vec.Scale(r, Math.Cos(a)), Vec.Scale(Vec.Cross(s.Normal, r), Math.Sin(a))));
    }

    public static SplitLine Split(IReadOnlyList<(Point3D Point, string Chamfer)> contour, Point3D point, Point3D normal)
    {
        var n = Vec.Unit(normal) ?? throw new ArgumentException("The cutting plane has no normal.");
        if (contour.Count < 2) throw new ArgumentException("The part has no reference line.");
        var arc = contour.Select(c => c.Chamfer == "arc_point").ToList();
        for (var i = 0; i < contour.Count; i++)
        {
            if (arc[i] && (i == 0 || i == contour.Count - 1 || arc[i - 1] || arc[i + 1]))
                throw new ArgumentException("The reference line has arc points side by side: this shape is not handled.");
            if (!arc[i] && contour[i].Chamfer != "none" && i > 0 && i < contour.Count - 1)
                throw new ArgumentException("The reference line has a rounded or chamfered corner (" + contour[i].Chamfer + "): only straight lines and 3-point arcs are handled.");
        }
        var pieces = new List<Piece>();
        for (var i = 0; i < contour.Count - 1;)
        {
            if (arc[i + 1])
            {
                var s = CurveMath.Arc(contour[i].Point, contour[i + 1].Point, contour[i + 2].Point, null)
                        ?? CurveMath.Line(contour[i].Point, contour[i + 2].Point);
                pieces.Add(new Piece { Segment = s, From = i, To = i + 2 });
                i += 2;
            }
            else
            {
                pieces.Add(new Piece { Segment = CurveMath.Line(contour[i].Point, contour[i + 1].Point), From = i, To = i + 1 });
                i++;
            }
        }
        var found = new List<(int Piece, double K)>();
        double Side(Point3D p) => Vec.Dot(Vec.Sub(p, point), n);
        for (var i = 0; i < pieces.Count; i++)
        {
            const int steps = 200;
            for (var j = 0; j < steps; j++)
            {
                double a = j / (double)steps, b = (j + 1) / (double)steps;
                double sa = Side(PointAt(pieces[i].Segment, a)), sb = Side(PointAt(pieces[i].Segment, b));
                if ((sa > 0) == (sb > 0)) continue;
                for (var it = 0; it < 60; it++)
                {
                    var m = (a + b) / 2;
                    if ((Side(PointAt(pieces[i].Segment, m)) > 0) == (sa > 0)) a = m; else b = m;
                }
                found.Add((i, (a + b) / 2));
            }
        }
        if (found.Count == 0) throw new ArgumentException("The plane does not cross the part's axis.");
        if (found.Count > 1) throw new ArgumentException("The plane crosses the part's axis " + found.Count + " times: move or turn it so it crosses once.");
        var (at, k) = found[0];
        var cut = pieces[at].Segment;
        var r = new SplitLine { At = PointAt(cut, k) };
        r.Direction = Vec.Unit(Vec.Sub(PointAt(cut, Math.Min(1, k + 1e-4)), PointAt(cut, Math.Max(0, k - 1e-4))))!;
        for (var i = 0; i <= pieces[at].From; i++) r.First.Add((contour[i].Point, arc[i]));
        if (cut.Kind == "arc") r.First.Add((PointAt(cut, k / 2), true));
        r.First.Add((r.At, false));
        r.Second.Add((r.At, false));
        if (cut.Kind == "arc") r.Second.Add((PointAt(cut, (1 + k) / 2), true));
        for (var i = pieces[at].To; i < contour.Count; i++) r.Second.Add((contour[i].Point, arc[i]));
        r.FirstLength = pieces.Take(at).Sum(p => p.Segment.Length) + k * cut.Length;
        r.SecondLength = pieces.Skip(at + 1).Sum(p => p.Segment.Length) + (1 - k) * cut.Length;
        return r;
    }
}
