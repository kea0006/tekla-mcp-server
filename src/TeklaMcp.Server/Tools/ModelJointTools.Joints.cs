using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using ModelContextProtocol.Server;
using TeklaMcp.Core;
using TeklaMcp.Core.Geometry;
using TeklaMcp.Core.Joints;
using TeklaMcp.Core.Models;
using TeklaMcp.Core.Structure;

namespace TeklaMcp.Server.Tools;

public static partial class ModelJointTools
{
    /// <summary>showProgress around one call: whatever happens, Dispose puts the view back.</summary>
    private sealed class ProgressView : IDisposable
    {
        private readonly ITeklaModelService _model;
        private readonly List<string> _warnings;
        private readonly bool _on;
        private bool _coloured;

        public ProgressView(ITeklaModelService model, bool on, string label, IEnumerable<Point3D> around, List<string> warnings)
        {
            _model = model;
            _warnings = warnings;
            var points = around.ToList();
            _on = on && points.Count > 0;
            if (!_on) return;
            var box = new Box3D(new Point3D(points.Min(p => p.X), points.Min(p => p.Y), points.Min(p => p.Z)),
                new Point3D(points.Max(p => p.X), points.Max(p => p.Y), points.Max(p => p.Z)));
            var warning = model.BeginJointView(box, label);
            if (warning != null) warnings.Add(warning);
        }

        public void Color(IEnumerable<string> guids, string role)
        {
            if (!_on) return;
            _model.ColorJointView(guids.ToList(), role);
            _coloured = true;
        }

        public void Clashes(ClashResult? check)
        {
            if (check != null) Color(check.Findings.Where(f => f.Kind == "overlap").SelectMany(f => new[] { f.PartAGuid, f.PartBGuid }).Distinct(), "clash");
        }

        public void Dispose()
        {
            if (_on) _warnings.AddRange(_model.EndJointView(_coloured ? 2 : 0));
        }
    }

    private static T Checked<T>(Func<T> action)
    {
        try { return action(); }
        catch (ArgumentException ex) { throw new ModelContextProtocol.McpException(ex.Message); }
    }

    private static FaceSolid SolidOf(ITeklaModelService model, string guid, out PartSolidGeometry solid)
    {
        solid = model.GetPartSolids(new PartSolidRequest { Guids = new List<string> { guid }, MaxFaces = 20000, MaxPoints = 200000 }).FirstOrDefault()
                ?? new PartSolidGeometry();
        if (!solid.Found) throw new ModelContextProtocol.McpException("Part " + guid + " not found or without a solid. " + solid.Message);
        if (solid.Truncated) throw new ModelContextProtocol.McpException("The solid of part " + guid + " is too detailed to be read (" + solid.TruncatedReason + ").");
        return FaceSolid.From(solid);
    }

    /// <summary>The ends of a part with their tangents and its solid; the caller picks the end.</summary>
    private static (JointEnd Start, JointEnd End) EndsOf(ITeklaModelService model, string guid)
    {
        var g = model.GetPartCurveGeometry(new PartCurveGeometryRequest { Guid = guid });
        if (!g.Found) throw new ModelContextProtocol.McpException("Part " + guid + " not found. " + g.Message);
        var ends = FitPlanner.Ends(g) ?? throw new ModelContextProtocol.McpException("Part " + guid + " (" + g.Type + ") has no axis: a beam, column or PolyBeam is expected.");
        var solid = SolidOf(model, guid, out _);
        return (new JointEnd { Guid = g.Guid, Name = g.Name, End = ends.Start, Other = ends.End, Out = ends.StartOut, Solid = solid },
            new JointEnd { Guid = g.Guid, Name = g.Name, End = ends.End, Other = ends.Start, Out = ends.EndOut, Solid = solid });
    }

    private static string Id(string? guid, string name)
    {
        var g = (guid ?? "").Trim();
        if (g.Length == 0) throw new ModelContextProtocol.McpException(name + " is required (part GUID).");
        return g;
    }

    /// <summary>Preview, or write + colours + local clash check.</summary>
    private static JointResult Finish(ITeklaModelService model, JointResult r, WriteTarget target, bool apply, bool showProgress, string label)
    {
        r.Target = target;
        var points = r.Plan.Plates.SelectMany(p => p.Contour).Concat(r.Plan.Cuts.SelectMany(c => c.Contour)).ToList();
        using (var view = new ProgressView(model, showProgress && apply, label, points, r.Warnings))
        {
            r.Applied = Checked(() => model.ApplyJoint(r.Plan, apply));
            r.Warnings.AddRange(r.Applied.Warnings);
            r.Applied.Warnings.Clear();
            var w = r.Applied.Write;
            if (string.IsNullOrEmpty(w.Outcome)) w.Outcome = WriteOutcome.FromCounts(apply, w.CreatedCount, w.Errors.Count);
            r.Outcome = w.Outcome;
            if (!apply) return r;
            if (w.Outcome == WriteOutcome.NotWritten || w.Outcome == WriteOutcome.Unknown)
                throw new ModelContextProtocol.McpException(
                    (r.Applied.RolledBack ? "Nothing was kept in the model: " : "The write failed and the model may be changed: ") + string.Join(" | ", w.Errors) + " " + w.Message);
            var plates = r.Applied.Created.Where(c => c.Kind == "plate").Select(c => c.Guid).ToList();
            var touched = r.Plan.Fits.Select(f => f.PartGuid).Concat(r.Plan.Cuts.Select(c => c.Target))
                .Where(g => r.Plan.Plates.All(p => p.Key != g)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            view.Color(touched, "modified");
            view.Color(plates, "created");
            r.LocalCheck = model.CheckLocalClashes(new LocalClashRequest { Guids = plates.Concat(touched).ToList() });
            view.Clashes(r.LocalCheck);
        }
        return r;
    }

    [McpServerTool(Name = "tekla_end_plate_joint", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false)]
    [Description(
        "Join two parts end to end with a pair of bolted end plates (straight members or curved PolyBeams). The plates lie in the plane " +
        "bisecting the two axes; each part is cut back by the plate thickness, each plate is welded to its part in the shop, and the bolts are " +
        "laid out in the plate's own frame. Bolts left at 0 are chosen: as wide as possible with the edge distance (1.2 x d0 rounded up to 5 mm, " +
        "25 mm for M16) and room for the washer beside the profile. One washer, nut side; class 8.8; site bolts. The ends used are the two " +
        "nearest each other. Preview by default. After apply: created objects, weight balance (an unexplained change is taken back) and a local clash check.")]
    public static JointResult EndPlateJoint(
        ITeklaModelService model,
        [Description("GUID of the first part.")] string partA,
        [Description("GUID of the second part.")] string partB,
        [Description("Thickness of each plate, mm (default 20).")] double thicknessMm = 20,
        [Description("'section' (default: outline of the profile, flush) or 'rect' (rectangle around it + overhang).")] string shape = "section",
        [Description("shape='rect': overhang on the left and right, mm.")] double overhangXMm = 0,
        [Description("shape='rect': overhang at the top and bottom, mm.")] double overhangYMm = 0,
        [Description("Bolt diameter, mm (default 20).")] double boltSize = 20,
        [Description("Bolt rows, one above the other (0 = chosen).")] int rows = 0,
        [Description("Bolt files, side by side (0 = chosen).")] int columns = 0,
        [Description("Vertical pitch between rows, mm (0 = chosen).")] double pitchMm = 0,
        [Description("Horizontal gauge between files, mm (0 = chosen).")] double gaugeMm = 0,
        [Description("Moves the bolts sideways from the plate's centre, mm.")] double offsetXMm = 0,
        [Description("Moves the bolts up from the plate's centre, mm.")] double offsetYMm = 0,
        [Description("Bolt assembly standard of the Tekla catalogue (default '" + BoltGroupSpec.DefaultStandard + "'; a warning says when the open catalogue lacks it).")] string boltStandard = BoltGroupSpec.DefaultStandard,
        [Description("Weld size a, mm (0 = by thickness: 5, 6 or 8).")] double weldMm = 0,
        [Description("Plate material (default S275JR).")] string material = "S275JR",
        [Description("Plate name (default PLATINE ABOUT).")] string name = "PLATINE ABOUT",
        [Description("Plate class (default 4).")] string partClass = "4",
        [Description("false (default) = preview; true = write.")] bool apply = false,
        [Description(ShowProgressDescription)] bool showProgress = false,
        [Description(ToolHelpers.ExpectedModelPathDescription)] string? expectedModelPath = null)
    {
        if (!(thicknessMm >= 3 && thicknessMm <= 100)) throw new ModelContextProtocol.McpException("thicknessMm must be between 3 and 100.");
        var form = (shape ?? "section").Trim().ToLowerInvariant();
        if (form != "section" && form != "rect") throw new ModelContextProtocol.McpException("shape must be 'section' or 'rect'.");
        if (form == "section" && (overhangXMm != 0 || overhangYMm != 0)) throw new ModelContextProtocol.McpException("An overhang needs shape='rect'.");
        var target = ToolHelpers.ResolveTarget(model, expectedModelPath);
        string ga = Id(partA, "partA"), gb = Id(partB, "partB");
        if (string.Equals(ga, gb, StringComparison.OrdinalIgnoreCase)) throw new ModelContextProtocol.McpException("partA and partB are the same part.");
        var a = EndsOf(model, ga);
        var b = EndsOf(model, gb);
        var pair = new[] { (a.Start, b.Start), (a.Start, b.End), (a.End, b.Start), (a.End, b.End) }.OrderBy(p => Vec.Distance(p.Item1.End, p.Item2.End)).First();
        var plan = Checked(() => EndPlatePlanner.Plan(pair.Item1, pair.Item2, new EndPlateOptions
        {
            Thickness = thicknessMm, Shape = form, OverhangX = overhangXMm, OverhangY = overhangYMm, Bolt = boltSize, Standard = boltStandard, Rows = rows, Columns = columns,
            PitchY = pitchMm, GaugeX = gaugeMm, OffsetX = offsetXMm, OffsetY = offsetYMm, Weld = weldMm, Material = material, Name = name, Class = partClass,
        }));
        return Finish(model, plan, target, apply, showProgress, "Platines d'about");
    }

    [McpServerTool(Name = "tekla_cleat_connection", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false)]
    [Description(
        "Connect a carried part (purlin, trimmer) to a support (rafter) with a cleat: a plate welded to the support in the shop, lying against the " +
        "carried part's web at tw/2 + webGapMm, bolted through that web. The cleat reaches the support's web and is notched to stay clear of its " +
        "flanges. Edge distances are checked (1.2 x d0 rounded up to 5 mm, 25 mm for M16). One washer, nut side; class 8.8; site bolts. The carried " +
        "part's end nearest the support is used and is not recut. Preview by default. After apply: created objects, weight balance (an unexplained change is taken back) and a local clash check.")]
    public static JointResult CleatConnection(
        ITeklaModelService model,
        [Description("GUID of the support (rafter).")] string support,
        [Description("GUID of the carried part (purlin).")] string carried,
        [Description("Cleat thickness, mm (default 10).")] double thicknessMm = 10,
        [Description("Side of the carried part's web: 'right' (default) or 'left', looking towards the support.")] string side = "right",
        [Description("Play between cleat and web, mm (default 1).")] double webGapMm = 1,
        [Description("Clearance to the support's flanges, mm (default 5).")] double flangeGapMm = 5,
        [Description("Bolt diameter, mm (default 16).")] double boltSize = 16,
        [Description("Bolts across the depth (default 2).")] int rows = 2,
        [Description("Bolts along the carried part (default 1).")] int columns = 1,
        [Description("Pitch across the depth, mm (0 = chosen).")] double pitchMm = 0,
        [Description("Spacing along the carried part, mm (0 = chosen).")] double spacingMm = 0,
        [Description("From the carried part's end to the first bolt, mm (0 = 2 x d0).")] double endDistanceMm = 0,
        [Description("Cleat height, mm (0 = the free height between the flanges).")] double heightMm = 0,
        [Description("Bolt assembly standard of the Tekla catalogue (default '" + BoltGroupSpec.DefaultStandard + "'; a warning says when the open catalogue lacks it).")] string boltStandard = BoltGroupSpec.DefaultStandard,
        [Description("Weld size a on both sides, mm (0 = by thickness).")] double weldMm = 0,
        [Description("Cleat material (default S275JR).")] string material = "S275JR",
        [Description("Cleat name (default ECLISSE PANNE).")] string name = "ECLISSE PANNE",
        [Description("Cleat class (default 3).")] string partClass = "3",
        [Description("false (default) = preview; true = write.")] bool apply = false,
        [Description(ShowProgressDescription)] bool showProgress = false,
        [Description(ToolHelpers.ExpectedModelPathDescription)] string? expectedModelPath = null)
    {
        if (!(thicknessMm >= 3 && thicknessMm <= 60)) throw new ModelContextProtocol.McpException("thicknessMm must be between 3 and 60.");
        if (rows < 1 || columns < 1 || rows * columns > 24) throw new ModelContextProtocol.McpException("rows and columns must be at least 1 (24 bolts at most).");
        var s = (side ?? "right").Trim().ToLowerInvariant();
        if (s != "right" && s != "left") throw new ModelContextProtocol.McpException("side must be 'right' or 'left'.");
        var target = ToolHelpers.ResolveTarget(model, expectedModelPath);
        string gs = Id(support, "support"), gc = Id(carried, "carried");
        if (string.Equals(gs, gc, StringComparison.OrdinalIgnoreCase)) throw new ModelContextProtocol.McpException("support and carried are the same part.");
        var solid = SolidOf(model, gs, out var raw);
        var box = new Box3D(raw.AabbMin!, raw.AabbMax!);
        var info = model.GetPartCurveGeometry(new PartCurveGeometryRequest { Guid = gs });
        var ends = EndsOf(model, gc);
        // The end nearest the support's steel, not only its box (a sloping rafter's box is large).
        double Near(JointEnd e) => Math.Min(solid.Hits(Vec.Sub(e.End, Vec.Scale(e.Out, 600)), e.Out, 1200).Select(h => Math.Abs(h - 600)).DefaultIfEmpty(5000).Min(), 5000) + FitPlanner.DistanceToBox(e.End, box);
        var end = Near(ends.Start) < Near(ends.End) ? ends.Start : ends.End;
        var plan = Checked(() => CleatPlanner.Plan(new JointEnd { Guid = info.Guid, Name = info.Name, Solid = solid }, end, new CleatOptions
        {
            Thickness = thicknessMm, WebGap = webGapMm, FlangeGap = flangeGapMm, Bolt = boltSize, Standard = boltStandard, Rows = rows, Columns = columns, PitchV = pitchMm,
            PitchAlong = spacingMm, EndDistance = endDistanceMm, Height = heightMm, Weld = weldMm, Side = s == "right" ? 1 : -1, Material = material, Name = name, Class = partClass,
        }));
        return Finish(model, plan, target, apply, showProgress, "Eclisse " + end.Name);
    }

    [McpServerTool(Name = "tekla_notch_around", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false)]
    [Description(
        "Cut an opening in a flat plate around a part running through it, with a gap. The opening follows the crossing part's axis, so a skew " +
        "crossing keeps its gap through the thickness. shape='profile' (default) follows the section, 'box' is its rectangle. When less than " +
        "minStripMm of plate would be left at an edge, the opening is carried out through that edge. A cut that would split the plate in two is " +
        "taken back. Preview by default. After apply: the cut, weight balance and a local clash check.")]
    public static JointResult NotchAround(
        ITeklaModelService model,
        [Description("GUID of the plate to cut.")] string plate,
        [Description("GUID of the part running through it.")] string crossing,
        [Description("Gap around the crossing part, mm (default 3).")] double gapMm = 3,
        [Description("'profile' (default) or 'box'.")] string shape = "profile",
        [Description("Thinnest strip of plate kept at an edge, mm (default 20).")] double minStripMm = 20,
        [Description("false (default) = preview; true = write.")] bool apply = false,
        [Description(ShowProgressDescription)] bool showProgress = false,
        [Description(ToolHelpers.ExpectedModelPathDescription)] string? expectedModelPath = null)
    {
        var form = (shape ?? "profile").Trim().ToLowerInvariant();
        if (form != "profile" && form != "box") throw new ModelContextProtocol.McpException("shape must be 'profile' or 'box'.");
        if (!(gapMm >= 0 && gapMm <= 100)) throw new ModelContextProtocol.McpException("gapMm must be between 0 and 100.");
        var target = ToolHelpers.ResolveTarget(model, expectedModelPath);
        string gp = Id(plate, "plate"), gc = Id(crossing, "crossing");
        if (string.Equals(gp, gc, StringComparison.OrdinalIgnoreCase)) throw new ModelContextProtocol.McpException("plate and crossing are the same part.");
        var plateInfo = model.GetPartCurveGeometry(new PartCurveGeometryRequest { Guid = gp });
        var info = model.GetPartCurveGeometry(new PartCurveGeometryRequest { Guid = gc });
        var solid = SolidOf(model, gp, out _);
        var bodies = solid.Bodies();
        var plan = Checked(() => NotchPlanner.Plan(plateInfo.Guid, plateInfo.Name, solid, info.Name, SolidOf(model, gc, out _),
            info.Segments.Count > 0 ? info : null, gapMm, form, minStripMm));
        var result = Finish(model, plan, target, apply, showProgress, "Grugeage " + plateInfo.Name);
        if (!apply) return result;
        var after = SolidOf(model, plateInfo.Guid, out _);
        if (after.Bodies() > bodies)
        {
            var cut = result.Applied!.Created.First(c => c.Kind == "cut");
            var undone = model.DeleteJointCut(cut.Guid);
            throw new ModelContextProtocol.McpException("This opening would cut the plate in two" + (undone ? ": it was taken back, the plate is as before."
                : ", and Tekla refused to take it back: delete the cut " + cut.Guid + " or use Ctrl+Z."));
        }
        if (Math.Abs(result.Applied!.ExplainedWeightKg ?? 0) < 0.005 && Math.Abs(after.Volume() - solid.Volume()) < 1)
            result.Warnings.Add("Le plat n'a rien perdu : l'ouverture ne le touche pas.");
        return result;
    }

    [McpServerTool(Name = "tekla_split_part", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false)]
    [Description(
        "Cut a straight beam or a curved PolyBeam in two at a plane, with a gap on each side, without deforming the curve: both pieces are rebuilt " +
        "from the original reference line (each arc keeps its circle). Profile, position, class, numbering and user fields are kept; cuts, end " +
        "fittings, bolts and welds go to the piece they lie on. The original keeps its GUID as the first piece. The plane is given by point + " +
        "normal, or by atMm (distance along the part from its start, square cut). " +
        "Weight and lengths are checked and a wrong result is taken back. Preview by default.")]
    public static SplitPartResult SplitPart(
        ITeklaModelService model,
        [Description("GUID of the part to cut.")] string partGuid,
        [Description("A point of the cutting plane 'x,y,z' (global mm).")] string? point = null,
        [Description("Normal of the plane 'dx,dy,dz'; empty = square to the part at that point.")] string? normal = null,
        [Description("Instead of point: distance from the part's start along its axis, mm.")] double? atMm = null,
        [Description("Gap on each side of the plane, mm (default 0).")] double gapMm = 0,
        [Description("false (default) = preview; true = write.")] bool apply = false,
        [Description(ShowProgressDescription)] bool showProgress = false,
        [Description(ToolHelpers.ExpectedModelPathDescription)] string? expectedModelPath = null)
    {
        if (!(gapMm >= 0 && gapMm <= 500)) throw new ModelContextProtocol.McpException("gapMm must be between 0 and 500.");
        if (string.IsNullOrWhiteSpace(point) == (atMm == null)) throw new ModelContextProtocol.McpException("Give either point or atMm.");
        var target = ToolHelpers.ResolveTarget(model, expectedModelPath);
        var g = model.GetPartCurveGeometry(new PartCurveGeometryRequest { Guid = Id(partGuid, "partGuid") });
        if (!g.Found || g.Segments.Count == 0) throw new ModelContextProtocol.McpException("Part " + partGuid + " not found or without an axis. " + g.Message);
        Point3D? at = null;
        Point3D? direction = null;
        if (atMm is double distance)
        {
            var left = distance;
            foreach (var s in g.Segments)
            {
                if (left <= s.Length)
                {
                    at = CurveSplit.PointAt(s, left / s.Length);
                    direction = Vec.Sub(CurveSplit.PointAt(s, Math.Min(1, left / s.Length + 1e-4)), CurveSplit.PointAt(s, Math.Max(0, left / s.Length - 1e-4)));
                    break;
                }
                left -= s.Length;
            }
            if (distance <= 0 || at == null) throw new ModelContextProtocol.McpException("atMm must be between 0 and the part's length (" + Math.Round(g.Segments.Sum(s => s.Length)) + " mm).");
        }
        else at = ToolHelpers.ParsePoint(point!) ?? throw new ModelContextProtocol.McpException("point must be 'x,y,z'.");
        if (!string.IsNullOrWhiteSpace(normal)) direction = ToolHelpers.ParsePoint(normal!) ?? throw new ModelContextProtocol.McpException("normal must be 'dx,dy,dz'.");
        if (direction == null)
        {
            var best = double.MaxValue;
            foreach (var s in g.Segments)
                for (var i = 0; i < 400; i++)
                {
                    var p = CurveSplit.PointAt(s, i / 400.0);
                    var q = CurveSplit.PointAt(s, (i + 1) / 400.0);
                    var d = Vec.Distance(at, Vec.Scale(Vec.Add(p, q), 0.5));
                    if (d < best) { best = d; direction = Vec.Sub(q, p); }
                }
        }
        if (direction == null || Vec.Unit(direction) == null) throw new ModelContextProtocol.McpException("The plane has no normal.");

        var warnings = new List<string>();
        SplitPartResult result;
        using (var view = new ProgressView(model, showProgress && apply, "Coupe " + g.Name, new[] { at }, warnings))
        {
            result = Checked(() => model.SplitPart(new SplitPartRequest { Guid = g.Guid, Point = at, Normal = Vec.Unit(direction)!, GapMm = gapMm }, apply));
            result.Write.Target = target;
            if (string.IsNullOrEmpty(result.Write.Outcome)) result.Write.Outcome = WriteOutcome.FromCounts(apply, result.Write.CreatedCount, result.Write.Errors.Count);
            if (apply)
            {
                if (result.SecondGuid == null || result.Write.Outcome == WriteOutcome.Unknown)
                    throw new ModelContextProtocol.McpException((result.RolledBack ? "The part was not cut and is as before: " : "The cut failed and the model may be changed: ") +
                                                                string.Join(" | ", result.Write.Errors));
                view.Color(new[] { result.FirstGuid }, "modified");
                view.Color(new[] { result.SecondGuid }, "created");
                result.LocalCheck = model.CheckLocalClashes(new LocalClashRequest { Guids = new List<string> { result.FirstGuid, result.SecondGuid } });
                view.Clashes(result.LocalCheck);
            }
        }
        result.Warnings.AddRange(warnings);
        return result;
    }

    [McpServerTool(Name = "tekla_read_joint", ReadOnly = true, OpenWorld = false)]
    [Description(
        "Read the joint between two parts A and B in one call, without a script: the plates linking them (size, thickness, grade, weight), the bolt groups " +
        "(diameter, standard, hole, washers, positions, smallest pitch, smallest edge distance in each plate), the welds (throats, parts joined) and the end " +
        "cuts. 'findings' lists what a checker should look at: a pitch under 2.2 d0, an edge distance under 1.2 d0 (EN 1993-1-8 table 3.3 minima, " +
        "direction of the load not considered), a bolt outside its plate, and the TDA rules that can be read here: washers other than one on the nut side, " +
        "a bolt class above 8.8, a plate grade above S275, a plate larger than a 2000 x 4000 sheet. Edge distances are measured in the " +
        "plates only, not in the rolled profiles. Changes nothing.")]
    public static JointReading ReadJoint(
        ITeklaModelService model,
        [Description("GUID of part A (a beam or column of the joint).")] string partA,
        [Description("GUID of part B (the other beam of the joint).")] string partB,
        [Description("Other plates to read with the joint (stiffeners not linked to both parts): GUIDs separated by ',' or ';'.")] string? extraPlates = null,
        [Description("true = include every bolt position (global mm); false (default) = counts and measures only.")] bool includePositions = false)
    {
        var reading = Checked(() => JointReader.Describe(model.ReadJoint(Id(partA, "partA"), Id(partB, "partB"), ToolHelpers.ParseList(extraPlates))));
        if (!includePositions) foreach (var g in reading.BoltGroups) g.Positions.Clear();
        return reading;
    }
    [McpServerTool(Name = "tekla_copy_joint", ReadOnly = false, Destructive = true, Idempotent = true, OpenWorld = false)]
    [Description(
        "Copy a validated joint between parts A and B (plates, welds, bolts, end cuts) to every similar place in the model: same pair of profiles, " +
        "same angle within angleToleranceDeg, same position within positionToleranceMm. A must be the straight part carrying the joint (the rafter); a " +
        "mirrored place gets the mirrored joint. Places whose two parts are already linked are listed and skipped. The preview lists the places; " +
        "apply writes them one after the other, checks the weight of each and stops at the first problem. Restrict with onlyParts.")]
    public static JointCopyResult CopyJoint(
        ITeklaModelService model,
        [Description("GUID of part A of the validated joint (straight part carrying it, e.g. the rafter).")] string partA,
        [Description("GUID of part B of the validated joint (e.g. the purlin).")] string partB,
        [Description("Largest difference of angle, degrees (default 0.5).")] double angleToleranceDeg = 0.5,
        [Description("Largest difference of position of B's end, mm (default 2).")] double positionToleranceMm = 2,
        [Description("Copy only to places using one of these parts: GUIDs separated by ',' or ';'.")] string? onlyParts = null,
        [Description("Other plates to copy with the joint (stiffeners): GUIDs separated by ',' or ';'.")] string? extraPlates = null,
        [Description("Most places written in one call (default 10, at most 25).")] int maxCopies = 10,
        [Description("false (default) = preview (the list of places); true = write.")] bool apply = false,
        [Description(ShowProgressDescription)] bool showProgress = false,
        [Description(ToolHelpers.ExpectedModelPathDescription)] string? expectedModelPath = null)
    {
        if (!(angleToleranceDeg >= 0 && angleToleranceDeg <= 10)) throw new ModelContextProtocol.McpException("angleToleranceDeg must be between 0 and 10.");
        if (!(positionToleranceMm >= 0 && positionToleranceMm <= 50)) throw new ModelContextProtocol.McpException("positionToleranceMm must be between 0 and 50.");
        if (maxCopies < 1 || maxCopies > 25) throw new ModelContextProtocol.McpException("maxCopies must be between 1 and 25.");
        var target = ToolHelpers.ResolveTarget(model, expectedModelPath);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var result = new JointCopyResult { Target = target };
        var source = Checked(() => model.ReadJoint(Id(partA, "partA"), Id(partB, "partB"), ToolHelpers.ParseList(extraPlates)));
        result.Warnings.AddRange(source.Warnings);
        var membersA = model.FindMembers(source.A.Profile);
        var membersB = string.Equals(source.A.Profile, source.B.Profile, StringComparison.OrdinalIgnoreCase) ? membersA : model.FindMembers(source.B.Profile);
        var found = Checked(() => JointCopyPlanner.Find(source, membersA, membersB, angleToleranceDeg, positionToleranceMm));
        var only = new HashSet<string>(ToolHelpers.ParseList(onlyParts), StringComparer.OrdinalIgnoreCase);
        if (only.Count > 0) found = found.Where(f => only.Contains(f.Site.PartA) || only.Contains(f.Site.PartB)).ToList();
        result.Similar = found.Count;
        var links = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
        IReadOnlyList<string> Links(string g) => links.TryGetValue(g, out var known) ? known : links[g] = model.LinkedParts(g);
        foreach (var (site, _) in found)
        {
            result.Sites.Add(site);
            // Linked directly, or through a common plate.
            if (!Links(site.PartA).Contains(site.PartB, StringComparer.OrdinalIgnoreCase) && !Links(site.PartA).Intersect(Links(site.PartB), StringComparer.OrdinalIgnoreCase).Any() &&
                !Links(site.PartB).Any(p => Links(p).Contains(site.PartA, StringComparer.OrdinalIgnoreCase) || Links(p).Intersect(Links(site.PartA), StringComparer.OrdinalIgnoreCase).Any(q => q != site.PartB))) continue;
            site.Status = "already_joined";
            result.AlreadyJoined++;
        }
        var j = source.Joint;
        result.Summary.Add("Assemblage modèle " + source.A.Name + " (" + source.A.Profile + ") / " + source.B.Name + " (" + source.B.Profile + ") : " + j.Plates.Count + " plat(s), " +
                           j.Bolts.Sum(b => b.Positions.Count) + " boulon(s), " + j.Welds.Count + " soudure(s), " + j.Fits.Count + " recoupe(s), " + Math.Round(j.Plates.Sum(p => p.WeightKg), 1) + " kg");
        result.Summary.Add(result.Similar + " situation(s) semblable(s), dont " + result.AlreadyJoined + " déjà assemblée(s) ; " + (result.Similar - result.AlreadyJoined) + " à faire");
        result.Warnings.AddRange(model.ApplyJoint(source.Joint, false).Warnings);
        result.Outcome = WriteOutcome.Planned;
        if (!apply) return result;

        var before = model.GetModelBalance(20);
        var created = new List<string>();
        var todo = found.Where(f => f.Site.Status == "planned").ToList();
        for (var i = 0; i < todo.Count; i++)
        {
            var (site, joint) = todo[i];
            if (i >= maxCopies || clock.Elapsed.TotalSeconds > 40)
            {
                foreach (var rest in todo.Skip(i)) rest.Site.Status = "not_reached";
                result.Warnings.Add((todo.Count - i) + " situation(s) restante(s) : relance le même appel pour continuer (celles déjà faites sont reconnues).");
                break;
            }
            using var view = new ProgressView(model, showProgress, "Recopie " + (i + 1) + "/" + todo.Count, joint.Plates.SelectMany(p => p.Contour).Concat(joint.Bolts.SelectMany(b => b.Positions)), result.Warnings);
            var done = model.ApplyJoint(joint, true);
            if (done.Write.Outcome != WriteOutcome.Committed && done.Write.CreatedCount == 0 || done.RolledBack || done.Write.Errors.Count > 0)
            {
                site.Status = "failed";
                site.Note = string.Join(" | ", done.Write.Errors);
                foreach (var rest in todo.Skip(i + 1)) rest.Site.Status = "not_reached";
                result.Warnings.Add("Arrêt à la situation " + (i + 1) + " : " + (done.RolledBack ? "elle a été annulée, les précédentes sont gardées." : "l'état de la maquette est à vérifier."));
                break;
            }
            site.Status = "copied";
            site.WeightKg = done.BalanceDelta?.WeightKg;
            site.CreatedGuids = done.Created.Where(c => c.Kind == "plate" || c.Kind == "bolts").Select(c => c.Guid).ToList();
            var plates = done.Created.Where(c => c.Kind == "plate").Select(c => c.Guid).ToList();
            created.AddRange(plates);
            var check = plates.Count > 0 ? model.CheckLocalClashes(new LocalClashRequest { Guids = plates }) : null;
            site.Clashes = check?.Overlaps ?? 0;
            result.Copied++;
            view.Color(new[] { site.PartA, site.PartB }, "modified");
            view.Color(plates, "created");
            view.Clashes(check);
        }
        result.BalanceDelta = TeklaMcp.Core.Checkpoints.Balance.Compare(before, model.GetModelBalance(20));
        if (created.Count > 0) result.LocalCheck = model.CheckLocalClashes(new LocalClashRequest { Guids = created });
        var failed = result.Sites.Count(s => s.Status == "failed");
        result.Outcome = result.Copied == 0 ? WriteOutcome.NotWritten : failed > 0 ? WriteOutcome.Partial : WriteOutcome.Committed;
        if (result.Copied == 0 && failed > 0) throw new ModelContextProtocol.McpException("Nothing was copied: " + result.Sites.First(s => s.Status == "failed").Note);
        return result;
    }
}
