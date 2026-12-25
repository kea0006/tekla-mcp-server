using System;
using System.Collections.Generic;
using System.Linq;
using TeklaMcp.Core.Models;

namespace TeklaMcp.Core.Geometry;

/// <summary>Small immutable 3D vector for the solid queries (Point3D is a mutable DTO).</summary>
public readonly struct SolidVec
{
    public readonly double X, Y, Z;
    public SolidVec(double x, double y, double z) { X = x; Y = y; Z = z; }
    public static SolidVec From(Point3D p) => new SolidVec(p.X, p.Y, p.Z);
    public Point3D ToPoint() => new Point3D(X, Y, Z);
    public static SolidVec operator +(SolidVec a, SolidVec b) => new SolidVec(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
    public static SolidVec operator -(SolidVec a, SolidVec b) => new SolidVec(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
    public static SolidVec operator *(SolidVec a, double s) => new SolidVec(a.X * s, a.Y * s, a.Z * s);
    public double Dot(SolidVec b) => X * b.X + Y * b.Y + Z * b.Z;
    public SolidVec Cross(SolidVec b) => new SolidVec(Y * b.Z - Z * b.Y, Z * b.X - X * b.Z, X * b.Y - Y * b.X);
    public double Length => Math.Sqrt(X * X + Y * Y + Z * Z);
    public SolidVec Normalized() { var l = Length; return l < 1e-12 ? new SolidVec(0, 0, 0) : this * (1 / l); }
}

/// <summary>
/// One planar face of a <see cref="SolidShape"/>: its outward unit normal, plane and loops, with
/// the loops pre-projected to 2D in the face plane (even-odd over all loops, so holes work).
/// </summary>
public sealed class ShapeFace
{
    private readonly SolidVec _u, _v;
    private readonly List<double[]> _loops2D = new List<double[]>(); // x0,y0,x1,y1,…
    private readonly List<SolidVec[]> _loops3D;

    public SolidVec Normal { get; }
    public SolidVec Origin { get; }
    public double Area { get; }
    public SolidVec Centroid { get; }
    public IReadOnlyList<SolidVec> Outer { get; }

    public ShapeFace(SolidVec normal, IReadOnlyList<IReadOnlyList<SolidVec>> loops)
    {
        _loops3D = loops.Where(l => l.Count >= 3).Select(l => l.ToArray()).ToList();
        if (_loops3D.Count == 0) throw new ArgumentException("A face needs a loop of at least 3 points.");

        // Newell normal of the largest loop: used when the backend's normal is missing, and to
        // orient a given normal-less face; a given normal wins (Tekla's points outward).
        var n = normal.Normalized();
        var newell = Newell(_loops3D.OrderByDescending(l => Newell(l).Length).First());
        if (n.Length < 0.5) n = newell.Normalized();
        Normal = n;
        Origin = _loops3D[0][0];

        var helper = Math.Abs(n.X) < 0.9 ? new SolidVec(1, 0, 0) : new SolidVec(0, 1, 0);
        _u = n.Cross(helper).Normalized();
        _v = n.Cross(_u);

        double outerArea = -1;
        var outerIndex = 0;
        double totalSigned = 0;
        for (var i = 0; i < _loops3D.Count; i++)
        {
            var flat = new double[_loops3D[i].Length * 2];
            for (var k = 0; k < _loops3D[i].Length; k++)
            {
                var d = _loops3D[i][k] - Origin;
                flat[2 * k] = d.Dot(_u);
                flat[2 * k + 1] = d.Dot(_v);
            }
            _loops2D.Add(flat);
            var a = Math.Abs(SignedArea(flat));
            if (a > outerArea) { outerArea = a; outerIndex = i; }
            totalSigned += a;
        }
        Area = Math.Max(0, 2 * outerArea - totalSigned); // outer minus holes
        Outer = _loops3D[outerIndex];
        Centroid = Centroid2D(_loops2D[outerIndex]);
    }

    private static SolidVec Newell(IReadOnlyList<SolidVec> loop)
    {
        double nx = 0, ny = 0, nz = 0;
        for (var i = 0; i < loop.Count; i++)
        {
            var a = loop[i];
            var b = loop[(i + 1) % loop.Count];
            nx += (a.Y - b.Y) * (a.Z + b.Z);
            ny += (a.Z - b.Z) * (a.X + b.X);
            nz += (a.X - b.X) * (a.Y + b.Y);
        }
        return new SolidVec(nx, ny, nz) * 0.5;
    }

    private static double SignedArea(double[] f)
    {
        double s = 0;
        var n = f.Length / 2;
        for (var i = 0; i < n; i++)
        {
            var j = (i + 1) % n;
            s += f[2 * i] * f[2 * j + 1] - f[2 * j] * f[2 * i + 1];
        }
        return s / 2;
    }

    private SolidVec Centroid2D(double[] f)
    {
        double a = 0, cx = 0, cy = 0;
        var n = f.Length / 2;
        for (var i = 0; i < n; i++)
        {
            var j = (i + 1) % n;
            var cross = f[2 * i] * f[2 * j + 1] - f[2 * j] * f[2 * i + 1];
            a += cross;
            cx += (f[2 * i] + f[2 * j]) * cross;
            cy += (f[2 * i + 1] + f[2 * j + 1]) * cross;
        }
        if (Math.Abs(a) < 1e-9)
        {
            // Degenerate loop: plain vertex average.
            for (var i = 0; i < n; i++) { cx += f[2 * i]; cy += f[2 * i + 1]; }
            return To3D(cx / n, cy / n);
        }
        return To3D(cx / (3 * a), cy / (3 * a));
    }

    private SolidVec To3D(double x, double y) => Origin + _u * x + _v * y;

    /// <summary>Signed distance from the face PLANE (positive on the normal's side).</summary>
    public double PlaneDistance(SolidVec p) => (p - Origin).Dot(Normal);

    /// <summary>True when p, projected on the face plane, falls inside the face (holes excluded).</summary>
    public bool ContainsProjected(SolidVec p)
    {
        var d = p - Origin;
        return Inside2D(d.Dot(_u), d.Dot(_v));
    }

    private bool Inside2D(double x, double y)
    {
        var inside = false;
        foreach (var f in _loops2D)
        {
            var n = f.Length / 2;
            for (int i = 0, j = n - 1; i < n; j = i++)
            {
                double xi = f[2 * i], yi = f[2 * i + 1], xj = f[2 * j], yj = f[2 * j + 1];
                if ((yi > y) != (yj > y) && x < (xj - xi) * (y - yi) / (yj - yi) + xi)
                    inside = !inside;
            }
        }
        return inside;
    }

    /// <summary>In-plane distance from p's projection to the face boundary (0 when inside).</summary>
    public double InPlaneDistance(SolidVec p)
    {
        var d = p - Origin;
        double x = d.Dot(_u), y = d.Dot(_v);
        if (Inside2D(x, y)) return 0;
        return EdgeDistance2D(x, y);
    }

    private double EdgeDistance2D(double x, double y)
    {
        var best = double.MaxValue;
        foreach (var f in _loops2D)
        {
            var n = f.Length / 2;
            for (int i = 0, j = n - 1; i < n; j = i++)
            {
                double ax = f[2 * j], ay = f[2 * j + 1], bx = f[2 * i], by = f[2 * i + 1];
                double ex = bx - ax, ey = by - ay;
                var len2 = ex * ex + ey * ey;
                var t = len2 < 1e-18 ? 0 : Math.Max(0, Math.Min(1, ((x - ax) * ex + (y - ay) * ey) / len2));
                double dx = ax + t * ex - x, dy = ay + t * ey - y;
                best = Math.Min(best, dx * dx + dy * dy);
            }
        }
        return Math.Sqrt(best);
    }

    /// <summary>3D distance from p to the face (a polygon with holes).</summary>
    public double Distance(SolidVec p)
    {
        var d = p - Origin;
        var h = d.Dot(Normal);
        double x = d.Dot(_u), y = d.Dot(_v);
        if (Inside2D(x, y)) return Math.Abs(h);
        var e = EdgeDistance2D(x, y);
        return Math.Sqrt(h * h + e * e);
    }

    /// <summary>
    /// Ray hit: the parameter t &gt; 0 where origin + t·dir crosses the face, or null.
    /// </summary>
    public double? Hit(SolidVec origin, SolidVec dir)
    {
        var denom = dir.Dot(Normal);
        if (Math.Abs(denom) < 1e-12) return null;
        var t = (Origin - origin).Dot(Normal) / denom;
        if (t <= 1e-9) return null;
        var q = origin + dir * t - Origin;
        return Inside2D(q.Dot(_u), q.Dot(_v)) ? t : (double?)null;
    }

    /// <summary>Points spread over the face: centres of an n×n grid on its bounding box, kept when inside.</summary>
    public List<SolidVec> Sample(int n)
    {
        double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
        foreach (var f in _loops2D)
        {
            for (var i = 0; i < f.Length / 2; i++)
            {
                minX = Math.Min(minX, f[2 * i]); maxX = Math.Max(maxX, f[2 * i]);
                minY = Math.Min(minY, f[2 * i + 1]); maxY = Math.Max(maxY, f[2 * i + 1]);
            }
        }
        var points = new List<SolidVec>();
        for (var i = 0; i < n; i++)
        {
            var x = minX + (i + 0.5) * (maxX - minX) / n;
            for (var j = 0; j < n; j++)
            {
                var y = minY + (j + 0.5) * (maxY - minY) / n;
                if (Inside2D(x, y)) points.Add(To3D(x, y));
            }
        }
        return points;
    }
}

/// <summary>
/// A part solid prepared for geometric queries — inside test (ray casting), distance to the
/// surface — built from <see cref="PartSolidGeometry"/> faces (live: Tekla's solid; mock: a box).
/// Faces are planar polygons with outward normals; nothing assumes the solid is convex.
/// </summary>
public sealed class SolidShape
{
    // A skewed direction so a ray rarely grazes an edge or runs inside a face.
    private static readonly SolidVec RayA = new SolidVec(0.5773, 0.5779, 0.5769).Normalized();
    private static readonly SolidVec RayB = new SolidVec(-0.4127, 0.6361, -0.6519).Normalized();

    public IReadOnlyList<ShapeFace> Faces { get; }
    public Point3D Min { get; }
    public Point3D Max { get; }

    /// <summary>True when the backend capped the face list: the shape is incomplete.</summary>
    public bool Truncated { get; set; }

    public SolidShape(IReadOnlyList<ShapeFace> faces)
    {
        Faces = faces;
        double minX = double.MaxValue, minY = double.MaxValue, minZ = double.MaxValue;
        double maxX = double.MinValue, maxY = double.MinValue, maxZ = double.MinValue;
        foreach (var f in faces)
        {
            foreach (var v in f.Outer)
            {
                minX = Math.Min(minX, v.X); minY = Math.Min(minY, v.Y); minZ = Math.Min(minZ, v.Z);
                maxX = Math.Max(maxX, v.X); maxY = Math.Max(maxY, v.Y); maxZ = Math.Max(maxZ, v.Z);
            }
        }
        Min = new Point3D(minX, minY, minZ);
        Max = new Point3D(maxX, maxY, maxZ);
    }

    /// <summary>Null when the solid has no usable face.</summary>
    public static SolidShape? FromSolid(PartSolidGeometry solid)
    {
        if (solid == null || !solid.Found || solid.Faces.Count == 0) return null;
        var faces = new List<ShapeFace>();
        foreach (var face in solid.Faces)
        {
            var loops = face.Loops
                .Select(l => (IReadOnlyList<SolidVec>)l.Vertices.Select(SolidVec.From).ToList())
                .Where(l => l.Count >= 3).ToList();
            if (loops.Count == 0) continue;
            try { faces.Add(new ShapeFace(SolidVec.From(face.Normal ?? new Point3D()), loops)); }
            catch (ArgumentException) { /* degenerate face */ }
        }
        return faces.Count < 4 ? null : new SolidShape(faces) { Truncated = solid.Truncated };
    }

    /// <summary>
    /// The six faces of a box swept from start to end: <paramref name="height"/> along
    /// <paramref name="up"/> (made perpendicular to the axis), <paramref name="width"/> across,
    /// centred on the axis. Outward normals, counter-clockwise loops seen from outside.
    /// </summary>
    public static IEnumerable<(Point3D Normal, List<Point3D> Loop)> OrientedBoxFaces(
        Point3D start, Point3D end, Point3D up, double width, double height)
    {
        var s = SolidVec.From(start);
        var e = SolidVec.From(end);
        var ax = (e - s).Normalized();
        var u = SolidVec.From(up);
        var zz = (u - ax * u.Dot(ax)).Normalized();
        if (zz.Length < 0.5)
        {
            var alt = Math.Abs(ax.X) < 0.9 ? new SolidVec(1, 0, 0) : new SolidVec(0, 1, 0);
            zz = (alt - ax * alt.Dot(ax)).Normalized();
        }
        var yy = zz.Cross(ax); // ax, yy, zz right-handed
        double hw = width / 2, hh = height / 2;
        SolidVec C(SolidVec p, double a, double b) => p + yy * a + zz * b;
        var s00 = C(s, -hw, -hh); var s10 = C(s, hw, -hh); var s11 = C(s, hw, hh); var s01 = C(s, -hw, hh);
        var e00 = C(e, -hw, -hh); var e10 = C(e, hw, -hh); var e11 = C(e, hw, hh); var e01 = C(e, -hw, hh);
        (Point3D, List<Point3D>) F(SolidVec n, params SolidVec[] loop) => (n.ToPoint(), loop.Select(v => v.ToPoint()).ToList());
        var neg = ax * -1;
        yield return F(neg, s00, s01, s11, s10);
        yield return F(ax, e00, e10, e11, e01);
        yield return F(zz * -1, s00, s10, e10, e00);
        yield return F(zz, s01, e01, e11, s11);
        yield return F(yy * -1, s00, e00, e01, s01);
        yield return F(yy, s10, s11, e11, e10);
    }

    /// <summary>
    /// The faces of a cross-section swept straight from start to end — any simple polygon, e.g. an
    /// H section. Section points are (W, H): W across, H along <paramref name="up"/> (made
    /// perpendicular to the axis), in the same frame as <see cref="OrientedBoxFaces"/>.
    /// </summary>
    public static IEnumerable<(Point3D Normal, List<Point3D> Loop)> ExtrudedFaces(
        Point3D start, Point3D end, Point3D up, IReadOnlyList<(double W, double H)> section)
    {
        var s = SolidVec.From(start);
        var e = SolidVec.From(end);
        var ax = (e - s).Normalized();
        var u = SolidVec.From(up);
        var zz = (u - ax * u.Dot(ax)).Normalized();
        if (zz.Length < 0.5)
        {
            var alt = Math.Abs(ax.X) < 0.9 ? new SolidVec(1, 0, 0) : new SolidVec(0, 1, 0);
            zz = (alt - ax * alt.Dot(ax)).Normalized();
        }
        var yy = zz.Cross(ax);

        // Counter-clockwise in (W, H): then the outward normal of edge a→b is (dH, −dW).
        var pts = section.ToList();
        double area = 0;
        for (var i = 0; i < pts.Count; i++)
        {
            var a = pts[i]; var b = pts[(i + 1) % pts.Count];
            area += a.W * b.H - b.W * a.H;
        }
        if (area < 0) pts.Reverse();

        SolidVec C(SolidVec p, (double W, double H) q) => p + yy * q.W + zz * q.H;
        Point3D[] Ring(SolidVec p) => pts.Select(q => C(p, q).ToPoint()).ToArray();
        var startRing = Ring(s);
        var endRing = Ring(e);
        yield return ((ax * -1).ToPoint(), startRing.Reverse().ToList());
        yield return (ax.ToPoint(), endRing.ToList());
        for (var i = 0; i < pts.Count; i++)
        {
            var j = (i + 1) % pts.Count;
            double dW = pts[j].W - pts[i].W, dH = pts[j].H - pts[i].H;
            var n = (yy * dH + zz * -dW).Normalized();
            yield return (n.ToPoint(), new List<Point3D> { startRing[i], startRing[j], endRing[j], endRing[i] });
        }
    }

    public static SolidShape Extruded(Point3D start, Point3D end, Point3D up, IReadOnlyList<(double W, double H)> section) =>
        FromFaces(ExtrudedFaces(start, end, up, section));

    private static SolidShape FromFaces(IEnumerable<(Point3D Normal, List<Point3D> Loop)> faces) =>
        new SolidShape(faces
            .Select(f => new ShapeFace(SolidVec.From(f.Normal), new[] { (IReadOnlyList<SolidVec>)f.Loop.Select(SolidVec.From).ToList() }))
            .ToList());

    /// <summary>
    /// Box around this solid in a frame of three orthonormal axes: (min, max) of the vertices along
    /// each. For a straight member with axis along its reference line this is the profile's
    /// bounding rectangle swept — its envelope.
    /// </summary>
    public (double Min, double Max)[] Extents(SolidVec a, SolidVec b, SolidVec c)
    {
        var axes = new[] { a, b, c };
        var result = new (double Min, double Max)[3];
        for (var k = 0; k < 3; k++)
        {
            var values = Vertices.Select(v => v.Dot(axes[k])).ToList();
            result[k] = (values.Min(), values.Max());
        }
        return result;
    }

    public static SolidShape OrientedBox(Point3D start, Point3D end, Point3D up, double width, double height) =>
        new SolidShape(OrientedBoxFaces(start, end, up, width, height)
            .Select(f => new ShapeFace(SolidVec.From(f.Normal), new[] { (IReadOnlyList<SolidVec>)f.Loop.Select(SolidVec.From).ToList() }))
            .ToList());

    public IEnumerable<SolidVec> Vertices => Faces.SelectMany(f => f.Outer);

    /// <summary>Inside test by ray casting; two skewed rays must agree, else the nearer surface decides.</summary>
    public bool Contains(Point3D p) => Contains(SolidVec.From(p));

    public bool Contains(SolidVec p)
    {
        if (p.X < Min.X - 1e-6 || p.Y < Min.Y - 1e-6 || p.Z < Min.Z - 1e-6 ||
            p.X > Max.X + 1e-6 || p.Y > Max.Y + 1e-6 || p.Z > Max.Z + 1e-6) return false;
        var a = Crossings(p, RayA) % 2 == 1;
        var b = Crossings(p, RayB) % 2 == 1;
        if (a == b) return a;
        // Disagreement = a ray grazed an edge: a third opinion.
        return Crossings(p, new SolidVec(-RayA.X, RayB.Y, RayA.Z).Normalized()) % 2 == 1;
    }

    private int Crossings(SolidVec p, SolidVec dir)
    {
        var count = 0;
        foreach (var f in Faces)
            if (f.Hit(p, dir).HasValue) count++;
        return count;
    }

    public double DistanceToSurface(Point3D p) => DistanceToSurface(SolidVec.From(p));

    public double DistanceToSurface(SolidVec p)
    {
        var best = double.MaxValue;
        foreach (var f in Faces)
        {
            // A face cannot be nearer than its plane.
            if (Math.Abs(f.PlaneDistance(p)) >= best) continue;
            best = Math.Min(best, f.Distance(p));
        }
        return best;
    }

    /// <summary>Negative inside (penetration depth), positive outside (clearance).</summary>
    public double SignedDistance(Point3D p) => SignedDistance(SolidVec.From(p));

    public double SignedDistance(SolidVec p)
    {
        var d = DistanceToSurface(p);
        return Contains(p) ? -d : d;
    }

    /// <summary>Distance between this shape's AABB and a point (0 inside the box).</summary>
    public double BoxDistance(SolidVec p)
    {
        double dx = Math.Max(0, Math.Max(Min.X - p.X, p.X - Max.X));
        double dy = Math.Max(0, Math.Max(Min.Y - p.Y, p.Y - Max.Y));
        double dz = Math.Max(0, Math.Max(Min.Z - p.Z, p.Z - Max.Z));
        return Math.Sqrt(dx * dx + dy * dy + dz * dz);
    }

    /// <summary>True when the two AABBs overlap by more than <paramref name="margin"/> on every axis.</summary>
    public bool BoxOverlaps(SolidShape other, double margin) =>
        Math.Min(Max.X, other.Max.X) - Math.Max(Min.X, other.Min.X) > margin &&
        Math.Min(Max.Y, other.Max.Y) - Math.Max(Min.Y, other.Min.Y) > margin &&
        Math.Min(Max.Z, other.Max.Z) - Math.Max(Min.Z, other.Min.Z) > margin;
}
