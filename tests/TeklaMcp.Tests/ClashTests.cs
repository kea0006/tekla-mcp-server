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
    public void Pairs_beyond_a_page_continue_with_the_cursor()
    {
        var beam = Part("BEAM", Box(0, 0, 0, 2000, 100, 200));
        var plates = Enumerable.Range(0, 4).Select(i => Part("P" + i, Box(100 + i * 400, 0, 190, 200 + i * 400, 100, 210))).ToList();
        var first = ClashRunner.Run(new[] { beam }, plates, new ClashRequest { MaxPairs = 2 });
        Assert.Equal(4, first.CandidatePairs);
        Assert.Equal(2, first.Overlaps);
        Assert.Equal(2, first.Unchecked);
        Assert.Equal(2, first.NextCursor);
        Assert.True(first.Truncated);
        var second = ClashRunner.Run(new[] { beam }, plates, new ClashRequest { MaxPairs = 2, Cursor = first.NextCursor!.Value });
        Assert.Equal(2, second.Overlaps);
        Assert.Null(second.NextCursor);
        Assert.Equal(0, second.Unchecked);
        var all = first.Findings.Concat(second.Findings).Select(f => f.PartAGuid == "BEAM" ? f.PartBGuid : f.PartAGuid);
        Assert.Equal(new[] { "P0", "P1", "P2", "P3" }, all.OrderBy(g => g));
    }

    // ------------------------------------------------------------ oriented parts (kea.12) ----

    /// <summary>A box-shaped part in any orientation: its solid is exactly its oriented box.</summary>
    private static ClashPart OPart(string guid, Obb o, string material = "S235JR")
    {
        var corners = o.Corners().ToList();
        return new ClashPart
        {
            Guid = guid, Name = guid, Material = material,
            Box = Box(corners.Min(p => p.X), corners.Min(p => p.Y), corners.Min(p => p.Z),
                      corners.Max(p => p.X), corners.Max(p => p.Y), corners.Max(p => p.Z)),
            Oriented = () => o,
            Hits = (origin, dir, max) =>
            {
                var lo = o.ToLocal(origin);
                var p = new[] { lo.X, lo.Y, lo.Z };
                var d = new[] { Vec.Dot(dir, o.Axes[0]), Vec.Dot(dir, o.Axes[1]), Vec.Dot(dir, o.Axes[2]) };
                double t0 = 0, t1 = max;
                for (var k = 0; k < 3; k++)
                {
                    if (Math.Abs(d[k]) < 1e-12)
                    {
                        if (Math.Abs(p[k]) > o.Half[k] + 1e-9) return new double[0];
                        continue;
                    }
                    var a = (-o.Half[k] - p[k]) / d[k];
                    var b = (o.Half[k] - p[k]) / d[k];
                    t0 = Math.Max(t0, Math.Min(a, b));
                    t1 = Math.Min(t1, Math.Max(a, b));
                }
                return t1 > t0 ? new[] { t0, t1 } : new double[0];
            },
        };
    }

    /// <summary>An oriented box centred at c, turned by <paramref name="degrees"/> about Z, with sizes along its own x, y, z.</summary>
    private static Obb Turned(Point3D c, double degrees, double sx, double sy, double sz)
    {
        var r = degrees * Math.PI / 180;
        return new Obb
        {
            Center = c,
            Axes = new[] { new Point3D(Math.Cos(r), Math.Sin(r), 0), new Point3D(-Math.Sin(r), Math.Cos(r), 0), new Point3D(0, 0, 1) },
            Half = new[] { sx / 2, sy / 2, sz / 2 },
        };
    }

    [Fact]
    public void A_flat_bar_through_a_turned_plate_is_an_overlap_as_deep_as_the_bar_is_thick()
    {
        // Field case: PL12 crossed by a PL80*8 came out 'contact' with depth z=8 in kea.11.
        var plate = OPart("PL12", Turned(new Point3D(0, 0, 0), 30, 300, 300, 12));
        var bar = OPart("PL80*8", Turned(new Point3D(20, 10, 0), 30, 80, 8, 400));
        var f = Assert.Single(Run(plate, bar).Findings);
        Assert.Equal("overlap", f.Kind);
        Assert.Equal(8, f.DepthMm!.Value, 0);
        Assert.Equal("PL80*8", f.FramePartGuid);
        Assert.True(f.ConfirmingRays >= 2);
    }

    [Fact]
    public void A_batten_sunk_into_a_board_is_an_overlap_measured_on_its_thin_axis()
    {
        // Field case: liteau/volige came out 'overlap' on y=5.5 alone (x=0, z=0) — one rule must decide.
        var board = OPart("VOLIGE", Turned(new Point3D(0, 0, 0), 25, 2000, 200, 22), "C24");
        var batten = OPart("LITEAU", Turned(new Point3D(0, 0, 11 + 20 - 5.5), 115, 1500, 27, 40), "C24");
        var f = Assert.Single(Run(board, batten).Findings);
        Assert.Equal("overlap", f.Kind);
        Assert.Equal(5.5, f.DepthMm!.Value, 1);
        Assert.Equal(1, Math.Abs(f.DepthDirection!.Z), 3);
    }

    [Fact]
    public void Turned_plates_face_to_face_are_a_contact_even_with_rays_lying_in_the_face()
    {
        var lower = OPart("LOWER", Turned(new Point3D(0, 0, 0), 30, 400, 300, 20));
        var upper = OPart("UPPER", Turned(new Point3D(50, 0, 10 + 6), 30, 200, 150, 12));
        var f = Assert.Single(Run(lower, upper).Findings);
        Assert.Equal("contact", f.Kind);
        Assert.Equal(0, f.GapMm!.Value, 1);
        Assert.Null(f.DepthMm);
    }

    [Fact]
    public void Rays_stop_once_each_axis_is_confirmed_and_contacts_get_no_fine_grid()
    {
        var plate = OPart("PL12", Turned(new Point3D(0, 0, 0), 30, 300, 300, 12));
        var board = OPart("VOLIGE", Turned(new Point3D(0, 0, 6 + 11 - 12), 30, 2000, 200, 22), "C24"); // 12 mm in
        var overlap = Run(plate, board);
        Assert.Equal("overlap", Assert.Single(overlap.Findings).Kind);
        Assert.Equal(12, overlap.Findings[0].DepthMm!.Value, 1);
        Assert.True(overlap.Rays <= 12, "rays " + overlap.Rays);   // 2 per axis plus a few misses, not 75+

        var lower = OPart("VOLIGE", Turned(new Point3D(0, 0, 0), 30, 2000, 200, 22), "C24");
        var batten = OPart("LITEAU", Turned(new Point3D(0, 0, 11 + 20), 120, 1500, 27, 40), "C24");
        var contact = Run(lower, batten);
        var f = Assert.Single(contact.Findings);
        Assert.Equal("contact", f.Kind);
        Assert.Equal(0, contact.RefinedAxes);
        Assert.True(contact.Rays <= 75, "rays " + contact.Rays);
        if (f.Note != null) Assert.Contains("common material", f.Note);
        Assert.True(contact.Timings.RaysSeconds >= 0);
    }

    [Fact]
    public void Parallel_sloping_timbers_whose_boxes_overlap_are_cleared_by_their_oriented_boxes_without_rays()
    {
        var one = OPart("T1", Turned(new Point3D(0, 0, 0), 45, 6000, 100, 200), "C24");
        var two = OPart("T2", Turned(new Point3D(-212, 212, 0), 45, 6000, 100, 200), "C24"); // 300 mm aside
        var result = Run(one, two);
        Assert.Equal(1, result.CandidatePairs);     // the global boxes overlap…
        Assert.Equal(1, result.ClearByOrientedBoxes); // …the oriented ones do not
        Assert.Equal(0, result.Rays);
        Assert.Equal("clear", Assert.Single(result.Findings).Kind);
    }

    [Fact]
    public void SkipBetween_drops_wood_against_wood_and_keeps_wood_against_steel()
    {
        Assert.True(ClashRunner.TryParseSelectors("material:C24*; class:99", out var skip, out var error), error);
        var a = OPart("A", Turned(new Point3D(0, 0, 0), 0, 1000, 100, 100), "C24");
        var b = OPart("B", Turned(new Point3D(0, 0, 90), 0, 1000, 100, 100), "C24");
        var steel = OPart("S", Turned(new Point3D(0, 0, -90), 0, 1000, 100, 100), "S355J2");
        var result = ClashRunner.Run(new[] { a, b, steel }, null, new ClashRequest { SkipBetween = skip });
        Assert.Equal(1, result.Skipped);        // A/B, both C24
        Assert.Equal(1, result.CandidatePairs); // A/steel, after the skip
        Assert.Contains("S", new[] { Assert.Single(result.Findings).PartAGuid, result.Findings[0].PartBGuid });
    }

    [Fact]
    public void Priority_pairs_come_first()
    {
        Assert.True(ClashRunner.TryParseSelectors("mat:S355*", out var first, out _));
        var beam = OPart("BEAM", Turned(new Point3D(0, 0, 0), 0, 4000, 100, 200), "C24");
        var small = OPart("SMALL", Turned(new Point3D(-1000, 0, 100), 0, 50, 50, 20), "C24");
        var steel = OPart("STEEL", Turned(new Point3D(1000, 0, 100), 0, 300, 300, 20), "S355J2");
        var page = ClashRunner.Run(new[] { beam }, new[] { small, steel }, new ClashRequest { Priority = first, MaxPairs = 1 });
        Assert.Equal("STEEL", Assert.Single(page.Findings).PartBGuid);
        Assert.Equal(1, page.NextCursor);
    }

    [Fact]
    public void Selectors_accept_material_and_explain_an_unknown_kind()
    {
        Assert.True(ClashRunner.TryParseSelectors("material:GL24h; name:LITEAU; class:3", out var list, out _));
        Assert.Equal(new[] { "material", "name", "class" }, list.Select(s => s.Kind));
        Assert.False(ClashRunner.TryParseSelectors("profile:IPE200", out _, out var error));
        Assert.Contains("material:<material>", error);
    }

    [Fact]
    public void Oriented_boxes_separate_only_when_apart()
    {
        var a = Turned(new Point3D(0, 0, 0), 45, 6000, 100, 200);
        Assert.True(Obb.Separated(a, Turned(new Point3D(-212, 212, 0), 45, 6000, 100, 200), 1));
        Assert.False(Obb.Separated(a, Turned(new Point3D(0, 0, 150), 0, 300, 300, 200), 1));
        var frame = Obb.FromFrame(new Point3D(100, 0, 0), new Point3D(0, 2, 0), new Point3D(-1, 0, 0),
                                  Box(0, -50, -10, 1000, 50, 10))!;
        Assert.Equal(100, frame.Center.X, 6);
        Assert.Equal(500, frame.Center.Y, 6);
        Assert.Equal(500, frame.Half[0], 6);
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
