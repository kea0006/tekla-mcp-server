using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using TeklaMcp.Core;
using TeklaMcp.Core.Ifc;
using TeklaMcp.Core.FileExchange;
using TeklaMcp.Core.Models;
using TS = Tekla.Structures;
using TSM = Tekla.Structures.Model;
using TSG = Tekla.Structures.Geometry3d;

namespace TeklaMcp.Tekla;

/// <summary>
/// Live-Tekla half of the file-exchange tools. The file mechanics (path policy, format,
/// paging, status sidecar) live in <see cref="ExportRunner"/> / <see cref="UdaImportRunner"/>;
/// what stays here is the only part that needs Tekla: walking the model and reading properties.
///
/// The scan follows the same rule as the rest of the backend — filter with <c>MapBasic</c>,
/// then pay for report properties, solids, coordinate systems and UDAs only on rows that
/// actually reach the file, and only for the fields the caller asked for.
/// </summary>
public sealed partial class TeklaModelService
{
    public ExportResult ExportObjectsToFile(ObjectQuery query, ExportRequest request)
    {
        request = request ?? new ExportRequest();
        query = query ?? new ObjectQuery();

        if (!ExportFields.TryParse(request.Fields, out var fieldSet, out var fieldError))
            return Failed(request.Path, fieldError);

        TSM.Model model;
        try
        {
            model = GetConnectedModel();
        }
        catch (Exception ex)
        {
            return Failed(request.Path, ErrorText.Flatten(ex));
        }

        var policy = FilePathPolicy.FromEnvironment(TryGetModelFolder(model));

        // The work plane must stay global for the WHOLE iteration, not just the setup — the
        // rows are produced lazily inside ExportRunner.Run.
        return InGlobalWorkPlane(model, () => ExportRunner.Run(
            policy,
            request.Path,
            request.Format,
            request.Append,
            request.Cursor,
            request.MaxObjects,
            BackendName,
            fieldSet.Names,
            ExportRowBuilder.PartPrototype(fieldSet),
            (skip, state) => StreamPartRows(model, query, fieldSet, request, skip, state),
            request.MaxSeconds));
    }

    public ExportResult ExportReferenceObjectsToFile(ReferenceExportRequest request)
    {
        request = request ?? new ReferenceExportRequest();

        TSM.Model model;
        try
        {
            model = GetConnectedModel();
        }
        catch (Exception ex)
        {
            return Failed(request.Path, ErrorText.Flatten(ex));
        }

        var modelPath = TryGetModelFolder(model);
        var policy = FilePathPolicy.FromEnvironment(modelPath);

        return InGlobalWorkPlane(model, () => ExportRunner.Run(
            policy,
            request.Path,
            request.Format,
            request.Append,
            request.Cursor,
            request.MaxObjects,
            BackendName,
            ExportRowBuilder.ReferenceFieldNames,
            ExportRowBuilder.ReferencePrototype(),
            (skip, state) => StreamReferenceRows(model, request, modelPath ?? "", skip, state),
            request.MaxSeconds));
    }

    public UdaFileWriteResult SetUdasFromFile(UdaFileWriteRequest request)
    {
        request = request ?? new UdaFileWriteRequest();

        TSM.Model model;
        try
        {
            model = GetConnectedModel();
        }
        catch (Exception ex)
        {
            return new UdaFileWriteResult
            {
                Applied = false,
                Backend = BackendName,
                Message = ErrorText.Flatten(ex),
            };
        }

        var policy = FilePathPolicy.FromEnvironment(TryGetModelFolder(model));
        return UdaImportRunner.Run(policy, request, BackendName, new TeklaUdaImportTarget(model));
    }

    public PartFileCreateResult CreatePartsFromFile(PartFileCreateRequest request)
    {
        request = request ?? new PartFileCreateRequest();

        TSM.Model model;
        try
        {
            model = GetConnectedModel();
        }
        catch (Exception ex)
        {
            return new PartFileCreateResult
            {
                Write = new WriteResult { Operation = "create_from_file", Applied = false, Backend = BackendName },
                Message = ErrorText.Flatten(ex),
            };
        }

        var policy = FilePathPolicy.FromEnvironment(TryGetModelFolder(model));
        return PartFileImportRunner.Run(policy, request, BackendName, CreateParts, DeletePartsByName);
    }

    // ------------------------------------------------------------------- sources ----

    private static IEnumerable<DataRow> StreamPartRows(
        TSM.Model model,
        ObjectQuery query,
        ExportFieldSet fieldSet,
        ExportRequest request,
        long skip,
        ExportScanState state)
    {
        var row = new DataRow();
        var record = new PartExportRecord();
        long skipped = 0;

        foreach (var mo in EnumerateSource(model, query, partsFallback: request.PartsOnly))
        {
            // Cursor skip: consume the enumerator without touching a single property — a bare
            // MoveNext is far cheaper than a property-reading iteration on live Tekla.
            if (skipped < skip) { skipped++; continue; }

            if (request.MaxObjects is int cap && cap > 0 && state.ScannedObjects >= cap)
            {
                state.StoppedEarly = true;
                yield break;
            }
            if (state.StopIfOutOfTime()) yield break;
            state.ScannedObjects++;

            var info = MapBasic(mo);
            if (info is null || !Matches(info, query) || !MatchesUda(mo, query)) continue;

            record.Reset();
            record.CopyFrom(info);
            FillExportRecord(mo, record, fieldSet);

            ExportRowBuilder.BuildPartRow(fieldSet, record, row);
            yield return row;
        }
    }

    /// <summary>
    /// Read the expensive members — but only the ones the field set asked for. Each block below
    /// is a per-object remoting call; <c>GetSolid()</c> alone is ~1.5 ms on a live model, which
    /// is ~100 s over a 65k-part export.
    /// </summary>
    private static void FillExportRecord(
        TSM.ModelObject mo, PartExportRecord record, ExportFieldSet fieldSet)
    {
        var part = mo as TSM.Part;

        if (fieldSet.NeedsReportProperties && part != null)
        {
            var assemblyPos = "";
            if (part.GetReportProperty("ASSEMBLY_POS", ref assemblyPos) && assemblyPos.Length > 0)
                record.AssemblyPos = assemblyPos;

            double weight = 0;
            if (part.GetReportProperty("WEIGHT", ref weight)) record.WeightKg = Math.Round(weight, 2);

            double length = 0;
            if (part.GetReportProperty("LENGTH", ref length)) record.LengthMm = Math.Round(length, 1);
        }

        if (fieldSet.NeedsCog && part != null)
        {
            // TODO(windows): COG_X/COG_Y/COG_Z are standard part report properties; confirm they
            // are populated for CustomPart/Brep on the live model.
            double cogX = 0, cogY = 0, cogZ = 0;
            if (part.GetReportProperty("COG_X", ref cogX) &&
                part.GetReportProperty("COG_Y", ref cogY) &&
                part.GetReportProperty("COG_Z", ref cogZ))
                record.Cog = new Point3D(Math.Round(cogX, 2), Math.Round(cogY, 2), Math.Round(cogZ, 2));
        }

        if (fieldSet.NeedsSolid && part != null)
        {
            try
            {
                var solid = part.GetSolid();
                if (solid != null)
                {
                    record.MinX = Math.Round(solid.MinimumPoint.X, 2);
                    record.MinY = Math.Round(solid.MinimumPoint.Y, 2);
                    record.MinZ = Math.Round(solid.MinimumPoint.Z, 2);
                    record.MaxX = Math.Round(solid.MaximumPoint.X, 2);
                    record.MaxY = Math.Round(solid.MaximumPoint.Y, 2);
                    record.MaxZ = Math.Round(solid.MaximumPoint.Z, 2);
                }
            }
            catch
            {
                // Some object types have no solid; an empty AABB is the honest answer.
            }
        }

        if (fieldSet.NeedsCoordSystem)
        {
            try
            {
                var cs = mo.GetCoordinateSystem();
                if (cs != null)
                {
                    record.CsOrigin = new Point3D(
                        Math.Round(cs.Origin.X, 2), Math.Round(cs.Origin.Y, 2), Math.Round(cs.Origin.Z, 2));
                    record.CsAxisX = Normalize(cs.AxisX.X, cs.AxisX.Y, cs.AxisX.Z);
                    record.CsAxisY = Normalize(cs.AxisY.X, cs.AxisY.Y, cs.AxisY.Z);
                    // Documented definition: Z is the cross product of X and Y.
                    record.CsAxisZ = Normalize(
                        cs.AxisX.Y * cs.AxisY.Z - cs.AxisX.Z * cs.AxisY.Y,
                        cs.AxisX.Z * cs.AxisY.X - cs.AxisX.X * cs.AxisY.Z,
                        cs.AxisX.X * cs.AxisY.Y - cs.AxisX.Y * cs.AxisY.X);
                }
            }
            catch
            {
                // TODO(windows): verify GetCoordinateSystem across every part type.
            }
        }

        if (fieldSet.NeedsContour || fieldSet.NeedsEndPoints)
        {
            var contour = ReadContourPoints(mo);
            if (contour != null && contour.Count > 0)
            {
                if (fieldSet.NeedsContour) record.ContourPoints = contour;
                // MapBasic only knows Beam endpoints; a PolyBeam's run is its contour.
                if (fieldSet.NeedsEndPoints && record.StartPoint is null)
                {
                    record.StartPoint = contour[0];
                    record.EndPoint = contour[contour.Count - 1];
                }
            }
        }

        foreach (var name in fieldSet.UdaNames)
            if (TryGetUserPropertyAsString(mo, name, out var value))
                record.Udas[name] = value;
    }

    /// <summary>Contour polygon of a ContourPlate / PolyBeam in global mm, or null.</summary>
    private static List<Point3D>? ReadContourPoints(TSM.ModelObject mo)
    {
        TSM.Contour? contour = null;
        if (mo is TSM.ContourPlate plate) contour = plate.Contour;
        else if (mo is TSM.PolyBeam polyBeam) contour = polyBeam.Contour;
        if (contour?.ContourPoints is null) return null;

        try
        {
            var points = new List<Point3D>();
            foreach (var item in (IEnumerable)contour.ContourPoints)
            {
                if (!(item is TSG.Point point)) continue;
                points.Add(new Point3D(
                    Math.Round(point.X, 2), Math.Round(point.Y, 2), Math.Round(point.Z, 2)));
            }
            return points;
        }
        catch
        {
            // TODO(windows): verify ContourPoints materialization for bent/lofted plates.
            return null;
        }
    }

    private static IEnumerable<DataRow> StreamReferenceRows(
        TSM.Model model,
        ReferenceExportRequest request,
        string modelPath,
        long skip,
        ExportScanState state)
    {
        var entityFilter = new HashSet<string>(
            (request.EntityFilter ?? new List<string>())
                .Where(e => !string.IsNullOrWhiteSpace(e))
                .Select(e => e.Trim()),
            StringComparer.OrdinalIgnoreCase);

        if (!request.Details && !request.IncludeFaceAabb)
        {
            foreach (var fast in StreamReferenceRowsFast(model, request, entityFilter, skip, state))
                yield return fast;
            yield break;
        }

        // OFF by default. Field report (Tekla 2021, model 3155, 2026-08-13): running the
        // internal face query across an IFC overlay pegged a core inside Tekla and left the UI
        // unresponsive; killing this process did NOT release it, because the work had already
        // been handed to Tekla. Probe a new reference model with maxObjects=5 before enabling.
        var maxFaces = request.IncludeFaceAabb ? Math.Max(1, request.MaxFacesPerObject) : 0;
        var maxPoints = maxFaces > 0 ? Math.Min(200000, Math.Max(1024, maxFaces * 64)) : 0;
        var row = new DataRow();
        long skipped = 0;

        foreach (var mo in EnumerateReferenceObjects(model, request, state))
        {
            if (skipped < skip) { skipped++; continue; }

            if (request.MaxObjects is int cap && cap > 0 && state.ScannedObjects >= cap)
            {
                state.StoppedEarly = true;
                yield break;
            }
            if (state.StopIfOutOfTime()) yield break;
            state.ScannedObjects++;

            if (!(mo is TSM.ReferenceModelObject reference)) continue;

            // Cheap pre-filter (issue #45): when Tekla's report property already yields a real
            // IFC* entity keyword (not blank / "Auto" junk) that does not match entityFilter,
            // skip before paying for full custom-attribute and IFC-file mapping.
            if (entityFilter.Count > 0 &&
                TryReadCheapIfcEntity(reference, out var cheapEntity) &&
                !entityFilter.Contains(cheapEntity!))
                continue;

            ReferenceGeometryInfo info;
            try
            {
                // maxFaces>0 gives an exact AABB from face polygons; the faces themselves are
                // NOT written — only the box they span. Keep the vertex budget bounded anyway:
                // an unbounded per-object point list is a memory risk on pathological meshes.
                info = MapReferenceGeometry(reference, maxFaces, maxPoints, modelPath);
            }
            catch (Exception ex)
            {
                state.Message = Aggregation.Append(
                    state.Message, $"Object {reference.Identifier.ID}: " + ErrorText.Flatten(ex));
                continue;
            }

            if (entityFilter.Count > 0 && !entityFilter.Contains(info.Entity ?? "")) continue;
            if (request.Region != null && !ReferenceRegion.Meets(info, request.Region)) continue;

            // An AABB spanned by a truncated face set is too SMALL — never pass it off as exact.
            if (info.Truncated && string.Equals(info.AabbSource, "tekla-faces", StringComparison.Ordinal))
                info.AabbSource = "tekla-faces-truncated";

            ExportRowBuilder.BuildReferenceRow(info, row);
            yield return row;
        }
    }

    // ------------------------------------------------------------ fast reference path ----

    private sealed class IfcLookup
    {
        public Dictionary<string, IfcEntityIndex.Entry> ByTeklaGuid = new Dictionary<string, IfcEntityIndex.Entry>(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string> ExternalByTeklaGuid = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public string Note = "";
    }

    /// <summary>IFC lookups per reference model and file version, so paging does not reread a 700 MB file.</summary>
    private static readonly Dictionary<string, IfcLookup> IfcLookups = new Dictionary<string, IfcLookup>(StringComparer.OrdinalIgnoreCase);

    private static readonly ArrayList BoxNames = new ArrayList
    {
        "BOUNDING_BOX_MIN_X", "BOUNDING_BOX_MIN_Y", "BOUNDING_BOX_MIN_Z",
        "BOUNDING_BOX_MAX_X", "BOUNDING_BOX_MAX_Y", "BOUNDING_BOX_MAX_Z",
    };

    /// <summary>
    /// Lot 4 fast path: per object ONE report-property call (the six BOUNDING_BOX_* values and
    /// NAME), the IFC type and name from one pass over the IFC file joined through
    /// <c>ReferenceModel.GetReferenceModelObjectGuidsByExternalGuids</c>. The full mapping
    /// (custom attributes, IFC placements per object) took 53.5 s for 6 objects on the field IFC.
    /// </summary>
    private static IEnumerable<DataRow> StreamReferenceRowsFast(
        TSM.Model model, ReferenceExportRequest request, HashSet<string> entityFilter, long skip, ExportScanState state)
    {
        var models = new List<TSM.ReferenceModel>();
        var single = FindReferenceModel(model, request, out var lookupError);
        if (lookupError != null)
        {
            state.Message = Aggregation.Append(state.Message, lookupError);
            yield break;
        }
        if (single != null) models.Add(single);
        else
            models.AddRange(Drain(model.GetModelObjectSelector().GetAllObjectsWithType(TSM.ModelObject.ModelObjectEnum.REFERENCE_MODEL))
                .OfType<TSM.ReferenceModel>());

        var row = new DataRow();
        long skipped = 0;
        var noBox = 0;
        foreach (var referenceModel in models)
        {
            var lookup = GetIfcLookup(referenceModel);
            if (lookup.Note.Length > 0) state.Message = Aggregation.Append(state.Message, lookup.Note);
            var title = referenceModel.GetType().GetProperty("Title")?.GetValue(referenceModel, null) as string
                        ?? System.IO.Path.GetFileNameWithoutExtension(referenceModel.Filename ?? "") ?? "";
            foreach (var mo in Drain(referenceModel.GetChildren()))
            {
                if (skipped < skip) { skipped++; continue; }
                if (request.MaxObjects is int cap && cap > 0 && state.ScannedObjects >= cap)
                {
                    state.StoppedEarly = true;
                    yield break;
                }
                if (state.StopIfOutOfTime()) yield break;
                state.ScannedObjects++;
                if (!(mo is TSM.ReferenceModelObject reference)) continue;

                var info = new ReferenceGeometryInfo
                {
                    Id = reference.Identifier.ID,
                    Guid = ModelGuid(reference),
                    ReferenceModelTitle = title,
                    ReferenceModelFile = referenceModel.Filename ?? "",
                };
                var values = new Hashtable();
                try
                {
                    // TODO(windows): one GetAllReportProperties call per object (the field script read
                    // BOUNDING_BOX_* on 14 963 objects in 5.1 s with single calls).
                    reference.GetAllReportProperties(new ArrayList { "NAME" }, BoxNames, new ArrayList(), ref values);
                }
                catch (Exception ex)
                {
                    state.Message = Aggregation.Append(state.Message, "Object " + info.Id + ": " + ErrorText.Flatten(ex));
                }
                if (values.Count >= 6 && BoxNames.Cast<string>().All(n => values[n] is double))
                {
                    info.MinX = Math.Round((double)values["BOUNDING_BOX_MIN_X"], 1);
                    info.MinY = Math.Round((double)values["BOUNDING_BOX_MIN_Y"], 1);
                    info.MinZ = Math.Round((double)values["BOUNDING_BOX_MIN_Z"], 1);
                    info.MaxX = Math.Round((double)values["BOUNDING_BOX_MAX_X"], 1);
                    info.MaxY = Math.Round((double)values["BOUNDING_BOX_MAX_Y"], 1);
                    info.MaxZ = Math.Round((double)values["BOUNDING_BOX_MAX_Z"], 1);
                    info.AabbSource = "tekla-report-bbox";
                }
                else
                {
                    noBox++;
                }
                if (lookup.ByTeklaGuid.TryGetValue(info.Guid, out var entry))
                {
                    info.Entity = entry.Entity;
                    info.Name = entry.Name ?? "";
                    info.ObjectType = entry.ObjectType ?? "";
                }
                if (lookup.ExternalByTeklaGuid.TryGetValue(info.Guid, out var external)) info.ExternalGuid = external;
                // NAME on a reference object can be the reference model's FILE (field report kea.8): never a name.
                if (string.IsNullOrWhiteSpace(info.Name) && values["NAME"] is string reportName && !LooksLikeFile(reportName))
                    info.Name = reportName;

                if (entityFilter.Count > 0 && !entityFilter.Contains(info.Entity ?? "")) continue;
                if (request.Region != null && !ReferenceRegion.Meets(info, request.Region)) continue;
                ExportRowBuilder.BuildReferenceRow(info, row);
                yield return row;
            }
        }
        if (noBox > 0)
            state.Message = Aggregation.Append(state.Message, noBox + " object(s) had no BOUNDING_BOX_* report values" +
                                               (request.Region != null ? " and were left out by the region filter." : "."));
    }

    private static bool LooksLikeFile(string value) =>
        value.IndexOf('\\') >= 0 || value.IndexOf('/') >= 0 ||
        value.EndsWith(".ifc", StringComparison.OrdinalIgnoreCase) || value.EndsWith(".ifczip", StringComparison.OrdinalIgnoreCase);

    private static IfcLookup GetIfcLookup(TSM.ReferenceModel referenceModel)
    {
        string? file = null;
        try { file = referenceModel.ActiveFilePath; } catch { /* older revisions */ }
        if (string.IsNullOrWhiteSpace(file) || !System.IO.File.Exists(file)) file = referenceModel.Filename;
        if (string.IsNullOrWhiteSpace(file) || !System.IO.File.Exists(file))
            return new IfcLookup { Note = "IFC type/name: the file of reference model " + referenceModel.Identifier.ID + " was not found on this PC." };
        if (!file!.EndsWith(".ifc", StringComparison.OrdinalIgnoreCase))
            return new IfcLookup { Note = "IFC type/name: only a plain .ifc file is read (got " + System.IO.Path.GetFileName(file) + ")." };
        var stamp = new System.IO.FileInfo(file);
        var key = referenceModel.Identifier.ID + "|" + file + "|" + stamp.Length + "|" + stamp.LastWriteTimeUtc.Ticks;
        lock (IfcLookups)
        {
            if (IfcLookups.TryGetValue(key, out var cached)) return cached;
        }

        var lookup = new IfcLookup();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        IfcEntityIndex index;
        try
        {
            // Streamed line by line; a 719 MB Archicad IFC2X3 is never held in memory.
            index = IfcEntityIndex.Read(file);
        }
        catch (Exception ex)
        {
            lookup.Note = "IFC type/name: reading " + System.IO.Path.GetFileName(file) + " failed: " + ErrorText.Flatten(ex);
            lock (IfcLookups) IfcLookups[key] = lookup;
            return lookup;
        }
        var readSeconds = Math.Round(clock.Elapsed.TotalSeconds, 1);

        // Tekla's batch call refuses the WHOLE batch when one GUID is not to its liking
        // ("ArgumentException: Invalid identifier", field report kea.8). Ask in chunks and split a
        // refused chunk in two until the offending GUIDs are isolated and left out.
        var externals = index.Guids.ToList();
        var refused = new List<string>();
        var errors = new List<string>();
        var checkedAlignment = false;
        var aligned = true;
        var pending = new Stack<List<string>>();
        for (var i = externals.Count == 0 ? -1 : (externals.Count - 1) / 1000 * 1000; i >= 0; i -= 1000)
            pending.Push(externals.Skip(i).Take(1000).ToList());
        while (pending.Count > 0 && aligned)
        {
            var chunk = pending.Pop();
            if (chunk.Count == 0) continue;
            List<string>? mapped = null;
            try
            {
                // TODO(windows): the order of the answer is assumed to follow the request; checked on samples.
                mapped = referenceModel.GetReferenceModelObjectGuidsByExternalGuids(chunk);
            }
            catch (Exception ex)
            {
                if (chunk.Count == 1)
                {
                    refused.Add(chunk[0]);
                    if (errors.Count < 3) errors.Add(chunk[0] + ": " + ErrorText.Flatten(ex));
                    continue;
                }
                var half = chunk.Count / 2;
                pending.Push(chunk.Skip(half).ToList());
                pending.Push(chunk.Take(half).ToList());
                continue;
            }
            if (mapped == null || mapped.Count != chunk.Count)
            {
                aligned = false;
                break;
            }
            if (!checkedAlignment)
            {
                var agree = SamplesAgree(referenceModel, chunk, mapped);
                if (agree == false) { aligned = false; break; }
                if (agree == true) checkedAlignment = true;
            }
            for (var i = 0; i < chunk.Count; i++)
            {
                if (string.IsNullOrWhiteSpace(mapped[i]) || !index.TryGet(chunk[i], out var entry)) continue;
                var teklaGuid = mapped[i].Trim().Trim('{', '}');
                lookup.ByTeklaGuid[teklaGuid] = entry;
                lookup.ExternalByTeklaGuid[teklaGuid] = chunk[i];
            }
        }

        if (!aligned)
        {
            lookup.ByTeklaGuid.Clear();
            lookup.ExternalByTeklaGuid.Clear();
            lookup.Note = "IFC type/name: Tekla's external-GUID mapping did not line up with " + System.IO.Path.GetFileName(file) +
                          " — types and names left empty. details=true reads them per object (slow).";
        }
        else
        {
            lookup.Note = "IFC type/name read from " + System.IO.Path.GetFileName(file) + " (" + index.Count + " IFC objects in " +
                          readSeconds + " s, " + lookup.ByTeklaGuid.Count + " matched in Tekla, " +
                          Math.Round(clock.Elapsed.TotalSeconds, 1) + " s in all; cached for later pages)." +
                          (index.Rejected > 0 ? " " + index.Rejected + " statement(s) with a malformed GlobalId skipped." : "") +
                          (refused.Count > 0 ? " Tekla refused " + refused.Count + " GlobalId(s), left without type: " +
                                               string.Join("; ", errors) + "." : "") +
                          (checkedAlignment ? "" : " Order not confirmed on samples.");
        }
        lock (IfcLookups) IfcLookups[key] = lookup;
        return lookup;
    }

    /// <summary>true = samples agree, false = a sample disagrees, null = nothing could be checked.</summary>
    private static bool? SamplesAgree(TSM.ReferenceModel referenceModel, List<string> externals, List<string> mapped)
    {
        var checkedCount = 0;
        for (var i = 0; i < externals.Count && checkedCount < 3; i += Math.Max(1, externals.Count / 3))
        {
            if (string.IsNullOrWhiteSpace(mapped[i])) continue;
            TSM.ReferenceModelObject? direct = null;
            try { direct = referenceModel.GetReferenceModelObjectByExternalGuid(externals[i]); }
            catch { continue; }
            if (direct == null) continue;
            if (!string.Equals(ModelGuid(direct), mapped[i].Trim().Trim('{', '}'), StringComparison.OrdinalIgnoreCase)) return false;
            checkedCount++;
        }
        return checkedCount > 0 ? true : (bool?)null;
    }

    /// <summary>
    /// Source for the reference export: one named reference model's children when the caller
    /// asked for it (cheaper and unambiguous), otherwise every reference object in the model.
    /// </summary>
    private static IEnumerable<TSM.ModelObject> EnumerateReferenceObjects(
        TSM.Model model, ReferenceExportRequest request, ExportScanState state)
    {
        var referenceModel = FindReferenceModel(model, request, out var lookupError);
        if (lookupError != null)
        {
            state.Message = Aggregation.Append(state.Message, lookupError);
            return Enumerable.Empty<TSM.ModelObject>();
        }

        if (referenceModel != null) return Drain(referenceModel.GetChildren());

        return Drain(model.GetModelObjectSelector()
                          .GetAllObjectsWithType(TSM.ModelObject.ModelObjectEnum.REFERENCE_MODEL_OBJECT));
    }

    private static bool TryReadCheapIfcEntity(TSM.ReferenceModelObject reference, out string? entity)
    {
        entity = null;
        try
        {
            var value = ReadReferenceString(reference, "ENTITY", "IFC_ENTITY", "ENTITY_TYPE");
            if (!string.IsNullOrWhiteSpace(value) &&
                value.StartsWith("IFC", StringComparison.OrdinalIgnoreCase))
            {
                entity = value.Trim();
                return true;
            }
        }
        catch
        {
            // Fall through to full MapReferenceGeometry.
        }
        return false;
    }

    private static TSM.ReferenceModel? FindReferenceModel(
        TSM.Model model, ReferenceExportRequest request, out string? error)
    {
        error = null;
        var hasId = request.ReferenceModelId.HasValue;
        var hasGuid = !string.IsNullOrWhiteSpace(request.ReferenceModelGuid);
        if (!hasId && !hasGuid) return null;

        try
        {
            TS.Identifier identifier;
            if (hasId)
            {
                identifier = new TS.Identifier(request.ReferenceModelId!.Value);
            }
            else if (Guid.TryParse(request.ReferenceModelGuid!.Trim(), out var parsed))
            {
                identifier = new TS.Identifier(parsed);
            }
            else
            {
                error = $"'{request.ReferenceModelGuid}' is not a GUID.";
                return null;
            }

            if (model.SelectModelObject(identifier) is TSM.ReferenceModel found) return found;

            error = hasId
                ? $"No reference model with id {request.ReferenceModelId}."
                : $"No reference model with GUID '{request.ReferenceModelGuid}'.";
            return null;
        }
        catch (Exception ex)
        {
            error = "Reference model lookup failed: " + ErrorText.Flatten(ex);
            return null;
        }
    }

    // -------------------------------------------------------------- import target ----

    /// <summary>
    /// Routes the shared import runner at the live model: GUID lookup, per-field UDA read, and
    /// a write that ends in <c>Modify()</c> per object plus one <c>CommitChanges()</c> for the
    /// batch (same shape as the other write paths in this backend).
    /// </summary>
    private sealed class TeklaUdaImportTarget : IUdaImportTarget
    {
        private readonly TSM.Model _model;

        public TeklaUdaImportTarget(TSM.Model model) => _model = model;

        public object? Resolve(string guid) => TrySelectObjectByGuid(_model, guid);

        public UdaImportIdentity Describe(object handle)
        {
            var mo = (TSM.ModelObject)handle;
            var identity = new UdaImportIdentity
            {
                Guid = mo.Identifier.GUID.ToString(),
                Id = mo.Identifier.ID,
                Type = mo.GetType().Name,
            };

            try
            {
                var assemblyPos = "";
                if (mo.GetReportProperty("ASSEMBLY_POS", ref assemblyPos) && assemblyPos.Length > 0)
                    identity.AssemblyPos = assemblyPos;
            }
            catch
            {
                // The mark is a convenience in the preview, never a reason to fail a row.
            }

            return identity;
        }

        public string? ReadUda(object handle, string name) =>
            TryGetUserPropertyAsString((TSM.ModelObject)handle, name, out var value) ? value : null;

        public string? CheckValue(string name, string value) =>
            UdaValues.TryConvertForWrite(UdaKindOf(name), name, value, out _, out var error) ? null : error;

        public int WriteUdas(object handle, IReadOnlyList<KeyValuePair<string, string>> values)
        {
            var mo = (TSM.ModelObject)handle;
            var updates = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var pair in values) updates[pair.Key] = pair.Value;

            return ApplyUdaUpdates(mo, updates, out var changedFields) ? changedFields : 0;
        }

        public void Commit()
        {
            // Not swallowed: the per-object writes already reached Tekla, so a throwing commit
            // (typically a lost connection) is reported by UdaImportRunner as `unknown` — the
            // same contract as the other write paths, instead of a silent `committed`.
            _model.CommitChanges();
        }
    }

    // ------------------------------------------------------------------- helpers ----

    private static ExportResult Failed(string? path, string message) => new ExportResult
    {
        Backend = BackendName,
        Path = (path ?? "").Trim(),
        Message = message,
    };

    /// <summary>Folder of the open model — an implicitly allowed export root.</summary>
    private static string? TryGetModelFolder(TSM.Model model)
    {
        try
        {
            var path = model.GetInfo()?.ModelPath;
            return string.IsNullOrWhiteSpace(path) ? null : path;
        }
        catch
        {
            return null;
        }
    }

    private static Point3D? Normalize(double x, double y, double z)
    {
        var length = Math.Sqrt(x * x + y * y + z * z);
        if (length <= 1e-9) return null;
        return new Point3D(
            Math.Round(x / length, 6), Math.Round(y / length, 6), Math.Round(z / length, 6));
    }
}
