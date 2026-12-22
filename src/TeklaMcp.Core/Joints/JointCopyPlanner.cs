using System;
using System.Collections.Generic;
using System.Linq;
using TeklaMcp.Core.Models;
using TeklaMcp.Core.Structure;

namespace TeklaMcp.Core.Joints;

/// <summary>A rigid move, possibly mirrored: from the source joint's axes to the target's.</summary>
public sealed class JointTransform
{
    public Point3D From = new Point3D(), To = new Point3D();
    public Point3D[] S = new Point3D[3], T = new Point3D[3];
    public Point3D Vector(Point3D v) => Vec.Add(Vec.Scale(T[0], Vec.Dot(v, S[0])), Vec.Add(Vec.Scale(T[1], Vec.Dot(v, S[1])), Vec.Scale(T[2], Vec.Dot(v, S[2]))));
    public Point3D Point(Point3D p) => Vec.Add(To, Vector(Vec.Sub(p, From)));
    public bool Mirrored => Vec.Dot(Vec.Cross(T[0], T[1]), T[2]) * Vec.Dot(Vec.Cross(S[0], S[1]), S[2]) < 0;
}

/// <summary>
/// tekla_copy_joint: finds the pairs (A', B') placed like the validated joint's pair (A, B) and moves the joint there.
/// A' carries the frame (its axis, its section); B' must then fall where B is, within the tolerances.
/// </summary>
public static class JointCopyPlanner
{
    private sealed class Pose
    {
        public Point3D Node = new Point3D();
        /// <summary>A's direction, A's depth, A's width; B's direction away from the joint, B's depth, B's width, B's end.</summary>
        public Point3D A = new Point3D(), Ua = new Point3D(), Wa = new Point3D(), B = new Point3D(), Ub = new Point3D(), Wb = new Point3D(), End = new Point3D();
        public double Reach;
        public bool AtAEnd;
    }

    public static List<(JointCopySite Site, JointSpec Joint)> Find(JointSource source, IReadOnlyList<JointMember> membersA, IReadOnlyList<JointMember> membersB,
        double angleTolerance, double positionTolerance)
    {
        var r = new List<(JointCopySite, JointSpec)>();
        if (source.A.Curved) throw new ArgumentException(source.A.Name + " est cintré : la recopie se repère sur une pièce A droite (donne la pièce droite en A).");
        var poses = new[] { true, false }.Select(end => PoseOf(source.A, source.B, end)).Where(p => p != null).Select(p => p!).OrderBy(p => p.Reach).ToList();
        if (poses.Count == 0) throw new ArgumentException("Les deux pièces modèles sont parallèles et éloignées : assemblage non reconnu.");
        var from = poses[0];
        foreach (var a in membersA.Where(m => !m.Curved))
        foreach (var b in membersB)
        {
            if (Same(a.Guid, b.Guid) || (Same(a.Guid, source.A.Guid) && Same(b.Guid, source.B.Guid))) continue;
            (double Angle, double Distance, JointTransform T)? best = null;
            foreach (var end in new[] { true, false })
            {
                var to = PoseOf(a, b, end);
                if (to == null || Math.Abs(to.Reach - from.Reach) > positionTolerance + 1) continue;
                if (from.AtAEnd != to.AtAEnd && from.AtAEnd) continue; // a joint at A's end is not one along A
                foreach (var s in new[] { 1, -1 })
                foreach (var u in Flips(a.ProfileType, true))
                foreach (var w in Flips(a.ProfileType, false))
                {
                    var t = new JointTransform
                    {
                        From = from.Node, To = to.Node, S = new[] { from.A, from.Ua, from.Wa },
                        T = new[] { Vec.Scale(to.A, s), Vec.Scale(to.Ua, u), Vec.Scale(to.Wa, w) },
                    };
                    var angle = Angle(t.Vector(from.B), to.B);
                    // B's section must land on itself, allowing the flips its own symmetry allows.
                    angle = Math.Max(angle, Flips(b.ProfileType, true).Min(f => Angle(t.Vector(from.Ub), Vec.Scale(to.Ub, f))));
                    angle = Math.Max(angle, Flips(b.ProfileType, false).Min(f => Angle(t.Vector(from.Wb), Vec.Scale(to.Wb, f))));
                    var distance = Vec.Distance(t.Point(from.End), to.End);
                    if (angle > angleTolerance || distance > positionTolerance) continue;
                    // The straight copy is preferred to a mirrored one of the same quality.
                    var cost = angle + distance + (t.Mirrored ? 0.01 : 0);
                    if (best == null || cost < best.Value.Angle + best.Value.Distance + (best.Value.T.Mirrored ? 0.01 : 0)) best = (angle, distance, t);
                }
            }
            if (best == null) continue;
            var site = new JointCopySite
            {
                PartA = a.Guid, PartAName = a.Name, PartB = b.Guid, PartBName = b.Name, At = Vec.Round(best.Value.T.To, 0),
                AngleDeviationDeg = Math.Round(best.Value.Angle, 3), PositionDeviationMm = Math.Round(best.Value.Distance, 2), Mirrored = best.Value.T.Mirrored,
            };
            r.Add((site, Move(source, best.Value.T, a, b)));
        }
        return r.OrderBy(x => x.Item1.PartA).ThenBy(x => x.Item1.At.X).ThenBy(x => x.Item1.At.Y).ToList();
    }

    /// <summary>The joint moved, its references to A and B replaced.</summary>
    public static JointSpec Move(JointSource source, JointTransform t, JointMember a, JointMember b)
    {
        string Ref(string g) => Same(g, source.A.Guid) ? a.Guid : Same(g, source.B.Guid) ? b.Guid : g;
        Point3D P(Point3D p) => Vec.Round(t.Point(p), 3);
        var from = source.Joint;
        var to = new JointSpec { Origin = "mcp:copy_joint" };
        foreach (var p in from.Plates)
            to.Plates.Add(new JointPlate { Key = p.Key, Name = p.Name, Class = p.Class, Material = p.Material, ThicknessMm = p.ThicknessMm, WeightKg = p.WeightKg, Contour = p.Contour.Select(P).ToList() });
        foreach (var c in from.Cuts) to.Cuts.Add(new JointCut { Target = Ref(c.Target), ThicknessMm = c.ThicknessMm, Contour = c.Contour.Select(P).ToList() });
        foreach (var w in from.Welds) to.Welds.Add(new JointWeld { Main = Ref(w.Main), Secondary = Ref(w.Secondary), SizeAbove = w.SizeAbove, SizeBelow = w.SizeBelow, Around = w.Around });
        foreach (var x in from.Bolts)
            to.Bolts.Add(new BoltGroupSpec
            {
                Positions = x.Positions.Select(P).ToList(), Axis = Vec.Round(t.Vector(x.Axis), 7), PartToBoltToGuid = Ref(x.PartToBoltToGuid), PartToBeBoltedGuid = Ref(x.PartToBeBoltedGuid),
                OtherPartGuids = x.OtherPartGuids.Select(Ref).ToList(), BoltSize = x.BoltSize, BoltStandard = x.BoltStandard, Tolerance = x.Tolerance, CutLength = x.CutLength,
                ExtraLength = x.ExtraLength, Washer1 = x.Washer1, Washer2 = x.Washer2, Washer3 = x.Washer3, Nut1 = x.Nut1, Nut2 = x.Nut2, HolesOnly = x.HolesOnly,
            });
        foreach (var f in from.Fits)
        {
            var m = Same(f.PartGuid, source.A.Guid) ? a : b;
            var near = t.Point(f.EndPoint);
            var atEnd = Vec.Distance(m.End, near) < Vec.Distance(m.Start, near);
            to.Fits.Add(new FitPartEndSpec
            {
                PartGuid = m.Guid, EndPoint = atEnd ? m.End : m.Start, OtherEndPoint = atEnd ? m.Start : m.End, ReplaceEndFittings = f.ReplaceEndFittings, Origin = to.Origin,
                Plane = new FittingSpec { Origin = P(f.Plane.Origin), AxisX = Vec.Round(t.Vector(f.Plane.AxisX), 7), AxisY = Vec.Round(t.Vector(f.Plane.AxisY), 7) },
            });
        }
        return to;
    }

    private static Pose? PoseOf(JointMember a, JointMember b, bool bEnd)
    {
        var da = Vec.Unit(Vec.Sub(a.End, a.Start));
        var end = bEnd ? b.End : b.Start;
        var db = Vec.Unit(Vec.Sub(bEnd ? b.Start : b.End, end));
        if (da == null || db == null) return null;
        var length = Vec.Distance(a.Start, a.End);
        // Node: the point of A's axis nearest to B's end.
        var s = Vec.Dot(Vec.Sub(end, a.Start), da);
        if (s < -500 || s > length + 500) return null;
        var node = Vec.Add(a.Start, Vec.Scale(da, s));
        var reach = Vec.Distance(node, end);
        if (reach > 1500) return null;
        Point3D Clean(Point3D up, Point3D axis) => Vec.Unit(Vec.Sub(up, Vec.Scale(axis, Vec.Dot(up, axis)))) ?? FitPlanner.InPlaneAxes(axis).X;
        var ua = Clean(a.Up, da);
        var ub = Clean(b.Up, db);
        return new Pose
        {
            Node = node, A = da, Ua = ua, Wa = Vec.Cross(da, ua), B = db, Ub = ub, Wb = Vec.Cross(db, ub), End = end, Reach = reach,
            AtAEnd = s < 100 || s > length - 100,
        };
    }

    /// <summary>Sections symmetric about both axes may be flipped both ways; a channel only along its depth.</summary>
    private static int[] Flips(string type, bool depth)
    {
        switch ((type ?? "").ToUpperInvariant())
        {
            case "I": case "M": case "RO": case "RU": case "B": case "H": return new[] { 1, -1 };
            case "U": return depth ? new[] { 1, -1 } : new[] { 1 };
            default: return new[] { 1 };
        }
    }

    private static double Angle(Point3D a, Point3D b) =>
        Math.Atan2(Vec.Norm(Vec.Cross(a, b)), Vec.Dot(a, b)) * 180 / Math.PI;

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
