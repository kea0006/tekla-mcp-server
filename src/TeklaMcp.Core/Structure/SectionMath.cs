using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using TeklaMcp.Core.FileExchange;
using TeklaMcp.Core.Models;
using TeklaMcp.Core.Rendering;

namespace TeklaMcp.Core.Structure;

/// <summary>
/// The plane of a section: origin, unit normal, and its 2D axes. z is global Z projected on the
/// plane (global Y for a horizontal plane), u = normal × z, so a vertical plane reads like an
/// elevation seen from the side opposite to the normal: u to the right, z up.
/// </summary>
public sealed class PlaneFrame
{
    public Point3D Origin { get; private set; } = new Point3D();
    public Point3D Normal { get; private set; } = new Point3D();
    public Point3D U { get; private set; } = new Point3D();
    public Point3D Z { get; private set; } = new Point3D();

    public static bool TryCreate(Point3D point, Point3D normal, out PlaneFrame frame, out string error)
    {
        frame = new PlaneFrame();
        error = "";
        var n = Vec.Unit(normal);
        if (n == null)
        {
            error = "The plane normal is zero.";
            return false;
        }
        var up = new Point3D(0, 0, 1);
        var z = Vec.Unit(Vec.Sub(up, Vec.Scale(n, Vec.Dot(n, up))));
        if (z == null)
        {
            var y = new Point3D(0, 1, 0);
            z = Vec.Unit(Vec.Sub(y, Vec.Scale(n, Vec.Dot(n, y))))!;
        }
        frame = new PlaneFrame
        {
            Origin = Vec.Copy(point),
            Normal = n,
            Z = z,
            U = Vec.Unit(Vec.Cross(n, z))!,
        };
        return true;
    }

    public double[] ToPlane(Point3D p)
    {
        var d = Vec.Sub(p, Origin);
        return new[] { Math.Round(Vec.Dot(d, U), 1), Math.Round(Vec.Dot(d, Z), 1) };
    }

    public double SignedDistance(Point3D p) => Vec.Dot(Vec.Sub(p, Origin), Normal);

    /// <summary>Three points spanning the plane, as Tekla's Solid.IntersectAllFaces wants them.</summary>
    public Point3D[] ThreePoints() => new[]
    {
        Vec.Copy(Origin),
        Vec.Add(Origin, Vec.Scale(U, 1000)),
        Vec.Add(Origin, Vec.Scale(Z, 1000)),
    };

    public override string ToString() =>
        "point (" + Fmt(Origin) + "), normal (" + Fmt(Normal) + ")";

    private static string Fmt(Point3D p) =>
        string.Join(", ", new[] { p.X, p.Y, p.Z }.Select(v => Math.Round(v, 4).ToString(CultureInfo.InvariantCulture)));
}

/// <summary>Section helpers shared by both backends: the mock's box section, the summary, the file and the picture.</summary>
public static class SectionMath
{
    /// <summary>The polygon where <paramref name="frame"/> cuts <paramref name="box"/>, in plane coordinates; null if it misses.</summary>
    public static SectionLoop? CutBox(PlaneFrame frame, Box3D box)
    {
        var corners = new List<Point3D>();
        foreach (var x in new[] { box.Min.X, box.Max.X })
        foreach (var y in new[] { box.Min.Y, box.Max.Y })
        foreach (var z in new[] { box.Min.Z, box.Max.Z })
            corners.Add(new Point3D(x, y, z));
        var hits = new List<Point3D>();
        for (var i = 0; i < 8; i++)
        for (var j = i + 1; j < 8; j++)
        {
            var a = corners[i];
            var b = corners[j];
            var differing = (a.X != b.X ? 1 : 0) + (a.Y != b.Y ? 1 : 0) + (a.Z != b.Z ? 1 : 0);
            if (differing != 1) continue; // only the 12 edges
            var da = frame.SignedDistance(a);
            var db = frame.SignedDistance(b);
            if (Math.Abs(da) < 1e-9) hits.Add(a);
            if ((da < 0 && db > 0) || (da > 0 && db < 0))
                hits.Add(Vec.Add(a, Vec.Scale(Vec.Sub(b, a), da / (da - db))));
        }
        var points = hits.Select(frame.ToPlane)
            .GroupBy(p => p[0] + "|" + p[1]).Select(g => g.First()).ToList();
        if (points.Count < 3) return null;
        var cu = points.Average(p => p[0]);
        var cz = points.Average(p => p[1]);
        return new SectionLoop
        {
            Outer = true,
            Points = points.OrderBy(p => Math.Atan2(p[1] - cz, p[0] - cu)).ToList(),
        };
    }

    public static void Bounds(SectionPiece piece)
    {
        var all = piece.Loops.SelectMany(l => l.Points).ToList();
        if (all.Count == 0) return;
        piece.UMin = all.Min(p => p[0]);
        piece.UMax = all.Max(p => p[0]);
        piece.ZMin = all.Min(p => p[1]);
        piece.ZMax = all.Max(p => p[1]);
    }

    /// <summary>
    /// Builds the answer: counts, a capped summary, and the contours — in the file when
    /// <paramref name="path"/> is given (through <paramref name="policy"/>), else in the answer
    /// up to <paramref name="maxAnswerPoints"/>.
    /// </summary>
    public static SectionResult Finish(
        SectionScan scan, PlaneFrame frame, FilePathPolicy? policy, string? path, string? format,
        bool image, int maxAnswerPoints = 4000)
    {
        var result = new SectionResult
        {
            Plane = frame.ToString(),
            UAxis = Vec.Round(frame.U, 4),
            ZAxis = Vec.Round(frame.Z, 4),
            ScannedParts = scan.ScannedParts,
            CutParts = scan.Pieces.Count,
            Loops = scan.Pieces.Sum(p => p.Loops.Count),
            Points = scan.Pieces.Sum(p => p.Loops.Sum(l => l.Points.Count)),
            Truncated = scan.Truncated,
            Source = scan.Source,
            Backend = scan.Backend,
            Warnings = new List<string>(scan.Warnings),
        };
        foreach (var piece in scan.Pieces) Bounds(piece);
        foreach (var piece in scan.Pieces.Take(200))
            result.Summary.Add(new SectionSummaryRow
            {
                Guid = piece.Guid, Name = piece.Name, Profile = piece.Profile, Loops = piece.Loops.Count,
                UMin = piece.UMin, UMax = piece.UMax, ZMin = piece.ZMin, ZMax = piece.ZMax,
            });
        result.SummaryTruncated = scan.Pieces.Count > 200;

        if (!string.IsNullOrWhiteSpace(path))
        {
            var fmt = (format ?? Path.GetExtension(path!).TrimStart('.')).Trim().ToLowerInvariant();
            if (fmt != "json" && fmt != "dxf")
                throw new ArgumentException("format must be 'json' or 'dxf' (got '" + fmt + "').");
            if (!path!.EndsWith("." + fmt, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("The file extension must match the format: use a ." + fmt + " path.");
            var policyToUse = policy ?? FilePathPolicy.FromEnvironment();
            if (!policyToUse.TryResolveForWrite(path, out var full, out var error))
                throw new ArgumentException(error);
            File.WriteAllText(full, fmt == "dxf" ? ToDxf(scan, frame) : ToJson(scan, frame), new UTF8Encoding(false));
            result.Path = full;
            result.Format = fmt;
        }
        else
        {
            result.Pieces = new List<SectionPiece>();
            var left = maxAnswerPoints;
            foreach (var piece in scan.Pieces)
            {
                var count = piece.Loops.Sum(l => l.Points.Count);
                if (count > left)
                {
                    result.PiecesTruncated = true;
                    break;
                }
                result.Pieces.Add(piece);
                left -= count;
            }
            if (result.PiecesTruncated)
                result.Warnings.Add("The contours do not all fit in the answer (" + result.Points + " points): " +
                                    "pass a .json or .dxf path to get them all in a file.");
        }

        if (image) result.Image = Render(scan, frame);
        return result;
    }

    public static string ToJson(SectionScan scan, PlaneFrame frame)
    {
        var sb = new StringBuilder();
        sb.Append("{\"plane\":{\"origin\":").Append(P(frame.Origin))
          .Append(",\"normal\":").Append(P(frame.Normal))
          .Append(",\"u\":").Append(P(frame.U))
          .Append(",\"z\":").Append(P(frame.Z))
          .Append("},\"units\":\"mm\",\"source\":").Append(S(scan.Source))
          .Append(",\"pieces\":[");
        var first = true;
        foreach (var piece in scan.Pieces)
        {
            if (!first) sb.Append(',');
            first = false;
            sb.Append("{\"guid\":").Append(S(piece.Guid))
              .Append(",\"name\":").Append(S(piece.Name))
              .Append(",\"profile\":").Append(S(piece.Profile))
              .Append(",\"class\":").Append(S(piece.Class))
              .Append(",\"loops\":[");
            for (var i = 0; i < piece.Loops.Count; i++)
            {
                if (i > 0) sb.Append(',');
                var loop = piece.Loops[i];
                sb.Append("{\"outer\":").Append(loop.Outer ? "true" : "false").Append(",\"points\":[");
                for (var k = 0; k < loop.Points.Count; k++)
                {
                    if (k > 0) sb.Append(',');
                    sb.Append('[').Append(N(loop.Points[k][0])).Append(',').Append(N(loop.Points[k][1])).Append(']');
                }
                sb.Append("]}");
            }
            sb.Append("]}");
        }
        sb.Append("]}");
        return sb.ToString();
    }

    /// <summary>An ASCII DXF (R12): one closed POLYLINE per loop, X = u, Y = z, layer = part name.</summary>
    public static string ToDxf(SectionScan scan, PlaneFrame frame)
    {
        var sb = new StringBuilder();
        void G(int code, string value) => sb.Append(code).Append("\r\n").Append(value).Append("\r\n");
        G(0, "SECTION"); G(2, "HEADER"); G(9, "$INSUNITS"); G(70, "4"); G(0, "ENDSEC");
        G(0, "SECTION"); G(2, "ENTITIES");
        foreach (var piece in scan.Pieces)
        {
            var layer = Layer(piece.Name);
            foreach (var loop in piece.Loops)
            {
                G(0, "POLYLINE"); G(8, layer); G(66, "1"); G(70, "1");
                foreach (var p in loop.Points)
                {
                    G(0, "VERTEX"); G(8, layer); G(10, N(p[0])); G(20, N(p[1])); G(30, "0");
                }
                G(0, "SEQEND"); G(8, layer);
            }
        }
        G(0, "ENDSEC"); G(0, "EOF");
        return sb.ToString();
    }

    public static RenderedImage? Render(SectionScan scan, PlaneFrame frame, int width = 1400, int height = 900)
    {
        var all = scan.Pieces.SelectMany(p => p.Loops).SelectMany(l => l.Points).ToList();
        if (all.Count == 0) return null;
        double uMin = all.Min(p => p[0]), uMax = all.Max(p => p[0]);
        double zMin = all.Min(p => p[1]), zMax = all.Max(p => p[1]);
        var spanU = Math.Max(uMax - uMin, 1);
        var spanZ = Math.Max(zMax - zMin, 1);
        const double margin = 30;
        var scale = Math.Min((width - 2 * margin) / spanU, (height - 2 * margin - 20) / spanZ);
        var canvas = new RasterCanvas(width, height, Rgb.FromHex(0xFFFFFF));
        (double X, double Y) Px(double[] p) =>
            (margin + (p[0] - uMin) * scale, height - margin - (p[1] - zMin) * scale);
        var palette = new[] { 0x1F77B4, 0xD62728, 0x2CA02C, 0xFF7F0E, 0x9467BD, 0x8C564B, 0xE377C2, 0x17BECF };
        var colours = new Dictionary<string, Rgb>(StringComparer.OrdinalIgnoreCase);
        foreach (var piece in scan.Pieces)
        {
            if (!colours.TryGetValue(piece.Name, out var colour))
            {
                colour = Rgb.FromHex(palette[colours.Count % palette.Length]);
                colours[piece.Name] = colour;
            }
            foreach (var loop in piece.Loops)
            {
                var pts = loop.Points.Select(Px).ToList();
                if (loop.Outer) canvas.FillPolygon(pts, colour, 0.35);
                for (var i = 0; i < pts.Count; i++)
                {
                    var a = pts[i];
                    var b = pts[(i + 1) % pts.Count];
                    canvas.DrawLine(a.X, a.Y, b.X, b.Y, colour, 1.5);
                }
            }
        }
        var legend = string.Join("  ", colours.Keys.Take(8));
        canvas.DrawText(8, 6, ("SECTION " + legend).ToUpperInvariant(), Rgb.FromHex(0x000000), 1);
        return new RenderedImage { Bytes = PngEncoder.Encode(canvas), MimeType = "image/png", Width = width, Height = height };
    }

    private static string Layer(string name)
    {
        var clean = new string((name ?? "").Select(c => char.IsLetterOrDigit(c) || c == '_' || c == '-' ? c : '_').ToArray());
        return string.IsNullOrEmpty(clean) ? "PART" : clean.ToUpperInvariant();
    }

    private static string N(double v) => Math.Round(v, 1).ToString("0.###", CultureInfo.InvariantCulture);

    private static string P(Point3D p) => "[" + Math.Round(p.X, 4).ToString(CultureInfo.InvariantCulture) + "," +
                                          Math.Round(p.Y, 4).ToString(CultureInfo.InvariantCulture) + "," +
                                          Math.Round(p.Z, 4).ToString(CultureInfo.InvariantCulture) + "]";

    private static string S(string? s)
    {
        var sb = new StringBuilder("\"");
        foreach (var c in s ?? "")
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4"));
                    else sb.Append(c);
                    break;
            }
        }
        return sb.Append('"').ToString();
    }
}
