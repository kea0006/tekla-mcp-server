using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using TeklaMcp.Core;
using TeklaMcp.Core.FileExchange;
using TeklaMcp.Core.Models;
using TeklaMcp.Core.Rendering;
using TeklaMcp.Core.Structure;

namespace TeklaMcp.Server.Tools;

/// <summary>
/// Structure work (fork lot 3): section by plane, shift with stretch, clearance by rays, bolt group
/// from global positions, concentric offset of an arc PolyBeam.
/// </summary>
[McpServerToolType]
[Toolset(ToolExposure.Model)]
public static class ModelStructureTools
{
    private const string FilterSyntax =
        "Families separated by ';': 'name:ARBALETRIER; class:3; name:LIT*' (a bare value is a name; * wildcard).";

    // ------------------------------------------------------------------ section ----

    [McpServerTool(Name = "tekla_section_by_plane", ReadOnly = false, Destructive = true, Idempotent = true,
        OpenWorld = false)]
    [Description(
        "Cut the parts by a plane and return each cut contour in PLANE coordinates (u along the plane, " +
        "z = global Z projected on the plane), with name, profile, class and GUID. The plane is a point + " +
        "normal, or a grid line (gridAxis + gridLabel: the vertical plane through that line). Live: Tekla " +
        "Solid.IntersectAllFaces on each part whose box straddles the plane. With path (.json or .dxf, " +
        "allowed roots as for tekla_export_parts_file) the contours go to the file and the answer keeps " +
        "counts + one summary line per part; without path the contours come in the answer, capped. " +
        "image=true adds a PNG of the section. Writes nothing in the model.")]
    public static IEnumerable<ContentBlock> SectionByPlane(
        ITeklaModelService model,
        [Description("A point on the plane 'x,y,z' (global mm). Not needed with gridAxis/gridLabel.")]
        string? point = null,
        [Description("Plane normal 'nx,ny,nz' (global), e.g. '0,1,0' for a cut across Y. Not needed with a grid line.")]
        string? normal = null,
        [Description("Grid axis 'X' or 'Y' of the cutting grid line (with gridLabel).")]
        string? gridAxis = null,
        [Description("Label of the cutting grid line, e.g. '3' or 'C'.")]
        string? gridLabel = null,
        [Description("Only these parts. " + FilterSyntax)]
        string? filter = null,
        [Description("Optional output file, absolute, .json or .dxf (DXF: one closed polyline per loop, " +
                     "layer = part name, X = u, Y = z).")]
        string? path = null,
        [Description("Also return a PNG of the section. Default false.")]
        bool image = false,
        [Description("Cap on parts scanned (default 5000).")]
        int maxParts = 5000)
    {
        if (!string.IsNullOrWhiteSpace(path))
            ServerMode.ThrowIfReadOnly("tekla_section_by_plane with path (it writes a file)");
        var (planePoint, planeNormal, note) = ResolvePlane(model, point, normal, gridAxis, gridLabel);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        if (!PlaneFrame.TryCreate(planePoint, planeNormal, out var frame, out var planeError))
            throw new ModelContextProtocol.McpException(planeError);

        var scan = model.SectionByPlane(new SectionRequest
        {
            Point = planePoint,
            Normal = planeNormal,
            Filter = Families(filter, "filter"),
            MaxParts = Math.Max(1, Math.Min(maxParts, 50000)),
        });
        if (note != null) scan.Warnings.Insert(0, note);

        FilePathPolicy? policy = null;
        if (!string.IsNullOrWhiteSpace(path))
            policy = FilePathPolicy.FromEnvironment(ModelFolder(model));

        SectionResult result;
        try { result = SectionMath.Finish(scan, frame, policy, path, null, image); }
        catch (ArgumentException ex) { throw new ModelContextProtocol.McpException(ex.Message); }
        result.ElapsedSeconds = Math.Round(clock.Elapsed.TotalSeconds, 2);

        if (result.Image is RenderedImage png)
        {
            result.Image = null;
            return ModelVisualTools.Answer(png, result);
        }
        return new ContentBlock[] { new TextContentBlock { Text = Json(result) } };
    }

    // ------------------------------------------------------------------ shift ----

    [McpServerTool(Name = "tekla_shift_structure", ReadOnly = false, Destructive = true, Idempotent = false,
        OpenWorld = false)]
    [Description(
        "Move a structure by a vector (e.g. raise it 200 mm), keeping chosen parts in place and stretching " +
        "others (columns). Preview by default (apply=false): the plan lists what moves, what stretches, what " +
        "stays, and how each bolt group is handled. Rules: a part in 'fixed' stays; a part in 'stretch' keeps " +
        "the end that lies back and moves the end that lies further along the vector (its fittings/cuts and " +
        "bolts at that end move with it); every other part in scope moves. Bolt groups on ONE moved part " +
        "follow it by themselves and are NOT moved again (moving them twice put 32 hole groups 200 mm too " +
        "high); groups across several parts are moved explicitly. After apply: total weight before/after and " +
        "a check that every bolt is still inside the boxes of its parts. Round trip +v then -v gives the same " +
        "model.")]
    public static ShiftResult ShiftStructure(
        ITeklaModelService model,
        [Description("Move vector 'dx,dy,dz' (mm), e.g. '0,0,200'.")]
        string vector,
        [Description("Parts that stay in place. " + FilterSyntax)]
        string? fixedParts = null,
        [Description("Parts stretched instead of moved (columns). " + FilterSyntax)]
        string? stretch = null,
        [Description("Only parts of these families are concerned (empty = whole model). " + FilterSyntax)]
        string? scope = null,
        [Description("false (default) = preview only; true = write.")]
        bool apply = false,
        [Description("Refuse above this many parts to move or stretch (default 5000).")]
        int limit = 5000,
        [Description(ToolHelpers.ExpectedModelPathDescription)]
        string? expectedModelPath = null)
    {
        var v = ToolHelpers.ParsePoint(vector)
                ?? throw new ModelContextProtocol.McpException("vector must be 'dx,dy,dz' in mm, e.g. '0,0,200'.");
        if (Vec.Norm(v) < 0.01) throw new ModelContextProtocol.McpException("vector is zero: nothing to move.");
        var target = ToolHelpers.ResolveTarget(model, expectedModelPath);
        ShiftResult result;
        try
        {
            result = model.ShiftStructure(new ShiftRequest
            {
                Vector = v,
                Fixed = Families(fixedParts, "fixedParts"),
                Stretch = Families(stretch, "stretch"),
                Scope = Families(scope, "scope"),
                Apply = apply,
                Limit = Math.Max(1, limit),
            });
        }
        catch (ArgumentException ex) { throw new ModelContextProtocol.McpException(ex.Message); }
        result.Write.Target = target;
        ToolHelpers.FailIfNothingApplied(result.Write);
        return result;
    }

    // ------------------------------------------------------------------ clearance ----

    [McpServerTool(Name = "tekla_clearance", ReadOnly = true, OpenWorld = false)]
    [Description(
        "Measure the free gap from group A to group B along a direction (default up): at every step mm along " +
        "each A part's centerline, rays spread across A's width cross A's solid; the gap runs from where a ray " +
        "LAST leaves A to the first B surface it meets. " +
        "Returns the minimum gap with its location and the two parts, plus a per-A-part summary (min, max, " +
        "rays that hit). A negative gap means B starts inside A (overlap). Live: Solid.Intersect with each " +
        "ray on the real solids. Example: groupA='name:ARBALETRIER', groupB='name:VOLIGE*', direction='0,0,1'.")]
    public static ClearanceResult Clearance(
        ITeklaModelService model,
        [Description("Group A (rays start here). " + FilterSyntax)]
        string groupA,
        [Description("Group B (what the rays look for). " + FilterSyntax)]
        string groupB,
        [Description("Ray direction 'dx,dy,dz' (global), default '0,0,1'.")]
        string? direction = null,
        [Description("Sampling step along A's centerline, mm (default 100, min 5).")]
        double stepMm = 100,
        [Description("Rays longer than this find nothing (mm, default 20000).")]
        double maxDistanceMm = 20000,
        [Description("Cap on centerline samples (default 5000).")]
        int maxSamples = 5000,
        [Description("Rays spread across each A part's real width at every sample, besides the one on the axis " +
                     "(default 5, max 15): the width is measured on A's solid at that sample, and the outer rays run " +
                     "3 mm inside its edges. The gap starts where a ray LAST leaves A's solid (flange tips of a " +
                     "channel laid flat), never at the axis; the minimum over all rays is kept.")]
        int raysAcross = 5)
    {
        var a = Families(groupA, "groupA");
        var b = Families(groupB, "groupB");
        if (a.IsEmpty || b.IsEmpty)
            throw new ModelContextProtocol.McpException("groupA and groupB are both required. " + FilterSyntax);
        var dir = string.IsNullOrWhiteSpace(direction) ? new Point3D(0, 0, 1) : ToolHelpers.ParsePoint(direction)
                  ?? throw new ModelContextProtocol.McpException("direction must be 'dx,dy,dz'.");
        if (Vec.Unit(dir) == null) throw new ModelContextProtocol.McpException("direction is zero.");
        return model.CheckClearance(new ClearanceRequest
        {
            GroupA = a,
            GroupB = b,
            Direction = dir,
            StepMm = Math.Max(5, stepMm),
            MaxDistanceMm = Math.Max(1, maxDistanceMm),
            MaxSamples = Math.Max(1, Math.Min(maxSamples, 50000)),
            RaysAcross = Math.Max(0, Math.Min(raysAcross, 15)),
        });
    }

    // ------------------------------------------------------------------ clashes ----

    [McpServerTool(Name = "tekla_check_clashes", ReadOnly = true, OpenWorld = false)]
    [Description(
        "Check clashes between parts, each one confirmed on the real solids. Filters, cheapest first: the parts' " +
        "global boxes give the candidate pairs; pairs joined by a bolt group or a weld are 'linked' (not tested, " +
        "hidden unless includeLinked); pairs whose ORIENTED boxes (each part's solid bounded in its own axes) are " +
        "apart are 'clear' without a ray; the rest are crossed by grids of rays along the three axes of the smaller " +
        "part (Solid.Intersect live) over the common region of the two oriented boxes, centre first, each axis " +
        "stopping once minConfirmingRays rays confirm; a fine grid only on an axis that did not confirm while the " +
        "common material found is narrower than two of its cells. timings gives the seconds per stage. One rule classifies every pair: 'overlap' when every axis whose rays crossed both " +
        "parts on at least minConfirmingRays rays also shows common material deeper than toleranceMm on at least " +
        "minConfirmingRays rays (depthMm = the smallest of those axis depths, depthDirection its global axis); " +
        "'contact' when they touch within toleranceMm (a plate bearing on a flange: common material only along rays in " +
        "the contact face — a note says so); 'clear' otherwise (hidden unless includeClear). Pairs are paged in a " +
        "stable order (priority pairs first, then small parts before long ones): when nextCursor is set, call again " +
        "with cursor=nextCursor and the same groups; counts are per page. Reads only. Example: groupA='name:POUTRE " +
        "CINTREE', groupB='name:ARBALETRIER'; a whole model: groupA='name:*', skipBetween='material:C24*'.")]
    public static ClashResult CheckClashes(
        ITeklaModelService model,
        [Description("Group A, the parts to check. " + FilterSyntax)]
        string groupA,
        [Description("Group B to check A against; empty = A against itself. " + FilterSyntax)]
        string? groupB = null,
        [Description("Skip a pair when BOTH parts match one of these: 'material:C24*; class:12; name:LITEAU' " +
                     "(e.g. wood against wood). Skipped pairs are counted, never tested.")]
        string? skipBetween = null,
        [Description("Test first the pairs where at least one part matches (same syntax as skipBetween, e.g. 'material:S355*').")]
        string? priority = null,
        [Description("Where to resume: the nextCursor of the previous page (default 0 = first page).")]
        int cursor = 0,
        [Description("Overlaps up to this depth and gaps up to it count as contacts (mm, default 1).")]
        double toleranceMm = 1,
        [Description("Rays per side of each grid along each axis (default 5 → 75 rays per grid, max 15).")]
        int raysPerSide = 5,
        [Description("An axis confirms an overlap only with at least this many rays of common material deeper than " +
                     "toleranceMm (default 2: one ray is not enough).")]
        int minConfirmingRays = 2,
        [Description("List the pairs joined by a bolt group or a weld (default false: counted only).")]
        bool includeLinked = false,
        [Description("List the box overlaps the exact test found clear (default false: counted only).")]
        bool includeClear = false,
        [Description("Pairs tested with rays in this page (default 1000, max 5000); linked and oriented-box-clear pairs do not count.")]
        int maxPairs = 1000,
        [Description("Time budget of a page, checked between pairs (s, default 40, max 50).")]
        double maxSeconds = 40,
        [Description("Cap on parts read per group (default 5000).")]
        int maxParts = 5000,
        [Description("Cap on findings listed (default 200).")]
        int maxResults = 200)
    {
        var a = Families(groupA, "groupA");
        if (a.IsEmpty) throw new ModelContextProtocol.McpException("groupA is required. " + FilterSyntax);
        var b = string.IsNullOrWhiteSpace(groupB) ? new PartFilter() : Families(groupB, "groupB");
        if (!ClashRunner.TryParseSelectors(skipBetween, out var skip, out var error))
            throw new ModelContextProtocol.McpException("skipBetween: " + error);
        if (!ClashRunner.TryParseSelectors(priority, out var first, out error))
            throw new ModelContextProtocol.McpException("priority: " + error);
        return model.CheckClashes(new ClashRequest
        {
            GroupA = a,
            GroupB = b,
            SkipBetween = skip,
            Priority = first,
            Cursor = Math.Max(0, cursor),
            ToleranceMm = Math.Max(0, Math.Min(toleranceMm, 50)),
            RaysPerSide = Math.Max(2, Math.Min(raysPerSide, 15)),
            MinConfirmingRays = Math.Max(1, Math.Min(minConfirmingRays, 20)),
            IncludeLinked = includeLinked,
            IncludeClear = includeClear,
            MaxPairs = Math.Max(1, Math.Min(maxPairs, 5000)),
            MaxSeconds = Math.Max(1, Math.Min(maxSeconds, 50)),
            MaxParts = Math.Max(1, Math.Min(maxParts, 20000)),
            MaxResults = Math.Max(1, Math.Min(maxResults, 2000)),
        });
    }

    // ------------------------------------------------------------------ bolts ----

    [McpServerTool(Name = "tekla_create_bolt_group", ReadOnly = false, Destructive = false, Idempotent = false,
        OpenWorld = false)]
    [Description(
        "Create ONE bolt group from global bolt positions and the bolt axis. The server chooses the group " +
        "plane and spacings itself (origin = first bolt, x towards the farthest bolt), creates the group, " +
        "reads the real bolt positions back and compares them with the request; a uniform offset Tekla adds " +
        "is corrected once and reported (correctedOffset). Preview by default. Washers and nuts are explicit: " +
        "the default is one washer on the nut side (washer2) and one nut — TDA practice. Tagged MCP_ORIGIN.")]
    public static BoltCreateResult CreateBoltGroup(
        ITeklaModelService model,
        [Description("Bolt positions 'x,y,z; x,y,z; ...' (global mm), all in one plane perpendicular to the axis.")]
        string positions,
        [Description("Bolt axis 'dx,dy,dz' from the head towards the nut (global).")]
        string axis,
        [Description("GUID of the part to bolt to (main part).")]
        string partToBoltTo,
        [Description("GUID of the part to be bolted (may equal partToBoltTo for holes in one part).")]
        string partToBeBolted,
        [Description("Optional other parts in the group: GUIDs separated by ',' or ';'.")]
        string? otherParts = null,
        [Description("Bolt diameter, mm (default 20).")]
        double boltSize = 20,
        [Description("Bolt standard as in the Tekla catalogue (default '" + BoltGroupSpec.DefaultStandard + "').")]
        string boltStandard = BoltGroupSpec.DefaultStandard,
        [Description("Hole tolerance, mm (default 2).")]
        double tolerance = 2,
        [Description("Cut length, mm (default 100): must span every bolted plate.")]
        double cutLength = 100,
        [Description("Extra length, mm (default 0).")]
        double extraLength = 0,
        [Description("Washer under the head (default false).")]
        bool washer1 = false,
        [Description("Washer 2 of the assembly, nut side (default false): a spring washer in the default standard.")]
        bool washer2 = false,
        [Description("Washer 3 of the assembly, nut side (default true): the flat washer in the default standard.")]
        bool washer3 = true,
        [Description("Nut (default true).")]
        bool nut1 = true,
        [Description("Second nut / lock nut (default false).")]
        bool nut2 = false,
        [Description("Holes only, no bolt (default false).")]
        bool holesOnly = false,
        [Description("false (default) = preview; true = create.")]
        bool apply = false,
        [Description(ToolHelpers.ExpectedModelPathDescription)]
        string? expectedModelPath = null)
    {
        var points = ToolHelpers.ParsePoints(positions);
        if (points.Count == 0)
            throw new ModelContextProtocol.McpException("positions must be 'x,y,z; x,y,z; ...' (global mm).");
        var ax = ToolHelpers.ParsePoint(axis) ?? throw new ModelContextProtocol.McpException("axis must be 'dx,dy,dz'.");
        if (Vec.Unit(ax) == null) throw new ModelContextProtocol.McpException("axis is zero.");
        if (string.IsNullOrWhiteSpace(partToBoltTo) || string.IsNullOrWhiteSpace(partToBeBolted))
            throw new ModelContextProtocol.McpException("partToBoltTo and partToBeBolted are required GUIDs.");
        var spec = new BoltGroupSpec
        {
            Positions = points,
            Axis = ax,
            PartToBoltToGuid = partToBoltTo.Trim(),
            PartToBeBoltedGuid = partToBeBolted.Trim(),
            OtherPartGuids = ToolHelpers.ParseList(otherParts),
            BoltSize = boltSize,
            BoltStandard = boltStandard,
            Tolerance = tolerance,
            CutLength = cutLength,
            ExtraLength = extraLength,
            Washer1 = washer1, Washer2 = washer2, Washer3 = washer3,
            Nut1 = nut1, Nut2 = nut2,
            HolesOnly = holesOnly,
        };
        var target = ToolHelpers.ResolveTarget(model, expectedModelPath);
        BoltCreateResult result;
        try { result = model.CreateBoltGroup(spec, apply); }
        catch (ArgumentException ex) { throw new ModelContextProtocol.McpException(ex.Message); }
        result.Write.Target = target;
        ToolHelpers.FailIfNothingApplied(result.Write);
        return result;
    }

    // ------------------------------------------------------------------ arc offset ----

    [McpServerTool(Name = "tekla_offset_curved_beam", ReadOnly = false, Destructive = true, Idempotent = false,
        OpenWorld = false)]
    [Description(
        "Offset a 3-point arc PolyBeam (start, arc point, end) onto the concentric circle: inward (towards " +
        "the centre, smaller radius) or outward. Each point keeps its angle, so the arc stays an arc with " +
        "the same centre and sweep. Preview by default; after apply the radius is read back from Tekla " +
        "(radiusReadBack). Not idempotent: each apply offsets again.")]
    public static ArcOffsetPlan OffsetCurvedBeam(
        ITeklaModelService model,
        [Description("GUID of the PolyBeam.")]
        string guid,
        [Description("Offset distance, mm (> 0).")]
        double distanceMm,
        [Description("'inward' (default) or 'outward'.")]
        string direction = "inward",
        [Description("false (default) = preview; true = write.")]
        bool apply = false,
        [Description(ToolHelpers.ExpectedModelPathDescription)]
        string? expectedModelPath = null)
    {
        if (!(distanceMm > 0)) throw new ModelContextProtocol.McpException("distanceMm must be > 0.");
        var dir = (direction ?? "inward").Trim().ToLowerInvariant();
        if (dir != "inward" && dir != "outward")
            throw new ModelContextProtocol.McpException("direction must be 'inward' or 'outward'.");
        var target = ToolHelpers.ResolveTarget(model, expectedModelPath);

        var geometry = model.GetPartCurveGeometry(new PartCurveGeometryRequest { Guid = guid.Trim() });
        if (!geometry.Found)
            throw new ModelContextProtocol.McpException("Part " + guid + " not found. " + geometry.Message);
        if (geometry.Contour.Count != 3)
            throw new ModelContextProtocol.McpException(
                "Part " + guid + " (" + geometry.Type + ") has " + geometry.Contour.Count + " contour points; this tool " +
                "handles a PolyBeam of exactly 3 points (start, arc point, end).");
        var warnings = new List<string>();
        if (!string.Equals(geometry.Contour[1].Chamfer, "arc_point", StringComparison.OrdinalIgnoreCase))
            warnings.Add("The middle point's chamfer is '" + geometry.Contour[1].Chamfer + "', not arc_point: the " +
                         "three points are offset on their circumcircle all the same.");

        ArcOffsetPlan plan;
        try
        {
            plan = ArcOffset.Plan(geometry.Contour[0].Point, geometry.Contour[1].Point, geometry.Contour[2].Point,
                distanceMm, dir == "inward");
        }
        catch (ArgumentException ex) { throw new ModelContextProtocol.McpException(ex.Message); }
        plan.Guid = geometry.Guid;
        plan.Warnings.AddRange(warnings);

        var write = model.MovePolyBeamPoints(plan.Guid, plan.After, apply);
        write.Target = target;
        plan.Write = ToolHelpers.FailIfNothingApplied(write);
        if (apply && write.ModifiedCount > 0)
        {
            var after = model.GetPartCurveGeometry(new PartCurveGeometryRequest { Guid = plan.Guid });
            var arc = after.Arcs.FirstOrDefault();
            plan.RadiusReadBack = arc?.Radius;
            if (plan.RadiusReadBack is double r && Math.Abs(r - plan.RadiusAfter) > 0.5)
                plan.Warnings.Add("Radius read back " + Math.Round(r, 2) + " mm differs from the planned " +
                                  plan.RadiusAfter + " mm.");
        }
        return plan;
    }

    // ------------------------------------------------------------------ helpers ----

    internal static PartFilter Families(string? text, string parameter)
    {
        if (!CaptureSetup.TryParseFamilies(text, false, out var families, out var error))
            throw new ModelContextProtocol.McpException(parameter + ": " + error);
        return new PartFilter { Families = families };
    }

    private static (Point3D Point, Point3D Normal, string? Note) ResolvePlane(
        ITeklaModelService model, string? point, string? normal, string? gridAxis, string? gridLabel)
    {
        if (!string.IsNullOrWhiteSpace(gridAxis) || !string.IsNullOrWhiteSpace(gridLabel))
        {
            if (string.IsNullOrWhiteSpace(gridAxis) || string.IsNullOrWhiteSpace(gridLabel))
                throw new ModelContextProtocol.McpException("gridAxis and gridLabel go together, e.g. gridAxis='X', gridLabel='3'.");
            var axis = gridAxis!.Trim().ToUpperInvariant();
            if (axis != "X" && axis != "Y")
                throw new ModelContextProtocol.McpException("gridAxis must be 'X' or 'Y'.");
            var lines = model.GetGrids()
                .Where(g => g.Axis.Equals(axis, StringComparison.OrdinalIgnoreCase) &&
                            g.Label.Trim().Equals(gridLabel!.Trim(), StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (lines.Count == 0)
                throw new ModelContextProtocol.McpException(
                    "No grid line " + axis + " '" + gridLabel + "'. Use tekla_list_grids for the labels.");
            var line = lines[0];
            var note = lines.Count > 1
                ? "Several grids have a line " + axis + " '" + gridLabel + "'; the first (grid " + line.GridId + ") was used."
                : null;
            if (line.Start is Point3D s && line.End is Point3D e)
            {
                var along = Vec.Unit(Vec.Sub(e, s));
                if (along != null)
                    return (s, new Point3D(along.Y, -along.X, 0), note); // horizontal normal across the line
            }
            // An X line has constant X (plane normal X); a Y line constant Y.
            return axis == "X"
                ? (new Point3D(line.Coordinate, 0, 0), new Point3D(1, 0, 0), note)
                : (new Point3D(0, line.Coordinate, 0), new Point3D(0, 1, 0), note);
        }
        var p = ToolHelpers.ParsePoint(point)
                ?? throw new ModelContextProtocol.McpException("point is required ('x,y,z'), or give gridAxis + gridLabel.");
        var n = ToolHelpers.ParsePoint(normal)
                ?? throw new ModelContextProtocol.McpException("normal is required ('nx,ny,nz'), or give gridAxis + gridLabel.");
        return (p, n, null);
    }

    private static string? ModelFolder(ITeklaModelService model)
    {
        try
        {
            var path = model.GetConnectionInfo().ModelPath;
            return string.IsNullOrWhiteSpace(path) ? null : path;
        }
        catch (Exception) { return null; }
    }

    private static readonly System.Text.Json.JsonSerializerOptions JsonOptions =
        new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)
        {
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        };

    private static string Json(object value) => System.Text.Json.JsonSerializer.Serialize(value, value.GetType(), JsonOptions);
}
