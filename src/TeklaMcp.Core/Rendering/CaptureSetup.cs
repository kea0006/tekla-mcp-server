using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using TeklaMcp.Core.Models;

namespace TeklaMcp.Core.Rendering;

/// <summary>
/// Parsing and comparison shared by both backends of the one-call capture (fork lot 2): part
/// families to hide or colour ("name:POTEAU; class:3=red"), a clip plane ("x,y,z,nx,ny,nz"), and
/// the before/after comparison of a view's state that says whether restore really restored it.
/// </summary>
public static class CaptureSetup
{
    public const int MaxFamilies = 20;

    private static readonly Dictionary<string, string> NamedColors = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["red"] = "#FF0000", ["rouge"] = "#FF0000",
        ["green"] = "#00C000", ["vert"] = "#00C000",
        ["blue"] = "#0050FF", ["bleu"] = "#0050FF",
        ["yellow"] = "#FFE000", ["jaune"] = "#FFE000",
        ["orange"] = "#FF8000",
        ["magenta"] = "#FF00FF",
        ["cyan"] = "#00E0E0",
        ["purple"] = "#8000C0", ["violet"] = "#8000C0",
        ["brown"] = "#8B4513", ["marron"] = "#8B4513",
        ["pink"] = "#FF80C0", ["rose"] = "#FF80C0",
        ["white"] = "#FFFFFF", ["blanc"] = "#FFFFFF",
        ["black"] = "#000000", ["noir"] = "#000000",
        ["grey"] = "#808080", ["gray"] = "#808080", ["gris"] = "#808080",
    };

    /// <summary>
    /// Parses "name:POTEAU; class:12; name:LIT*" (hide) or "name:ARBALETRIER=red; class:3=#0080FF"
    /// (colour, <paramref name="withColor"/>). Separators: ';' or newline. A bare value means name.
    /// </summary>
    public static bool TryParseFamilies(string? text, bool withColor, out List<PartFamily> families, out string error)
    {
        families = new List<PartFamily>();
        error = "";
        if (string.IsNullOrWhiteSpace(text)) return true;
        foreach (var raw in text!.Split(new[] { ';', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var item = raw.Trim();
            if (item.Length == 0) continue;
            string? color = null;
            if (withColor)
            {
                var eq = item.LastIndexOf('=');
                if (eq < 0)
                {
                    error = "Colour family '" + item + "' has no colour: write it as 'name:ARBALETRIER=red' or 'class:3=#FF8000'.";
                    return false;
                }
                if (!TryParseColor(item.Substring(eq + 1), out var hex))
                {
                    error = "Colour '" + item.Substring(eq + 1).Trim() + "' is not understood: use #RRGGBB or one of " +
                            string.Join(", ", NamedColors.Keys.Where(k => k == k.ToLowerInvariant()).Take(13)) + ".";
                    return false;
                }
                color = hex;
                item = item.Substring(0, eq).Trim();
            }
            var kind = "name";
            var pattern = item;
            var colon = item.IndexOf(':');
            if (colon > 0)
            {
                kind = item.Substring(0, colon).Trim().ToLowerInvariant();
                pattern = item.Substring(colon + 1).Trim();
            }
            if (kind == "nom") kind = "name";
            if (kind == "classe") kind = "class";
            if (kind != "name" && kind != "class")
            {
                error = "Family '" + raw.Trim() + "': use name:<part name> or class:<class number>.";
                return false;
            }
            if (pattern.Length == 0)
            {
                error = "Family '" + raw.Trim() + "' has an empty " + kind + ".";
                return false;
            }
            families.Add(new PartFamily { Kind = kind, Pattern = pattern, Color = color });
        }
        if (families.Count > MaxFamilies)
        {
            error = "At most " + MaxFamilies + " families per list (got " + families.Count + ").";
            return false;
        }
        return true;
    }

    /// <summary>True when a part with this name and class belongs to the family.</summary>
    public static bool Matches(PartFamily family, string? name, string? partClass)
    {
        var value = family.Kind == "class" ? partClass : name;
        if (value == null) return false;
        var v = value.Trim();
        var p = family.Pattern.Trim();
        if (p.IndexOf('*') < 0) return string.Equals(v, p, StringComparison.OrdinalIgnoreCase);
        var regex = "^" + string.Join(".*", p.Split('*').Select(Regex.Escape)) + "$";
        return Regex.IsMatch(v, regex, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    /// <summary>"#RRGGBB", "RRGGBB" or a colour name (English or French) → "#RRGGBB".</summary>
    public static bool TryParseColor(string? text, out string hex)
    {
        hex = "";
        var t = (text ?? "").Trim();
        if (NamedColors.TryGetValue(t, out var named))
        {
            hex = named;
            return true;
        }
        if (t.StartsWith("#")) t = t.Substring(1);
        if (t.Length == 6 && int.TryParse(t, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out _))
        {
            hex = "#" + t.ToUpperInvariant();
            return true;
        }
        return false;
    }

    /// <summary>"#RRGGBB" → red, green, blue in 0..1 (Tekla's Color).</summary>
    public static void ToRgb01(string hex, out double r, out double g, out double b)
    {
        var t = hex.TrimStart('#');
        r = int.Parse(t.Substring(0, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture) / 255.0;
        g = int.Parse(t.Substring(2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture) / 255.0;
        b = int.Parse(t.Substring(4, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture) / 255.0;
    }

    /// <summary>"x,y,z,nx,ny,nz" (global mm, any of , ; space as separators) → point + unit normal.</summary>
    public static bool TryParsePlane(string? text, out ClipPlaneSpec plane, out string error)
    {
        plane = new ClipPlaneSpec();
        error = "";
        var parts = (text ?? "").Split(new[] { ',', ';', ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
        var values = new List<double>();
        foreach (var p in parts)
        {
            if (!double.TryParse(p, NumberStyles.Float, CultureInfo.InvariantCulture, out var v))
            {
                error = "Clip plane value '" + p + "' is not a number.";
                return false;
            }
            values.Add(v);
        }
        if (values.Count != 6)
        {
            error = "clipPlane needs 6 numbers 'x,y,z,nx,ny,nz': a point on the plane (global mm) and its normal; got " +
                    values.Count + ".";
            return false;
        }
        var length = Math.Sqrt(values[3] * values[3] + values[4] * values[4] + values[5] * values[5]);
        if (length < 1e-9)
        {
            error = "The clip plane normal (nx,ny,nz) is zero.";
            return false;
        }
        plane.Point = new Point3D(values[0], values[1], values[2]);
        plane.Normal = new Point3D(values[3] / length, values[4] / length, values[5] / length);
        return true;
    }

    /// <summary>
    /// What differs between the state of a view before a capture and after its restore. Empty =
    /// identical within tolerance (0.5 mm on the camera location, 1e-3 on unit vectors, 0.1 % on
    /// the zoom factor). Differences that cannot be seen go to the other overload's notes.
    /// </summary>
    public static List<string> Compare(ViewStateSnapshot before, ViewStateSnapshot after) =>
        Compare(before, after, out _);

    /// <summary>As <see cref="Compare(ViewStateSnapshot, ViewStateSnapshot)"/>, plus invisible differences as notes.</summary>
    public static List<string> Compare(ViewStateSnapshot before, ViewStateSnapshot after, out List<string> notes)
    {
        var diffs = new List<string>();
        notes = new List<string>();
        if (!string.Equals(before.DisplayType, after.DisplayType, StringComparison.Ordinal))
            diffs.Add("display type " + before.DisplayType + " → " + after.DisplayType);
        if (before.ClipPlanes != after.ClipPlanes)
            diffs.Add("clip planes " + before.ClipPlanes + " → " + after.ClipPlanes);
        if (!string.Equals(before.ActiveView, after.ActiveView, StringComparison.Ordinal))
            diffs.Add("active view '" + before.ActiveView + "' → '" + after.ActiveView + "'");
        var openBefore = string.Join("|", before.OpenViews.OrderBy(v => v, StringComparer.Ordinal));
        var openAfter = string.Join("|", after.OpenViews.OrderBy(v => v, StringComparer.Ordinal));
        if (openBefore != openAfter)
            diffs.Add("open views [" + string.Join(", ", before.OpenViews) + "] → [" + string.Join(", ", after.OpenViews) + "]");
        diffs.AddRange(CompareCamera(before.Camera, after.Camera, notes));
        return diffs;
    }

    /// <summary>
    /// Camera differences that change the picture. In an ORTHOGONAL view a move of the camera along
    /// its own line of sight changes nothing on screen (Tekla may recompute it after a zoom), so it
    /// is reported in <paramref name="notes"/> with its size, not as a difference; any move across
    /// the line of sight, and any move of a perspective camera, is a difference.
    /// </summary>
    public static List<string> CompareCamera(ViewCameraInfo? a, ViewCameraInfo? b, List<string>? notes = null)
    {
        var diffs = new List<string>();
        if ((a == null) != (b == null))
        {
            diffs.Add("camera " + (a == null ? "unreadable before" : "unreadable after"));
            return diffs;
        }
        if (a == null || b == null) return diffs;

        var dx = b.Location.X - a.Location.X;
        var dy = b.Location.Y - a.Location.Y;
        var dz = b.Location.Z - a.Location.Z;
        var moved = Math.Sqrt(dx * dx + dy * dy + dz * dz);
        if (moved > 0.5)
        {
            var dirLength = Math.Sqrt(a.Direction.X * a.Direction.X + a.Direction.Y * a.Direction.Y + a.Direction.Z * a.Direction.Z);
            var along = dirLength < 1e-9 ? 0 : (dx * a.Direction.X + dy * a.Direction.Y + dz * a.Direction.Z) / dirLength;
            var across = Math.Sqrt(Math.Max(0, moved * moved - along * along));
            if (a.Perspective || b.Perspective || across > 0.5)
                diffs.Add("camera location (moved " + Math.Round(moved) + " mm, " + Math.Round(across) +
                          " mm across the line of sight)");
            else
                notes?.Add("camera moved " + Math.Round(along) + " mm along its line of sight only: invisible in an " +
                           "orthogonal view (Tekla recomputes this distance after a zoom)");
        }
        if (Distance(a.Direction, b.Direction) > 1e-3) diffs.Add("camera direction");
        if (Distance(a.Up, b.Up) > 1e-3) diffs.Add("camera up vector");
        var scale = Math.Max(Math.Abs(a.ZoomFactor), 1e-9);
        if (Math.Abs(a.ZoomFactor - b.ZoomFactor) / scale > 1e-3) diffs.Add("zoom factor " + a.ZoomFactor + " → " + b.ZoomFactor);
        if (Math.Abs(a.FieldOfView - b.FieldOfView) > 1e-3) diffs.Add("field of view");
        if (a.Perspective != b.Perspective) diffs.Add("projection (perspective/orthogonal)");
        return diffs;
    }

    /// <summary>
    /// The orthogonal zoom (mm per pixel, as Tekla's ZoomFactor behaves live) at which
    /// <paramref name="box"/> just fits a <paramref name="widthPx"/> × <paramref name="heightPx"/>
    /// window seen along <paramref name="direction"/> with <paramref name="up"/>. Null when it
    /// cannot be computed. Tekla adds its own margin, so compare with a tolerance.
    /// </summary>
    public static double? ExpectedZoom(Box3D box, Point3D direction, Point3D up, int widthPx, int heightPx)
    {
        if (box == null || widthPx <= 0 || heightPx <= 0) return null;
        var d = Normalize(direction);
        if (d == null) return null;
        // right = d × up, then re-orthogonalized up = right × d
        var right = Normalize(Cross(d, up));
        if (right == null) return null;
        var trueUp = Cross(right, d);
        double minU = double.MaxValue, maxU = double.MinValue, minV = double.MaxValue, maxV = double.MinValue;
        foreach (var x in new[] { box.Min.X, box.Max.X })
        foreach (var y in new[] { box.Min.Y, box.Max.Y })
        foreach (var z in new[] { box.Min.Z, box.Max.Z })
        {
            var u = x * right.X + y * right.Y + z * right.Z;
            var v = x * trueUp.X + y * trueUp.Y + z * trueUp.Z;
            minU = Math.Min(minU, u); maxU = Math.Max(maxU, u);
            minV = Math.Min(minV, v); maxV = Math.Max(maxV, v);
        }
        var zoom = Math.Max((maxU - minU) / widthPx, (maxV - minV) / heightPx);
        return zoom > 0 ? zoom : (double?)null;
    }

    /// <summary>
    /// A warning when the zoom Tekla ended at is far (more than 1.6× either way) from the zoom that
    /// frames the box; null when it is close or cannot be judged.
    /// </summary>
    public static string? ZoomMismatch(double? expected, double? obtained)
    {
        if (expected == null || obtained == null || expected <= 0 || obtained <= 0) return null;
        var ratio = obtained.Value / expected.Value;
        if (ratio <= 1.6 && ratio >= 1 / 1.6) return null;
        return "The zoom Tekla ended at (" + Math.Round(obtained.Value, 1) + ") differs from the zoom that frames the box (about " +
               Math.Round(expected.Value, 1) + "): the picture is " + (ratio > 1 ? "zoomed out" : "zoomed in") +
               " " + Math.Round(ratio > 1 ? ratio : 1 / ratio, 1) + "× compared with the box. Known on temporary views (kea.7).";
    }

    private static Point3D? Normalize(Point3D v)
    {
        var l = Math.Sqrt(v.X * v.X + v.Y * v.Y + v.Z * v.Z);
        return l < 1e-9 ? null : new Point3D(v.X / l, v.Y / l, v.Z / l);
    }

    private static Point3D Cross(Point3D a, Point3D b) =>
        new Point3D(a.Y * b.Z - a.Z * b.Y, a.Z * b.X - a.X * b.Z, a.X * b.Y - a.Y * b.X);

    /// <summary>
    /// Every camera difference, including a move along the line of sight that
    /// <see cref="CompareCamera"/> keeps as a note: what a restore keeps retrying for.
    /// </summary>
    public static List<string> StrictCameraDifferences(ViewCameraInfo? a, ViewCameraInfo? b)
    {
        var notes = new List<string>();
        var diffs = CompareCamera(a, b, notes);
        if (notes.Count > 0) diffs.Add("camera location (along the line of sight)");
        return diffs;
    }

    /// <summary>
    /// Applies camera changes until a check passes: each attempt runs, then <paramref name="pause"/>
    /// (Tekla applies view changes asynchronously), then <paramref name="read"/>. Used to put the
    /// user's camera back exactly (check = no difference to the saved camera) and to make sure a
    /// zoom took effect in a view Tekla is still opening. Never throws: a failing attempt counts.
    /// </summary>
    public static CameraRetryOutcome Retry(
        IList<Func<bool>> attempts, Func<ViewCameraInfo?> read, Func<ViewCameraInfo?, List<string>> remaining, Action pause)
    {
        var outcome = new CameraRetryOutcome();
        foreach (var attempt in attempts)
        {
            outcome.Attempts++;
            try { attempt(); }
            catch (Exception ex) { outcome.Errors.Add(ex.Message); }
            pause();
            ViewCameraInfo? now = null;
            try { now = read(); }
            catch (Exception ex) { outcome.Errors.Add(ex.Message); }
            outcome.Remaining = remaining(now);
            outcome.Last = now;
            if (outcome.Remaining.Count == 0)
            {
                outcome.Reached = true;
                break;
            }
        }
        return outcome;
    }

    private static double Distance(Point3D p, Point3D q)
    {
        var dx = p.X - q.X;
        var dy = p.Y - q.Y;
        var dz = p.Z - q.Z;
        return Math.Sqrt(dx * dx + dy * dy + dz * dz);
    }
}

/// <summary>What <see cref="CaptureSetup.Retry"/> achieved.</summary>
public sealed class CameraRetryOutcome
{
    public int Attempts { get; set; }
    public bool Reached { get; set; }
    public List<string> Remaining { get; set; } = new List<string>();
    public List<string> Errors { get; set; } = new List<string>();
    public ViewCameraInfo? Last { get; set; }
}
