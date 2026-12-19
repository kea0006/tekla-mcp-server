using System;
using System.Collections.Generic;
using System.Linq;
using TeklaMcp.Core.Geometry;
using TeklaMcp.Core.Models;

namespace TeklaMcp.Core.Structure;

/// <summary>
/// Bolt group from wanted positions (lot 3d): picks the group frame (origin = first bolt, x
/// towards the farthest bolt, bolt axis = z) and each bolt's local (x, y); after Tekla inserted
/// the group, <see cref="Compare"/> and <see cref="UniformOffset"/> say whether it landed where
/// asked — a field report saw every bolt ~32 mm off the base line for no visible reason.
/// </summary>
public static class BoltLayout
{
    public sealed class Frame
    {
        public Point3D Origin { get; set; } = new Point3D();
        public Point3D X { get; set; } = new Point3D();
        public Point3D Y { get; set; } = new Point3D();
        public Point3D Z { get; set; } = new Point3D();
        public List<double[]> Local { get; set; } = new List<double[]>();
        public List<string> Warnings { get; set; } = new List<string>();

        public Point3D ToGlobal(double x, double y) =>
            Vec.Add(Origin, Vec.Add(Vec.Scale(X, x), Vec.Scale(Y, y)));
    }

    public static Frame Plan(IReadOnlyList<Point3D> positions, Point3D axis)
    {
        if (positions == null || positions.Count == 0) throw new ArgumentException("Give at least one bolt position.");
        var z = Vec.Unit(axis) ?? throw new ArgumentException("The bolt axis is zero.");
        var origin = positions[0];
        Point3D? x = null;
        var far = 0.0;
        foreach (var p in positions.Skip(1))
        {
            var d = Vec.Sub(p, origin);
            var inPlane = Vec.Sub(d, Vec.Scale(z, Vec.Dot(d, z)));
            var length = Vec.Norm(inPlane);
            if (length > far + 1e-6)
            {
                far = length;
                x = Vec.Scale(inPlane, 1 / length);
            }
        }
        if (x == null || far < 1e-3)
        {
            var g = Math.Abs(z.X) < 0.9 ? new Point3D(1, 0, 0) : new Point3D(0, 1, 0);
            x = Vec.Unit(Vec.Sub(g, Vec.Scale(z, Vec.Dot(g, z))))!;
        }
        var frame = new Frame { Origin = Vec.Copy(origin), X = x, Z = z, Y = Vec.Unit(Vec.Cross(z, x))! };
        var offPlane = 0;
        foreach (var p in positions)
        {
            var d = Vec.Sub(p, origin);
            frame.Local.Add(new[] { Math.Round(Vec.Dot(d, frame.X), 2), Math.Round(Vec.Dot(d, frame.Y), 2) });
            if (Math.Abs(Vec.Dot(d, z)) > 1) offPlane++;
        }
        if (offPlane > 0)
            frame.Warnings.Add(offPlane + " position(s) are not in the plane through the first bolt perpendicular to the axis: " +
                               "they are projected on it (a bolt group lies in one plane).");
        return frame;
    }

    /// <summary>Each requested position against the nearest actual bolt.</summary>
    public static List<BoltPositionCheck> Compare(IReadOnlyList<Point3D> requested, IReadOnlyList<Point3D> actual)
    {
        var free = actual.ToList();
        var checks = new List<BoltPositionCheck>();
        for (var i = 0; i < requested.Count; i++)
        {
            var check = new BoltPositionCheck { Index = i, Requested = Vec.Round(requested[i]) };
            if (free.Count > 0)
            {
                var nearest = free.OrderBy(a => Vec.Distance(a, requested[i])).First();
                free.Remove(nearest);
                check.Actual = Vec.Round(nearest);
                check.DeviationMm = Math.Round(Vec.Distance(nearest, requested[i]), 2);
            }
            checks.Add(check);
        }
        return checks;
    }

    /// <summary>
    /// The offset every bolt got when the whole group landed shifted by the same vector (spread
    /// under 1 mm, size over 0.5 mm); null otherwise. Compares bolts in the order given.
    /// </summary>
    public static Point3D? UniformOffset(IReadOnlyList<Point3D> requested, IReadOnlyList<Point3D> actualInOrder)
    {
        if (requested.Count == 0 || requested.Count != actualInOrder.Count) return null;
        var deltas = requested.Select((r, i) => Vec.Sub(actualInOrder[i], r)).ToList();
        var mean = new Point3D(deltas.Average(d => d.X), deltas.Average(d => d.Y), deltas.Average(d => d.Z));
        if (Vec.Norm(mean) <= 0.5) return null;
        return deltas.All(d => Vec.Distance(d, mean) < 1) ? Vec.Round(mean) : null;
    }

    /// <summary>
    /// Pairs each requested bolt with the actual bolt in the SAME order Tekla lists them when
    /// possible (an XY list keeps the order), else with the nearest one.
    /// </summary>
    public static List<Point3D> InRequestOrder(IReadOnlyList<Point3D> requested, IReadOnlyList<Point3D> actual) =>
        actual.Count == requested.Count ? actual.ToList() : Compare(requested, actual).Select(c => c.Actual ?? c.Requested).ToList();
}

/// <summary>Concentric offset of a three-point arc (lot 3e).</summary>
public static class ArcOffset
{
    /// <summary>
    /// Moves start, arc point and end radially to the concentric circle <paramref name="distance"/>
    /// mm inside (towards the centre) or outside: each point keeps its angle, so the arc point
    /// stays the same fraction of the sweep.
    /// </summary>
    public static ArcOffsetPlan Plan(Point3D start, Point3D arcPoint, Point3D end, double distance, bool inward)
    {
        var center = CurveMath.Circumcenter(start, arcPoint, end)
                     ?? throw new ArgumentException("The three points are in a straight line: this is not an arc.");
        var radius = Vec.Distance(start, center);
        var newRadius = inward ? radius - distance : radius + distance;
        if (newRadius <= 1)
            throw new ArgumentException("An offset of " + distance + " mm inwards does not fit a radius of " +
                                        Math.Round(radius, 1) + " mm.");
        var k = newRadius / radius;
        Point3D Move(Point3D p) => Vec.Round(Vec.Add(center, Vec.Scale(Vec.Sub(p, center), k)), 3);
        return new ArcOffsetPlan
        {
            DistanceMm = distance,
            Direction = inward ? "inward" : "outward",
            Before = new List<Point3D> { Vec.Round(start, 3), Vec.Round(arcPoint, 3), Vec.Round(end, 3) },
            After = new List<Point3D> { Move(start), Move(arcPoint), Move(end) },
            Center = Vec.Round(center, 3),
            RadiusBefore = Math.Round(radius, 3),
            RadiusAfter = Math.Round(newRadius, 3),
        };
    }
}
