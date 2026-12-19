using System;
using System.Linq;
using TeklaMcp.Core.Geometry;
using TeklaMcp.Core.Models;

namespace TeklaMcp.Core.Checks;

/// <summary>How two solids overlap.</summary>
public sealed class ClashMeasure
{
    public bool Clash { get; set; }

    /// <summary>
    /// Penetration depth, mm: the deepest vertex of one solid inside the other, or — for members
    /// crossing without a vertex inside — the deepest sample point of the overlap.
    /// </summary>
    public double DepthMm { get; set; }

    /// <summary>Overlap volume on a sample grid, mm³ (an estimate).</summary>
    public double VolumeMm3 { get; set; }

    /// <summary>Centre of the overlap samples (or the deepest vertex).</summary>
    public Point3D? Location { get; set; }
}

/// <summary>
/// Solid–solid overlap by sampling, Tekla-free. Two sources, the larger depth wins:
/// vertices of each solid inside the other (exact for an embedded end), and a grid of points over
/// the intersection of the two boxes (catches members crossing with no vertex inside, and gives
/// the volume). Contact (faces touching) is not a clash: depth must exceed the tolerance.
/// </summary>
public static class ClashMath
{
    public const int DefaultGrid = 16;

    public static ClashMeasure Measure(SolidShape a, SolidShape b, double toleranceMm, int grid = DefaultGrid)
    {
        var result = new ClashMeasure();
        double minX = Math.Max(a.Min.X, b.Min.X), maxX = Math.Min(a.Max.X, b.Max.X);
        double minY = Math.Max(a.Min.Y, b.Min.Y), maxY = Math.Min(a.Max.Y, b.Max.Y);
        double minZ = Math.Max(a.Min.Z, b.Min.Z), maxZ = Math.Min(a.Max.Z, b.Max.Z);
        if (maxX - minX <= toleranceMm * 0.5 || maxY - minY <= toleranceMm * 0.5 || maxZ - minZ <= toleranceMm * 0.5)
            return result;

        double depth = 0;
        SolidVec? deepest = null;

        void Vertices(SolidShape from, SolidShape into)
        {
            foreach (var v in from.Vertices.Distinct())
            {
                if (into.BoxDistance(v) > 0 || !into.Contains(v)) continue;
                var d = into.DistanceToSurface(v);
                if (d > depth) { depth = d; deepest = v; }
            }
        }
        Vertices(a, b);
        Vertices(b, a);

        double sx = (maxX - minX) / grid, sy = (maxY - minY) / grid, sz = (maxZ - minZ) / grid;
        var cell = sx * sy * sz;
        double volume = 0, cx = 0, cy = 0, cz = 0;
        var count = 0;
        for (var i = 0; i < grid; i++)
        {
            var x = minX + (i + 0.5) * sx;
            for (var j = 0; j < grid; j++)
            {
                var y = minY + (j + 0.5) * sy;
                for (var k = 0; k < grid; k++)
                {
                    var p = new SolidVec(x, y, minZ + (k + 0.5) * sz);
                    if (!a.Contains(p) || !b.Contains(p)) continue;
                    volume += cell;
                    count++;
                    cx += p.X; cy += p.Y; cz += p.Z;
                    var d = Math.Min(a.DistanceToSurface(p), b.DistanceToSurface(p));
                    if (d > depth) { depth = d; deepest ??= p; }
                }
            }
        }

        result.DepthMm = Math.Round(depth, 1);
        result.VolumeMm3 = volume;
        result.Clash = depth > toleranceMm;
        if (count > 0) result.Location = SolidMath.Round(new Point3D(cx / count, cy / count, cz / count), 0);
        else if (deepest is SolidVec v) result.Location = SolidMath.Round(v.ToPoint(), 0);
        return result;
    }
}
