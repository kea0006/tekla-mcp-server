using System;
using System.Collections.Generic;
using System.Linq;
using TeklaMcp.Core.Models;
using TeklaMcp.Core.Structure;

namespace TeklaMcp.Core.Geometry;

/// <summary>
/// A part's solid held in memory as planar faces (outer and inner loops): rays and plane sections are computed
/// here instead of asking Tekla ray by ray (one Solid.Intersect call costs ~0.25 ms of remoting, live on 2026).
/// </summary>
public sealed class FaceSolid
{
    private sealed class Face
    {
        public Point3D Normal = new Point3D();
        public double D;
        public int U, V;
        public double MinU, MaxU, MinV, MaxV;
        public List<double[]> Us = new List<double[]>();
        public List<double[]> Vs = new List<double[]>();
        public List<List<Point3D>> Loops = new List<List<Point3D>>();
    }

    private readonly List<Face> _faces = new List<Face>();

    public int FaceCount => _faces.Count;

    public IEnumerable<Point3D> Vertices => _faces.SelectMany(f => f.Loops.SelectMany(l => l));

    /// <summary>Outward normal and loops of each face.</summary>
    public IEnumerable<(Point3D Normal, List<List<Point3D>> Loops)> Faces => _faces.Select(f => (f.Normal, f.Loops));

    public static FaceSolid From(PartSolidGeometry solid)
    {
        var s = new FaceSolid();
        foreach (var f in solid.Faces) s.Add(f.Normal, f.Loops.Select(l => l.Vertices));
        return s;
    }

    public static FaceSolid FromBox(Box3D box)
    {
        var s = new FaceSolid();
        foreach (var (n, loop) in SolidMath.BoxFaces(box.Min, box.Max)) s.Add(n, new[] { loop });
        return s;
    }

    public void Add(Point3D normal, IEnumerable<IEnumerable<Point3D>> loops)
    {
        var face = new Face { Loops = loops.Select(l => l.ToList()).Where(l => l.Count >= 3).ToList() };
        if (face.Loops.Count == 0) return;
        // The plane comes from the vertices (Newell on the largest loop); the given normal only orients it.
        Point3D? best = null;
        var bestArea = 0.0;
        List<Point3D>? outer = null;
        foreach (var l in face.Loops)
        {
            var n = Newell(l);
            var area = Vec.Norm(n);
            if (area > bestArea) { bestArea = area; best = n; outer = l; }
        }
        var unit = best == null ? null : Vec.Unit(best);
        if (unit == null || outer == null || bestArea < 1e-6) return; // sliver without area: no ray can cross it
        if (Vec.Dot(unit, normal) < 0) unit = Vec.Scale(unit, -1);
        face.Normal = unit;
        face.D = outer.Average(p => Vec.Dot(unit, p));
        double ax = Math.Abs(unit.X), ay = Math.Abs(unit.Y), az = Math.Abs(unit.Z);
        var drop = ax >= ay && ax >= az ? 0 : ay >= az ? 1 : 2;
        face.U = (drop + 1) % 3;
        face.V = (drop + 2) % 3;
        foreach (var l in face.Loops)
        {
            face.Us.Add(l.Select(p => Get(p, face.U)).ToArray());
            face.Vs.Add(l.Select(p => Get(p, face.V)).ToArray());
        }
        face.MinU = face.Us.Min(a => a.Min());
        face.MaxU = face.Us.Max(a => a.Max());
        face.MinV = face.Vs.Min(a => a.Min());
        face.MaxV = face.Vs.Max(a => a.Max());
        _faces.Add(face);
    }

    /// <summary>Distances along origin + t·dir (0 ≤ t ≤ max) where the line crosses the surface; edges may be reported twice.</summary>
    public List<double> Hits(Point3D origin, Point3D dir, double max)
    {
        const double edge = 1e-4;
        var list = new List<double>();
        foreach (var f in _faces)
        {
            var dn = Vec.Dot(f.Normal, dir);
            if (Math.Abs(dn) < 1e-9) continue;
            var t = (f.D - Vec.Dot(f.Normal, origin)) / dn;
            if (t < 0 || t > max) continue;
            double u = Get(origin, f.U) + t * Get(dir, f.U), v = Get(origin, f.V) + t * Get(dir, f.V);
            if (u < f.MinU - edge || u > f.MaxU + edge || v < f.MinV - edge || v > f.MaxV + edge) continue;
            if (Contains(f, u, v, edge)) list.Add(t);
        }
        return list;
    }

    private static bool Contains(Face f, double u, double v, double tol)
    {
        var inside = false;
        for (var k = 0; k < f.Us.Count; k++)
        {
            var us = f.Us[k];
            var vs = f.Vs[k];
            for (int i = 0, j = us.Length - 1; i < us.Length; j = i++)
            {
                if (OnEdge(u, v, us[i], vs[i], us[j], vs[j], tol)) return true;
                if ((vs[i] > v) != (vs[j] > v) && u < (us[j] - us[i]) * (v - vs[i]) / (vs[j] - vs[i]) + us[i]) inside = !inside;
            }
        }
        return inside;
    }

    private static bool OnEdge(double u, double v, double au, double av, double bu, double bv, double tol)
    {
        if (u < Math.Min(au, bu) - tol || u > Math.Max(au, bu) + tol || v < Math.Min(av, bv) - tol || v > Math.Max(av, bv) + tol) return false;
        double du = bu - au, dv = bv - av;
        var len = Math.Sqrt(du * du + dv * dv);
        return len < 1e-12 || Math.Abs((u - au) * dv - (v - av) * du) / len <= tol;
    }

    /// <summary>
    /// Closed contours of the solid in a plane (largest first, collinear points removed). The plane is moved by a
    /// few hundredths of a millimetre so it does not run through vertices.
    /// </summary>
    public List<List<Point3D>> Section(Point3D point, Point3D normal)
    {
        foreach (var nudge in new[] { 0.0137, -0.0171, 0.0311, -0.0473 })
        {
            var loops = Slice(point, normal, nudge, out var open);
            if (open == 0 && loops.Count > 0) return loops;
        }
        return Slice(point, normal, 0.0137, out _);
    }

    private List<List<Point3D>> Slice(Point3D point, Point3D normal, double nudge, out int open)
    {
        open = 0;
        var n = Vec.Unit(normal) ?? throw new ArgumentException("The section plane has no normal.");
        var d = Vec.Dot(n, point) + nudge;
        var segments = new List<(Point3D A, Point3D B)>();
        foreach (var f in _faces)
        {
            var line = Vec.Cross(n, f.Normal);
            if (Vec.Norm(line) < 1e-7) continue;
            var hits = new List<Point3D>();
            foreach (var l in f.Loops)
                for (var i = 0; i < l.Count; i++)
                {
                    var a = l[i];
                    var b = l[(i + 1) % l.Count];
                    var da = Vec.Dot(n, a) - d;
                    var db = Vec.Dot(n, b) - d;
                    if ((da > 0) == (db > 0)) continue;
                    hits.Add(Vec.Add(a, Vec.Scale(Vec.Sub(b, a), da / (da - db))));
                }
            hits = hits.OrderBy(p => Vec.Dot(p, line)).ToList();
            for (var i = 0; i + 1 < hits.Count; i += 2)
                if (Vec.Distance(hits[i], hits[i + 1]) > 1e-4) segments.Add((hits[i], hits[i + 1]));
        }
        var loops = new List<List<Point3D>>();
        while (segments.Count > 0)
        {
            var (a, b) = segments[segments.Count - 1];
            segments.RemoveAt(segments.Count - 1);
            var chain = new List<Point3D> { a, b };
            while (Vec.Distance(chain[0], chain[chain.Count - 1]) > 0.02 && segments.Count > 0)
            {
                var tail = chain[chain.Count - 1];
                var bestIndex = -1;
                var best = 0.5;
                var flip = false;
                for (var i = 0; i < segments.Count; i++)
                {
                    var da = Vec.Distance(tail, segments[i].A);
                    var db = Vec.Distance(tail, segments[i].B);
                    if (da < best) { best = da; bestIndex = i; flip = false; }
                    if (db < best) { best = db; bestIndex = i; flip = true; }
                }
                if (bestIndex < 0) break;
                chain.Add(flip ? segments[bestIndex].A : segments[bestIndex].B);
                segments.RemoveAt(bestIndex);
            }
            if (Vec.Distance(chain[0], chain[chain.Count - 1]) > 0.5) { open++; continue; }
            chain.RemoveAt(chain.Count - 1);
            chain = DropCollinear(chain);
            if (chain.Count >= 3) loops.Add(chain);
        }
        return loops.OrderByDescending(l => Vec.Norm(Newell(l))).ToList();
    }

    /// <summary>Separate bodies in the solid (faces joined by shared vertices): 2 means the part was cut in two.</summary>
    public int Bodies()
    {
        var parent = Enumerable.Range(0, _faces.Count).ToArray();
        int Find(int i) { while (parent[i] != i) i = parent[i] = parent[parent[i]]; return i; }
        var seen = new Dictionary<(long, long, long), int>();
        for (var i = 0; i < _faces.Count; i++)
            foreach (var p in _faces[i].Loops.SelectMany(l => l))
            {
                var key = ((long)Math.Round(p.X * 10), (long)Math.Round(p.Y * 10), (long)Math.Round(p.Z * 10));
                if (seen.TryGetValue(key, out var other)) parent[Find(i)] = Find(other);
                else seen[key] = i;
            }
        return Enumerable.Range(0, _faces.Count).Count(i => Find(i) == i);
    }

    /// <summary>Volume, mm³ (divergence theorem over the faces).</summary>
    public double Volume()
    {
        var v = 0.0;
        foreach (var f in _faces)
        {
            // Outer minus holes: loop areas are signed by nesting (largest loop first).
            var areas = f.Loops.Select(l => Vec.Norm(Newell(l)) / 2).OrderByDescending(a => a).ToList();
            v += f.D * (2 * areas[0] - areas.Sum()) / 3;
        }
        return Math.Abs(v);
    }

    private static List<Point3D> DropCollinear(List<Point3D> loop)
    {
        var list = new List<Point3D>(loop);
        for (var i = 0; i < list.Count && list.Count > 3;)
        {
            var a = list[(i + list.Count - 1) % list.Count];
            var b = list[(i + 1) % list.Count];
            var ab = Vec.Sub(b, a);
            var len = Vec.Norm(ab);
            var off = len < 1e-9 ? 0 : Vec.Norm(Vec.Cross(ab, Vec.Sub(list[i], a))) / len;
            if (off < 0.02) list.RemoveAt(i); else i++;
        }
        return list;
    }

    private static Point3D Newell(List<Point3D> l)
    {
        double x = 0, y = 0, z = 0;
        var o = l[0];
        for (var i = 0; i < l.Count; i++)
        {
            var c = Vec.Cross(Vec.Sub(l[i], o), Vec.Sub(l[(i + 1) % l.Count], o));
            x += c.X; y += c.Y; z += c.Z;
        }
        return new Point3D(x, y, z);
    }

    private static double Get(Point3D p, int k) => k == 0 ? p.X : k == 1 ? p.Y : p.Z;
}
