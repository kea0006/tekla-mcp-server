using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using TeklaMcp.Core.Models;

namespace TeklaMcp.Core.FileExchange;

/// <summary>A parsed row of a connection file: the spec plus the part references still to resolve.</summary>
public sealed class ConnectionFileRowSpec
{
    public ConnectionSpec Spec { get; set; } = new ConnectionSpec();
    public string PrimaryRef { get; set; } = "";
    public List<string> SecondaryRefs { get; set; } = new List<string>();

    /// <summary>Row-level replace; null = the request's.</summary>
    public bool? Replace { get; set; }
}

/// <summary>
/// Reads one row of <c>tekla_create_connections_from_file</c>. Columns (case-insensitive; an
/// unknown column is an error so a typo never passes silently):
///   component        number (144 = end plate) or the name of a custom component (required)
///   name             optional component name next to a number
///   primary          GUID or "NAME@x,y,z" (the part of that name nearest to the point)
///   secondaries      one or more, separated by ';' — GUIDs or "NAME@x,y,z"
///   upVector         "x,y,z"
///   autoDirection    Tekla AutoDirectionType name (NA, BASIC, …)
///   attributesFile   saved attributes of the component, loaded first
///   replace          true/false — overrides the call's replace for this row
///   attr:NAME        attribute: a number is set as a double, text as a string
///   attrInt:NAME     attribute set as an integer (option lists, counts)
///   attrString:NAME  attribute set as text even when it looks like a number
/// </summary>
public static class ConnectionFileRowParser
{
    public const string ComponentColumn = "component";

    private static readonly HashSet<string> Known = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "name", "primary", "secondaries", "upVector", "autoDirection", "attributesFile", "replace",
    };

    public static bool TryParse(DataFileRow row, out ConnectionFileRowSpec parsed, out string error)
    {
        parsed = new ConnectionFileRowSpec();
        error = "";
        if (row.Error != null) { error = row.Error; return false; }

        var component = (row.Guid ?? "").Trim();
        if (component.Length == 0) { error = "Missing 'component' (a number such as 144, or a component name)."; return false; }

        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in row.Values)
        {
            var key = (pair.Key ?? "").Trim();
            if (key.Length == 0) continue;
            var value = (pair.Value ?? "").Trim();
            var colon = key.IndexOf(':');
            if (colon > 0)
            {
                var prefix = key.Substring(0, colon);
                var attrName = key.Substring(colon + 1).Trim();
                string type;
                if (prefix.Equals("attr", StringComparison.OrdinalIgnoreCase)) type = TryNumber(value, out _) ? "double" : "string";
                else if (prefix.Equals("attrInt", StringComparison.OrdinalIgnoreCase)) type = "int";
                else if (prefix.Equals("attrString", StringComparison.OrdinalIgnoreCase)) type = "string";
                else { error = $"Unknown column '{key}' (attributes are attr:NAME, attrInt:NAME, attrString:NAME)."; return false; }
                if (attrName.Length == 0) { error = $"Empty attribute name in column '{key}'."; return false; }
                if (value.Length == 0) continue;
                if (type == "int" && !int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
                {
                    error = $"'{key}' = '{value}' is not an integer.";
                    return false;
                }
                parsed.Spec.Attributes.Add(new ComponentAttribute { Name = attrName, Type = type, Value = value });
                continue;
            }
            if (!Known.Contains(key)) { error = $"Unknown column '{key}'."; return false; }
            values[key] = value;
        }
        string Get(string k) => values.TryGetValue(k, out var v) ? v : "";

        if (int.TryParse(component, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number))
        {
            if (number <= 0 && number != -1) { error = $"Component number {number} is not valid."; return false; }
            parsed.Spec.Number = number;
            parsed.Spec.Name = Get("name");
        }
        else
        {
            parsed.Spec.Number = -1;
            parsed.Spec.Name = component;
        }

        parsed.PrimaryRef = Get("primary");
        if (parsed.PrimaryRef.Length == 0) { error = "Missing 'primary' (GUID or NAME@x,y,z)."; return false; }
        parsed.SecondaryRefs = Get("secondaries")
            .Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(s => s.Trim()).Where(s => s.Length > 0).ToList();
        if (parsed.SecondaryRefs.Count == 0)
        {
            error = "Missing 'secondaries' (GUIDs or NAME@x,y,z, separated by ';').";
            return false;
        }

        var up = Get("upVector");
        if (up.Length > 0)
        {
            var c = up.Split(',').Select(x => x.Trim()).ToArray();
            if (c.Length != 3 || !TryNumber(c[0], out var x) || !TryNumber(c[1], out var y) || !TryNumber(c[2], out var z))
            {
                error = $"upVector '{up}' must be x,y,z.";
                return false;
            }
            parsed.Spec.UpVector = new Point3D(x, y, z);
        }
        if (Get("autoDirection").Length > 0) parsed.Spec.AutoDirection = Get("autoDirection");
        parsed.Spec.AttributesFile = Get("attributesFile");

        var replace = Get("replace");
        if (replace.Length > 0)
        {
            if (replace.Equals("true", StringComparison.OrdinalIgnoreCase) || replace == "1") parsed.Replace = true;
            else if (replace.Equals("false", StringComparison.OrdinalIgnoreCase) || replace == "0") parsed.Replace = false;
            else { error = $"replace '{replace}' must be true or false."; return false; }
        }
        return true;
    }

    internal static bool TryNumber(string text, out double value) =>
        double.TryParse((text ?? "").Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out value);
}

/// <summary>
/// Turns "NAME@x,y,z" into the GUID of the part of that exact name (case-insensitive) nearest
/// to the point — distance to its reference line, else to its bounding box. A GUID passes
/// through. Too far or two parts at the same distance is an error, never a guess. Parts are
/// read once per name.
/// </summary>
public sealed class PartReferenceResolver
{
    private readonly Func<string, IReadOnlyList<ModelObjectInfo>> _findByName;
    private readonly double _tolerance;
    private readonly Dictionary<string, List<ModelObjectInfo>> _cache =
        new Dictionary<string, List<ModelObjectInfo>>(StringComparer.OrdinalIgnoreCase);

    public PartReferenceResolver(Func<string, IReadOnlyList<ModelObjectInfo>> findByName, double toleranceMm)
    {
        _findByName = findByName;
        _tolerance = toleranceMm > 0 ? toleranceMm : 500;
    }

    public static bool IsReference(string text) => (text ?? "").IndexOf('@') > 0;

    public bool TryResolve(string text, out string guid, out string note, out string error)
    {
        guid = note = error = "";
        text = (text ?? "").Trim();
        if (Guid.TryParse(text, out _)) { guid = text; return true; }

        var at = text.LastIndexOf('@');
        if (at <= 0) { error = $"'{text}' is neither a GUID nor a NAME@x,y,z reference."; return false; }
        var name = text.Substring(0, at).Trim();
        var c = text.Substring(at + 1).Split(',').Select(x => x.Trim()).ToArray();
        if (c.Length != 3 || !ConnectionFileRowParser.TryNumber(c[0], out var x) ||
            !ConnectionFileRowParser.TryNumber(c[1], out var y) || !ConnectionFileRowParser.TryNumber(c[2], out var z))
        {
            error = $"'{text}': the point after @ must be x,y,z in mm.";
            return false;
        }

        if (!_cache.TryGetValue(name, out var parts))
        {
            parts = _findByName(name)
                .Where(o => string.Equals((o.Name ?? "").Trim(), name, StringComparison.OrdinalIgnoreCase))
                .ToList();
            _cache[name] = parts;
        }
        if (parts.Count == 0) { error = $"No part named '{name}' in the model."; return false; }

        var ranked = parts
            .Select(o => (Part: o, Dist: Distance(o, x, y, z)))
            .Where(r => r.Dist.HasValue)
            .OrderBy(r => r.Dist!.Value)
            .ToList();
        if (ranked.Count == 0) { error = $"Parts named '{name}' have no position to compare."; return false; }

        var best = ranked[0];
        var where = $"({F(x)}, {F(y)}, {F(z)})";
        if (best.Dist!.Value > _tolerance)
        {
            error = $"No part named '{name}' within {F(_tolerance)} mm of {where} (nearest at {F(best.Dist.Value)} mm).";
            return false;
        }
        if (ranked.Count > 1 && ranked[1].Dist!.Value - best.Dist.Value < 1.0)
        {
            error = $"'{text}' is ambiguous: {best.Part.Guid} and {ranked[1].Part.Guid} are both {F(best.Dist.Value)} mm away. " +
                    "Move the point closer to the intended part or use its GUID.";
            return false;
        }
        guid = best.Part.Guid;
        note = $"{text} → {guid} ({F(best.Dist.Value)} mm)";
        return true;
    }

    private static string F(double v) => v.ToString("0.#", CultureInfo.InvariantCulture);

    private static double? Distance(ModelObjectInfo o, double x, double y, double z)
    {
        if (o.StartX.HasValue && o.StartY.HasValue && o.StartZ.HasValue && o.EndX.HasValue && o.EndY.HasValue && o.EndZ.HasValue)
        {
            double ax = o.StartX.Value, ay = o.StartY.Value, az = o.StartZ.Value;
            double ex = o.EndX.Value - ax, ey = o.EndY.Value - ay, ez = o.EndZ.Value - az;
            var len2 = ex * ex + ey * ey + ez * ez;
            var t = len2 < 1e-12 ? 0 : Math.Max(0, Math.Min(1, ((x - ax) * ex + (y - ay) * ey + (z - az) * ez) / len2));
            double dx = ax + t * ex - x, dy = ay + t * ey - y, dz = az + t * ez - z;
            return Math.Sqrt(dx * dx + dy * dy + dz * dz);
        }
        if (o.MinX.HasValue && o.MaxX.HasValue && o.MinY.HasValue && o.MaxY.HasValue && o.MinZ.HasValue && o.MaxZ.HasValue)
        {
            var dx = Math.Max(0, Math.Max(o.MinX.Value - x, x - o.MaxX.Value));
            var dy = Math.Max(0, Math.Max(o.MinY.Value - y, y - o.MaxY.Value));
            var dz = Math.Max(0, Math.Max(o.MinZ.Value - z, z - o.MaxZ.Value));
            return Math.Sqrt(dx * dx + dy * dy + dz * dz);
        }
        if (o.CenterX.HasValue && o.CenterY.HasValue && o.CenterZ.HasValue)
        {
            double dx = o.CenterX.Value - x, dy = o.CenterY.Value - y, dz = o.CenterZ.Value - z;
            return Math.Sqrt(dx * dx + dy * dy + dz * dz);
        }
        return null;
    }
}

/// <summary>Tekla's connection status → the colour of the connection symbol in the model.</summary>
public static class ConnectionStatusColors
{
    public static string Color(string? status)
    {
        var s = (status ?? "").Trim().ToUpperInvariant();
        if (s.StartsWith("STATUS_", StringComparison.Ordinal)) s = s.Substring(7);
        return s switch
        {
            "OK" => "green",
            "WARNING" => "yellow",
            "ERROR" => "red",
            _ => "unknown",
        };
    }
}

/// <summary>
/// The file half of <c>tekla_create_connections_from_file</c>: path policy, parsing, reference
/// resolution, paging, then one backend <c>CreateConnections</c> call per row so every row gets
/// its own outcome and status colour. A page with an invalid row (parse or reference) inserts
/// nothing. Stops at the first row whose outcome is unknown (connection lost mid-write).
/// </summary>
public static class ConnectionFileImportRunner
{
    private const int MessageLimit = 10;
    private const int RowLimit = 200;

    public static ConnectionFileCreateResult Run(
        FilePathPolicy policy,
        ConnectionFileCreateRequest request,
        string backendName,
        Func<string, IReadOnlyList<ModelObjectInfo>> findPartsByName,
        Func<IReadOnlyList<ConnectionSpec>, bool, WriteResult> create)
    {
        request ??= new ConnectionFileCreateRequest();
        var result = new ConnectionFileCreateResult();
        var write = result.Write;
        write.Backend = backendName;
        write.Applied = request.Apply;
        write.Outcome = request.Apply ? WriteOutcome.NotWritten : WriteOutcome.Planned;
        var watch = Stopwatch.StartNew();

        ConnectionFileCreateResult Done()
        {
            result.Seconds = Math.Round(watch.Elapsed.TotalSeconds, 1);
            return result;
        }

        if (!DataFileReader.TryResolveFormat(request.Format, request.Path, out var format, out var formatError))
        { result.Message = formatError; return Done(); }
        if (!Aggregation.TryParseCursor(request.Cursor, out var skip, out var cursorError))
        { result.Message = cursorError; return Done(); }
        if (!policy.TryResolveForRead(request.Path, out var fullPath, out var pathError))
        { result.Message = pathError; return Done(); }
        result.Path = fullPath;

        var resolver = new PartReferenceResolver(findPartsByName, request.ReferenceToleranceMm);
        var rows = new List<(ConnectionFileRowSpec Parsed, ConnectionFileRowResult Row)>();
        try
        {
            var reader = new DataFileReader(format, ConnectionFileRowParser.ComponentColumn);
            using var file = new StreamReader(fullPath, System.Text.Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            foreach (var row in reader.Read(file))
            {
                if (row.RecordIndex < skip) continue;
                if (request.MaxObjects is int cap && cap > 0 && result.RowsRead >= cap)
                {
                    result.Truncated = true;
                    break;
                }
                result.RowsRead++;
                var line = new ConnectionFileRowResult { Line = row.LineNumber, Component = (row.Guid ?? "").Trim() };
                if (ConnectionFileRowParser.TryParse(row, out var parsed, out var error) &&
                    Resolve(resolver, parsed, line, out error))
                {
                    result.ValidRows++;
                    rows.Add((parsed, line));
                }
                else
                {
                    result.InvalidRows++;
                    line.Outcome = "invalid";
                    line.Error = error;
                    rows.Add((parsed, line));
                    if (result.InvalidRows <= MessageLimit)
                        result.Message = Aggregation.Append(result.Message, $"line {row.LineNumber}: {error}");
                }
            }
        }
        catch (Exception ex)
        {
            result.Message = Aggregation.Append(result.Message, "Stopped while reading the file or resolving its parts: " + ErrorText.Flatten(ex));
            return Done();
        }

        if (result.InvalidRows > 0)
        {
            Publish(result, rows.Select(r => r.Row));
            result.Message = Aggregation.Append(result.Message,
                $"{result.InvalidRows} invalid row(s): nothing was inserted from this page. Fix the file and run again.");
            return Done();
        }

        var outcomes = new List<string>();
        var stopped = false;
        foreach (var (parsed, line) in rows)
        {
            if (stopped) { line.Outcome = "not_attempted"; continue; }
            var spec = parsed.Spec;
            spec.ReplaceExisting = parsed.Replace ?? request.Replace;
            spec.ReplaceSameComponentOnly = true;

            WriteResult w;
            try { w = create(new[] { spec }, request.Apply); }
            catch (Exception ex)
            {
                w = new WriteResult { Applied = request.Apply, Outcome = request.Apply ? WriteOutcome.Unknown : WriteOutcome.NotWritten };
                w.Errors.Add(ErrorText.Flatten(ex));
            }
            if (string.IsNullOrEmpty(w.Outcome))
                w.Outcome = WriteOutcome.FromCounts(request.Apply, w.CreatedCount + w.DeletedCount, w.Errors.Count);

            write.PlannedCount += w.PlannedCount;
            write.CreatedCount += w.CreatedCount;
            write.DeletedCount += w.DeletedCount;
            write.CreatedGuids.AddRange(w.CreatedGuids);
            write.CreatedIds.AddRange(w.CreatedIds);
            foreach (var e in w.Errors) write.Errors.Add($"line {line.Line}: {e}");
            if (!string.IsNullOrEmpty(w.Message) && w.Errors.Count == 0 && !w.Message!.StartsWith("Replace mode", StringComparison.Ordinal))
                result.Message = Aggregation.Append(result.Message, $"line {line.Line}: {w.Message}");

            line.Replaced = request.Apply ? (w.DeletedCount > 0 ? w.DeletedCount : (int?)null) : w.PlannedReplaceCount;
            var component = w.ComponentPreview.LastOrDefault();
            if (!request.Apply)
            {
                line.Outcome = w.Errors.Count == 0 ? "planned" : "failed";
            }
            else if (w.CreatedCount > 0)
            {
                line.Outcome = "created";
                line.ComponentId = w.CreatedIds.LastOrDefault();
                line.ComponentGuid = w.CreatedGuids.LastOrDefault();
                line.Status = component?.Status;
                line.Color = ConnectionStatusColors.Color(component?.Status);
                switch (line.Color)
                {
                    case "green": result.Green++; break;
                    case "yellow": result.Yellow++; break;
                    case "red": result.Red++; break;
                    default: result.StatusUnknown++; break;
                }
            }
            else line.Outcome = "failed";
            if (line.Outcome == "failed")
            {
                result.Failed++;
                line.Error = string.Join(" ", w.Errors.Concat(new[] { w.Message ?? "" }).Where(x => x.Length > 0));
            }

            outcomes.Add(w.Outcome);
            if (request.Apply && w.Outcome == WriteOutcome.Unknown)
            {
                stopped = true;
                result.Message = Aggregation.Append(result.Message,
                    $"line {line.Line}: the outcome is UNKNOWN (Tekla connection lost during the write) — stopped here. " +
                    "Read the model back (tekla_find_connections) before running again.");
            }
        }

        if (request.Apply)
        {
            if (outcomes.Contains(WriteOutcome.Unknown)) write.Outcome = WriteOutcome.Unknown;
            else if (outcomes.Count > 0 && outcomes.All(o => o == WriteOutcome.Committed)) write.Outcome = WriteOutcome.Committed;
            else if (outcomes.Any(o => o == WriteOutcome.Committed || o == WriteOutcome.Partial)) write.Outcome = WriteOutcome.Partial;
            else write.Outcome = WriteOutcome.NotWritten;
        }
        Publish(result, rows.Select(r => r.Row));

        if (result.Truncated)
        {
            result.NextCursor = (skip + result.RowsRead).ToString(CultureInfo.InvariantCulture);
            result.Message = Aggregation.Append(result.Message,
                $"Partial page: stopped after {result.RowsRead} rows (maxObjects). Repeat with cursor=nextCursor and the SAME arguments.");
        }
        else if (skip > 0 && result.RowsRead == 0)
        {
            result.Message = Aggregation.Append(result.Message, "Cursor points at or beyond the end of the file — no rows left.");
        }
        if (request.Apply && result.Write.CreatedCount > 0)
            result.Message = Aggregation.Append(result.Message,
                $"Status: {result.Green} green, {result.Yellow} yellow, {result.Red} red, {result.StatusUnknown} unknown.");
        if (!request.Apply)
            result.Message = Aggregation.Append(result.Message,
                "PREVIEW ONLY — nothing was inserted. Check the resolved parts per row, then re-run with apply=true and the same cursor.");
        return Done();
    }

    private static bool Resolve(PartReferenceResolver resolver, ConnectionFileRowSpec parsed, ConnectionFileRowResult line, out string error)
    {
        error = "";
        var notes = new List<string>();
        if (!resolver.TryResolve(parsed.PrimaryRef, out var primary, out var note, out error))
        {
            error = "primary: " + error;
            return false;
        }
        if (note.Length > 0) notes.Add(note);
        parsed.Spec.PrimaryGuid = primary;
        line.PrimaryGuid = primary;

        parsed.Spec.SecondaryGuids = new List<string>();
        foreach (var reference in parsed.SecondaryRefs)
        {
            if (!resolver.TryResolve(reference, out var guid, out note, out error))
            {
                error = "secondary: " + error;
                return false;
            }
            if (note.Length > 0) notes.Add(note);
            if (string.Equals(guid, primary, StringComparison.OrdinalIgnoreCase))
            {
                error = $"secondary '{reference}' is the primary part itself.";
                return false;
            }
            parsed.Spec.SecondaryGuids.Add(guid);
        }
        line.SecondaryGuids = parsed.Spec.SecondaryGuids.ToList();
        if (notes.Count > 0) line.References = notes;
        return true;
    }

    private static void Publish(ConnectionFileCreateResult result, IEnumerable<ConnectionFileRowResult> rows)
    {
        var all = rows.ToList();
        result.Rows = all.Take(RowLimit).ToList();
        result.RowsOmitted = Math.Max(0, all.Count - RowLimit);
    }
}
