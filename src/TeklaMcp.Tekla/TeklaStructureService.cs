using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using TeklaMcp.Core;
using TeklaMcp.Core.Ifc;
using TeklaMcp.Core.Models;
using TeklaMcp.Core.Rendering;
using TeklaMcp.Core.Structure;
using TS = Tekla.Structures;
using TSG = Tekla.Structures.Geometry3d;
using TSM = Tekla.Structures.Model;
using TSS = Tekla.Structures.Solid;

namespace TeklaMcp.Tekla;

/// <summary>
/// Fork lot 3 (section, shift, clearance, bolts by positions, PolyBeam points) and lot 4
/// (reference models list/placement jobs) on the live Open API. Every rule lives in Core
/// (<see cref="ShiftPlanner"/>, <see cref="ClearanceRunner"/>, <see cref="BoltLayout"/>,
/// <see cref="SectionMath"/>); this file only reads and writes Tekla. Compiled against 2021–2026,
/// NOT yet run live: every write is TODO(windows) until Kamel's test on a model copy.
/// </summary>
public sealed partial class TeklaModelService
{
    private static readonly ReferenceJobStore ReferenceJobs = new ReferenceJobStore();

    private static bool InPartFilter(PartFilter filter, TSM.Part part) =>
        filter.IsEmpty || filter.Families.Any(f => CaptureSetup.Matches(f, part.Name, part.Class));

    private static Box3D? SolidBox(TSM.Part part, out TSM.Solid? solid)
    {
        solid = null;
        try
        {
            solid = part.GetSolid();
            return new Box3D(ToPoint3D(solid.MinimumPoint), ToPoint3D(solid.MaximumPoint));
        }
        catch
        {
            return null;
        }
    }

    private static TSG.Vector ToVector(Point3D p) => new TSG.Vector(p.X, p.Y, p.Z);

    // ------------------------------------------------------------------ section ----

    public SectionScan SectionByPlane(SectionRequest request)
    {
        request = request ?? new SectionRequest();
        if (!PlaneFrame.TryCreate(request.Point, request.Normal, out var frame, out var error))
            throw new ArgumentException(error);
        var model = GetConnectedModel();
        return InGlobalWorkPlane(model, () =>
        {
            var scan = new SectionScan { Backend = BackendName, Source = "solid-faces" };
            var three = frame.ThreePoints().Select(ToPoint).ToArray();
            var failures = 0;
            foreach (var mo in EnumerateParts(model))
            {
                if (!(mo is TSM.Part part) || !InPartFilter(request.Filter, part)) continue;
                if (scan.ScannedParts >= request.MaxParts)
                {
                    scan.Truncated = true;
                    break;
                }
                scan.ScannedParts++;
                try
                {
                    var box = SolidBox(part, out var solid);
                    if (box == null || solid == null || !Straddles(frame, box)) continue;
                    // TODO(windows): IntersectAllFaces item = ArrayList of polygons (ArrayList of Point),
                    // outer polygon first (documented; the field script used it on 2026).
                    var piece = new SectionPiece
                    {
                        Guid = ModelGuid(part), Name = part.Name ?? "", Class = part.Class ?? "",
                        Profile = part.Profile?.ProfileString ?? "",
                    };
                    var faces = solid.IntersectAllFaces(three[0], three[1], three[2]);
                    while (faces.MoveNext())
                    {
                        if (!(faces.Current is ArrayList polygons)) continue;
                        var first = true;
                        foreach (var polygon in polygons)
                        {
                            if (!(polygon is ArrayList points)) continue;
                            var loop = new SectionLoop { Outer = first };
                            first = false;
                            foreach (var p in points)
                                if (p is TSG.Point point) loop.Points.Add(frame.ToPlane(ToPoint3D(point)));
                            if (loop.Points.Count >= 3) piece.Loops.Add(loop);
                        }
                    }
                    if (piece.Loops.Count > 0) scan.Pieces.Add(piece);
                }
                catch (Exception ex)
                {
                    if (failures++ < 5) scan.Warnings.Add((part.Name ?? "?") + " " + ModelGuid(part) + ": " + ErrorText.Flatten(ex));
                }
            }
            if (failures > 5) scan.Warnings.Add((failures - 5) + " more parts could not be cut.");
            return scan;
        });
    }

    private static bool Straddles(PlaneFrame frame, Box3D box)
    {
        var below = false;
        var above = false;
        foreach (var x in new[] { box.Min.X, box.Max.X })
        foreach (var y in new[] { box.Min.Y, box.Max.Y })
        foreach (var z in new[] { box.Min.Z, box.Max.Z })
        {
            var d = frame.SignedDistance(new Point3D(x, y, z));
            if (d <= 0) below = true;
            if (d >= 0) above = true;
        }
        return below && above;
    }

    // ------------------------------------------------------------------ shift ----

    public ShiftResult ShiftStructure(ShiftRequest request)
    {
        request = request ?? new ShiftRequest();
        var model = GetConnectedModel();
        return InGlobalWorkPlane(model, () => ShiftCore(model, request));
    }

    private ShiftResult ShiftCore(TSM.Model model, ShiftRequest request)
    {
        var scene = new ShiftScene();
        var objects = new Dictionary<string, TSM.ModelObject>(StringComparer.OrdinalIgnoreCase);
        var weights = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        var anchorBoxes = 0;
        foreach (var mo in EnumerateParts(model))
        {
            if (!(mo is TSM.Part part)) continue;
            var guid = ModelGuid(part);
            objects[guid] = part;
            var weight = 0.0;
            try { part.GetReportProperty("WEIGHT", ref weight); } catch { /* weight is informative */ }
            weights[guid] = weight;
            var sp = new ShiftPart { Guid = guid, Name = part.Name ?? "", Class = part.Class ?? "", Type = part.GetType().Name, WeightKg = weight };
            if (part is TSM.Beam beam && !(part is TSM.PolyBeam))
            {
                sp.Start = ToPoint3D(beam.StartPoint);
                sp.End = ToPoint3D(beam.EndPoint);
            }
            // Fixed parts anchor the stretched ends (ShiftPlanner): only they pay a GetSolid box.
            if (anchorBoxes < 2000 && MatchesFamilies(request.Fixed, sp))
            {
                sp.Box = SolidBox(part, out _);
                anchorBoxes++;
            }
            scene.Parts.Add(sp);
        }
        foreach (var mo in Drain(model.GetModelObjectSelector().GetAllObjectsWithType(TSM.ModelObject.ModelObjectEnum.BOLT_ARRAY))
                     .Concat(Drain(model.GetModelObjectSelector().GetAllObjectsWithType(TSM.ModelObject.ModelObjectEnum.BOLT_XYLIST)))
                     .Concat(Drain(model.GetModelObjectSelector().GetAllObjectsWithType(TSM.ModelObject.ModelObjectEnum.BOLT_CIRCLE))))
        {
            if (!(mo is TSM.BoltGroup bolt)) continue;
            var guid = ModelGuid(bolt);
            if (objects.ContainsKey(guid)) continue;
            objects[guid] = bolt;
            scene.BoltGroups.Add(ReadBoltGroup(bolt, guid));
        }

        var stretchCandidates = scene.Parts.Where(p => request.Stretch.Families.Any(f => CaptureSetup.Matches(f, p.Name, p.Class))).ToList();
        foreach (var candidate in stretchCandidates)
        {
            if (!(objects[candidate.Guid] is TSM.Part part)) continue;
            try
            {
                foreach (var child in Drain(part.GetBooleans()))
                {
                    var position = ChildPosition(child);
                    if (position == null) continue;
                    var guid = ModelGuid(child);
                    objects[guid] = child;
                    scene.Children.Add(new ShiftChild { Guid = guid, FatherGuid = candidate.Guid, Kind = child.GetType().Name, Position = position });
                }
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException("Could not read the fittings/cuts of " + candidate.Name + ": " + ErrorText.Flatten(ex), ex);
            }
        }

        var plan = ShiftPlanner.Plan(scene, request);
        var result = new ShiftResult
        {
            Vector = Vec.Copy(request.Vector),
            PartsMoved = plan.Moved.Count,
            PartsStretched = plan.Stretched.Count,
            PartsFixed = plan.Fixed.Count,
            BoltGroupsMoved = plan.BoltsMoved.Count,
            BoltGroupsFollowing = plan.BoltsFollowing.Count,
            BoltGroupsStaying = plan.BoltsStaying.Count,
            ChildrenMoved = plan.ChildrenMoved.Count,
            WeightBeforeKg = Math.Round(weights.Values.Sum(), 1),
            Warnings = plan.Warnings,
        };
        var write = result.Write;
        write.Applied = request.Apply;
        write.Backend = BackendName;
        write.PlannedCount = plan.Moved.Count + plan.Stretched.Count;
        foreach (var guid in plan.Moved.Concat(plan.Stretched.Select(s => s.Guid)).Take(20))
            if (MapBasic(objects[guid]) is ModelObjectInfo info) write.Preview.Add(info);
        write.PreviewTotal = write.PlannedCount;
        write.PreviewTruncated = write.PlannedCount > 20;
        if (write.PlannedCount > request.Limit)
            throw new ArgumentException("The shift touches " + write.PlannedCount + " parts, above limit=" + request.Limit +
                                        ": narrow scope or raise limit. Nothing was written.");
        var progress = new WriteProgress();
        if (!request.Apply) return StampShift(result, progress);

        var v = ToVector(request.Vector);
        void Move(string guid, string what)
        {
            try
            {
                progress.BeginWrite();
                // TODO(windows): MoveObject on parts, bolt groups and fittings verified by the field script (2026).
                if (!TSM.Operations.Operation.MoveObject(objects[guid], v))
                    throw new InvalidOperationException("Tekla refused to move " + what + " " + guid + " (MoveObject returned false).");
                write.ModifiedCount++;
            }
            catch (Exception ex)
            {
                progress.ItemFailed(ex);
                write.Errors.Add(ErrorText.Flatten(ex));
            }
        }
        try
        {
            foreach (var guid in plan.Moved) Move(guid, "part");
            foreach (var stretch in plan.Stretched)
            {
                try
                {
                    var beam = (TSM.Beam)objects[stretch.Guid];
                    progress.BeginWrite();
                    if (stretch.MovingEnd == "end")
                        beam.EndPoint = new TSG.Point(beam.EndPoint.X + v.X, beam.EndPoint.Y + v.Y, beam.EndPoint.Z + v.Z);
                    else
                        beam.StartPoint = new TSG.Point(beam.StartPoint.X + v.X, beam.StartPoint.Y + v.Y, beam.StartPoint.Z + v.Z);
                    if (!beam.Modify())
                        throw new InvalidOperationException("Tekla refused to stretch " + beam.Name + " " + stretch.Guid + ".");
                    write.ModifiedCount++;
                }
                catch (Exception ex)
                {
                    progress.ItemFailed(ex);
                    write.Errors.Add(ErrorText.Flatten(ex));
                }
            }
            foreach (var guid in plan.ChildrenMoved) Move(guid, "fitting/cut");
            foreach (var guid in plan.BoltsMoved) Move(guid, "bolt group");
            model.CommitChanges();
            progress.Complete();
        }
        catch (Exception ex)
        {
            progress.Fail(ex);
            write.Errors.Add(ErrorText.Flatten(ex));
            return StampShift(result, progress);
        }

        // Read back: weights of the touched parts, and every bolt of the moved/following groups
        // against the boxes of its parts.
        try
        {
            var after = result.WeightBeforeKg ?? 0;
            foreach (var stretch in plan.Stretched)
            {
                var mo = model.SelectModelObject(new TS.Identifier(new Guid(stretch.Guid)));
                var w = 0.0;
                if (mo != null && mo.GetReportProperty("WEIGHT", ref w)) after += w - weights[stretch.Guid];
            }
            result.WeightAfterKg = Math.Round(after, 1);

            var checkedGroups = new List<ShiftBoltGroup>();
            var boxes = new Dictionary<string, Box3D>(StringComparer.OrdinalIgnoreCase);
            foreach (var guid in plan.BoltsMoved.Concat(plan.BoltsFollowing))
            {
                if (!(model.SelectModelObject(new TS.Identifier(new Guid(guid))) is TSM.BoltGroup bolt)) continue;
                var group = ReadBoltGroup(bolt, guid);
                checkedGroups.Add(group);
                foreach (var partGuid in group.PartGuids)
                    if (!boxes.ContainsKey(partGuid) &&
                        model.SelectModelObject(new TS.Identifier(new Guid(partGuid))) is TSM.Part part &&
                        SolidBox(part, out _) is Box3D box)
                        boxes[partGuid] = box;
            }
            result.BoltGroupsChecked = checkedGroups.Count;
            result.BoltCheckFailures = ShiftPlanner.CheckBolts(checkedGroups, boxes);
        }
        catch (Exception ex)
        {
            result.Warnings.Add("The shift is committed, but the read-back check failed: " + ErrorText.Flatten(ex));
        }
        return StampShift(result, progress);
    }

    private static ShiftResult StampShift(ShiftResult result, WriteProgress progress)
    {
        Stamp(result.Write, progress);
        return result;
    }

    private static ShiftBoltGroup ReadBoltGroup(TSM.BoltGroup bolt, string guid)
    {
        var group = new ShiftBoltGroup { Guid = guid };
        void AddPart(TSM.ModelObject? part)
        {
            var g = part == null ? "" : ModelGuid(part);
            if (g.Length > 0 && !group.PartGuids.Contains(g, StringComparer.OrdinalIgnoreCase)) group.PartGuids.Add(g);
        }
        AddPart(bolt.PartToBoltTo);
        AddPart(bolt.PartToBeBolted);
        foreach (var other in bolt.GetOtherPartsToBolt() ?? new ArrayList()) AddPart(other as TSM.ModelObject);
        foreach (var p in bolt.BoltPositions ?? new ArrayList())
            if (p is TSG.Point point) group.Positions.Add(ToPoint3D(point));
        return group;
    }

    private static Point3D? ChildPosition(TSM.ModelObject child)
    {
        switch (child)
        {
            case TSM.Fitting fitting: return fitting.Plane?.Origin != null ? ToPoint3D(fitting.Plane.Origin) : null;
            case TSM.CutPlane cut: return cut.Plane?.Origin != null ? ToPoint3D(cut.Plane.Origin) : null;
            case TSM.BooleanPart boolean when boolean.OperativePart != null:
                var box = SolidBox(boolean.OperativePart, out _);
                return box == null ? null : new Point3D((box.Min.X + box.Max.X) / 2, (box.Min.Y + box.Max.Y) / 2, (box.Min.Z + box.Max.Z) / 2);
            default: return null;
        }
    }

    // ------------------------------------------------------------------ clearance ----

    public ClearanceResult CheckClearance(ClearanceRequest request)
    {
        request = request ?? new ClearanceRequest();
        var model = GetConnectedModel();
        var clock = Stopwatch.StartNew();
        return InGlobalWorkPlane(model, () =>
        {
            var a = new List<RayPart>();
            var b = new List<RayPart>();
            var warnings = new List<string>();
            foreach (var mo in EnumerateParts(model))
            {
                if (!(mo is TSM.Part part)) continue;
                var inA = !request.GroupA.IsEmpty && InPartFilter(request.GroupA, part) && a.Count < request.MaxPartsA;
                var inB = InPartFilter(request.GroupB, part) && b.Count < request.MaxPartsB;
                if (!inA && !inB) continue;
                var box = SolidBox(part, out var solid);
                if (box == null || solid == null) continue;
                var ray = new RayPart
                {
                    Guid = ModelGuid(part), Name = part.Name ?? "", Box = box,
                    Hits = (origin, dir, max) =>
                    {
                        var p1 = ToPoint(origin);
                        var p2 = ToPoint(Vec.Add(origin, Vec.Scale(dir, max)));
                        var list = new List<double>();
                        // TODO(windows): Solid.Intersect(LineSegment) used by the field script (6 s run).
                        foreach (var hit in solid.Intersect(new TSG.LineSegment(p1, p2)) ?? new ArrayList())
                            if (hit is TSG.Point point) list.Add(Vec.Dot(Vec.Sub(ToPoint3D(point), origin), dir));
                        return list;
                    },
                };
                if (inA)
                {
                    try
                    {
                        foreach (var p in part.GetCenterLine(false) ?? new ArrayList())
                            if (p is TSG.Point point) ray.Centerline.Add(ToPoint3D(point));
                    }
                    catch (Exception ex)
                    {
                        warnings.Add(part.Name + ": no centerline (" + ErrorText.Flatten(ex) + ").");
                    }
                    a.Add(ray);
                }
                if (inB) b.Add(ray);
            }
            var result = ClearanceRunner.Run(a, b, request);
            result.Warnings.InsertRange(0, warnings);
            if (a.Count >= request.MaxPartsA || b.Count >= request.MaxPartsB)
            {
                result.Truncated = true;
                result.Warnings.Add("Group A or B reached its cap (maxPartsA/maxPartsB): narrow the filters.");
            }
            result.Backend = BackendName;
            result.Source = "solid-rays";
            result.ElapsedSeconds = Math.Round(clock.Elapsed.TotalSeconds, 2);
            return result;
        });
    }

    // ------------------------------------------------------------------ clashes ----

    public ClashResult CheckClashes(ClashRequest request)
    {
        request = request ?? new ClashRequest();
        var model = GetConnectedModel();
        var clock = Stopwatch.StartNew();
        return InGlobalWorkPlane(model, () =>
        {
            var a = new List<ClashPart>();
            var b = new List<ClashPart>();
            var parts = new Dictionary<string, TSM.Part>(StringComparer.OrdinalIgnoreCase);
            var solids = new Dictionary<string, TSM.Solid?>(StringComparer.OrdinalIgnoreCase);
            var warnings = new List<string>();
            var solidBoxes = 0;
            var useReportBox = true;
            var reportChecks = 0;
            var self = request.GroupB.IsEmpty;
            var solidClock = new Stopwatch();
            var solidsRead = 0;
            foreach (var mo in EnumerateParts(model))
            {
                if (!(mo is TSM.Part part)) continue;
                var inA = InPartFilter(request.GroupA, part) && a.Count < request.MaxParts;
                var inB = !self && InPartFilter(request.GroupB, part) && b.Count < request.MaxParts;
                if (!inA && !inB) continue;
                var guid = ModelGuid(part);
                // Fast filter on the report box (one call); the solid only for pairs whose boxes meet.
                var box = useReportBox ? ReportBox(part) : null;
                if (box != null && reportChecks < 3)
                {
                    // The report box is trusted only after it matched the solid's box on the first parts.
                    reportChecks++;
                    var solidBox = SolidBox(part, out var checkedSolid);
                    solids[guid] = checkedSolid;
                    if (solidBox != null && (Vec.Distance(solidBox.Min, box.Min) > 5 || Vec.Distance(solidBox.Max, box.Max) > 5))
                    {
                        useReportBox = false;
                        warnings.Add("BOUNDING_BOX_* report values differ from the solid's box (" + part.Name +
                                     "): boxes are taken from the solids (slower).");
                        box = solidBox;
                    }
                }
                if (box == null)
                {
                    box = SolidBox(part, out var solid);
                    if (box == null) continue;
                    solids[guid] = solid;
                    if (useReportBox) solidBoxes++;
                }
                parts[guid] = part;
                TSM.Solid? SolidOf()
                {
                    if (!solids.TryGetValue(guid, out var known))
                    {
                        solidClock.Start();
                        try { SolidBox(part, out known); }
                        finally { solidClock.Stop(); }
                        solidsRead++;
                        solids[guid] = known;
                    }
                    return known;
                }
                var clash = new ClashPart
                {
                    Guid = guid, Name = part.Name ?? "", Profile = part.Profile?.ProfileString ?? "", Box = box,
                    Material = part.Material?.MaterialString ?? "", Class = part.Class ?? "",
                    // Read only for parts of a box-overlap pair: the solid is needed for the rays anyway.
                    Oriented = () => OrientedBox(part, SolidOf()),
                    Hits = (origin, dir, max) =>
                    {
                        var solid = SolidOf();
                        if (solid == null) throw new InvalidOperationException("no solid");
                        var list = new List<double>();
                        // TODO(windows): Solid.Intersect(LineSegment), as in tekla_clearance (verified live there).
                        foreach (var hit in solid.Intersect(new TSG.LineSegment(ToPoint(origin), ToPoint(Vec.Add(origin, Vec.Scale(dir, max))))) ?? new ArrayList())
                            if (hit is TSG.Point point) list.Add(Vec.Dot(Vec.Sub(ToPoint3D(point), origin), dir));
                        return list;
                    },
                };
                if (inA) a.Add(clash);
                if (inB) b.Add(clash);
            }

            var boxesSeconds = clock.Elapsed.TotalSeconds;
            var links = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
            Dictionary<string, string> LinksOf(string guid)
            {
                if (links.TryGetValue(guid, out var known)) return known;
                var found = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                var part = parts[guid];
                // TODO(windows): GetBolts/GetWelds per part, only for parts of a box-overlap pair.
                foreach (var bolt in Drain(part.GetBolts()).OfType<TSM.BoltGroup>())
                {
                    var name = "bolt group " + ModelGuid(bolt);
                    foreach (var other in new[] { bolt.PartToBoltTo, bolt.PartToBeBolted }
                                 .Concat((bolt.GetOtherPartsToBolt() ?? new ArrayList()).OfType<TSM.Part>()))
                        if (other != null) found[ModelGuid(other)] = name;
                }
                foreach (var weld in Drain(part.GetWelds()).OfType<TSM.BaseWeld>())
                {
                    var name = "weld " + ModelGuid(weld);
                    foreach (var other in new[] { weld.MainObject, weld.SecondaryObject })
                        if (other != null && !found.ContainsKey(ModelGuid(other))) found[ModelGuid(other)] = name;
                }
                found.Remove(guid);
                links[guid] = found;
                return found;
            }

            var result = ClashRunner.Run(a, self ? null : b, request,
                (x, y) => LinksOf(x.Guid).TryGetValue(y.Guid, out var link) ? link : null);
            result.Warnings.InsertRange(0, warnings);
            // Solid reads happen inside the oriented-box stage (first use of a part) or, rarely, the ray stage.
            var t = result.Timings;
            t.BoxesSeconds = Math.Round(boxesSeconds, 2);
            t.SolidsSeconds = Math.Round(solidClock.Elapsed.TotalSeconds, 2);
            t.SolidsRead = solidsRead;
            var inOriented = Math.Min(t.SolidsSeconds, t.OrientedBoxesSeconds);
            t.OrientedBoxesSeconds = Math.Round(t.OrientedBoxesSeconds - inOriented, 2);
            t.RaysSeconds = Math.Round(Math.Max(0, t.RaysSeconds - (t.SolidsSeconds - inOriented)), 2);
            if (solidBoxes > 0)
                result.Warnings.Add(solidBoxes + " part(s) had no BOUNDING_BOX_* report values: their box came from the solid.");
            if (a.Count >= request.MaxParts || b.Count >= request.MaxParts)
            {
                result.Truncated = true;
                result.Warnings.Add("A group reached maxParts=" + request.MaxParts + ": narrow the filters.");
            }
            result.Backend = BackendName;
            result.Source = "box-filter+oriented-boxes+solid-rays";
            result.ElapsedSeconds = Math.Round(clock.Elapsed.TotalSeconds, 2);
            return result;
        });
    }

    /// <summary>
    /// The solid's vertices bounded in the part's own coordinate system (global work plane): a tight box for a
    /// long or sloping part, used by the separating axis test before any ray. Null when it cannot be read.
    /// </summary>
    private static Obb? OrientedBox(TSM.Part part, TSM.Solid? solid)
    {
        if (solid == null) return null;
        // TODO(windows): GetCoordinateSystem + vertex enumeration as in tekla_get_part_solid (verified there).
        var cs = part.GetCoordinateSystem();
        var origin = ToPoint3D(cs.Origin);
        var x = Vec.Unit(ToPoint3D(cs.AxisX));
        var zRaw = x == null ? null : Vec.Cross(x, ToPoint3D(cs.AxisY));
        var z = zRaw == null ? null : Vec.Unit(zRaw);
        if (x == null || z == null) return null;
        var y = Vec.Cross(z, x);
        double[] lo = { double.MaxValue, double.MaxValue, double.MaxValue }, hi = { double.MinValue, double.MinValue, double.MinValue };
        var count = 0;
        var faces = solid.GetFaceEnumerator();
        while (faces.MoveNext())
        {
            if (!(faces.Current is TSS.Face face)) continue;
            var loops = face.GetLoopEnumerator();
            while (loops.MoveNext())
            {
                if (!(loops.Current is TSS.Loop loop)) continue;
                var vertices = loop.GetVertexEnumerator();
                while (vertices.MoveNext())
                {
                    if (!(vertices.Current is TSG.Point vertex)) continue;
                    var d = Vec.Sub(ToPoint3D(vertex), origin);
                    var p = new[] { Vec.Dot(d, x), Vec.Dot(d, y), Vec.Dot(d, z) };
                    for (var k = 0; k < 3; k++)
                    {
                        lo[k] = Math.Min(lo[k], p[k]);
                        hi[k] = Math.Max(hi[k], p[k]);
                    }
                    count++;
                }
            }
        }
        if (count < 4) return null;
        // Half a millimetre of margin: the box must contain the solid for the separation test to be safe.
        return Obb.FromFrame(origin, x, y,
            new Box3D(new Point3D(lo[0] - 0.5, lo[1] - 0.5, lo[2] - 0.5), new Point3D(hi[0] + 0.5, hi[1] + 0.5, hi[2] + 0.5)));
    }

    /// <summary>The part's box from its BOUNDING_BOX_* report values (current = global work plane); null when absent.</summary>
    private static Box3D? ReportBox(TSM.Part part)
    {
        var values = new Hashtable();
        try
        {
            part.GetAllReportProperties(new ArrayList(), BoxNames, new ArrayList(), ref values);
        }
        catch
        {
            return null;
        }
        if (!BoxNames.Cast<string>().All(n => values[n] is double)) return null;
        return new Box3D(
            new Point3D((double)values["BOUNDING_BOX_MIN_X"], (double)values["BOUNDING_BOX_MIN_Y"], (double)values["BOUNDING_BOX_MIN_Z"]),
            new Point3D((double)values["BOUNDING_BOX_MAX_X"], (double)values["BOUNDING_BOX_MAX_Y"], (double)values["BOUNDING_BOX_MAX_Z"]));
    }

    // ------------------------------------------------------------------ bolts ----

    public BoltCreateResult CreateBoltGroup(BoltGroupSpec spec, bool apply)
    {
        spec = spec ?? new BoltGroupSpec();
        var frame = BoltLayout.Plan(spec.Positions, spec.Axis);
        var result = new BoltCreateResult
        {
            Origin = Vec.Round(frame.Origin), XDirection = Vec.Round(frame.X, 4), YDirection = Vec.Round(frame.Y, 4),
            Local = frame.Local, Warnings = frame.Warnings,
        };
        var write = result.Write;
        write.Applied = apply;
        write.Backend = BackendName;
        write.PlannedCount = 1;
        var model = GetConnectedModel();
        TSM.Part Part(string guid) =>
            Guid.TryParse(guid, out var g) && model.SelectModelObject(new TS.Identifier(g)) is TSM.Part p
                ? p
                : throw new ArgumentException("Part '" + guid + "' not found.");
        var toBoltTo = Part(spec.PartToBoltToGuid);
        var toBeBolted = Part(spec.PartToBeBoltedGuid);
        var others = spec.OtherPartGuids.Select(Part).ToList();
        if (!apply) return result;

        var progress = new WriteProgress();
        var handler = model.GetWorkPlaneHandler();
        var previous = handler.GetCurrentTransformationPlane();
        var local = new TSM.TransformationPlane(ToPoint(frame.Origin), ToVector(frame.X), ToVector(frame.Y));
        var bolt = new TSM.BoltXYList();
        try
        {
            // Tekla puts a bolt group perpendicular to the CURRENT work plane: the plane's z is the bolt axis.
            handler.SetCurrentTransformationPlane(local);
            bolt.PartToBoltTo = toBoltTo;
            bolt.PartToBeBolted = toBeBolted;
            bolt.FirstPosition = new TSG.Point(0, 0, 0);
            bolt.SecondPosition = new TSG.Point(1000, 0, 0);
            bolt.StartPointOffset = new TSM.Offset();
            bolt.EndPointOffset = new TSM.Offset();
            foreach (var l in frame.Local)
            {
                bolt.AddBoltDistX(l[0]);
                bolt.AddBoltDistY(l[1]);
            }
            bolt.BoltSize = spec.BoltSize;
            bolt.BoltStandard = spec.BoltStandard;
            bolt.Tolerance = spec.Tolerance;
            bolt.CutLength = spec.CutLength;
            bolt.ExtraLength = spec.ExtraLength;
            bolt.Bolt = !spec.HolesOnly;
            bolt.Washer1 = spec.Washer1;
            bolt.Washer2 = spec.Washer2;
            bolt.Washer3 = spec.Washer3;
            bolt.Nut1 = spec.Nut1;
            bolt.Nut2 = spec.Nut2;
            foreach (var other in others) bolt.AddOtherPartToBolt(other);
            progress.BeginWrite();
            if (!bolt.Insert()) throw new InvalidOperationException("Tekla refused to insert the bolt group (Insert returned false).");
            write.CreatedCount = 1;
            result.BoltGroupGuid = ModelGuid(bolt);
            write.CreatedGuids.Add(result.BoltGroupGuid);
            bolt.SetUserProperty("MCP_ORIGIN", "mcp:create_bolt_group");
            model.CommitChanges();

            // Read back in global coordinates and compare; one correction for a uniform offset.
            handler.SetCurrentTransformationPlane(new TSM.TransformationPlane());
            var actual = ReadBolts(bolt);
            var ordered = BoltLayout.InRequestOrder(spec.Positions, actual);
            var offset = BoltLayout.UniformOffset(spec.Positions, ordered);
            if (offset != null)
            {
                handler.SetCurrentTransformationPlane(local);
                bolt.Select();
                var o = new Point3D(Vec.Dot(offset, frame.X), Vec.Dot(offset, frame.Y), Vec.Dot(offset, frame.Z));
                bolt.FirstPosition = new TSG.Point(-o.X, -o.Y, -o.Z);
                bolt.SecondPosition = new TSG.Point(1000 - o.X, -o.Y, -o.Z);
                if (bolt.Modify())
                {
                    model.CommitChanges();
                    result.CorrectedOffset = offset;
                    result.Warnings.Add("Tekla placed every bolt " + Math.Round(Vec.Norm(offset), 1) +
                                        " mm off the requested positions; the base line was moved once to correct it.");
                }
                handler.SetCurrentTransformationPlane(new TSM.TransformationPlane());
                actual = ReadBolts(bolt);
            }
            progress.Complete();
            result.Checks = BoltLayout.Compare(spec.Positions, actual);
            result.MaxDeviationMm = result.Checks.Count == 0 ? (double?)null : result.Checks.Max(c => c.DeviationMm ?? double.MaxValue);
            if (actual.Count != spec.Positions.Count)
                write.Errors.Add("Tekla reports " + actual.Count + " bolts for " + spec.Positions.Count + " requested positions.");
            else if (result.MaxDeviationMm > 1)
                write.Errors.Add("The bolts are up to " + result.MaxDeviationMm + " mm from the requested positions (see checks).");
            try
            {
                var cs = bolt.GetCoordinateSystem();
                var axis = Vec.Unit(ToPoint3D(TSG.Vector.Cross(cs.AxisX, cs.AxisY)));
                if (axis != null && Math.Abs(Vec.Dot(axis, frame.Z)) < 0.999)
                    result.Warnings.Add("The bolt axis Tekla reports (" + Vec.Round(axis, 3).X + ", " + Vec.Round(axis, 3).Y + ", " +
                                        Vec.Round(axis, 3).Z + ") is not the requested axis.");
            }
            catch
            {
                // informative only
            }
        }
        catch (Exception ex)
        {
            progress.Fail(ex);
            write.Errors.Add(ErrorText.Flatten(ex));
        }
        finally
        {
            handler.SetCurrentTransformationPlane(previous);
        }
        Stamp(write, progress);
        return result;
    }

    private static List<Point3D> ReadBolts(TSM.BoltGroup bolt)
    {
        bolt.Select();
        var list = new List<Point3D>();
        foreach (var p in bolt.BoltPositions ?? new ArrayList())
            if (p is TSG.Point point) list.Add(ToPoint3D(point));
        return list;
    }

    // ------------------------------------------------------------------ polybeam points ----

    public WriteResult MovePolyBeamPoints(string guid, IReadOnlyList<Point3D> points, bool apply)
    {
        var result = new WriteResult { Operation = "move_polybeam_points", Applied = apply, Backend = BackendName, PlannedCount = 1 };
        var model = GetConnectedModel();
        return InGlobalWorkPlane(model, () =>
        {
            if (!Guid.TryParse(guid, out var g) || !(model.SelectModelObject(new TS.Identifier(g)) is TSM.PolyBeam beam))
                throw new ArgumentException("'" + guid + "' is not a PolyBeam in the open model.");
            var contour = beam.Contour?.ContourPoints;
            if (contour == null || contour.Count != (points?.Count ?? 0))
                throw new ArgumentException("The PolyBeam has " + (contour?.Count ?? 0) + " contour points; got " + (points?.Count ?? 0) + ".");
            if (MapBasic(beam) is ModelObjectInfo info) result.Preview.Add(info);
            var progress = new WriteProgress();
            if (!apply) return Stamp(result, progress);
            try
            {
                for (var i = 0; i < contour.Count; i++)
                    if (contour[i] is TSM.ContourPoint cp) cp.SetPoint(ToPoint(points![i])); // keeps the chamfer
                progress.BeginWrite();
                beam.SetUserProperty("MCP_ORIGIN", "mcp:offset_curved_beam");
                if (!beam.Modify()) throw new InvalidOperationException("Tekla refused to modify the PolyBeam.");
                result.ModifiedCount = 1;
                model.CommitChanges();
                progress.Complete();
            }
            catch (Exception ex)
            {
                progress.Fail(ex);
                result.Errors.Add(ErrorText.Flatten(ex));
            }
            return Stamp(result, progress);
        });
    }

    // ------------------------------------------------------------------ reference models ----

    public IReadOnlyList<ReferenceModelInfo> ListReferenceModels()
    {
        var model = GetConnectedModel();
        return InGlobalWorkPlane(model, () =>
            Drain(model.GetModelObjectSelector().GetAllObjectsWithType(TSM.ModelObject.ModelObjectEnum.REFERENCE_MODEL))
                .OfType<TSM.ReferenceModel>().Select(MapReferenceModel).ToList());
    }

    private static ReferenceModelInfo MapReferenceModel(TSM.ReferenceModel r)
    {
        var info = new ReferenceModelInfo
        {
            Id = r.Identifier.ID,
            Guid = ModelGuid(r),
            Filename = r.Filename ?? "",
            Scale = r.Scale,
            RotationDeg = ReadOptionalDouble(r, "Rotation") ?? 0.0,
            Position = r.Position != null ? ToPoint3D(r.Position) : new Point3D(),
        };
        try { info.ActiveFilePath = r.ActiveFilePath; } catch { /* older revisions */ }
        try { info.Visibility = r.Visibility.ToString(); } catch { /* informative */ }
        info.Title = r.GetType().GetProperty("Title")?.GetValue(r, null) as string
                     ?? System.IO.Path.GetFileNameWithoutExtension(info.Filename) ?? "";
        return info;
    }

    public ReferenceModelJob PlaceReferenceModel(ReferenceModelPlacement placement, bool apply, double waitSeconds)
    {
        placement = placement ?? new ReferenceModelPlacement();
        var model = GetConnectedModel();
        TSM.ReferenceModel? existing = null;
        if (placement.ReferenceModelId.HasValue)
        {
            existing = model.SelectModelObject(new TS.Identifier(placement.ReferenceModelId.Value)) as TSM.ReferenceModel
                       ?? throw new ArgumentException("No reference model with id " + placement.ReferenceModelId + ".");
        }
        else if (string.IsNullOrWhiteSpace(placement.File) || !System.IO.File.Exists(placement.File))
        {
            throw new ArgumentException("file '" + placement.File + "' does not exist on this PC.");
        }
        var job = new ReferenceModelJob
        {
            Kind = existing != null ? "move" : "insert",
            Request = placement,
            Before = existing != null ? InGlobalWorkPlane(model, () => MapReferenceModel(existing)) : null,
            Backend = BackendName,
        };
        if (!apply)
        {
            job.Message = "Preview: nothing done. apply=true starts the job in the background; poll tekla_get_reference_model_job.";
            return job;
        }
        return ReferenceJobs.Start(job, j => InGlobalWorkPlane(model, () =>
        {
            // TODO(windows): runs on a worker thread; ReferenceModel.Insert/Modify took 55 s / 15 s live on a 719 MB IFC.
            var target = existing;
            if (target == null)
            {
                target = new TSM.ReferenceModel(placement.File!, ToPoint(placement.Position ?? new Point3D()), placement.Scale ?? 1.0);
#pragma warning disable CS0618 // Rotation (about Z) is the placement the tool offers; Rotation3D is the full 3D form.
                if (placement.RotationDeg.HasValue) target.Rotation = placement.RotationDeg.Value;
#pragma warning restore CS0618
                if (!string.IsNullOrWhiteSpace(placement.Title))
                    target.GetType().GetProperty("Title")?.SetValue(target, placement.Title, null);
                j.Outcome = WriteOutcome.Unknown;
                if (!target.Insert())
                {
                    j.Outcome = WriteOutcome.NotWritten;
                    j.Message = "Tekla refused to insert the reference model (Insert returned false).";
                    return false;
                }
            }
            else
            {
                if (placement.Position != null) target.Position = ToPoint(placement.Position);
#pragma warning disable CS0618 // Rotation (about Z) is the placement the tool offers; Rotation3D is the full 3D form.
                if (placement.RotationDeg.HasValue) target.Rotation = placement.RotationDeg.Value;
#pragma warning restore CS0618
                if (placement.Scale.HasValue) target.Scale = placement.Scale.Value;
                j.Outcome = WriteOutcome.Unknown;
                if (!target.Modify())
                {
                    j.Outcome = WriteOutcome.NotWritten;
                    j.Message = "Tekla refused to move the reference model (Modify returned false).";
                    return false;
                }
            }
            model.CommitChanges();
            target.Select();
            j.After = MapReferenceModel(target);
            return true;
        }), waitSeconds);
    }

    public ReferenceModelJob? GetReferenceModelJob(string jobId) => ReferenceJobs.Get(jobId);

    private static bool MatchesFamilies(PartFilter filter, ShiftPart part) =>
        !filter.IsEmpty && filter.Families.Any(f => CaptureSetup.Matches(f, part.Name, part.Class));
}
