using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using ModelContextProtocol.Server;
using TeklaMcp.Core;
using TeklaMcp.Core.Models;

namespace TeklaMcp.Server.Tools;

/// <summary>Semantic and geometric inspection of IFC/reference-model objects.</summary>
[McpServerToolType]
[Toolset(ToolExposure.Model)]
public static class ModelReferenceTools
{
    [McpServerTool(Name = "tekla_get_reference_geometry", ReadOnly = true, OpenWorld = false)]
    [Description(
        "Get semantic metadata and WORLD geometry for IFC/reference-model objects: external IFC " +
        "GUID, entity (e.g. IFCWINDOW), OverallWidth/Height, world AABB, placement (origin + " +
        "X/Y/Z axes in GLOBAL mm, honoring ReferenceModel.Position, Scale and Rotation3D/Rotation), " +
        "overlayTransform and capped face polygons. When faces are unavailable, Tekla's " +
        "BOUNDING_BOX_* report properties (aabbSource='tekla-report-bbox') and the reference IFC " +
        "file on disk (placementSource='ifc-file'; aabbSource='ifc-placement-estimate') fill in. " +
        "Address objects by integer id, by IFC GlobalId via externalGuids, or set useSelection=true. " +
        "Best-effort across IFC exporters.")]
    public static IReadOnlyList<ReferenceGeometryInfo> GetReferenceGeometry(
        ITeklaModelService model,
        [Description("Comma/semicolon/newline-separated Tekla integer IDs. Ignored with useSelection=true.")]
        string? ids = null,
        [Description("Comma/semicolon/newline-separated IFC GlobalIds (22-char, e.g. '0VZkpIecn7$9mG$7iL8u45'). " +
                     "Takes precedence over ids/useSelection.")]
        string? externalGuids = null,
        [Description("Read currently selected ReferenceModelObject instances. Default true.")]
        bool useSelection = true,
        [Description("Maximum reference objects (default 20, max 100).")]
        int maxObjects = 20,
        [Description("Maximum face polygons returned per object (default 100, max 1000; 0 = metadata only).")]
        int maxFacesPerObject = 100,
        [Description("Maximum face polygons across the whole response (default 1000, max 5000).")]
        int maxTotalFaces = 1000,
        [Description("Maximum face vertices across the whole response (default 20000, max 100000).")]
        int maxTotalPoints = 20000)
    {
        var parsedIds = ToolHelpers.ParseList(ids)
            .Select(s => int.TryParse(s, out var id) ? (int?)id : null)
            .Where(id => id.HasValue)
            .Select(id => id!.Value)
            .Distinct()
            .ToList();
        return model.GetReferenceGeometry(
            parsedIds,
            useSelection,
            maxObjects < 0 ? 0 : (maxObjects > 100 ? 100 : maxObjects),
            maxFacesPerObject < 0 ? 0 : (maxFacesPerObject > 1000 ? 1000 : maxFacesPerObject),
            maxTotalFaces < 0 ? 0 : (maxTotalFaces > 5000 ? 5000 : maxTotalFaces),
            maxTotalPoints < 0 ? 0 : (maxTotalPoints > 100000 ? 100000 : maxTotalPoints),
            ToolHelpers.ParseList(externalGuids));
    }
    // ------------------------------------------------------------------ fork lot 4 ----

    [McpServerTool(Name = "tekla_list_reference_models", ReadOnly = true, OpenWorld = false)]
    [Description("List the reference models (IFC, DWG, ...) inserted in the open model: id, GUID, title, " +
                 "file, active file path, position (global mm), rotation (deg), scale. Use the id with " +
                 "tekla_place_reference_model and tekla_export_reference_objects_file.")]
    public static IReadOnlyList<ReferenceModelInfo> ListReferenceModels(ITeklaModelService model)
        => model.ListReferenceModels();

    [McpServerTool(Name = "tekla_place_reference_model", ReadOnly = false, Destructive = true, Idempotent = false,
        OpenWorld = false)]
    [Description(
        "Insert a reference model from a file, or move/rotate/scale an existing one (referenceModelId), IN THE " +
        "BACKGROUND: a 719 MB IFC took longer than the client's ~60 s and was reported failed while Tekla " +
        "finished it. The call waits up to waitSeconds (default 30, max 50) and returns a job; while " +
        "state='running', poll tekla_get_reference_model_job with its jobId — do NOT call this again, that " +
        "would insert the file twice. Preview by default (apply=false: shows the current placement and the " +
        "request, writes nothing).")]
    public static ReferenceModelJob PlaceReferenceModel(
        ITeklaModelService model,
        [Description("Existing reference model id to move (from tekla_list_reference_models). Omit to insert a new file.")]
        int? referenceModelId = null,
        [Description("Absolute path of the file to insert (.ifc, .dwg, ...). Only for a new insertion.")]
        string? file = null,
        [Description("Optional title of the inserted reference model.")]
        string? title = null,
        [Description("Insertion point 'x,y,z' (global mm).")]
        string? position = null,
        [Description("Rotation about Z, degrees.")]
        double? rotationDeg = null,
        [Description("Scale (1 = file units as read).")]
        double? scale = null,
        [Description("false (default) = preview; true = start the job.")]
        bool apply = false,
        [Description("How long this call waits for the job before answering (seconds, 0–50, default 30).")]
        double waitSeconds = 30,
        [Description(ToolHelpers.ExpectedModelPathDescription)]
        string? expectedModelPath = null)
    {
        if (referenceModelId == null && string.IsNullOrWhiteSpace(file))
            throw new ModelContextProtocol.McpException("Give file (insert) or referenceModelId (move).");
        if (referenceModelId != null && !string.IsNullOrWhiteSpace(file))
            throw new ModelContextProtocol.McpException("Give file OR referenceModelId, not both.");
        Point3D? pos = null;
        if (!string.IsNullOrWhiteSpace(position))
            pos = ToolHelpers.ParsePoint(position) ??
                  throw new ModelContextProtocol.McpException("position must be 'x,y,z' in mm.");
        if (scale is double sc && !(sc > 0)) throw new ModelContextProtocol.McpException("scale must be > 0.");
        var target = ToolHelpers.ResolveTarget(model, expectedModelPath);
        ReferenceModelJob job;
        try
        {
            job = model.PlaceReferenceModel(new ReferenceModelPlacement
            {
                ReferenceModelId = referenceModelId,
                File = string.IsNullOrWhiteSpace(file) ? null : file!.Trim(),
                Title = title,
                Position = pos,
                RotationDeg = rotationDeg,
                Scale = scale,
            }, apply, System.Math.Max(0, System.Math.Min(waitSeconds, 50)));
        }
        catch (System.ArgumentException ex) { throw new ModelContextProtocol.McpException(ex.Message); }
        job.Target = target;
        return job;
    }

    [McpServerTool(Name = "tekla_get_reference_model_job", ReadOnly = true, OpenWorld = false)]
    [Description("State of a background reference-model insertion/placement started by tekla_place_reference_model: " +
                 "running, done (with the placement read back) or failed (with the reason). Jobs live in this " +
                 "server process only.")]
    public static ReferenceModelJob GetReferenceModelJob(
        ITeklaModelService model,
        [Description("The jobId returned by tekla_place_reference_model.")]
        string jobId)
        => model.GetReferenceModelJob(jobId.Trim())
           ?? throw new ModelContextProtocol.McpException(
               "No job '" + jobId + "' in this server process (jobs are lost when the server restarts). " +
               "Check tekla_list_reference_models to see whether the reference model is there.");
}
