using System.Collections.Generic;
using System.Linq;
using TeklaMcp.Core.Models;
using TeklaMcp.Core.Rendering;
using TeklaMcp.Mock;
using Xunit;

namespace TeklaMcp.Tests;

/// <summary>One-call capture (fork lot 2): families, colours, clip plane, before/after comparison, mock.</summary>
public class CaptureSetupTests
{
    [Fact]
    public void Hide_families_parse_by_name_and_class()
    {
        Assert.True(CaptureSetup.TryParseFamilies("name:VOLIGE; class:12\nLIT*;classe:3", false, out var f, out var e), e);
        Assert.Equal(new[] { "name:VOLIGE", "class:12", "name:LIT*", "class:3" }, f.Select(x => x.ToString()));
        Assert.True(CaptureSetup.TryParseFamilies("  ", false, out f, out _));
        Assert.Empty(f);
    }

    [Theory]
    [InlineData("profile:IPE200", "name:<part name> or class")]
    [InlineData("name:", "empty name")]
    public void Bad_hide_families_say_what_to_write(string text, string expected)
    {
        Assert.False(CaptureSetup.TryParseFamilies(text, false, out _, out var error));
        Assert.Contains(expected, error);
    }

    [Fact]
    public void Colour_families_need_a_colour_and_accept_names_or_hex()
    {
        Assert.True(CaptureSetup.TryParseFamilies("name:ARBALETRIER=rouge; class:3=#0080ff", true, out var f, out var e), e);
        Assert.Equal("#FF0000", f[0].Color);
        Assert.Equal("#0080FF", f[1].Color);
        Assert.False(CaptureSetup.TryParseFamilies("name:ARBALETRIER", true, out _, out e));
        Assert.Contains("no colour", e);
        Assert.False(CaptureSetup.TryParseFamilies("name:X=chartreuse", true, out _, out e));
        Assert.Contains("not understood", e);
        CaptureSetup.ToRgb01("#FF8000", out var r, out var g, out var b);
        Assert.Equal(1.0, r);
        Assert.Equal(128 / 255.0, g, 6);
        Assert.Equal(0.0, b);
    }

    [Theory]
    [InlineData("name:POTEAU", "poteau", "1", true)]
    [InlineData("name:POTEAU", "POTEAU RIVE", "1", false)]
    [InlineData("name:POTEAU*", "POTEAU RIVE", "1", true)]
    [InlineData("name:*RIVE", "POTEAU RIVE", "1", true)]
    [InlineData("class:12", "X", "12", true)]
    [InlineData("class:12", "X", "121", false)]
    [InlineData("name:A.B", "AxB", "1", false)] // regex characters are literal
    public void Families_match_exactly_or_by_wildcard(string spec, string name, string cls, bool expected)
    {
        Assert.True(CaptureSetup.TryParseFamilies(spec, false, out var f, out _));
        Assert.Equal(expected, CaptureSetup.Matches(f[0], name, cls));
    }

    [Fact]
    public void Clip_plane_normal_is_normalized_and_validated()
    {
        Assert.True(CaptureSetup.TryParsePlane("1000, 0, 3500; 0 0 2", out var p, out var e), e);
        Assert.Equal(3500, p.Point.Z);
        Assert.Equal(1.0, p.Normal.Z);
        Assert.False(CaptureSetup.TryParsePlane("0,0,0,0,0,0", out _, out e));
        Assert.Contains("zero", e);
        Assert.False(CaptureSetup.TryParsePlane("0,0,0,1", out _, out e));
        Assert.Contains("6 numbers", e);
    }

    private static ViewStateSnapshot State(string display = "DISPLAY_3D", double zoom = 12.5, double x = 1000) => new ViewStateSnapshot
    {
        ViewName = "3D",
        DisplayType = display,
        ActiveView = "View 1 - 3D",
        OpenViews = new List<string> { "3D", "Plan +0" },
        Camera = new ViewCameraInfo
        {
            Location = new Point3D(x, 2000, 3000),
            Direction = new Point3D(0.5774, -0.5774, -0.5774),
            Up = new Point3D(0, 0, 1),
            ZoomFactor = zoom,
        },
    };

    [Fact]
    public void Identical_states_compare_equal_within_tolerance()
    {
        Assert.Empty(CaptureSetup.Compare(State(), State(zoom: 12.5001, x: 1000.3)));
    }

    [Fact]
    public void A_3D_view_left_in_plane_display_is_reported()
    {
        var diffs = CaptureSetup.Compare(State(), State(display: "DISPLAY_VIEW_PLANE", zoom: 40));
        Assert.Contains(diffs, d => d.Contains("display type DISPLAY_3D → DISPLAY_VIEW_PLANE"));
        Assert.Contains(diffs, d => d.StartsWith("zoom factor"));
    }

    [Fact]
    public void Leftover_clip_plane_and_active_view_change_are_reported()
    {
        var after = State();
        after.ClipPlanes = 1;
        after.ActiveView = "View 2 - Plan +0";
        var diffs = CaptureSetup.Compare(State(), after);
        Assert.Contains(diffs, d => d.StartsWith("clip planes 0 → 1"));
        Assert.Contains(diffs, d => d.StartsWith("active view"));
    }

    /// <summary>The brief's acceptance case on the mock: a box and three hidden families in one call.</summary>
    [Fact]
    public void Mock_capture_frames_a_box_and_hides_three_families_in_one_call()
    {
        var mock = new MockTeklaModelService();
        Assert.True(CaptureSetup.TryParseFamilies("name:COLUMN; name:BRACE; class:7", false, out var hide, out _));
        Assert.True(CaptureSetup.TryParseFamilies("name:ARCH=orange", true, out var color, out _));
        Assert.True(SchematicSceneTools.TryParseBox("-1000,-1000,-1000, 20000,20000,10000", out var box, out _));

        var result = mock.CaptureView(new ViewCaptureRequest { Box = box, Hide = hide, Colors = color });

        Assert.True(result.Captured, result.Message);
        Assert.Equal(4 + 4 + 4, result.HiddenObjects);
        Assert.Equal(1, result.ColoredObjects);
        Assert.Equal(new[] { 4, 4, 4, 1 }, result.Families.Select(f => f.Matched));
        Assert.Equal(new[] { "hide", "hide", "hide", "color" }, result.Families.Select(f => f.Action));
        Assert.True(result.FamilyScanObjects > 0);
        Assert.DoesNotContain(result.Warnings, w => w.Contains("matched no part"));
    }

    [Fact]
    public void Mock_capture_warns_about_a_family_that_matches_nothing()
    {
        var mock = new MockTeklaModelService();
        Assert.True(CaptureSetup.TryParseFamilies("name:POTEAU", false, out var hide, out _));
        var result = mock.CaptureView(new ViewCaptureRequest { Hide = hide });
        Assert.True(result.Captured);
        Assert.Equal(0, result.HiddenObjects);
        Assert.Contains(result.Warnings, w => w.Contains("name:POTEAU") && w.Contains("matched no part"));
    }

    [Fact]
    public void Hidden_parts_are_not_drawn_by_the_mock_stand_in()
    {
        var mock = new MockTeklaModelService();
        var plain = mock.CaptureView(new ViewCaptureRequest { Format = "png" });
        Assert.True(CaptureSetup.TryParseFamilies("name:BEAM; name:COLUMN; name:BRACE; name:ARCH; name:BASE PLATE", false, out var all, out _));
        var empty = mock.CaptureView(new ViewCaptureRequest { Format = "png", Hide = all });
        Assert.True(plain.Captured && empty.Captured);
        Assert.NotEqual(plain.Image!.Bytes, empty.Image!.Bytes);
    }
}
