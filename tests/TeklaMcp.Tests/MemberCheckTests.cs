using System;
using System.Collections.Generic;
using System.Linq;
using TeklaMcp.Core.Checks;
using TeklaMcp.Core.Geometry;
using TeklaMcp.Core.Models;
using TeklaMcp.Mock;
using Xunit;

namespace TeklaMcp.Tests;

/// <summary>
/// tekla_check_member_ends / tekla_check_clashes: the polyhedron queries (inside, distance), the
/// clash measure and the member-end analysis, on hand-built box solids whose answers are known.
/// Support "NOUE" = 4 m along X, 200 wide (y ±100), 300 high (z −300..0): its side face is y = 100.
/// </summary>
public class MemberCheckTests
{
    private static Point3D P(double x, double y, double z) => new Point3D(x, y, z);
    private static readonly Point3D Up = P(0, 0, 1);

    private static CheckPart Part(string guid, string name, Point3D start, Point3D end, double width, double height) =>
        new CheckPart
        {
            Guid = guid,
            Name = name,
            Profile = "BOX",
            Type = "Beam",
            Start = start,
            End = end,
            Shape = SolidShape.OrientedBox(start, end, Up, width, height),
        };

    private static CheckPart Noue() => Part("noue", "NOUE", P(0, 0, -150), P(4000, 0, -150), 200, 300);

    /// <summary>A rib along −Y whose end face sits at y = endY, z from zMin to zMax.</summary>
    private static CheckPart Rib(string guid, double endY, double zMin, double zMax, double x = 1000) =>
        Part(guid, "NERVURE", P(x, 2000, (zMin + zMax) / 2), P(x, endY, (zMin + zMax) / 2), 60, zMax - zMin);

    private static MemberEndCheckResult Analyze(params CheckPart[] members) =>
        MemberEndAnalyzer.Analyze(members, new[] { Noue() }, new MemberEndOptions());

    private static List<MemberEndDefect> AtEnd(MemberEndCheckResult r, string guid) =>
        r.Defects.Where(d => d.MemberGuid == guid && d.End == "end").ToList();

    // ------------------------------------------------------------------ solids ----

    [Fact]
    public void OrientedBox_InsideAndDistance()
    {
        var box = Noue().Shape;
        Assert.True(box.Contains(P(2000, 0, -150)));
        Assert.False(box.Contains(P(2000, 130, -150)));
        Assert.Equal(30, box.DistanceToSurface(P(2000, 130, -150)), 3);
        Assert.Equal(-50, box.SignedDistance(P(2000, 50, -150)), 3);
        Assert.Equal(-300, box.Min.Z, 3);
        Assert.Equal(0, box.Max.Z, 3);
        Assert.Equal(6, box.Faces.Count);
    }

    [Fact]
    public void FromSolid_ReadsBackendFaces()
    {
        var solid = new PartSolidGeometry { Guid = "b", Found = true, AabbMin = P(0, 0, 0), AabbMax = P(100, 100, 100) };
        foreach (var (normal, loop) in SolidMath.BoxFaces(P(0, 0, 0), P(100, 100, 100)))
            solid.Faces.Add(new SolidFace { Normal = normal, Loops = { new SolidLoop { Vertices = loop } } });
        var shape = SolidShape.FromSolid(solid)!;
        Assert.True(shape.Contains(P(50, 50, 50)));
        Assert.Equal(10, shape.DistanceToSurface(P(50, 50, 110)), 3);
        // Outside a corner: distance to the edge, not to a face plane.
        Assert.Equal(Math.Sqrt(200), shape.DistanceToSurface(P(110, 110, 50)), 3);
    }

    // ------------------------------------------------------------------ clashes ---

    [Fact]
    public void Clash_CrossingBoxes_VolumeAndDepth()
    {
        var a = Noue().Shape;
        var b = Rib("r", -2000, -200, -100, 2000).Shape; // passes straight through the support
        var m = ClashMath.Measure(a, b, 1.0);
        Assert.True(m.Clash);
        Assert.InRange(m.VolumeMm3, 1.2e6 * 0.9, 1.2e6 * 1.1); // 60 × 200 × 100
        Assert.InRange(m.DepthMm, 20, 31);
        Assert.NotNull(m.Location);
        Assert.Equal(2000, m.Location!.X, 0);
    }

    [Fact]
    public void Clash_TouchingBoxes_AreNotAClash()
    {
        var a = Noue().Shape;
        var b = Rib("r", 100, -200, -100).Shape; // end face exactly on the support side
        Assert.False(ClashMath.Measure(a, b, 1.0).Clash);
    }

    [Fact]
    public void Clash_EmbeddedEnd_DepthIsTheEmbedding()
    {
        var a = Noue().Shape;
        var b = Rib("r", 80, -200, -100).Shape; // end 20 mm into the support
        var m = ClashMath.Measure(a, b, 1.0);
        Assert.True(m.Clash);
        Assert.Equal(20, m.DepthMm, 0);
    }

    // ------------------------------------------------------------- member ends ---

    [Fact]
    public void MemberEnd_Gap()
    {
        var r = Analyze(Rib("a1", 130, -200, -100));
        var gap = Assert.Single(AtEnd(r, "a1"));
        Assert.Equal("gap", gap.Kind);
        Assert.Equal(30, gap.ValueMm!.Value, 1);
        Assert.Equal("noue", gap.OtherGuid);
        Assert.Equal("high", gap.Severity);
    }

    [Fact]
    public void MemberEnd_GoodEnd_HasNoDefect()
    {
        var r = Analyze(Rib("ok", 100, -200, -100));
        Assert.Empty(AtEnd(r, "ok"));
        Assert.Equal(1, r.EndsOk);
    }

    [Fact]
    public void MemberEnd_Overlap()
    {
        var r = Analyze(Rib("ov", 80, -200, -100));
        var d = Assert.Single(AtEnd(r, "ov"));
        Assert.Equal("overlap", d.Kind);
        Assert.Equal(20, d.ValueMm!.Value, 1);
    }

    [Fact]
    public void MemberEnd_AboveTheSupportTop_IsLevelOnly()
    {
        // 161 mm high end, the top 61 mm above the support (top at z = 0): one defect, level —
        // the part above the support is not ALSO reported as void.
        var r = Analyze(Rib("a4", 100, -100, 61));
        var d = Assert.Single(AtEnd(r, "a4"));
        Assert.Equal("level", d.Kind);
        Assert.Equal(61, d.LevelMm!.Value, 0);
    }

    [Fact]
    public void MemberEnd_PartOfTheEndInTheVoid()
    {
        // End past the support's end (support runs x 0..4000; the 60 wide end spans x 3990..4050):
        // 50 mm bears on nothing beyond the support end.
        var r = Analyze(Rib("v", 100, -200, -100, 4020));
        var d = Assert.Single(AtEnd(r, "v"));
        Assert.Equal("void", d.Kind);
        Assert.Equal(50, d.ValueMm!.Value, 0);
        Assert.InRange(d.Percent!.Value, 79, 88); // 50 / 60 = 83 %
    }

    [Fact]
    public void MemberEnd_AboveAndPastTheEnd_LevelAndVoidForTheSideOnly()
    {
        var r = Analyze(Rib("both", 100, -100, 61, 4020));
        var defects = AtEnd(r, "both");
        Assert.Equal(61, defects.Single(x => x.Kind == "level").LevelMm!.Value, 0);
        Assert.Equal(50, defects.Single(x => x.Kind == "void").ValueMm!.Value, 0); // not √(50² + 61²)
    }

    [Fact]
    public void MemberEnd_AboveButLevelOff_StaysVoid()
    {
        var off = MemberEndAnalyzer.Analyze(new[] { Rib("a4", 100, -100, 61) }, new[] { Noue() }, new MemberEndOptions { LevelCheck = "off" });
        Assert.Equal(61, AtEnd(off, "a4").Single(x => x.Kind == "void").ValueMm!.Value, 0);
    }

    // --------------------------------------------------- open flank, level -------

    /// <summary>HEA-like support along X: 300 high (z −300..0), flanges 200 × 15, web 10.</summary>
    private static CheckPart HSupport()
    {
        var section = new List<(double W, double H)>
        {
            (-100, -150), (100, -150), (100, -135), (5, -135), (5, 135), (100, 135),
            (100, 150), (-100, 150), (-100, 135), (-5, 135), (-5, -135), (-100, -135),
        };
        var start = P(0, 0, -150);
        var end = P(4000, 0, -150);
        return new CheckPart
        {
            Guid = "hea", Name = "NOUE CENTRALE", Profile = "HEA300", Type = "Beam",
            Start = start, End = end, Shape = SolidShape.Extruded(start, end, Up, section),
        };
    }

    [Fact]
    public void Extruded_HSection_IsOpenBetweenFlanges()
    {
        var h = HSupport().Shape;
        Assert.True(h.Contains(P(2000, 0, -150)));      // web
        Assert.False(h.Contains(P(2000, 50, -150)));    // between the flanges
        Assert.True(h.Contains(P(2000, 50, -5)));       // top flange
        Assert.Equal(14, h.Faces.Count);                 // 12 sides + 2 ends
    }

    [Fact]
    public void MemberEnd_OpenFlank_IsInfoNotVoidNorGap()
    {
        var r = MemberEndAnalyzer.Analyze(new[] { Rib("of", 100, -200, -100) }, new[] { HSupport() }, new MemberEndOptions());
        var defects = AtEnd(r, "of");
        var d = Assert.Single(defects);
        Assert.Equal("open_flank", d.Kind);
        Assert.Equal("info", d.Severity);
        Assert.Equal("hea", d.OtherGuid);
        Assert.Equal(1, r.EndsOk); // info only: the end is fine
        Assert.Equal("info", r.Defects.Last().Severity);
    }

    [Fact]
    public void MemberEnd_Level_AboveTheSupportTop()
    {
        // A1: 200 high end flush on the flank of the H support, its top 30 mm above the support top.
        var r = MemberEndAnalyzer.Analyze(new[] { Rib("a1", 100, -170, 30) }, new[] { HSupport() }, new MemberEndOptions());
        var level = AtEnd(r, "a1").Single(x => x.Kind == "level");
        Assert.Equal(30, level.ValueMm!.Value, 0);
        Assert.Equal(30, level.LevelMm!.Value, 0);
        Assert.Equal("high", level.Severity);
        Assert.Contains("above", level.Text);
        Assert.DoesNotContain(AtEnd(r, "a1"), x => x.Kind == "gap");
    }

    [Fact]
    public void MemberEnd_Level_BelowOnlyWhenAsked()
    {
        var rib = Rib("low", 100, -200, -100); // top 100 mm below the support top
        Assert.DoesNotContain(Analyze(rib).Defects, x => x.Kind == "level");
        var both = MemberEndAnalyzer.Analyze(new[] { rib }, new[] { Noue() }, new MemberEndOptions { LevelCheck = "both" });
        Assert.Equal(-100, AtEnd(both, "low").Single(x => x.Kind == "level").LevelMm!.Value, 0);
        var off = MemberEndAnalyzer.Analyze(new[] { Rib("hi", 100, -100, 61) }, new[] { Noue() }, new MemberEndOptions { LevelCheck = "off" });
        Assert.DoesNotContain(off.Defects, x => x.Kind == "level");
    }

    [Fact]
    public void MemberEnd_Level_NotCheckedWhenTheEndSitsOnTop()
    {
        // A post standing on the support top: the bearing face is the top, no level comparison.
        var post = Part("post", "NERVURE", P(2000, 0, 1000), P(2000, 0, 0), 60, 60);
        var r = MemberEndAnalyzer.Analyze(new[] { post }, new[] { Noue() }, new MemberEndOptions { LevelCheck = "both" });
        Assert.DoesNotContain(r.Defects, x => x.Kind == "level");
    }

    [Fact]
    public void MemberEnd_NotPlumb()
    {
        // Rib turned 10° in plan: its square end meets the support side out of plumb by 60·sin 10°.
        var angle = 10 * Math.PI / 180;
        var dir = P(Math.Sin(angle), -Math.Cos(angle), 0);
        var end = P(1000, 100 + 30 * Math.Sin(angle), -150); // nearest corner touches y = 100
        var start = P(end.X - 2000 * dir.X, end.Y - 2000 * dir.Y, -150);
        var rib = Part("tilt", "NERVURE", start, end, 60, 100);
        var r = Analyze(rib);
        var d = AtEnd(r, "tilt").Single(x => x.Kind == "not_plumb");
        Assert.Equal(60 * Math.Sin(angle), d.ValueMm!.Value, 0);
        Assert.Equal(10, d.Degrees!.Value, 0);
        Assert.DoesNotContain(AtEnd(r, "tilt"), x => x.Kind == "gap" || x.Kind == "overlap");
    }

    [Fact]
    public void MemberEnd_CrossingAndNoSupport()
    {
        var r = Analyze(Rib("x", -2000, -200, -100, 2000));
        Assert.Contains(r.Defects, d => d.MemberGuid == "x" && d.Kind == "crosses" && d.OtherGuid == "noue");
        Assert.Contains(r.Defects, d => d.MemberGuid == "x" && d.Kind == "no_support");
    }

    [Fact]
    public void MemberEnd_DefectsSortedBySeverityThenSize()
    {
        var r = Analyze(Rib("a1", 130, -200, -100, 500), Rib("small", 103, -200, -100, 1500), Rib("a4", 100, -100, 61, 2500));
        var values = r.Defects.Select(d => (d.Severity, d.ValueMm ?? 0)).ToList();
        Assert.Equal("high", values[0].Severity);
        Assert.Equal(new[] { 61.0, 30.0 }, values.Take(2).Select(v => Math.Round(v.Item2)).ToArray()); // a4 level, a1 gap
        Assert.Equal("low", values.Last().Severity);
    }

    [Fact]
    public void MemberEnd_NeighbourMembersCrossing()
    {
        var a = Rib("m1", 100, -200, -100, 1000);
        var b = Part("m2", "NERVURE", P(800, 1000, -150), P(1200, 1000, -150), 60, 100); // crosses m1
        var r = MemberEndAnalyzer.Analyze(new[] { a, b }, new[] { Noue() }, new MemberEndOptions());
        Assert.Contains(r.Defects, d => d.Kind == "crosses" &&
                                        ((d.MemberGuid == "m1" && d.OtherGuid == "m2") || (d.MemberGuid == "m2" && d.OtherGuid == "m1")));
    }

    // ------------------------------------------------- name filter + mock run ---

    [Theory]
    [InlineData("NERVURE", "nervure", true)]
    [InlineData("NERVURE", "NERVURE 2", false)]
    [InlineData("NOUE*", "NOUE CENTRALE", true)]
    [InlineData("*CENTRALE", "NOUE CENTRALE", true)]
    [InlineData("NOUE*", "ARBA", false)]
    [InlineData("NOUE CENTRALE,RIVE", "rive", true)]
    [InlineData("NOUE CENTRALE, RIVE", "NOUE CENTRALE", true)]
    [InlineData("NOUE CENTRALE,RIVE", "NOUE", false)]
    [InlineData("NOUE*,RIVE", "NOUE LATERALE", true)]
    public void NameFilter_ExactOrWildcard(string pattern, string name, bool expected) =>
        Assert.Equal(expected, CheckPartFilter.NameMatches(pattern, name));

    [Fact]
    public void Mock_CheckMemberEnds_EndToEnd()
    {
        var model = new MockTeklaModelService();
        var create = model.CreateParts(new[]
        {
            new PartSpec { Kind = "beam", Name = "NOUE CENTRALE", Profile = "RHS300*200", Start = P(0, 0, -150), End = P(4000, 0, -150) },
            new PartSpec { Kind = "beam", Name = "NERVURE", Profile = "RHS100*60", Start = P(1000, 2000, -150), End = P(1000, 130, -150) },
            new PartSpec { Kind = "beam", Name = "NERVURE", Profile = "RHS161*60", Start = P(3000, 2000, -19.5), End = P(3000, 100, -19.5) },
        }, apply: true);
        Assert.Equal(3, create.CreatedCount);

        var result = MemberEndChecker.Run(model, new MemberEndCheckRequest
        {
            Members = new CheckPartFilter { Name = "NERVURE" },
            Supports = new CheckPartFilter { Name = "NOUE*" },
        });

        Assert.Equal(2, result.MembersChecked);
        Assert.Equal(1, result.SupportsFound);
        Assert.Contains(result.Defects, d => d.Kind == "gap" && Math.Abs(d.ValueMm!.Value - 30) < 1);
        Assert.Contains(result.Defects, d => d.Kind == "level" && Math.Abs(d.LevelMm!.Value - 61) < 1);
        Assert.DoesNotContain(result.Defects, d => d.Kind == "void");
        // The far ends (y = 2000) rest on nothing.
        Assert.Equal(2, result.Defects.Count(d => d.Kind == "no_support"));
    }

    [Fact]
    public void Mock_CheckMemberEnds_SeveralSupportNames()
    {
        var model = new MockTeklaModelService();
        model.CreateParts(new[]
        {
            new PartSpec { Kind = "beam", Name = "NOUE CENTRALE", Profile = "RHS300*200", Start = P(0, 0, -150), End = P(4000, 0, -150) },
            new PartSpec { Kind = "beam", Name = "RIVE", Profile = "RHS300*200", Start = P(0, 3000, -150), End = P(4000, 3000, -150) },
            new PartSpec { Kind = "beam", Name = "NERVURE", Profile = "RHS100*60", Start = P(1000, 2900, -150), End = P(1000, 100, -150) },
        }, apply: true);

        var result = MemberEndChecker.Run(model, new MemberEndCheckRequest
        {
            Members = new CheckPartFilter { Name = "NERVURE" },
            Supports = new CheckPartFilter { Name = "NOUE CENTRALE,RIVE" },
        });

        Assert.Equal(2, result.SupportsFound);
        Assert.Equal(2, result.EndsOk); // both ends rest on a support
        Assert.DoesNotContain(result.Defects, d => d.Kind == "no_support");
    }

    [Fact]
    public void Mock_Check_RequiresAFilter()
    {
        var model = new MockTeklaModelService();
        var result = MemberEndChecker.Run(model, new MemberEndCheckRequest
        {
            Members = new CheckPartFilter(),
            Supports = new CheckPartFilter { Name = "NOUE" },
        });
        Assert.Contains("filter", result.Message ?? "", StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, result.MembersChecked);
    }

    // ------------------------------------------------------------------ proposed cut ---

    [Theory]
    [InlineData("gap", "square")]
    [InlineData("overlap", "square")]
    [InlineData("void", "square")]
    [InlineData("not_plumb", "parallel")]
    public void ProposeFix_GivesTheFitToPartArguments(string kind, string mode)
    {
        var fix = MemberEndAnalyzer.ProposeFix(new MemberEndDefect { Kind = kind, ValueMm = 12, Degrees = 3, MemberGuid = "M", OtherGuid = "S", End = "end" });
        Assert.NotNull(fix);
        Assert.Equal("tekla_fit_to_part", fix!.Tool);
        Assert.Equal("M", fix.PartGuid);
        Assert.Equal("S", fix.AgainstGuid);
        Assert.Equal("end", fix.End);
        Assert.Equal(mode, fix.Mode);
        Assert.Equal(0, fix.GapMm);
        Assert.Contains("mode=" + mode, fix.Text);
    }

    [Theory]
    [InlineData("level")]
    [InlineData("open_flank")]
    [InlineData("crosses")]
    [InlineData("no_support")]
    public void ProposeFix_OffersNothingWhereADecisionIsNeeded(string kind)
    {
        Assert.Null(MemberEndAnalyzer.ProposeFix(new MemberEndDefect { Kind = kind, MemberGuid = "M", OtherGuid = "S", End = "end" }));
        Assert.Null(MemberEndAnalyzer.ProposeFix(new MemberEndDefect { Kind = "gap", MemberGuid = "M", End = "end" }));
    }

    [Fact]
    public void Summarize_GathersAnEndInOneRowWithOneCut_AndDropsWhatIsBelowTheSeverity()
    {
        MemberEndDefect D(string kind, string sev, string? end, string member = "M") =>
            new MemberEndDefect { Kind = kind, Severity = sev, End = end, MemberGuid = member, OtherGuid = "S", Text = kind };
        var result = new MemberEndCheckResult
        {
            Defects = { D("void", "high", "end"), D("overlap", "medium", "end"), D("not_plumb", "low", "end"), D("crosses", "high", null), D("gap", "low", "start", "N") },
        };
        foreach (var d in result.Defects) d.Fix = MemberEndAnalyzer.ProposeFix(d);

        MemberEndAnalyzer.Summarize(result, "medium");

        Assert.Equal(3, result.Defects.Count);
        Assert.Equal(2, result.DefectsBelowSeverity);
        var row = Assert.Single(result.ToFix);
        Assert.Equal("high", row.Severity);
        Assert.Equal(2, row.Findings.Count);
        Assert.Contains("mode=square", row.Fix!.Text);
        Assert.Contains("entrant", row.Fix.Text); // the overlap decides the cut, not the void
    }
}