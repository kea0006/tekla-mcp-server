using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using TeklaMcp.Core.FileExchange;
using TeklaMcp.Core.Models;
using TeklaMcp.Core.Rendering;
using TeklaMcp.Core.Structure;
using TeklaMcp.Mock;
using Xunit;

namespace TeklaMcp.Tests;

/// <summary>Fork lot 3: section by plane, shift with stretch, clearance, bolts by positions, arc offset.</summary>
public class StructureToolsTests : IDisposable
{
    private readonly string _root;
    private readonly MockTeklaModelService _model = new MockTeklaModelService();

    public StructureToolsTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "teklamcp-structure-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    internal static PartFilter Filter(string text)
    {
        Assert.True(CaptureSetup.TryParseFamilies(text, false, out var families, out var error), error);
        return new PartFilter { Families = families };
    }

    private static Box3D Box(double x0, double y0, double z0, double x1, double y1, double z1) =>
        new Box3D(new Point3D(x0, y0, z0), new Point3D(x1, y1, z1));

    // ------------------------------------------------------------------ section ----

    [Fact]
    public void Plane_axes_read_like_an_elevation()
    {
        Assert.True(PlaneFrame.TryCreate(new Point3D(0, 1000, 0), new Point3D(0, 1, 0), out var frame, out _));
        Assert.Equal(1, frame.Z.Z, 6);
        Assert.Equal(1, Math.Abs(frame.U.X), 6);
        Assert.Equal(0, frame.SignedDistance(new Point3D(500, 1000, 300)), 6);
        Assert.Equal(300, frame.ToPlane(new Point3D(500, 1000, 300))[1], 1);

        // Horizontal plane: z falls back to global Y.
        Assert.True(PlaneFrame.TryCreate(new Point3D(0, 0, 0), new Point3D(0, 0, 1), out var flat, out _));
        Assert.Equal(1, flat.Z.Y, 6);
        Assert.False(PlaneFrame.TryCreate(new Point3D(), new Point3D(), out _, out _));
    }

    [Fact]
    public void A_box_cut_across_gives_its_rectangle()
    {
        PlaneFrame.TryCreate(new Point3D(0, 500, 0), new Point3D(0, 1, 0), out var frame, out _);
        var loop = SectionMath.CutBox(frame, Box(-100, 0, 0, 100, 1000, 400));
        Assert.NotNull(loop);
        Assert.Equal(4, loop!.Points.Count);
        Assert.Equal(200, loop.Points.Max(p => p[0]) - loop.Points.Min(p => p[0]), 1);
        Assert.Equal(400, loop.Points.Max(p => p[1]) - loop.Points.Min(p => p[1]), 1);
        Assert.Null(SectionMath.CutBox(frame, Box(-100, 600, 0, 100, 1000, 400)));
    }

    [Fact]
    public void Mock_section_filters_by_family_and_writes_json_and_dxf()
    {
        var scan = _model.SectionByPlane(new SectionRequest
        {
            Point = new Point3D(0, 0, 2000), Normal = new Point3D(0, 0, 1), Filter = Filter("name:COLUMN"),
        });
        Assert.NotEmpty(scan.Pieces);
        Assert.All(scan.Pieces, p => Assert.Equal("COLUMN", p.Name));
        Assert.Equal("mock-box", scan.Source);

        PlaneFrame.TryCreate(new Point3D(0, 0, 2000), new Point3D(0, 0, 1), out var frame, out _);
        var policy = new FilePathPolicy(new[] { _root });

        var json = SectionMath.Finish(scan, frame, policy, Path.Combine(_root, "cut.json"), null, false);
        Assert.Equal("json", json.Format);
        Assert.Null(json.Pieces);
        Assert.Contains("\"loops\"", File.ReadAllText(json.Path!), StringComparison.OrdinalIgnoreCase);

        var dxf = SectionMath.Finish(scan, frame, policy, Path.Combine(_root, "cut.dxf"), null, true);
        var text = File.ReadAllText(dxf.Path!);
        Assert.Contains("POLYLINE", text);
        Assert.Contains("COLUMN", text);
        Assert.EndsWith("EOF", text.TrimEnd());
        Assert.NotNull(dxf.Image);
        Assert.Equal(scan.Pieces.Count, dxf.CutParts);

        Assert.Throws<ArgumentException>(() =>
            SectionMath.Finish(scan, frame, policy, Path.Combine(_root, "cut.txt"), null, false));
        Assert.Throws<ArgumentException>(() =>
            SectionMath.Finish(scan, frame, policy, Path.Combine(Path.GetTempPath(), "outside-" + Guid.NewGuid() + ".json"), null, false));
    }

    [Fact]
    public void Section_without_file_caps_the_contours_in_the_answer()
    {
        var scan = _model.SectionByPlane(new SectionRequest { Point = new Point3D(0, 0, 2000), Normal = new Point3D(0, 0, 1) });
        PlaneFrame.TryCreate(new Point3D(0, 0, 2000), new Point3D(0, 0, 1), out var frame, out _);
        var full = SectionMath.Finish(scan, frame, null, null, null, false);
        Assert.Equal(scan.Pieces.Count, full.Pieces!.Count);
        Assert.False(full.PiecesTruncated);

        var capped = SectionMath.Finish(scan, frame, null, null, null, false, maxAnswerPoints: 4);
        Assert.True(capped.PiecesTruncated);
        Assert.Single(capped.Pieces!);
        Assert.Contains(capped.Warnings, w => w.Contains(".dxf"));
    }

    [Fact]
    public void Dxf_extension_is_allowed_by_the_file_policy()
    {
        var policy = new FilePathPolicy(new[] { _root });
        Assert.True(policy.TryResolveForWrite(Path.Combine(_root, "cut.dxf"), out _, out var error), error);
    }

    // ------------------------------------------------------------------ shift ----

    private static Dictionary<string, (Point3D? S, Point3D? E, double W)> Snapshot(MockTeklaModelService model) =>
        model.FindObjects(new ObjectQuery(), 100000)
            .ToDictionary(o => o.Guid, o => (
                o.StartX.HasValue ? new Point3D(o.StartX.Value, o.StartY ?? 0, o.StartZ ?? 0) : (Point3D?)null,
                o.EndX.HasValue ? new Point3D(o.EndX.Value, o.EndY ?? 0, o.EndZ ?? 0) : (Point3D?)null,
                o.WeightKg ?? 0));

    [Fact]
    public void Preview_shift_changes_nothing_and_plans_the_bolts()
    {
        var before = Snapshot(_model);
        var bolts = _model.MockBoltPositions();
        var preview = _model.ShiftStructure(new ShiftRequest
        {
            Vector = new Point3D(0, 0, 200), Fixed = Filter("name:BASE PLATE"), Stretch = Filter("name:COLUMN"),
        });
        Assert.False(preview.Write.Applied);
        Assert.True(preview.PartsMoved > 0);
        Assert.True(preview.PartsStretched > 0);
        Assert.True(preview.BoltGroupsMoved > 0);      // column + beam groups at the column tops
        Assert.True(preview.BoltGroupsStaying > 0);    // base plate bolts
        Assert.True(preview.ChildrenMoved > 0);        // fittings at the column tops
        Assert.Equal(before.Keys.OrderBy(k => k), Snapshot(_model).Keys.OrderBy(k => k));
        Assert.All(before, kv => Assert.Equal(kv.Value.W, Snapshot(_model)[kv.Key].W));
        Assert.Equal(bolts.Count, _model.MockBoltPositions().Count);
    }

    [Fact]
    public void Shift_up_then_down_leaves_the_model_identical()
    {
        var request = new ShiftRequest
        {
            Fixed = Filter("name:BASE PLATE"), Stretch = Filter("name:COLUMN"), Apply = true,
        };
        var before = Snapshot(_model);
        var boltsBefore = _model.MockBoltPositions();
        var fittingsBefore = _model.MockFittingPositions();

        request.Vector = new Point3D(0, 0, 200);
        var up = _model.ShiftStructure(request);
        Assert.Empty(up.BoltCheckFailures);
        Assert.True(up.WeightAfterKg > up.WeightBeforeKg); // longer columns weigh more

        // The columns kept their foot and raised their head.
        var column = _model.FindObjects(new ObjectQuery(), 100000).Where(o => o.Name == "COLUMN").Take(1).First();
        Assert.Equal(before[column.Guid].S!.Z, column.StartZ!.Value, 3);
        Assert.Equal(before[column.Guid].E!.Z + 200, column.EndZ!.Value, 3);

        request.Vector = new Point3D(0, 0, -200);
        var down = _model.ShiftStructure(request);
        Assert.Empty(down.BoltCheckFailures);
        Assert.Equal(up.WeightBeforeKg!.Value, down.WeightAfterKg!.Value, 0);

        var after = Snapshot(_model);
        foreach (var kv in before)
        {
            if (kv.Value.S != null) Assert.True(Vec.Distance(kv.Value.S, after[kv.Key].S!) < 0.01, kv.Key);
            if (kv.Value.E != null) Assert.True(Vec.Distance(kv.Value.E, after[kv.Key].E!) < 0.01, kv.Key);
            Assert.Equal(kv.Value.W, after[kv.Key].W, 1);
        }
        var boltsAfter = _model.MockBoltPositions();
        foreach (var kv in boltsBefore)
            for (var i = 0; i < kv.Value.Count; i++)
                Assert.True(Vec.Distance(kv.Value[i], boltsAfter[kv.Key][i]) < 0.01, kv.Key);
        foreach (var kv in _model.MockFittingPositions())
            Assert.True(Vec.Distance(fittingsBefore[kv.Key], kv.Value) < 0.01, kv.Key);
    }

    [Fact]
    public void Single_part_bolts_follow_their_part_and_are_not_moved_twice()
    {
        var scene = new ShiftScene
        {
            Parts =
            {
                new ShiftPart { Guid = "P", Name = "PANNE", Start = new Point3D(0, 0, 0), End = new Point3D(1000, 0, 0) },
                new ShiftPart { Guid = "Q", Name = "PANNE", Start = new Point3D(1000, 0, 0), End = new Point3D(2000, 0, 0) },
                new ShiftPart { Guid = "F", Name = "PLATINE", Start = new Point3D(0, 0, -500), End = new Point3D(0, 0, -490) },
            },
            BoltGroups =
            {
                new ShiftBoltGroup { Guid = "single", PartGuids = { "P" }, Positions = { new Point3D(500, 0, 0) } },
                new ShiftBoltGroup { Guid = "multi", PartGuids = { "P", "Q" }, Positions = { new Point3D(1000, 0, 0) } },
                new ShiftBoltGroup { Guid = "mixed", PartGuids = { "Q", "F" }, Positions = { new Point3D(0, 0, -495) } },
            },
        };
        var plan = ShiftPlanner.Plan(scene, new ShiftRequest { Vector = new Point3D(0, 0, 200), Fixed = Filter("name:PLATINE") });
        Assert.Contains("single", plan.BoltsFollowing);
        Assert.DoesNotContain("single", plan.BoltsMoved);
        Assert.Contains("multi", plan.BoltsMoved);
        Assert.Contains("mixed", plan.BoltsMoved);
        Assert.Contains(plan.Warnings, w => w.Contains("mixed"));
        Assert.Contains("F", plan.Fixed);
    }

    [Fact]
    public void Shift_above_the_limit_is_refused()
    {
        Assert.Throws<ArgumentException>(() =>
            _model.ShiftStructure(new ShiftRequest { Vector = new Point3D(0, 0, 200), Limit = 1 }));
    }

    // ------------------------------------------------------------------ clearance ----

    [Fact]
    public void Clearance_finds_the_gap_between_two_boxes()
    {
        var a = new RayPart
        {
            Guid = "A", Name = "ARBALETRIER", Box = Box(0, -50, -100, 1000, 50, 100),
            Centerline = { new Point3D(0, 0, 0), new Point3D(1000, 0, 0) },
        };
        a.Hits = (o, d, m) => ClearanceRunner.BoxHits(a.Box!, o, d, m);
        var b = new RayPart { Guid = "B", Name = "VOLIGE", Box = Box(400, -50, 350, 600, 50, 400) };
        b.Hits = (o, d, m) => ClearanceRunner.BoxHits(b.Box!, o, d, m);

        var result = ClearanceRunner.Run(new[] { a }, new[] { b }, new ClearanceRequest { StepMm = 100 });
        Assert.NotNull(result.Minimum);
        Assert.Equal(250, result.Minimum!.ClearanceMm, 1);
        Assert.Equal("B", result.Minimum.PartBGuid);
        var summary = Assert.Single(result.PerPart);
        Assert.Equal(11, summary.Samples);
        Assert.Equal(3, summary.SamplesWithHit); // x = 400, 500, 600
    }

    [Fact]
    public void Clearance_of_a_flat_channel_starts_at_its_flange_tips_not_at_its_axis()
    {
        // A channel laid flat, open upwards: web z 0..10, flanges y ±(40..50) up to z 60, axis at z 30
        // in the void between the flanges. A plate above at z 90. Gap = 90 - 60 = 30 (kea.8 said 60).
        var parts = new[]
        {
            Box(0, -50, 0, 1000, 50, 10), Box(0, -50, 0, 1000, -40, 60), Box(0, 40, 0, 1000, 50, 60),
        };
        var channel = new RayPart
        {
            Guid = "U", Name = "U", Box = Box(0, -50, 0, 1000, 50, 60),
            Centerline = { new Point3D(0, 0, 30), new Point3D(1000, 0, 30) },
            Hits = (o, d, m) => parts.SelectMany(b => ClearanceRunner.BoxHits(b, o, d, m)).ToList(),
        };
        var plate = new RayPart { Guid = "P", Name = "PLATE", Box = Box(0, -200, 90, 1000, 200, 100) };
        plate.Hits = (o, d, m) => ClearanceRunner.BoxHits(plate.Box!, o, d, m);

        var result = ClearanceRunner.Run(new[] { channel }, new[] { plate }, new ClearanceRequest { StepMm = 250 });
        Assert.Equal(30, result.Minimum!.ClearanceMm, 1);
        Assert.Equal(60, result.Minimum.FromPoint.Z, 1);

        // With rays on the axis only, the web is still crossed (from behind): gap from the web top.
        var axisOnly = ClearanceRunner.Run(new[] { channel }, new[] { plate }, new ClearanceRequest { StepMm = 250, RaysAcross = 1 });
        Assert.Equal(80, axisOnly.Minimum!.ClearanceMm, 1);
    }

    [Fact]
    public void Clearance_of_a_flat_channel_skewed_in_plan_uses_its_real_width_not_its_box()
    {
        // kea.9 field report: the same channel laid flat, but at 45° in plan. Its axis-aligned box is
        // far wider than its section, so rays spread across the BOX fell beside the flanges and only
        // the axis ray (through the web) found B: 80 here, 88 mm live instead of ~30.
        var c = Math.Sqrt(0.5);
        var u = new Point3D(c, c, 0);
        var v = new Point3D(-c, c, 0);
        Point3D Local(Point3D p) => new Point3D(p.X * u.X + p.Y * u.Y, p.X * v.X + p.Y * v.Y, p.Z);
        var parts = new[]
        {
            Box(0, -50, 0, 1000, 50, 10), Box(0, -50, 0, 1000, -40, 60), Box(0, 40, 0, 1000, 50, 60),
        };
        var corners = new[] { new Point3D(0, -50, 0), new Point3D(0, 50, 0), new Point3D(1000, -50, 0), new Point3D(1000, 50, 0) }
            .Select(p => new Point3D(p.X * u.X + p.Y * v.X, p.X * u.Y + p.Y * v.Y, 0)).ToList();
        var channel = new RayPart
        {
            Guid = "U", Name = "U",
            Box = Box(corners.Min(p => p.X), corners.Min(p => p.Y), 0, corners.Max(p => p.X), corners.Max(p => p.Y), 60),
            Centerline = { new Point3D(0, 0, 30), new Point3D(1000 * c, 1000 * c, 30) },
            Hits = (o, d, m) => parts.SelectMany(b => ClearanceRunner.BoxHits(b, Local(o), Local(d), m)).ToList(),
        };
        var plate = new RayPart { Guid = "P", Name = "PLATE", Box = Box(-2000, -2000, 90, 2000, 2000, 100) };
        plate.Hits = (o, d, m) => ClearanceRunner.BoxHits(plate.Box!, o, d, m);

        var result = ClearanceRunner.Run(new[] { channel }, new[] { plate }, new ClearanceRequest { StepMm = 250 });
        Assert.Equal(30, result.Minimum!.ClearanceMm, 1);
        Assert.Equal(60, result.Minimum.FromPoint.Z, 1);
    }

    [Fact]
    public void Bolts_joining_two_parts_pass_when_each_bolt_is_in_one_of_them()
    {
        var boxes = new Dictionary<string, Box3D>
        {
            ["U"] = Box(0, 0, 0, 1000, 100, 10),
            ["SPLICE"] = Box(900, 0, 10, 1200, 100, 20),
        };
        var splice = new ShiftBoltGroup
        {
            Guid = "g", PartGuids = { "U", "SPLICE" },
            Positions = { new Point3D(950, 50, 10), new Point3D(1100, 50, 15) }, // second bolt only in the splice
        };
        Assert.Empty(ShiftPlanner.CheckBolts(new[] { splice }, boxes));
        splice.Positions.Add(new Point3D(1500, 50, 15));
        Assert.Contains("1 of 3", Assert.Single(ShiftPlanner.CheckBolts(new[] { splice }, boxes)));
    }

    [Fact]
    public void Samples_include_both_ends()
    {
        var points = ClearanceRunner.Samples(new[] { new Point3D(0, 0, 0), new Point3D(250, 0, 0) }, 100).ToList();
        Assert.Equal(new[] { 0.0, 100, 200, 250 }, points.Select(p => p.X));
    }

    [Fact]
    public void Mock_clearance_between_columns_and_beams_reports_a_minimum()
    {
        var result = _model.CheckClearance(new ClearanceRequest
        {
            GroupA = Filter("name:BASE PLATE"), GroupB = Filter("name:BEAM"), StepMm = 50,
        });
        Assert.True(result.PartsA > 0);
        Assert.NotNull(result.Minimum);
        Assert.True(result.Minimum!.ClearanceMm > 0);
        Assert.Equal("mock-box", result.Source);
    }

    // ------------------------------------------------------------------ bolts ----

    [Fact]
    public void Bolt_layout_picks_the_plane_and_spacings()
    {
        var positions = new List<Point3D>
        {
            new Point3D(1000, 0, 500), new Point3D(1000, 0, 600), new Point3D(1100, 0, 500), new Point3D(1100, 0, 600),
        };
        var frame = BoltLayout.Plan(positions, new Point3D(0, 1, 0));
        Assert.Empty(frame.Warnings);
        Assert.Equal(0, Vec.Dot(frame.X, new Point3D(0, 1, 0)), 6);
        foreach (var (p, i) in positions.Select((p, i) => (p, i)))
            Assert.True(Vec.Distance(p, frame.ToGlobal(frame.Local[i][0], frame.Local[i][1])) < 0.01);
    }

    [Fact]
    public void A_uniform_32mm_drift_is_recognised_and_a_scatter_is_not()
    {
        var requested = new List<Point3D> { new Point3D(0, 0, 0), new Point3D(100, 0, 0), new Point3D(0, 100, 0) };
        var drifted = requested.Select(p => Vec.Add(p, new Point3D(0, 32, 0))).ToList();
        var offset = BoltLayout.UniformOffset(requested, drifted);
        Assert.NotNull(offset);
        Assert.Equal(32, offset!.Y, 2);

        var scattered = new List<Point3D> { new Point3D(0, 32, 0), new Point3D(100, 0, 0), new Point3D(0, 100, 0) };
        Assert.Null(BoltLayout.UniformOffset(requested, scattered));
        Assert.Null(BoltLayout.UniformOffset(requested, requested));

        var checks = BoltLayout.Compare(requested, drifted);
        Assert.All(checks, c => Assert.Equal(32, c.DeviationMm!.Value, 2));
    }

    [Fact]
    public void Mock_bolt_group_previews_then_creates_with_origin_tag()
    {
        var parts = _model.FindObjects(new ObjectQuery(), 100000).Where(o => o.Name == "BASE PLATE").Take(1)
            .Concat(_model.FindObjects(new ObjectQuery(), 100000).Where(o => o.Name == "COLUMN").Take(1)).ToList();
        var spec = new BoltGroupSpec
        {
            Positions = { new Point3D(0, 0, 10), new Point3D(100, 0, 10) },
            Axis = new Point3D(0, 0, -1),
            PartToBoltToGuid = parts[0].Guid,
            PartToBeBoltedGuid = parts[1].Guid,
        };
        var preview = _model.CreateBoltGroup(spec, false);
        Assert.Null(preview.BoltGroupGuid);
        Assert.Equal(0, preview.MaxDeviationMm!.Value, 2);

        var created = _model.CreateBoltGroup(spec, true);
        Assert.NotNull(created.BoltGroupGuid);
        Assert.Equal(1, created.Write.CreatedCount);
        Assert.Equal("tekla_create_bolt_group", _model.GetObjectUdas(created.BoltGroupGuid!, new[] { "MCP_ORIGIN" }).Udas["MCP_ORIGIN"]);

        spec.PartToBoltToGuid = "nope";
        Assert.Throws<ArgumentException>(() => _model.CreateBoltGroup(spec, false));
    }

    // ------------------------------------------------------------------ arc offset ----

    [Fact]
    public void Arc_offset_keeps_centre_and_angles()
    {
        var plan = ArcOffset.Plan(new Point3D(-1000, 0, 0), new Point3D(0, 0, 1000), new Point3D(1000, 0, 0), 100, true);
        Assert.Equal(1000, plan.RadiusBefore, 3);
        Assert.Equal(900, plan.RadiusAfter, 3);
        Assert.Equal(new Point3D(-900, 0, 0).X, plan.After[0].X, 3);
        Assert.Equal(900, plan.After[1].Z, 3);

        Assert.Equal(1100, ArcOffset.Plan(new Point3D(-1000, 0, 0), new Point3D(0, 0, 1000), new Point3D(1000, 0, 0), 100, false).RadiusAfter, 3);
        Assert.Throws<ArgumentException>(() => ArcOffset.Plan(new Point3D(0, 0, 0), new Point3D(1, 0, 0), new Point3D(2, 0, 0), 10, true));
        Assert.Throws<ArgumentException>(() => ArcOffset.Plan(new Point3D(-1000, 0, 0), new Point3D(0, 0, 1000), new Point3D(1000, 0, 0), 1000, true));
    }

    [Fact]
    public void Mock_arch_offset_reads_back_the_new_radius()
    {
        var arch = _model.FindObjects(new ObjectQuery(), 100000).First(o => o.Type == "PolyBeam");
        var geometry = _model.GetPartCurveGeometry(new PartCurveGeometryRequest { Guid = arch.Guid });
        Assert.Equal(3, geometry.Contour.Count);
        var radius = geometry.Arcs[0].Radius;

        var plan = ArcOffset.Plan(geometry.Contour[0].Point, geometry.Contour[1].Point, geometry.Contour[2].Point, 150, true);
        var preview = _model.MovePolyBeamPoints(arch.Guid, plan.After, false);
        Assert.Equal(0, preview.ModifiedCount);
        Assert.Equal(radius, _model.GetPartCurveGeometry(new PartCurveGeometryRequest { Guid = arch.Guid }).Arcs[0].Radius, 3);

        var write = _model.MovePolyBeamPoints(arch.Guid, plan.After, true);
        Assert.Equal(1, write.ModifiedCount);
        Assert.Equal(radius - 150, _model.GetPartCurveGeometry(new PartCurveGeometryRequest { Guid = arch.Guid }).Arcs[0].Radius, 1);
    }
}
