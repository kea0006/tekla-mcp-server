using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using TeklaMcp.Core;
using TeklaMcp.Core.Checkpoints;
using TeklaMcp.Core.Models;
using TS = Tekla.Structures;
using TSM = Tekla.Structures.Model;

namespace TeklaMcp.Tekla;

/// <summary>
/// Fork lot 5: model balance, checkpoints (a copy of the saved model folder) and deletion of the
/// welds between one pair of parts. The Open API has no transaction or undo marker
/// (<c>ModelInternal.Operation.dotUndo</c> undoes one step, blindly), so a checkpoint is a file copy.
/// </summary>
public sealed partial class TeklaModelService
{
    // ------------------------------------------------------------------ balance ----

    public ModelBalance GetModelBalance(double maxSeconds)
    {
        var model = GetConnectedModel();
        return Balance(model, maxSeconds);
    }

    private static ModelBalance Balance(TSM.Model model, double maxSeconds)
    {
        var clock = Stopwatch.StartNew();
        var balance = new ModelBalance
        {
            Backend = BackendName,
            TakenAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
        };
        var weight = 0.0;
        foreach (var mo in EnumerateParts(model))
        {
            if (!(mo is TSM.Part part)) continue;
            balance.Parts++;
            if (!balance.WeightComplete) continue;
            if (clock.Elapsed.TotalSeconds > maxSeconds)
            {
                balance.WeightComplete = false;
                continue;
            }
            var w = 0.0;
            try
            {
                if (part.GetReportProperty("WEIGHT", ref w)) weight += w;
                balance.WeighedParts++;
            }
            catch
            {
                // A part that cannot be weighed leaves the weight incomplete, never silently low.
                balance.WeightComplete = false;
            }
        }
        balance.WeightKg = balance.WeightComplete ? Math.Round(weight, 1) : (double?)null;
        balance.BoltGroups = CountDistinct(model, TSM.ModelObject.ModelObjectEnum.BOLT_ARRAY,
            TSM.ModelObject.ModelObjectEnum.BOLT_XYLIST, TSM.ModelObject.ModelObjectEnum.BOLT_CIRCLE);
        balance.Welds = CountDistinct(model, TSM.ModelObject.ModelObjectEnum.WELD, TSM.ModelObject.ModelObjectEnum.POLYGON_WELD);
        if (!balance.WeightComplete)
            balance.Message = "Weight not complete: " + balance.WeighedParts + " of " + balance.Parts +
                              " parts weighed within " + maxSeconds + " s. Counts are exact.";
        balance.Seconds = Math.Round(clock.Elapsed.TotalSeconds, 2);
        return balance;
    }

    private static int CountDistinct(TSM.Model model, params TSM.ModelObject.ModelObjectEnum[] types)
    {
        var ids = new HashSet<int>();
        foreach (var type in types)
            foreach (var mo in Drain(model.GetModelObjectSelector().GetAllObjectsWithType(type)))
                ids.Add(mo.Identifier.ID);
        return ids.Count;
    }

    // ------------------------------------------------------------------ checkpoints ----

    public CheckpointResult CreateCheckpoint(string? comment, bool apply)
    {
        var result = new CheckpointResult { Operation = "create_checkpoint", Applied = apply, Backend = BackendName };
        var model = GetConnectedModel();
        var info = model.GetInfo();
        var folder = info.ModelPath ?? "";
        var handler = new TSM.ModelHandler();
        result.ModelSavedBefore = handler.IsModelSaved();
        result.Excluded = Exclusions();
        if (!Directory.Exists(folder))
            throw new InvalidOperationException("The model folder '" + folder + "' is not reachable from this PC: no checkpoint can be copied.");

        var files = CheckpointFiles.Select(folder);
        result.Files = files.Count;
        result.Bytes = CheckpointFiles.SizeOf(folder, files);
        if (result.Bytes > CheckpointFiles.MaxBytes)
            throw new InvalidOperationException("The model folder holds " + Mb(result.Bytes) + " MB to copy (cap " +
                                                Mb(CheckpointFiles.MaxBytes) + " MB). Nothing was saved or copied.");
        result.BalanceBefore = Balance(model, 15);
        if (!apply)
        {
            result.Message = (result.ModelSavedBefore == false ? "The model has unsaved changes: apply=true SAVES them first (the copy is of the saved model). " : "") +
                             "apply=true copies " + result.Files + " files (" + Mb(result.Bytes) + " MB) to " + CheckpointFiles.Root() + ".";
            return result;
        }

        var progress = new WriteProgress();
        try
        {
            progress.BeginWrite();
            // TODO(windows): Save() before the copy, so the database on disk is the model the user sees.
            if (!handler.Save("[Tekla MCP] checkpoint" + (string.IsNullOrWhiteSpace(comment) ? "" : ": " + comment!.Trim()), Environment.UserName))
            {
                result.Outcome = WriteOutcome.NotWritten;
                result.Message = "Tekla refused ModelHandler.Save(): no checkpoint was copied (close the drawing editor or any open dialog and retry).";
                return result;
            }
            var checkpoint = CopyCheckpoint(info, folder, "manual", comment, result.BalanceBefore);
            progress.Complete();
            result.Checkpoint = checkpoint;
            result.Files = checkpoint.Files;
            result.Bytes = checkpoint.Bytes;
            result.Outcome = WriteOutcome.Committed;
            result.Message = "Model saved, checkpoint '" + checkpoint.Id + "' copied to " + checkpoint.Folder + ".";
        }
        catch (Exception ex)
        {
            progress.Fail(ex);
            result.Outcome = progress.Outcome(true, 0, 1);
            result.Message = ErrorText.Flatten(ex);
        }
        return result;
    }

    private static CheckpointInfo CopyCheckpoint(TSM.ModelInfo info, string folder, string kind, string? comment, ModelBalance? balance)
    {
        var files = CheckpointFiles.Select(folder);
        var now = DateTime.Now;
        var root = CheckpointFiles.Root();
        var id = CheckpointFiles.NewId(now, kind);
        var target = CheckpointFiles.FolderFor(root, info.ModelName ?? "model", id);
        for (var n = 2; Directory.Exists(target); n++) target = CheckpointFiles.FolderFor(root, info.ModelName ?? "model", id + "-" + n);
        CheckpointFiles.Copy(folder, files, target);
        var checkpoint = new CheckpointInfo
        {
            Id = Path.GetFileName(target), Kind = kind, ModelName = info.ModelName ?? "", ModelPath = folder,
            CreatedAt = now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture), Comment = comment, Folder = target,
            Files = files.Count, Bytes = CheckpointFiles.SizeOf(target, files), Balance = balance,
        };
        CheckpointFiles.WriteManifest(checkpoint);
        return checkpoint;
    }

    public IReadOnlyList<CheckpointInfo> ListCheckpoints()
    {
        var info = GetConnectedModel().GetInfo();
        return CheckpointFiles.List(CheckpointFiles.Root(), info.ModelName ?? "", info.ModelPath ?? "");
    }

    public CheckpointResult RestoreCheckpoint(string checkpointId, bool discardUnsavedChanges, bool apply)
    {
        var model = GetConnectedModel();
        var info = model.GetInfo();
        var folder = info.ModelPath ?? "";
        var checkpoint = CheckpointFiles.List(CheckpointFiles.Root(), info.ModelName ?? "", folder)
                             .FirstOrDefault(c => string.Equals(c.Id, (checkpointId ?? "").Trim(), StringComparison.OrdinalIgnoreCase))
                         ?? throw new ArgumentException("No checkpoint '" + checkpointId + "' for the open model " + folder +
                                                        ". tekla_list_checkpoints lists them.");
        var handler = new TSM.ModelHandler();
        var result = new CheckpointResult
        {
            Operation = "restore_checkpoint", Applied = apply, Backend = BackendName, Checkpoint = checkpoint,
            ModelSavedBefore = handler.IsModelSaved(), Files = checkpoint.Files, Bytes = checkpoint.Bytes, Excluded = Exclusions(),
        };
        result.BalanceBefore = Balance(model, 15);
        if (result.ModelSavedBefore == false && !discardUnsavedChanges)
        {
            result.Outcome = WriteOutcome.NotWritten;
            result.Message = "The open model has unsaved changes, and a restore DISCARDS them. Save first (tekla_save_model) " +
                             "or create a checkpoint, or pass discardUnsavedChanges=true once the user agreed.";
            return result;
        }
        if (!apply)
        {
            result.Message = "Preview: apply=true copies the saved model to a pre-restore checkpoint, closes the model, puts back the " +
                             checkpoint.Files + " files of '" + checkpoint.Id + "' and opens the model again.";
            return result;
        }

        var progress = new WriteProgress();
        try
        {
            result.PreRestore = CopyCheckpoint(info, folder, "pre-restore", "before restoring " + checkpoint.Id, result.BalanceBefore);
            progress.BeginWrite();
            // TODO(windows): Close() then a file copy then Open() of the same folder — not yet run live.
            handler.Close();
            CheckpointFiles.Restore(checkpoint.Folder, folder);
            var opened = handler.Open(folder, false);
            var after = GetConnectedModel();
            var path = after.GetInfo().ModelPath ?? "";
            if (!ModelPaths.Same(path, folder))
                throw new InvalidOperationException("Open() returned " + opened + " and Tekla reports '" + path + "'. The files are restored; " +
                                                    "open " + folder + " in Tekla.");
            progress.Complete();
            result.BalanceAfter = Balance(after, 15);
            result.BalanceDelta = Core.Checkpoints.Balance.Compare(result.BalanceBefore, result.BalanceAfter);
            result.Outcome = WriteOutcome.Committed;
            result.Message = "Restored '" + checkpoint.Id + "'. The state before the restore is checkpoint '" + result.PreRestore.Id +
                             "' (" + result.PreRestore.Folder + ").";
        }
        catch (Exception ex)
        {
            progress.Fail(ex);
            result.Outcome = progress.Outcome(true, 0, 1);
            result.Message = ErrorText.Flatten(ex) +
                             (result.PreRestore != null ? " The model as it was saved before is in checkpoint '" + result.PreRestore.Id + "' (" +
                                                          result.PreRestore.Folder + ")." : " Nothing was changed.");
        }
        return result;
    }

    private static List<string> Exclusions() =>
        CheckpointFiles.ExcludedFolders.Select(f => f + "\\").Concat(CheckpointFiles.ExcludedExtensions.Select(e => "*" + e)).ToList();

    private static string Mb(long bytes) => Math.Round(bytes / 1048576.0, 1).ToString(CultureInfo.InvariantCulture);

    // ------------------------------------------------------------------ welds ----

    public WeldDeleteResult DeleteWeldsBetween(string partAGuid, string partBGuid, bool apply)
    {
        var model = GetConnectedModel();
        var a = SelectPart(model, partAGuid);
        var b = SelectPart(model, partBGuid);
        var result = new WeldDeleteResult { PartA = ModelGuid(a), PartB = ModelGuid(b) };
        var write = result.Write;
        write.Applied = apply;
        write.Backend = BackendName;

        bool Pair(TSM.BaseWeld w)
        {
            var main = ModelGuid(w.MainObject);
            var secondary = ModelGuid(w.SecondaryObject);
            return (Eq(main, result.PartA) && Eq(secondary, result.PartB)) || (Eq(main, result.PartB) && Eq(secondary, result.PartA));
        }

        var welds = WeldsOf(a).Concat(WeldsOf(b)).GroupBy(w => w.Identifier.ID).Select(g => g.First()).ToList();
        var pair = welds.Where(Pair).ToList();
        result.Welds = pair.Select(MapWeld).ToList();
        result.OtherWelds = welds.Where(w => !Pair(w)).Select(MapWeld).ToList();
        write.PlannedCount = pair.Count;
        if (pair.Count == 0) write.Message = "No weld joins these two parts.";
        if (!apply || pair.Count == 0) return result;

        var progress = new WriteProgress();
        try
        {
            foreach (var weld in pair)
            {
                progress.BeginWrite();
                // Delete the weld object itself, selected by its own identifier — never through a
                // part's weld enumerator (deleting via Part.GetWelds() took other welds with it).
                if (weld.Delete())
                    write.DeletedCount++;
                else
                    write.Errors.Add("Tekla refused to delete weld " + weld.Identifier.ID + ".");
            }
            model.CommitChanges();
            progress.Complete();
        }
        catch (Exception ex)
        {
            progress.Fail(ex);
            write.Errors.Add(ErrorText.Flatten(ex));
        }
        var left = new HashSet<int>(WeldsOf(a).Concat(WeldsOf(b)).Select(w => w.Identifier.ID));
        result.OtherWeldsLost = result.OtherWelds.Where(w => !left.Contains(w.Id)).Select(w => w.Guid.Length > 0 ? w.Guid : w.Id.ToString(CultureInfo.InvariantCulture)).ToList();
        if (result.OtherWeldsLost.Count > 0)
            result.Warnings.Add(result.OtherWeldsLost.Count + " other weld(s) of these parts disappeared with the delete: check them (Ctrl+Z undoes the delete).");
        write.Outcome = progress.Outcome(true, write.DeletedCount, write.Errors.Count);
        return result;
    }

    private static TSM.Part SelectPart(TSM.Model model, string guid)
    {
        if (!Guid.TryParse((guid ?? "").Trim(), out var g))
            throw new ArgumentException("'" + guid + "' is not a GUID.");
        return model.SelectModelObject(new TS.Identifier(g)) as TSM.Part
               ?? throw new ArgumentException("Part '" + guid + "' not found.");
    }

    private static IEnumerable<TSM.BaseWeld> WeldsOf(TSM.Part part) => Drain(part.GetWelds()).OfType<TSM.BaseWeld>();

    private static WeldInfo MapWeld(TSM.BaseWeld w)
    {
        var info = new WeldInfo
        {
            Guid = ModelGuid(w), Id = w.Identifier.ID, Type = w.GetType().Name,
            MainPartGuid = ModelGuid(w.MainObject), SecondaryPartGuid = ModelGuid(w.SecondaryObject),
        };
        try { info.SizeAbove = w.SizeAbove; info.SizeBelow = w.SizeBelow; } catch { /* informative */ }
        return info;
    }

    private static bool Eq(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
