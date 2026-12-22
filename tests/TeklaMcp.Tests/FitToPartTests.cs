using System;
using System.Collections.Generic;
using System.Linq;
using TeklaMcp.Core.Geometry;
using TeklaMcp.Core.Joints;
using TeklaMcp.Core.Models;
using TeklaMcp.Core.Structure;
using TeklaMcp.Mock;
using Xunit;

namespace TeklaMcp.Tests;

/// <summary>Lot 7, tekla_fit_to_part: where the cut goes, and the mock primitive.</summary>
public class FitToPartTests
{
    private static Point3D P(double x, double y, double z) => new Point3D(x, y, z);

    private static List<FitPlanner.Face> BoxFaces(Point3D min, Point3D max) =>
        SolidMath.BoxFaces(min, max).Select(f => new FitPlanner.Face { Normal = f.Normal, Loop = f.Loop }).ToList();

    private static List<Point3D> Corners(Point3D min, Point3D max) =>
        SolidMath.BoxFaces(min, max).SelectMany(f => f.Loop).ToList();

    /// <summary>A beam along +X ending at x=1200 (section 100 wide, 200 high) running into a column face at x=1000.</summary>
    private static (Point3D End, Point3D Tangent, List<Point3D> Section) Beam()
    {
        var end = P(1200, 0, 1500);
        var tangent = P(1, 0, 0);
        return (end, tangent, FitPlanner.SectionOffsets(Corners(P(0, -50, 1400), P(1200, 50, 1600)), end, tangent));
    }

    [Fact]
    public void A_square_cut_stops_the_beam_at_the_gap_from_the_face()
    {
        var (end, t, section) = Beam();
        var plan = FitPlanner.Plan(end, t, section, BoxFaces(P(1000, -150, 0), P(1300, 150, 3000)), "square", 5);
        Assert.Equal("axis", plan.FaceFoundBy);
        Assert.Equal(-1, plan.FaceNormal.X, 6);
        Assert.Equal(995, plan.CutOrigin.X, 2);
        Assert.Equal(-205, plan.EndMoveMm, 2);
        Assert.Equal(1, plan.CutNormal.X, 6);
        Assert.Equal(0, plan.AngleDeg, 2);
    }

    /// <summary>A face turned 30° in plan, through (1000, 0, 0), looking back at the beam.</summary>
    private static List<FitPlanner.Face> SkewFace()
    {
        var c = Math.Cos(Math.PI / 6);
        var s = Math.Sin(Math.PI / 6);
        var n = P(-c, -s, 0);
        var u = P(-s, c, 0); // in plane, horizontal
        var q = P(1000, 0, 1500);
        var loop = new List<Point3D>
        {
            Vec.Add(q, Vec.Add(Vec.Scale(u, -2000), P(0, 0, -2000))), Vec.Add(q, Vec.Add(Vec.Scale(u, 2000), P(0, 0, -2000))),
            Vec.Add(q, Vec.Add(Vec.Scale(u, 2000), P(0, 0, 2000))), Vec.Add(q, Vec.Add(Vec.Scale(u, -2000), P(0, 0, 2000))),
        };
        return new List<FitPlanner.Face> { new FitPlanner.Face { Normal = n, Loop = loop } };
    }

    [Fact]
    public void A_square_cut_against_a_skew_face_is_placed_by_the_first_corner_that_reaches_it()
    {
        var (end, t, section) = Beam();
        var plan = FitPlanner.Plan(end, t, section, SkewFace(), "square", 0);
        Assert.Equal(30, plan.AngleDeg, 1);
        Assert.Equal(-200 - 50 * Math.Tan(Math.PI / 6), plan.EndMoveMm, 1); // the y=+50 edge touches first
        Assert.Equal(1, plan.CutNormal.X, 6);                                // still square to the beam
    }

    [Fact]
    public void A_parallel_cut_follows_the_face_at_the_gap()
    {
        var (end, t, section) = Beam();
        var plan = FitPlanner.Plan(end, t, section, SkewFace(), "parallel", 10);
        var c = Math.Cos(Math.PI / 6);
        Assert.Equal(c, plan.CutNormal.X, 4);
        Assert.Equal(0.5, plan.CutNormal.Y, 4);
        Assert.Equal(1000 - 10 * c, plan.CutOrigin.X, 1);
        // The cut plane is 10 mm from the face, measured along the face normal.
        var n = plan.FaceNormal;
        Assert.Equal(10, Vec.Dot(Vec.Sub(plan.CutOrigin, plan.FacePoint), n), 1);
    }

    [Fact]
    public void When_the_axis_misses_the_face_the_section_finds_it()
    {
        var (end, t, section) = Beam();
        var plan = FitPlanner.Plan(end, t, section, BoxFaces(P(1000, 30, 0), P(1010, 200, 3000)), "square", 0);
        Assert.Equal("section", plan.FaceFoundBy);
        Assert.Equal(1000, plan.CutOrigin.X, 2);
    }

    [Fact]
    public void A_part_pointing_away_from_B_is_refused_with_a_reason()
    {
        var (end, t, section) = Beam();
        var ex = Assert.Throws<ArgumentException>(() =>
            FitPlanner.Plan(end, t, section, BoxFaces(P(1000, 500, 0), P(1300, 800, 3000)), "square", 0));
        Assert.Contains("does not point at any face of B", ex.Message);
    }

    [Fact]
    public void The_end_tangent_of_an_arc_follows_the_curve_not_the_chord()
    {
        var arc = new CurveSegmentInfo
        {
            Kind = "arc", Start = P(-1000, 0, 0), Mid = P(0, 0, 1000), End = P(1000, 0, 0),
            Center = P(0, 0, 0), Normal = P(0, 1, 0),
        };
        var ends = FitPlanner.Ends(new PartCurveGeometry { Segments = new List<CurveSegmentInfo> { arc } })!.Value;
        Assert.Equal(-1, ends.StartOut.Z, 6); // leaves the start going up: outward is down
        Assert.Equal(-1, ends.EndOut.Z, 6);   // arrives at the end going down
        Assert.Equal(0, ends.EndOut.X, 6);
    }

    [Fact]
    public void Mock_fitting_moves_the_end_and_replaces_its_own_fitting_on_the_next_run()
    {
        var model = new MockTeklaModelService();
        var beam = model.FindObjects(new ObjectQuery { Type = "Beam" }).First(o => o.StartX.HasValue && o.EndX.HasValue);
        var start = P(beam.StartX!.Value, beam.StartY ?? 0, beam.StartZ ?? 0);
        var endPt = P(beam.EndX!.Value, beam.EndY ?? 0, beam.EndZ ?? 0);
        var axis = Vec.Unit(Vec.Sub(endPt, start))!;
        var mid = Vec.Scale(Vec.Add(start, endPt), 0.5);
        var (ax, ay) = FitPlanner.InPlaneAxes(axis);
        var spec = new FitPartEndSpec
        {
            PartGuid = beam.Guid, EndPoint = endPt, OtherEndPoint = start,
            Plane = new FittingSpec { Origin = mid, AxisX = ax, AxisY = ay },
        };
        var preview = model.FitPartEnd(spec, apply: false);
        Assert.Equal(0, preview.CreatedCount);
        Assert.Equal(beam.LengthMm, model.FindObjects(new ObjectQuery { Type = "Beam" }).First(o => o.Guid == beam.Guid).LengthMm);

        var applied = model.FitPartEnd(spec, apply: true);
        Assert.Single(applied.CreatedGuids);
        var after = model.FindObjects(new ObjectQuery { Type = "Beam" }).First(o => o.Guid == beam.Guid);
        Assert.Equal(Vec.Distance(start, endPt) / 2, after.LengthMm!.Value, 1);

        var again = model.FitPartEnd(spec, apply: true);
        Assert.Equal(1, again.DeletedCount);

        var check = model.CheckLocalClashes(new LocalClashRequest { Guids = new List<string> { beam.Guid, "missing-guid" } });
        Assert.Equal("mock-box", check.Source);
        Assert.Contains(check.Warnings, w => w.Contains("missing-guid"));
    }
}
