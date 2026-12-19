using System;
using TeklaMcp.Core.Models;

namespace TeklaMcp.Core.Structure;

/// <summary>Small vector helpers on <see cref="Point3D"/> (global millimetres).</summary>
public static class Vec
{
    public static Point3D Add(Point3D a, Point3D b) => new Point3D(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
    public static Point3D Sub(Point3D a, Point3D b) => new Point3D(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
    public static Point3D Scale(Point3D a, double k) => new Point3D(a.X * k, a.Y * k, a.Z * k);
    public static double Dot(Point3D a, Point3D b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z;

    public static Point3D Cross(Point3D a, Point3D b) =>
        new Point3D(a.Y * b.Z - a.Z * b.Y, a.Z * b.X - a.X * b.Z, a.X * b.Y - a.Y * b.X);

    public static double Norm(Point3D a) => Math.Sqrt(Dot(a, a));
    public static double Distance(Point3D a, Point3D b) => Norm(Sub(a, b));

    public static Point3D? Unit(Point3D a)
    {
        var n = Norm(a);
        return n < 1e-9 ? null : Scale(a, 1 / n);
    }

    public static Point3D Copy(Point3D a) => new Point3D(a.X, a.Y, a.Z);

    public static Point3D Round(Point3D a, int digits = 2) =>
        new Point3D(Math.Round(a.X, digits), Math.Round(a.Y, digits), Math.Round(a.Z, digits));

    public static bool Inside(Box3D box, Point3D p, double tolerance) =>
        p.X >= box.Min.X - tolerance && p.X <= box.Max.X + tolerance &&
        p.Y >= box.Min.Y - tolerance && p.Y <= box.Max.Y + tolerance &&
        p.Z >= box.Min.Z - tolerance && p.Z <= box.Max.Z + tolerance;

    public static bool Overlaps(Box3D a, Box3D b) =>
        a.Min.X <= b.Max.X && a.Max.X >= b.Min.X &&
        a.Min.Y <= b.Max.Y && a.Max.Y >= b.Min.Y &&
        a.Min.Z <= b.Max.Z && a.Max.Z >= b.Min.Z;

    /// <summary>
    /// Distances along a ray (origin + t·dir, dir unit, 0 ≤ t ≤ maxDistance) where it enters and
    /// leaves <paramref name="box"/>; null when it misses.
    /// </summary>
    public static (double Enter, double Exit)? RayBox(Point3D origin, Point3D dir, Box3D box, double maxDistance)
    {
        double tMin = 0, tMax = maxDistance;
        if (!Slab(origin.X, dir.X, box.Min.X, box.Max.X, ref tMin, ref tMax)) return null;
        if (!Slab(origin.Y, dir.Y, box.Min.Y, box.Max.Y, ref tMin, ref tMax)) return null;
        if (!Slab(origin.Z, dir.Z, box.Min.Z, box.Max.Z, ref tMin, ref tMax)) return null;
        return (tMin, tMax);
    }

    private static bool Slab(double o, double d, double min, double max, ref double tMin, ref double tMax)
    {
        if (Math.Abs(d) < 1e-12) return o >= min && o <= max;
        var t1 = (min - o) / d;
        var t2 = (max - o) / d;
        if (t1 > t2) { var t = t1; t1 = t2; t2 = t; }
        tMin = Math.Max(tMin, t1);
        tMax = Math.Min(tMax, t2);
        return tMin <= tMax;
    }
}
