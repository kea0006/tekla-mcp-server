using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using TeklaMcp.Core.Models;

namespace TeklaMcp.Core.FileExchange;

/// <summary>
/// Reads part specifications from a flat jsonl/csv file. One row = one part; every value is a
/// scalar so the existing hand-rolled reader handles it and the same file works as CSV.
///
/// Columns (case-insensitive; unknown columns are an error so a typo never passes silently):
///   kind               beam | column | plate | polybeam (required)
///   sx sy sz ex ey ez  start/end point, mm (beam, column)
///   points             "x,y,z;x,y,z,arc;..." contour (plate, polybeam); a 4th field "arc"
///                      marks a polybeam point as an arc midpoint
///   profile material name class
///   plane planeOffset rotation rotationOffset depth depthOffset
///   fittings           "ox,oy,oz,xx,xy,xz,yx,yy,yz;..." — origin, axis X, axis Y of each plane
///   uda:NAME           any user-defined attribute
/// </summary>
public static class PartFileRowParser
{
    private static readonly HashSet<string> Known = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "sx", "sy", "sz", "ex", "ey", "ez", "points", "profile", "material", "name", "class",
        "plane", "planeOffset", "rotation", "rotationOffset", "depth", "depthOffset", "fittings",
    };

    private static readonly HashSet<string> Kinds = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "beam", "column", "plate", "polybeam",
    };

    /// <summary>Column holding the part kind — doubles as the reader's key column.</summary>
    public const string KindColumn = "kind";

    /// <summary>Turn one file row into a spec. Never throws.</summary>
    public static bool TryParse(DataFileRow row, out PartSpec spec, out string error)
    {
        spec = new PartSpec();
        error = "";
        if (row.Error != null) { error = row.Error; return false; }

        var kind = (row.Guid ?? "").Trim().ToLowerInvariant();
        if (!Kinds.Contains(kind))
        {
            error = $"Unknown kind '{row.Guid}'. Use beam, column, plate or polybeam.";
            return false;
        }
        spec.Kind = kind;

        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in row.Values)
        {
            var key = (pair.Key ?? "").Trim();
            if (key.Length == 0) continue;
            if (key.StartsWith("uda:", StringComparison.OrdinalIgnoreCase))
            {
                var udaName = key.Substring(4).Trim();
                if (udaName.Length == 0) { error = "Empty UDA name in column 'uda:'."; return false; }
                if (!string.IsNullOrEmpty(pair.Value)) spec.Udas[udaName] = pair.Value;
                continue;
            }
            if (!Known.Contains(key)) { error = $"Unknown column '{key}'."; return false; }
            values[key] = pair.Value ?? "";
        }

        string Get(string k) => values.TryGetValue(k, out var v) ? v.Trim() : "";

        spec.Profile = Get("profile");
        spec.Material = Get("material");
        spec.Name = Get("name");
        spec.Class = Get("class");
        if (spec.Profile.Length == 0) { error = "Missing profile."; return false; }

        if (kind == "beam" || kind == "column")
        {
            var c = new double[6];
            var names = new[] { "sx", "sy", "sz", "ex", "ey", "ez" };
            for (var i = 0; i < 6; i++)
            {
                if (!TryNumber(Get(names[i]), out c[i])) { error = $"Missing or invalid '{names[i]}'."; return false; }
            }
            spec.Start = new Point3D(c[0], c[1], c[2]);
            spec.End = new Point3D(c[3], c[4], c[5]);
            if (Math.Abs(c[0] - c[3]) < 1e-6 && Math.Abs(c[1] - c[4]) < 1e-6 && Math.Abs(c[2] - c[5]) < 1e-6)
            {
                error = "Start and end points are the same.";
                return false;
            }
        }
        else
        {
            if (!TryParsePoints(Get("points"), kind == "polybeam", spec.Contour, spec.ArcPointIndices, out error))
                return false;
            var min = kind == "plate" ? 3 : 2;
            if (spec.Contour.Count < min) { error = $"A {kind} needs at least {min} points."; return false; }
            foreach (var i in spec.ArcPointIndices)
            {
                if (i == 0 || i == spec.Contour.Count - 1)
                {
                    error = "An arc point cannot be the first or last point of a polybeam.";
                    return false;
                }
            }
        }

        var position = new PartPosition();
        var hasPosition = false;
        if (Get("plane").Length > 0) { position.Plane = Get("plane").ToUpperInvariant(); hasPosition = true; }
        if (Get("rotation").Length > 0) { position.Rotation = Get("rotation").ToUpperInvariant(); hasPosition = true; }
        if (Get("depth").Length > 0) { position.Depth = Get("depth").ToUpperInvariant(); hasPosition = true; }
        foreach (var offset in new[] { "planeOffset", "rotationOffset", "depthOffset" })
        {
            var text = Get(offset);
            if (text.Length == 0) continue;
            if (!TryNumber(text, out var value)) { error = $"Invalid '{offset}'."; return false; }
            hasPosition = true;
            if (offset == "planeOffset") position.PlaneOffset = value;
            else if (offset == "rotationOffset") position.RotationOffset = value;
            else position.DepthOffset = value;
        }
        if (hasPosition) spec.Position = position;

        return TryParseFittings(Get("fittings"), spec.Fittings, out error);
    }

    private static bool TryParsePoints(string text, bool allowArc, List<Point3D> points, List<int> arcs, out string error)
    {
        error = "";
        if (text.Length == 0) { error = "Missing 'points'."; return false; }
        foreach (var item in text.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = item.Split(',').Select(p => p.Trim()).ToArray();
            if (parts.Length < 3 || parts.Length > 4) { error = $"Point '{item}' must be x,y,z or x,y,z,arc."; return false; }
            if (!TryNumber(parts[0], out var x) || !TryNumber(parts[1], out var y) || !TryNumber(parts[2], out var z))
            {
                error = $"Point '{item}' has an invalid coordinate.";
                return false;
            }
            if (parts.Length == 4)
            {
                if (!allowArc || !string.Equals(parts[3], "arc", StringComparison.OrdinalIgnoreCase))
                {
                    error = $"Point '{item}': the 4th field may only be 'arc', on a polybeam.";
                    return false;
                }
                arcs.Add(points.Count);
            }
            points.Add(new Point3D(x, y, z));
        }
        return true;
    }

    private static bool TryParseFittings(string text, List<FittingSpec> fittings, out string error)
    {
        error = "";
        if (text.Length == 0) return true;
        foreach (var item in text.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = item.Split(',').Select(p => p.Trim()).ToArray();
            var v = new double[9];
            if (parts.Length != 9 || parts.Where((p, i) => !TryNumber(p, out v[i])).Any())
            {
                error = $"Fitting '{item}' must be 9 numbers: origin, axis X, axis Y.";
                return false;
            }
            var ax = new Point3D(v[3], v[4], v[5]);
            var ay = new Point3D(v[6], v[7], v[8]);
            var cx = ax.Y * ay.Z - ax.Z * ay.Y;
            var cy = ax.Z * ay.X - ax.X * ay.Z;
            var cz = ax.X * ay.Y - ax.Y * ay.X;
            if (Math.Sqrt(cx * cx + cy * cy + cz * cz) < 1e-9)
            {
                error = $"Fitting '{item}': axis X and axis Y are parallel or zero.";
                return false;
            }
            fittings.Add(new FittingSpec { Origin = new Point3D(v[0], v[1], v[2]), AxisX = ax, AxisY = ay });
        }
        return true;
    }

    private static bool TryNumber(string text, out double value) =>
        double.TryParse((text ?? "").Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out value);
}

/// <summary>
/// The file half of <c>tekla_create_parts_from_file</c>: path policy, parsing, paging. The
/// model half is the backend's ordinary <c>CreateParts</c>, so preview and apply behave exactly
/// like <c>tekla_create_beams</c>. An invalid row creates nothing from the page: the whole page
/// is refused so a half-built batch never lands in the model.
/// </summary>
public static class PartFileImportRunner
{
    private const int MessageLimit = 10;

    /// <summary>Never throws — failures land in <see cref="PartFileCreateResult.Message"/>.</summary>
    public static PartFileCreateResult Run(
        FilePathPolicy policy,
        PartFileCreateRequest request,
        string backendName,
        Func<IReadOnlyList<PartSpec>, bool, WriteResult> create)
    {
        request = request ?? new PartFileCreateRequest();
        var result = new PartFileCreateResult();
        result.Write.Backend = backendName;
        result.Write.Applied = request.Apply;
        result.Write.Outcome = request.Apply ? WriteOutcome.NotWritten : WriteOutcome.Planned;
        var stopwatch = Stopwatch.StartNew();

        if (!DataFileReader.TryResolveFormat(request.Format, request.Path, out var format, out var formatError))
        {
            result.Message = formatError;
            return result;
        }
        if (!Aggregation.TryParseCursor(request.Cursor, out var skip, out var cursorError))
        {
            result.Message = cursorError;
            return result;
        }
        if (!policy.TryResolveForRead(request.Path, out var fullPath, out var pathError))
        {
            result.Message = pathError;
            return result;
        }
        result.Path = fullPath;

        var specs = new List<PartSpec>();
        try
        {
            var reader = new DataFileReader(format, PartFileRowParser.KindColumn);
            using (var file = new StreamReader(fullPath, System.Text.Encoding.UTF8, detectEncodingFromByteOrderMarks: true))
            {
                foreach (var row in reader.Read(file))
                {
                    if (row.RecordIndex < skip) continue;
                    if (request.MaxObjects is int cap && cap > 0 && result.RowsRead >= cap)
                    {
                        result.Truncated = true;
                        break;
                    }
                    result.RowsRead++;
                    if (PartFileRowParser.TryParse(row, out var spec, out var error))
                    {
                        result.ValidRows++;
                        result.FittingsRequested += spec.Fittings.Count;
                        specs.Add(spec);
                    }
                    else
                    {
                        result.InvalidRows++;
                        if (result.InvalidRows <= MessageLimit)
                            result.Message = Aggregation.Append(result.Message, $"line {row.LineNumber}: {error}");
                    }
                }
            }
        }
        catch (Exception ex)
        {
            result.Message = Aggregation.Append(result.Message, "Could not read the file: " + ErrorText.Flatten(ex));
            result.Seconds = Math.Round(stopwatch.Elapsed.TotalSeconds, 1);
            return result;
        }

        if (result.InvalidRows > 0)
        {
            result.Write.PlannedCount = specs.Count;
            result.Message = Aggregation.Append(result.Message,
                $"{result.InvalidRows} invalid row(s): nothing was created from this page. Fix the file and run again.");
            result.Seconds = Math.Round(stopwatch.Elapsed.TotalSeconds, 1);
            return result;
        }

        if (specs.Count > 0)
        {
            var write = create(specs, request.Apply);
            write.Operation = "create_from_file";
            result.Write = write;
        }

        if (result.Truncated)
        {
            result.NextCursor = (skip + result.RowsRead).ToString(CultureInfo.InvariantCulture);
            result.Message = Aggregation.Append(result.Message,
                $"Partial page: stopped after {result.RowsRead} rows (maxObjects). Repeat with " +
                "cursor=nextCursor and the SAME arguments to continue through the file.");
        }
        else if (skip > 0 && result.RowsRead == 0)
        {
            result.Message = Aggregation.Append(result.Message,
                "Cursor points at or beyond the end of the file — no rows left to process.");
        }
        if (!request.Apply)
            result.Message = Aggregation.Append(result.Message,
                "PREVIEW ONLY — nothing was created. Re-run with apply=true and the same cursor to create these parts.");

        result.Seconds = Math.Round(stopwatch.Elapsed.TotalSeconds, 1);
        return result;
    }
}
