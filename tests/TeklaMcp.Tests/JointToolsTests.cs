using System;
using System.Collections.Generic;
using System.Linq;
using TeklaMcp.Core;
using TeklaMcp.Core.Geometry;
using TeklaMcp.Core.Joints;
using TeklaMcp.Core.Models;
using TeklaMcp.Core.Structure;
using TeklaMcp.Mock;
using Xunit;

namespace TeklaMcp.Tests;

/// <summary>Lot 7, tools 2 to 6: end plates, cleats, notches, split, copy — the geometry, on hand-made solids.</summary>
public class JointToolsTests
{
    private static Point3D P(double x, double y, double z) => new Point3D(x, y, z);

    /// <summary>I section, depth h along v, width b along u, centred.</summary>
    private static List<P2> I(double h, double b, double tw, double tf) => new List<P2>
    {
        new P2(-b / 2, -h / 2), new P2(b / 2, -h / 2), new P2(b / 2, -h / 2 + tf), new P2(tw / 2, -h / 2 + tf), new P2(tw / 2, h / 2 - tf), new P2(b / 2, h / 2 - tf),
        new P2(b / 2, h / 2), new P2(-b / 2, h / 2), new P2(-b / 2, h / 2 - tf), new P2(-tw / 2, h / 2 - tf), new P2(-tw / 2, -h / 2 + tf), new P2(-b / 2, -h / 2 + tf),
    };

    /// <summary>A section pushed from a to b, its depth along up.</summary>
    private static FaceSolid Extrude(List<P2> section, Point3D a, Point3D b, Point3D up)
    {
        var x = Vec.Unit(Vec.Sub(b, a))!;
        var u = Vec.Cross(up, x);
        List<Point3D> At(Point3D o) => section.Select(p => Vec.Add(o, Vec.Add(Vec.Scale(u, p.X), Vec.Scale(up, p.Y)))).ToList();
        var s = new FaceSolid();
        var la = At(a);
        var lb = At(b);
        s.Add(Vec.Scale(x, -1), new[] { la });
        s.Add(x, new[] { lb });
        for (var i = 0; i < section.Count; i++)
        {
            var j = (i + 1) % section.Count;
            double dx = section[j].X - section[i].X, dy = section[j].Y - section[i].Y;
            var n = Vec.Unit(Vec.Add(Vec.Scale(u, dy), Vec.Scale(up, -dx)))!;
            s.Add(n, new[] { new List<Point3D> { la[i], la[j], lb[j], lb[i] } });
        }
        return s;
    }

    private static JointEnd End(string guid, List<P2> section, Point3D end, Point3D other, Point3D up) => new JointEnd
    {
        Guid = guid, Name = guid, End = end, Other = other, Out = Vec.Unit(Vec.Sub(end, other))!, Solid = Extrude(section, other, end, up),
    };

    private static readonly List<P2> Hea200 = I(190, 200, 6.5, 10);
    private static readonly List<P2> Ipe160 = I(160, 82, 5, 7.4);

    // ---------------------------------------------------------------- solids ----

    [Fact]
    public void Face_solid_measures_volume_sections_and_bodies()
    {
        var s = Extrude(Hea200, P(0, 0, 0), P(1000, 0, 0), P(0, 0, 1));
        var area = Math.Abs(PlateMath.Area(Hea200));
        Assert.Equal(area * 1000, s.Volume(), 0);
        Assert.Equal(1, s.Bodies());
        Assert.Single(s.Section(P(500, 0, 0), P(1, 0, 0)));
        // Across the depth at the web's axis, from below: into the bottom flange, out of the top one.
        var hits = s.Hits(P(500, 0, -300), P(0, 0, 1), 1000).OrderBy(h => h).ToList();
        Assert.Equal(205, hits.First(), 2);
        Assert.Equal(395, hits.Last(), 2);
        var two = FaceSolid.FromBox(new Box3D(P(0, 0, 0), P(10, 10, 10)));
        foreach (var (n, loops) in FaceSolid.FromBox(new Box3D(P(50, 0, 0), P(60, 10, 10))).Faces) two.Add(n, loops);
        Assert.Equal(2, two.Bodies());
    }

    [Theory]
    [InlineData(16, 25)]
    [InlineData(20, 30)]
    [InlineData(12, 20)]
    public void Smallest_edge_distance_follows_the_shop_rule(double bolt, double edge) => Assert.Equal(edge, PlateMath.MinEdge(bolt));

    // ---------------------------------------------------------------- end plates ----

    [Fact]
    public void End_plates_of_two_beams_in_line()
    {
        var a = End("A", Hea200, P(3000, 0, 0), P(0, 0, 0), P(0, 0, 1));
        var b = End("B", Hea200, P(3000, 0, 0), P(6000, 0, 0), P(0, 0, 1));
        var r = EndPlatePlanner.Plan(a, b, new EndPlateOptions { Thickness = 20, Bolt = 16 });
        Assert.Equal(2, r.Plan.Plates.Count);
        // Each part stops one plate thickness before the joint; the plates touch at x = 3000.
        Assert.Equal(new[] { 2980.0, 3020.0 }, r.Plan.Fits.Select(f => Math.Round(f.Plane.Origin.X, 2)));
        Assert.All(r.Plan.Plates[0].Contour, p => Assert.Equal(2990, p.X, 2));
        Assert.All(r.Plan.Plates[1].Contour, p => Assert.Equal(3010, p.X, 2));
        Assert.Equal(200 * 190 * 20 * 7.85e-6, r.Plan.Plates[0].WeightKg, 2);
        var bolts = r.Plan.Bolts.Single();
        Assert.Equal(4, bolts.Positions.Count);
        Assert.True(!bolts.Washer1 && !bolts.Washer2 && bolts.Washer3 && bolts.Nut1);
        Assert.Equal("SB8.8G-EN 15048", bolts.BoltStandard);
        var spec = new BoltGroupSpec();
        Assert.True(spec.BoltStandard == bolts.BoltStandard && !spec.Washer1 && !spec.Washer2 && spec.Washer3 && spec.Nut1 && !spec.Nut2);
        Assert.All(bolts.Positions, p => Assert.True(100 - Math.Abs(p.Y) >= 25 && 95 - Math.Abs(p.Z) >= 25 && Math.Abs(p.Y) - 3.25 >= 21));
    }

    [Fact]
    public void End_plates_at_an_angle_lie_in_the_bisecting_plane()
    {
        var c = Math.Cos(Math.PI / 9);
        var s = Math.Sin(Math.PI / 9);
        var a = End("A", Hea200, P(3000, 0, 0), P(0, 0, 0), P(0, 0, 1));
        var b = End("B", Hea200, P(3000, 0, 0), P(3000 + 3000 * c, 3000 * s, 0), P(0, 0, 1));
        var r = EndPlatePlanner.Plan(a, b, new EndPlateOptions { Bolt = 16 });
        Assert.Equal(20, r.Figures["angleDeg"], 1);
        var axis = r.Plan.Bolts[0].Axis;
        Assert.Equal(10, Math.Abs(Math.Atan2(axis.Y, axis.X)) * 180 / Math.PI, 2);
    }

    [Fact]
    public void Crossing_parts_are_not_joined_end_to_end()
    {
        var a = End("A", Hea200, P(3000, 0, 0), P(0, 0, 0), P(0, 0, 1));
        var b = End("B", Hea200, P(3000, 0, 0), P(3000, 3000, 0), P(0, 0, 1));
        Assert.Throws<ArgumentException>(() => EndPlatePlanner.Plan(a, b, new EndPlateOptions()));
    }

    [Fact]
    public void Bolts_that_do_not_fit_are_refused_with_the_figures()
    {
        var a = End("A", Ipe160, P(3000, 0, 0), P(0, 0, 0), P(0, 0, 1));
        var b = End("B", Ipe160, P(3000, 0, 0), P(6000, 0, 0), P(0, 0, 1));
        var ex = Assert.Throws<ArgumentException>(() => EndPlatePlanner.Plan(a, b, new EndPlateOptions { Bolt = 24, Rows = 2, Columns = 2 }));
        Assert.Contains("M24", ex.Message);
        // With an overhang there is room beside the profile.
        var r = EndPlatePlanner.Plan(a, b, new EndPlateOptions { Bolt = 16, Shape = "rect", OverhangX = 60 });
        Assert.Equal(4, r.Plan.Bolts[0].Positions.Count);
    }

    // ---------------------------------------------------------------- cleat ----

    /// <summary>Rafter HEA200 along Y, purlin IPE160 along X stopping 10 mm from its web.</summary>
    private static (JointEnd Support, JointEnd Carried) Purlin(double gap = 10)
    {
        var rafter = End("R", Hea200, P(0, 3000, 0), P(0, -3000, 0), P(0, 0, 1));
        var purlin = End("P", Ipe160, P(3.25 + gap, 0, 0), P(4000, 0, 0), P(0, 0, 1));
        return (rafter, purlin);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(-1)]
    public void A_cleat_lies_against_the_web_and_stays_clear_of_the_flanges(int side)
    {
        var (rafter, purlin) = Purlin();
        var r = CleatPlanner.Plan(rafter, purlin, new CleatOptions { Side = side });
        var cleat = r.Plan.Plates.Single();
        // tw/2 + play + half the cleat.
        Assert.All(cleat.Contour, p => Assert.Equal(2.5 + 1 + 5, Math.Abs(p.Y), 2));
        Assert.Equal(3.25, cleat.Contour.Min(p => p.X), 1); // welded on the web's face
        // Within the purlin's flanges, and in the rafter only between its flanges.
        Assert.All(cleat.Contour, p => Assert.True(Math.Abs(p.Z) <= 80 - 7.4 - 5 + 0.1));
        var bolts = r.Plan.Bolts.Single();
        Assert.Equal(2, bolts.Positions.Count);
        Assert.True(r.Figures["minEdgeMm"] >= 25);
        Assert.Equal("P", bolts.PartToBeBoltedGuid);
        Assert.Equal("R", r.Plan.Welds.Single().Main);
        // The nut (end of the axis) is on the cleat's side of the web.
        Assert.True(bolts.Axis.Y * cleat.Contour[0].Y > 0);
    }

    [Fact]
    public void A_cleat_reaching_past_the_support_flanges_is_notched()
    {
        // A shallow rafter (HEA100-like) under a deep purlin: its flanges stand in front of the web.
        var rafter = End("R", I(130, 100, 5, 8), P(0, 3000, 0), P(0, -3000, 0), P(0, 0, 1));
        var purlin = End("P", I(200, 100, 5.6, 8.5), P(60, 0, 0), P(4000, 0, 0), P(0, 0, 1));
        var r = CleatPlanner.Plan(rafter, purlin, new CleatOptions());
        var contour = r.Plan.Plates[0].Contour;
        Assert.Equal(8, contour.Count);
        var solid = rafter.Solid;
        // No corner of the cleat nearer than the play to the flanges.
        Assert.DoesNotContain(contour, p => Math.Abs(p.Z) > 57 - 4.9 && p.X < 50 + 4.9);
    }

    [Fact]
    public void A_purlin_pointing_away_from_the_support_is_refused()
    {
        var (rafter, _) = Purlin();
        var away = End("P", Ipe160, P(3000, 0, 1000), P(6000, 0, 1000), P(0, 0, 1));
        Assert.Throws<ArgumentException>(() => CleatPlanner.Plan(rafter, away, new CleatOptions()));
    }

    // ---------------------------------------------------------------- notch ----

    private static PartCurveGeometry Line(Point3D a, Point3D b) => new PartCurveGeometry { Found = true, Segments = new List<CurveSegmentInfo> { CurveMath.Line(a, b) } };

    [Fact]
    public void A_notch_follows_the_profile_with_its_gap()
    {
        var plate = FaceSolid.FromBox(new Box3D(P(-6, -400, -400), P(6, 400, 400)));
        var beam = Extrude(Ipe160, P(-1000, 0, 0), P(1000, 0, 0), P(0, 0, 1));
        var r = NotchPlanner.Plan("PL", "PLAT", plate, "PANNE", beam, Line(P(-1000, 0, 0), P(1000, 0, 0)), 3, "profile", 20);
        var cut = r.Plan.Cuts.Single();
        Assert.Equal("PL", cut.Target);
        Assert.Equal(12, cut.Contour.Count);
        Assert.Equal(44, cut.Contour.Max(p => p.Y), 1);
        Assert.Equal(83, cut.Contour.Max(p => p.Z), 1);
        Assert.True(cut.ThicknessMm > 12);
        Assert.Empty(r.Warnings);
    }

    [Fact]
    public void A_thin_strip_left_at_the_edge_opens_the_notch()
    {
        var plate = FaceSolid.FromBox(new Box3D(P(-6, -400, -400), P(6, 400, 90)));
        var beam = Extrude(Ipe160, P(-1000, 0, 0), P(1000, 0, 0), P(0, 0, 1));
        var r = NotchPlanner.Plan("PL", "PLAT", plate, "PANNE", beam, Line(P(-1000, 0, 0), P(1000, 0, 0)), 3, "profile", 20);
        Assert.True(r.Plan.Cuts[0].Contour.Max(p => p.Z) > 100);
        Assert.Equal(-83, r.Plan.Cuts[0].Contour.Min(p => p.Z), 1);
        Assert.NotEmpty(r.Warnings);
    }

    [Fact]
    public void A_part_beside_the_plate_is_not_notched()
    {
        var plate = FaceSolid.FromBox(new Box3D(P(-6, -400, -400), P(6, 400, 400)));
        var beam = Extrude(Ipe160, P(100, 0, 0), P(1000, 0, 0), P(0, 0, 1));
        Assert.Throws<ArgumentException>(() => NotchPlanner.Plan("PL", "PLAT", plate, "PANNE", beam, Line(P(100, 0, 0), P(1000, 0, 0)), 3, "profile", 20));
    }

    // ---------------------------------------------------------------- split ----

    [Fact]
    public void Splitting_an_arc_keeps_both_pieces_on_the_same_circle()
    {
        // Half circle of radius 5000 about the origin, from +X over +Y to -X.
        var line = new List<(Point3D, string)> { (P(5000, 0, 0), "none"), (P(0, 5000, 0), "arc_point"), (P(-5000, 0, 0), "none") };
        var r = CurveSplit.Split(line, P(2500, 0, 0), P(1, 0, 0));
        Assert.Equal(2500, r.At.X, 3);
        Assert.Equal(5000 * Math.PI, r.FirstLength + r.SecondLength, 2);
        Assert.Equal(5000 * Math.PI / 3, r.FirstLength, 2);
        Assert.All(r.First.Concat(r.Second), p => Assert.Equal(5000, Vec.Norm(p.Point), 3));
        Assert.Equal(new[] { false, true, false }, r.First.Select(p => p.Arc));
        Assert.Equal(new[] { false, true, false }, r.Second.Select(p => p.Arc));
        // The rebuilt second piece really is the rest of the arc.
        Assert.Equal(r.SecondLength, CurveMath.Arc(r.Second[0].Point, r.Second[1].Point, r.Second[2].Point, null)!.Length, 2);
    }

    [Fact]
    public void A_plane_that_misses_or_crosses_twice_is_refused()
    {
        var line = new List<(Point3D, string)> { (P(5000, 0, 0), "none"), (P(0, 5000, 0), "arc_point"), (P(-5000, 0, 0), "none") };
        Assert.Throws<ArgumentException>(() => CurveSplit.Split(line, P(9000, 0, 0), P(1, 0, 0)));
        Assert.Throws<ArgumentException>(() => CurveSplit.Split(line, P(0, 3000, 0), P(0, 1, 0)));
    }

    [Fact]
    public void Walking_back_along_an_arc_gives_the_direction_there()
    {
        var arc = CurveMath.Arc(P(5000, 0, 0), P(0, 5000, 0), P(-5000, 0, 0), null)!;
        var at = FitPlanner.Along(new[] { arc }, true, 5000 * Math.PI / 2)!.Value;
        Assert.Equal(5000, at.Point.Y, 2);
        Assert.Equal(-1, at.Out.X, 4); // out of the end: on towards -X
        Assert.Null(FitPlanner.Along(new[] { arc }, true, 20000));
    }

    // ---------------------------------------------------------------- copy ----

    private static JointMember M(string guid, Point3D a, Point3D b, string type = "I") => new JointMember
    {
        Guid = guid, Name = guid, Profile = guid.Substring(0, 1), ProfileType = type, Start = a, End = b, Up = P(0, 0, 1),
    };

    private static JointSource Source() => new JointSource
    {
        A = M("A1", P(0, 0, 0), P(0, 10000, 0)), B = M("B1", P(10, 2000, 0), P(4000, 2000, 0)),
        Joint = new JointSpec
        {
            Plates = { new JointPlate { Key = "p", Name = "ECLISSE", ThicknessMm = 10, Contour = { P(3, 2008, -50), P(100, 2008, -50), P(100, 2008, 50) } } },
            Welds = { new JointWeld { Main = "A1", Secondary = "p" } },
            Bolts = { new BoltGroupSpec { Positions = { P(60, 2003, 0) }, Axis = P(0, 1, 0), PartToBoltToGuid = "p", PartToBeBoltedGuid = "B1" } },
        },
    };

    [Fact]
    public void A_joint_is_found_and_moved_along_the_rafter_and_on_its_other_side()
    {
        var a = new[] { M("A1", P(0, 0, 0), P(0, 10000, 0)) };
        var b = new[]
        {
            M("B1", P(10, 2000, 0), P(4000, 2000, 0)), M("B2", P(10, 5000, 0), P(4000, 5000, 0)), M("B3", P(-4000, 7000, 0), P(-10, 7000, 0)),
            M("B4", P(10, 8000, 0), P(4000, 8300, 0)), M("B5", P(40, 9000, 0), P(4000, 9000, 0)),
        };
        var found = JointCopyPlanner.Find(Source(), a, b, 0.5, 2);
        Assert.Equal(new[] { "B2", "B3" }, found.Select(f => f.Site.PartB).OrderBy(x => x)); // B4 turned 4°, B5 30 mm further
        var straight = found.Single(f => f.Site.PartB == "B2").Joint;
        Assert.Equal(5008, straight.Plates[0].Contour[0].Y, 2);
        Assert.Equal("B2", straight.Bolts[0].PartToBeBoltedGuid);
        Assert.Equal("p", straight.Bolts[0].PartToBoltToGuid);
        var other = found.Single(f => f.Site.PartB == "B3").Joint;
        Assert.Equal(-3, other.Plates[0].Contour.Max(p => p.X), 2);
        // Bolt on the axis of B3's web side, plate and bolt moved together.
        Assert.Equal(5, Math.Abs(other.Plates[0].Contour[0].Y - other.Bolts[0].Positions[0].Y), 2);
    }

    // ---------------------------------------------------------------- mock ----

    [Fact]
    public void Mock_applies_a_joint_and_splits_a_straight_part()
    {
        var model = new MockTeklaModelService();
        var beam = model.FindObjects(new ObjectQuery { Type = "Beam" }).First(o => o.StartX.HasValue && o.EndX.HasValue && o.WeightKg > 0);
        var spec = Source().Joint;
        spec.Welds[0].Main = beam.Guid;
        spec.Bolts[0].PartToBeBoltedGuid = beam.Guid;
        Assert.Empty(model.ApplyJoint(spec, false).Created);
        var done = model.ApplyJoint(spec, true);
        Assert.Equal(new[] { "plate", "weld", "bolts" }, done.Created.Select(c => c.Kind));
        Assert.Contains(done.Created[0].Guid, model.LinkedParts(beam.Guid));

        var start = P(beam.StartX!.Value, beam.StartY ?? 0, beam.StartZ ?? 0);
        var end = P(beam.EndX!.Value, beam.EndY ?? 0, beam.EndZ ?? 0);
        var weight = beam.WeightKg!.Value;
        var r = model.SplitPart(new SplitPartRequest { Guid = beam.Guid, Point = Vec.Scale(Vec.Add(start, end), 0.5), Normal = Vec.Sub(end, start), GapMm = 0 }, true);
        Assert.NotNull(r.SecondGuid);
        Assert.Equal(weight, r.FirstWeightKg!.Value + r.SecondWeightKg!.Value, 3);
    }

    [Fact]
    public void Channel_of_a_second_tekla_carries_its_pid()
    {
        Assert.Equal("Tekla.Structures.Model-Console-18508:2026.0.0.0", RemotingChannelNames.WithPid("Tekla.Structures.Model-Console:2026.0.0.0", 18508));
    }
}
