using System.Collections.Generic;
using System.Linq;
using TeklaMcp.Core.Joints;
using TeklaMcp.Core.Models;
using Xunit;

namespace TeklaMcp.Tests;

/// <summary>tekla_read_joint: the measures taken from a joint read in the model.</summary>
public class JointReaderTests
{
    private static Point3D P(double x, double y, double z) => new Point3D(x, y, z);

    /// <summary>A 200 x 100 x 10 plate standing in the plane x = 500, with a group of 4 bolts.</summary>
    private static JointSource Source(double boltSize, double edge, double pitch)
    {
        var s = new JointSource
        {
            A = new JointMember { Guid = "A", Name = "ARBALETRIER", Profile = "IPE330" },
            B = new JointMember { Guid = "B", Name = "PANNE", Profile = "IPE160" },
        };
        s.Joint.Plates.Add(new JointPlate
        {
            Key = "P1", Name = "GOUSSET", Material = "S275JR", ThicknessMm = 10, WeightKg = 1.57,
            Contour = new List<Point3D> { P(500, 0, 0), P(500, 200, 0), P(500, 200, 100), P(500, 0, 100) },
        });
        s.Joint.Bolts.Add(new BoltGroupSpec
        {
            BoltSize = boltSize, Tolerance = 2, PartToBoltToGuid = "P1", PartToBeBoltedGuid = "B", Washer3 = true,
            Positions = new List<Point3D> { P(505, edge, edge), P(505, edge + pitch, edge), P(505, edge, 100 - edge), P(505, edge + pitch, 100 - edge) },
        });
        s.Joint.Welds.Add(new JointWeld { Main = "A", Secondary = "P1", SizeAbove = 5, Around = true });
        return s;
    }

    [Fact]
    public void Plate_bolts_and_welds_are_measured()
    {
        var r = JointReader.Describe(Source(16, 30, 60));
        var plate = Assert.Single(r.Plates);
        Assert.Equal(200, plate.LengthMm);
        Assert.Equal(100, plate.WidthMm);
        var g = Assert.Single(r.BoltGroups);
        Assert.Equal(4, g.Count);
        Assert.Equal(18, g.HoleMm);
        Assert.Equal(40, g.MinPitchMm);      // 100 - 2 x 30 across the plate
        var e = Assert.Single(g.Edges);      // only the plate has an outline: nothing for the profile B
        Assert.Equal("GOUSSET", e.PlateName);
        Assert.Equal(30, e.MinEdgeMm);
        Assert.True(e.AllInside);
        Assert.Equal(new[] { "GOUSSET", "PANNE" }, g.Parts.Select(p => p.Name).ToArray());
        var w = Assert.Single(r.Welds);
        Assert.Equal("ARBALETRIER", w.MainName);
        Assert.Equal("GOUSSET", w.SecondaryName);
        Assert.Empty(r.Findings);            // 40 >= 2.2 x 18 = 39.6 ; 30 >= 1.2 x 18 = 21.6 ; one washer, nut side
    }

    [Fact]
    public void Short_edge_short_pitch_and_washers_are_reported()
    {
        var s = Source(20, 20, 40);
        s.Joint.Bolts[0].Washer1 = true;
        var r = JointReader.Describe(s);
        Assert.Contains(r.Findings, f => f.Contains("pince 20 mm") && f.Contains("26.4"));
        Assert.Contains(r.Findings, f => f.Contains("entraxe 40 mm") && f.Contains("48.4"));
        Assert.Contains(r.Findings, f => f.Contains("rondelles 1 côté tête"));
    }

    [Fact]
    public void A_bolt_outside_its_plate_is_reported()
    {
        var s = Source(16, 30, 60);
        s.Joint.Bolts[0].Positions[0] = P(505, -40, 50);
        var r = JointReader.Describe(s);
        Assert.False(r.BoltGroups[0].Edges[0].AllInside);
        Assert.Contains(r.Findings, f => f.Contains("hors du contour"));
    }

    [Fact]
    public void Tda_rules_on_grade_bolt_class_and_sheet_size_are_reported()
    {
        var s = Source(16, 30, 60);
        s.Joint.Plates[0].Material = "S355J2";
        s.Joint.Plates[0].Contour = new List<Point3D> { P(500, 0, 0), P(500, 4200, 0), P(500, 4200, 100), P(500, 0, 100) };
        s.Joint.Bolts[0].BoltStandard = "HR10.9-EN 14399";
        var r = JointReader.Describe(s);
        Assert.Contains(r.Findings, f => f.Contains("au-dessus de S275"));
        Assert.Contains(r.Findings, f => f.Contains("format de tôle"));
        Assert.Contains(r.Findings, f => f.Contains("au-dessus de la classe 8.8"));
        Assert.False(JointReader.GradeAbove("S275JR", 275));
        Assert.False(JointReader.BoltClassAbove88("SB8.8G-EN 15048"));
        Assert.False(JointReader.BoltClassAbove88("7990"));
    }

    [Fact]
    public void End_plate_narrower_than_the_flange_is_reported_and_a_gusset_is_not()
    {
        // Plate in the plane x = 500, 200 x 100. Member A along X: the plate is its end plate. IPE330: b = 160.
        var s = Source(16, 30, 60);
        s.A.Start = P(0, 100, 50); s.A.End = P(500, 100, 50); s.A.FlangeWidthMm = 160;
        Assert.Contains(JointReader.Describe(s).Findings, f => f.Contains("largeur d'aile"));

        s.A.FlangeWidthMm = 200; // one dimension equals the flange
        Assert.DoesNotContain(JointReader.Describe(s).Findings, f => f.Contains("largeur d'aile"));

        s.A.FlangeWidthMm = 160; s.A.Start = P(500, 0, 50); s.A.End = P(500, 3000, 50); // member lying in the plate plane: a gusset
        Assert.DoesNotContain(JointReader.Describe(s).Findings, f => f.Contains("largeur d'aile"));

        s.A.FlangeWidthMm = 0; s.A.Start = P(0, 100, 50); s.A.End = P(500, 100, 50); // width not read: silent
        Assert.DoesNotContain(JointReader.Describe(s).Findings, f => f.Contains("largeur d'aile"));
    }
}