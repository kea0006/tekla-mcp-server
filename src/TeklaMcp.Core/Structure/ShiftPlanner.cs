using System;
using System.Collections.Generic;
using System.Linq;
using TeklaMcp.Core.Models;
using TeklaMcp.Core.Rendering;

namespace TeklaMcp.Core.Structure;

/// <summary>
/// Decides what a structure shift does to every part, bolt group and fitting — the same plan
/// for the mock and for Tekla. The rules come from a field report (lot 3b): a bolt group that
/// bolts ONE part follows that part when the part is moved, so moving it again puts it twice
/// as far (32 hole groups ended 200 mm too high); a group that bolts SEVERAL parts does not
/// follow and is moved explicitly.
/// </summary>
public static class ShiftPlanner
{
    private enum Role { Moved, Stretched, Fixed }

    public static ShiftPlan Plan(ShiftScene scene, ShiftRequest request)
    {
        var plan = new ShiftPlan();
        var vector = request.Vector;
        var roles = new Dictionary<string, Role>(StringComparer.OrdinalIgnoreCase);
        var movingEnds = new Dictionary<string, (Point3D Moving, Point3D Fixed)>(StringComparer.OrdinalIgnoreCase);

        var anchors = scene.Parts
            .Where(p => p.Box != null && (MatchesAny(request.Fixed, p) ||
                                          (!request.Scope.IsEmpty && !MatchesAny(request.Scope, p))))
            .ToList();
        double AnchorDistance(Point3D point, string self) =>
            anchors.Where(a => !a.Guid.Equals(self, StringComparison.OrdinalIgnoreCase))
                .Select(a => BoxDistance(a.Box!, point))
                .DefaultIfEmpty(double.MaxValue)
                .Min();

        foreach (var part in scene.Parts)
        {
            if (!request.Scope.IsEmpty && !MatchesAny(request.Scope, part))
            {
                roles[part.Guid] = Role.Fixed;
                continue;
            }
            if (MatchesAny(request.Fixed, part))
            {
                roles[part.Guid] = Role.Fixed;
                plan.Fixed.Add(part.Guid);
                continue;
            }
            if (MatchesAny(request.Stretch, part))
            {
                if (part.Start == null || part.End == null)
                {
                    roles[part.Guid] = Role.Fixed;
                    plan.Fixed.Add(part.Guid);
                    plan.Warnings.Add(part.Name + " " + part.Guid + " (" + part.Type + ") has no start/end point to stretch: left in place.");
                    continue;
                }
                // The end away from the anchors moves (a column keeps its foot on its base plate,
                // raised OR lowered); with no anchor near either end, the end further along the vector.
                var anchorStart = AnchorDistance(part.Start, part.Guid);
                var anchorEnd = AnchorDistance(part.End, part.Guid);
                var ds = Vec.Dot(part.Start, vector);
                var de = Vec.Dot(part.End, vector);
                if (Math.Abs(anchorStart - anchorEnd) > 1 && Math.Min(anchorStart, anchorEnd) <= AnchorReach)
                {
                    ds = anchorStart;
                    de = anchorEnd;
                }
                else if (Math.Abs(de - ds) < 1e-6)
                {
                    roles[part.Guid] = Role.Fixed;
                    plan.Fixed.Add(part.Guid);
                    plan.Warnings.Add(part.Name + " " + part.Guid + " is perpendicular to the shift: no end lies further along it, left in place.");
                    continue;
                }
                var endMoves = de > ds;
                roles[part.Guid] = Role.Stretched;
                plan.Stretched.Add(new ShiftStretch { Guid = part.Guid, MovingEnd = endMoves ? "end" : "start" });
                movingEnds[part.Guid] = endMoves ? (part.End, part.Start) : (part.Start, part.End);
                continue;
            }
            roles[part.Guid] = Role.Moved;
            plan.Moved.Add(part.Guid);
        }

        bool NearMovingEnd(string partGuid, Point3D p)
        {
            var ends = movingEnds[partGuid];
            return Vec.Distance(p, ends.Moving) < Vec.Distance(p, ends.Fixed);
        }

        foreach (var group in scene.BoltGroups)
        {
            var parts = group.PartGuids.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var center = Center(group.Positions);
            var partRoles = parts.Select(g => roles.TryGetValue(g, out var r) ? r : Role.Fixed).ToList();
            var anyMoved = partRoles.Contains(Role.Moved);
            var anyFixed = partRoles.Contains(Role.Fixed);

            if (parts.Count <= 1)
            {
                var role = partRoles.Count == 0 ? Role.Fixed : partRoles[0];
                if (role == Role.Moved) plan.BoltsFollowing.Add(group.Guid);
                else if (role == Role.Stretched && center != null && NearMovingEnd(parts[0], center)) plan.BoltsMoved.Add(group.Guid);
                else plan.BoltsStaying.Add(group.Guid);
                continue;
            }

            if (anyMoved)
            {
                plan.BoltsMoved.Add(group.Guid);
                if (anyFixed)
                    plan.Warnings.Add("Bolt group " + group.Guid + " bolts moved parts to fixed parts: it was moved with the moved parts — check that connection.");
                continue;
            }
            var stretched = parts.Where((g, i) => partRoles[i] == Role.Stretched).ToList();
            if (stretched.Count > 0 && center != null && stretched.Any(g => NearMovingEnd(g, center)))
                plan.BoltsMoved.Add(group.Guid);
            else
                plan.BoltsStaying.Add(group.Guid);
        }

        foreach (var child in scene.Children)
        {
            if (roles.TryGetValue(child.FatherGuid, out var role) && role == Role.Stretched &&
                NearMovingEnd(child.FatherGuid, child.Position))
                plan.ChildrenMoved.Add(child.Guid);
        }
        return plan;
    }

    /// <summary>An anchor counts only within this distance of a stretched part's end (mm).</summary>
    private const double AnchorReach = 500;

    private static double BoxDistance(Box3D box, Point3D p)
    {
        double Axis(double v, double lo, double hi) => v < lo ? lo - v : (v > hi ? v - hi : 0);
        var dx = Axis(p.X, Math.Min(box.Min.X, box.Max.X), Math.Max(box.Min.X, box.Max.X));
        var dy = Axis(p.Y, Math.Min(box.Min.Y, box.Max.Y), Math.Max(box.Min.Y, box.Max.Y));
        var dz = Axis(p.Z, Math.Min(box.Min.Z, box.Max.Z), Math.Max(box.Min.Z, box.Max.Z));
        return Math.Sqrt(dx * dx + dy * dy + dz * dz);
    }

    /// <summary>
    /// After the shift: every bolt of a checked group must lie inside at least one of the boxes of the
    /// parts it bolts (grown by <paramref name="toleranceMm"/>). A box check, not the exact solid.
    /// </summary>
    public static List<string> CheckBolts(
        IEnumerable<ShiftBoltGroup> groups, IReadOnlyDictionary<string, Box3D> boxes, double toleranceMm = 5)
    {
        // A bolt joining two parts (splice plate + channel) sits in the UNION of their boxes, not in
        // each one: testing each part separately flagged 12 sound splices on V5 (kea.8).
        var failures = new List<string>();
        foreach (var group in groups)
        {
            var partBoxes = group.PartGuids.Distinct(StringComparer.OrdinalIgnoreCase)
                .Where(boxes.ContainsKey).Select(g => boxes[g]).ToList();
            if (partBoxes.Count == 0) continue;
            var outside = group.Positions.Count(p => !partBoxes.Any(box => Vec.Inside(box, p, toleranceMm)));
            if (outside > 0)
                failures.Add("bolt group " + group.Guid + ": " + outside + " of " + group.Positions.Count +
                             " bolts outside every part of the group (" + string.Join(", ", group.PartGuids) + ")");
        }
        return failures;
    }

    private static bool MatchesAny(PartFilter filter, ShiftPart part) =>
        filter.Families.Any(f => CaptureSetup.Matches(f, part.Name, part.Class));

    private static Point3D? Center(IReadOnlyList<Point3D> points)
    {
        if (points.Count == 0) return null;
        return new Point3D(points.Average(p => p.X), points.Average(p => p.Y), points.Average(p => p.Z));
    }
}
