using System;
using System.Collections.Generic;
using System.ComponentModel;
using ModelContextProtocol.Server;
using TeklaMcp.Core;
using TeklaMcp.Core.Models;

namespace TeklaMcp.Server.Tools;

/// <summary>
/// Fork lot 5: a model balance to compare before/after a change, checkpoints to come back to,
/// and weld deletion limited to one pair of parts.
/// </summary>
[McpServerToolType]
[Toolset(ToolExposure.Model)]
public static class ModelCheckpointTools
{
    [McpServerTool(Name = "tekla_get_model_balance", ReadOnly = true, OpenWorld = false)]
    [Description(
        "Balance of the open model: number of parts, bolt groups and welds, and total weight (sum of WEIGHT, kg). " +
        "Take it before and after a change to check that nothing else moved. tekla_run_csharp does it by itself " +
        "for mutating runs (balanceDelta). On a big model weighing stops after maxSeconds (weightComplete=false; " +
        "counts stay exact).")]
    public static ModelBalance GetModelBalance(
        ITeklaModelService model,
        [Description("Time budget for weighing the parts, seconds (default 20, max 50).")]
        double maxSeconds = 20)
        => model.GetModelBalance(Math.Max(1, Math.Min(maxSeconds, 50)));

    [McpServerTool(Name = "tekla_create_checkpoint", ReadOnly = false, Destructive = true, Idempotent = false,
        OpenWorld = false)]
    [Description(
        "Create a CHECKPOINT to come back to before a risky change: apply=true SAVES the model, then copies its " +
        "folder (database, attributes, drawings — not plot files, reports, logs, NC or reference IFC/DWG/PDF) to " +
        "%LOCALAPPDATA%\\TeklaMcp\\checkpoints\\<model>\\<id> (or TEKLA_MCP_CHECKPOINT_ROOT), with the model " +
        "balance. Preview by default: files, size and whether there are unsaved changes the save would keep. " +
        "Come back with tekla_restore_checkpoint.")]
    public static CheckpointResult CreateCheckpoint(
        ITeklaModelService model,
        [Description("Optional comment, also written to Tekla's save history.")]
        string? comment = null,
        [Description("false (default) = preview; true = save the model and copy it.")]
        bool apply = false,
        [Description(ToolHelpers.ExpectedModelPathDescription)]
        string? expectedModelPath = null)
    {
        var target = ToolHelpers.ResolveTarget(model, expectedModelPath);
        CheckpointResult result;
        try { result = model.CreateCheckpoint(comment, apply); }
        catch (Exception ex) when (ex is ArgumentException || ex is InvalidOperationException)
        {
            throw new ModelContextProtocol.McpException(ex.Message);
        }
        result.Target = target;
        return Check(result);
    }

    [McpServerTool(Name = "tekla_list_checkpoints", ReadOnly = true, OpenWorld = false)]
    [Description("Checkpoints of the open model, newest first: id, kind (manual / pre-restore), date, comment, " +
                 "folder, files, size and the balance at that time.")]
    public static IReadOnlyList<CheckpointInfo> ListCheckpoints(ITeklaModelService model) => model.ListCheckpoints();

    [McpServerTool(Name = "tekla_restore_checkpoint", ReadOnly = false, Destructive = true, Idempotent = false,
        OpenWorld = false)]
    [Description(
        "Bring the open model back to a checkpoint. apply=true first copies the current SAVED model to a " +
        "'pre-restore' checkpoint (so the restore can itself be undone), then closes the model, puts back the " +
        "checkpoint's files and opens the model again; the answer compares the balance before and after. Refused " +
        "while the model has unsaved changes unless discardUnsavedChanges=true (only after the user agreed: they " +
        "are lost). Plot files, reports and reference files in the model folder are not touched. Preview by default.")]
    public static CheckpointResult RestoreCheckpoint(
        ITeklaModelService model,
        [Description("Checkpoint id from tekla_list_checkpoints, e.g. '20261219-231500'.")]
        string checkpointId,
        [Description("Discard unsaved changes (default false). Only after the user agreed.")]
        bool discardUnsavedChanges = false,
        [Description("false (default) = preview; true = restore.")]
        bool apply = false,
        [Description(ToolHelpers.ExpectedModelPathDescription)]
        string? expectedModelPath = null)
    {
        if (string.IsNullOrWhiteSpace(checkpointId))
            throw new ModelContextProtocol.McpException("checkpointId is required (tekla_list_checkpoints).");
        var target = ToolHelpers.ResolveTarget(model, expectedModelPath);
        CheckpointResult result;
        try { result = model.RestoreCheckpoint(checkpointId, discardUnsavedChanges, apply); }
        catch (Exception ex) when (ex is ArgumentException || ex is InvalidOperationException)
        {
            throw new ModelContextProtocol.McpException(ex.Message);
        }
        result.Target = target;
        return Check(result);
    }

    [McpServerTool(Name = "tekla_delete_welds", ReadOnly = false, Destructive = true, Idempotent = false,
        OpenWorld = false)]
    [Description(
        "Delete the welds that join exactly two parts (either way round) — and only those. Deleting through a " +
        "part's weld list once removed other welds of the same part; here each weld is deleted by its own id, and " +
        "after apply the parts' other welds are read again (otherWeldsLost must be empty). Preview by default: " +
        "the welds that would go and the other welds of both parts.")]
    public static WeldDeleteResult DeleteWelds(
        ITeklaModelService model,
        [Description("GUID of the first part.")]
        string partA,
        [Description("GUID of the second part.")]
        string partB,
        [Description("false (default) = preview; true = delete.")]
        bool apply = false,
        [Description(ToolHelpers.ExpectedModelPathDescription)]
        string? expectedModelPath = null)
    {
        if (string.IsNullOrWhiteSpace(partA) || string.IsNullOrWhiteSpace(partB))
            throw new ModelContextProtocol.McpException("partA and partB are both required GUIDs.");
        if (string.Equals(partA.Trim(), partB.Trim(), StringComparison.OrdinalIgnoreCase))
            throw new ModelContextProtocol.McpException("partA and partB are the same part.");
        var target = ToolHelpers.ResolveTarget(model, expectedModelPath);
        WeldDeleteResult result;
        try { result = model.DeleteWeldsBetween(partA, partB, apply); }
        catch (ArgumentException ex) { throw new ModelContextProtocol.McpException(ex.Message); }
        result.Write.Target = target;
        ToolHelpers.FailIfNothingApplied(result.Write);
        return result;
    }

    private static readonly System.Text.Json.JsonSerializerOptions Json =
        new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);

    /// <summary>An unknown outcome must be read back; a failed apply is an error, not a quiet answer.</summary>
    private static CheckpointResult Check(CheckpointResult result)
    {
        if (result.Outcome == WriteOutcome.Unknown)
            throw new ModelContextProtocol.McpException(
                "apply=true outcome UNKNOWN (" + result.Operation + "): check the model in Tekla before anything else. " +
                "Result: " + System.Text.Json.JsonSerializer.Serialize(result, Json));
        if (result.Applied && result.Outcome != WriteOutcome.Committed)
            throw new ModelContextProtocol.McpException(
                "apply=true failed (" + result.Operation + "), outcome '" + result.Outcome + "': " + result.Message);
        return result;
    }
}
