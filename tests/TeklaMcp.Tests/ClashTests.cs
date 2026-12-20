using System;
using System.Collections.Generic;
using System.Linq;
using TeklaMcp.Core.Models;
using TeklaMcp.Core.Rendering;
using TeklaMcp.Core.Structure;
using TeklaMcp.Mock;
using Xunit;

namespace TeklaMcp.Tests;

/// <summary>Lot 6: clashes confirmed on the solids and classified.</summary>
public class ClashTests
{
    private static Box3D Box(double x0, double y0, double z0, double x1, double y1, double z1) =>
        new Box3D(new Point3D(x0, y0, z0), new Point3D(x1, y1, z1));

    /// <summary>A part made of boxes (an L, a channel…): its box spans them all, its solid is their union.</summary>
    private static ClashPart Part(string guid, params Box3D[] pieces)
    {
        var box = Box(pieces.Min(p => p.Min.X), pieces.Min(p => p.Min.Y), pieces.Min(p => p.Min.Z),
                      pieces.Max(p => p.Max.X), pieces.Max(p => p.Max.Y), pieces.Max(p => p.Max.Z));
        return new ClashPart
        {
            Guid = guid, Name = guid, Box = box,
            Hits = (o, d, m) =>
            {
                // Union of the pieces: merge their stretches, return the merged boundaries.
                var stretches = pieces.Select(p => ClearanceRunner.BoxHits(p, o, d, m)).Where(h => h.Count == 2)
                                      .Select(h => (In: h[0], Out: h[1])).OrderBy(s => s.In).ToList();
                var merged = new List<(double In, double Out)>();
                foreach (var s in stretches)
                    if (merged.Count > 0 && s.In <= merged[merged.Count - 1].Out)
                        merged[merged.Count - 1] = (merged[merged.Count - 1].In, Math.Max(merged[merged.Count - 1].Out, s.Out));
                    else merged.Add(s);
                return merged.SelectMany(s => new[] { s.In, s.Out }).ToList();
            },
        };
    }

    private static ClashResult Run(ClashPart a, ClashPart b, ClashRequest? request = null, Func<ClashPart, ClashPart, string?>? link = null) =>
        ClashRunner.Run(new[] { a }, new[] { b }, request ?? new ClashRequest { IncludeClear = true }, link);

    [Fact]
    public void A_real_overlap_is_confirmed_with_its_depth()
    {
        var beam = Part("BEAM", Box(0, 0, 0, 2000, 100, 200));
        var plate = Part("PLATE", Box(900, -50, 180, 1100, 150, 200)); // 20 mm down into the beam
        var result = Run(beam, plate);
        var f = Assert.Single(result.Findings);
        Assert.Equal("overlap", f.Kind);
        Assert.Equal(20, f.DepthMm!.Value, 1);
        Assert.Equal(1, result.Overlaps);
    }

    [Fact]
    public void A_plate_bearing_on_a_flange_is_a_contact_not_a_clash()
    {
        var beam = Part("BEAM", Box(0, 0, 0, 2000, 100, 200));
        var plate = Part("PLATE", Box(900, 0, 200, 1100, 100, 215)); // sits on top, faces touching
        var f = Assert.Single(Run(beam, plate).Findings);
        Assert.Equal("contact", f.Kind);
        Assert.Equal(0, f.GapMm!.Value, 1);
    }

    [Fact]
    public void Boxes_that_meet_without_steel_in_common_are_a_false_alarm()
    {
        // The field case in miniature: an L whose box covers a corner where the other part sits,
        // a 400 mm high box overlap and no steel there (a vertical ray finds nothing at that height).
        var l = Part("L", Box(0, 0, 0, 2000, 100, 100), Box(0, 0, 0, 100, 100, 2000));
        var other = Part("RAFTER", Box(500, 0, 500, 1500, 100, 900));
        var result = Run(l, other);
        var f = Assert.Single(result.Findings);
        Assert.Equal("clear", f.Kind);
        Assert.Equal(100, f.BoxOverlapMm, 1);   // what a box estimate reports (the boxes share 100×400×1000 mm)
        Assert.Equal(1, result.Clear);
        Assert.Equal(0, result.Overlaps);
        Assert.Empty(Run(l, other, new ClashRequest()).Findings); // hidden by default, still counted
    }

    [Fact]
    public void Parts_joined_by_a_bolt_group_or_weld_are_skipped_by_default()
    {
        var beam = Part("BEAM", Box(0, 0, 0, 2000, 100, 200));
        var plate = Part("PLATE", Box(900, -50, 180, 1100, 150, 200));
        var hidden = Run(beam, plate, new ClashRequest(), (x, y) => "weld w1");
        Assert.Empty(hidden.Findings);
        Assert.Equal(1, hidden.Linked);
        Assert.Equal(0, hidden.Overlaps);
        var shown = Run(beam, plate, new ClashRequest { IncludeLinked = true }, (x, y) => "weld w1");
        Assert.Equal("weld w1", Assert.Single(shown.Findings).Link);
    }

    [Fact]
    public void Pairs_beyond_the_budget_are_reported_unchecked()
    {
        var beam = Part("BEAM", Box(0, 0, 0, 2000, 100, 200));
        var plates = Enumerable.Range(0, 4).Select(i => Part("P" + i, Box(100 + i * 400, 0, 190, 200 + i * 400, 100, 210))).ToList();
        var result = ClashRunner.Run(new[] { beam }, plates, new ClashRequest { MaxPairs = 2 });
        Assert.Equal(4, result.CandidatePairs);
        Assert.Equal(2, result.Overlaps);
        Assert.Equal(2, result.Unchecked);
        Assert.True(result.Truncated);
    }

    [Fact]
    public void The_box_filter_finds_the_same_pairs_as_checking_every_pair()
    {
        var random = new Random(3);
        var parts = Enumerable.Range(0, 120).Select(i =>
        {
            double x = random.Next(0, 5000), y = random.Next(0, 5000), z = random.Next(0, 1000);
            return Part("p" + i, Box(x, y, z, x + random.Next(10, 800), y + random.Next(10, 800), z + random.Next(10, 300)));
        }).ToList();
        var found = ClashRunner.Candidates(parts, parts, true, 1).Select(c => string.Join("|", new[] { c.A.Guid, c.B.Guid }.OrderBy(g => g))).ToHashSet();
        var expected = new HashSet<string>();
        for (var i = 0; i < parts.Count; i++)
        for (var j = i + 1; j < parts.Count; j++)
            if (ClashRunner.BoxOverlap(parts[i].Box, parts[j].Box, 1) != null)
                expected.Add(string.Join("|", new[] { parts[i].Guid, parts[j].Guid }.OrderBy(g => g)));
        Assert.Equal(expected.OrderBy(k => k), found.OrderBy(k => k));
    }

    [Fact]
    public void Mock_columns_and_their_welded_base_plates_are_linked_not_clashing()
    {
        var model = new MockTeklaModelService();
        Assert.True(CaptureSetup.TryParseFamilies("name:COLUMN", false, out var columns, out _));
        Assert.True(CaptureSetup.TryParseFamilies("name:BASE PLATE", false, out var plates, out _));
        var result = model.CheckClashes(new ClashRequest
        {
            GroupA = new PartFilter { Families = columns }, GroupB = new PartFilter { Families = plates }, IncludeLinked = true,
        });
        Assert.True(result.CandidatePairs > 0);
        Assert.True(result.Linked > 0);
        Assert.All(result.Findings.Where(f => f.Kind == "linked"), f => Assert.StartsWith("weld", f.Link));
        Assert.Equal("mock-box", result.Source);
    }
}
