using System;
using System.Collections.Generic;
using System.Linq;
using TeklaMcp.Core.Models;

namespace TeklaMcp.Core.Structure;

/// <summary>
/// An oriented box: a part's solid bounded in the part's own coordinate system. A long timber or a
/// plate laid on a slope has an axis-aligned box much bigger than itself; its oriented box is tight,
/// so two of them prove most box overlaps clear without a single ray (separating axis test).
/// </summary>
public sealed class Obb
{
    public Point3D Center { get; set; } = new Point3D();
    /// <summary>Three orthonormal axes, global.</summary>
    public Point3D[] Axes { get; set; } = { new Point3D(1, 0, 0), new Point3D(0, 1, 0), new Point3D(0, 0, 1) };
    /// <summary>Half extents along <see cref="Axes"/>.</summary>
    public double[] Half { get; set; } = new double[3];

    public double Volume => 8 * Half[0] * Half[1] * Half[2];

    public static Obb FromBox(Box3D box) => new Obb
    {
        Center = new Point3D((box.Min.X + box.Max.X) / 2, (box.Min.Y + box.Max.Y) / 2, (box.Min.Z + box.Max.Z) / 2),
        Half = new[] { (box.Max.X - box.Min.X) / 2, (box.Max.Y - box.Min.Y) / 2, (box.Max.Z - box.Min.Z) / 2 },
    };

    /// <summary>
    /// From a local frame (origin, x and y axes, not necessarily unit) and the solid's box in that frame.
    /// Null when the axes are degenerate.
    /// </summary>
    public static Obb? FromFrame(Point3D origin, Point3D axisX, Point3D axisY, Box3D local)
    {
        var x = Vec.Unit(axisX);
        var zRaw = x == null ? null : Vec.Cross(x, axisY);
        var z = zRaw == null ? null : Vec.Unit(zRaw);
        if (x == null || z == null) return null;
        var y = Vec.Cross(z, x);
        var c = new Point3D((local.Min.X + local.Max.X) / 2, (local.Min.Y + local.Max.Y) / 2, (local.Min.Z + local.Max.Z) / 2);
        return new Obb
        {
            Center = Vec.Add(origin, Vec.Add(Vec.Scale(x, c.X), Vec.Add(Vec.Scale(y, c.Y), Vec.Scale(z, c.Z)))),
            Axes = new[] { x, y, z },
            Half = new[] { (local.Max.X - local.Min.X) / 2, (local.Max.Y - local.Min.Y) / 2, (local.Max.Z - local.Min.Z) / 2 },
        };
    }

    public Point3D ToLocal(Point3D p)
    {
        var d = Vec.Sub(p, Center);
        return new Point3D(Vec.Dot(d, Axes[0]), Vec.Dot(d, Axes[1]), Vec.Dot(d, Axes[2]));
    }

    public Point3D ToGlobal(Point3D local) =>
        Vec.Add(Center, Vec.Add(Vec.Scale(Axes[0], local.X), Vec.Add(Vec.Scale(Axes[1], local.Y), Vec.Scale(Axes[2], local.Z))));

    public IEnumerable<Point3D> Corners()
    {
        foreach (var sx in new[] { -1, 1 })
        foreach (var sy in new[] { -1, 1 })
        foreach (var sz in new[] { -1, 1 })
            yield return ToGlobal(new Point3D(sx * Half[0], sy * Half[1], sz * Half[2]));
    }

    /// <summary>This box in its own frame: [-half, +half].</summary>
    public Box3D LocalBox() => new Box3D(new Point3D(-Half[0], -Half[1], -Half[2]), new Point3D(Half[0], Half[1], Half[2]));

    /// <summary>The axis-aligned box, in THIS frame, of another oriented box.</summary>
    public Box3D LocalBoxOf(Obb other)
    {
        var pts = other.Corners().Select(ToLocal).ToList();
        return new Box3D(new Point3D(pts.Min(p => p.X), pts.Min(p => p.Y), pts.Min(p => p.Z)),
                         new Point3D(pts.Max(p => p.X), pts.Max(p => p.Y), pts.Max(p => p.Z)));
    }

    /// <summary>Separating axis test: true when the boxes are more than <paramref name="tol"/> apart.</summary>
    public static bool Separated(Obb a, Obb b, double tol)
    {
        var axes = new List<Point3D>(15);
        axes.AddRange(a.Axes);
        axes.AddRange(b.Axes);
        foreach (var u in a.Axes)
        foreach (var v in b.Axes)
        {
            var c = Vec.Cross(u, v);
            if (Vec.Norm(c) > 1e-6) axes.Add(Vec.Unit(c)!);
        }
        var d = Vec.Sub(b.Center, a.Center);
        foreach (var axis in axes)
        {
            double ra = 0, rb = 0;
            for (var i = 0; i < 3; i++)
            {
                ra += a.Half[i] * Math.Abs(Vec.Dot(a.Axes[i], axis));
                rb += b.Half[i] * Math.Abs(Vec.Dot(b.Axes[i], axis));
            }
            if (Math.Abs(Vec.Dot(d, axis)) > ra + rb + tol) return true;
        }
        return false;
    }
}
