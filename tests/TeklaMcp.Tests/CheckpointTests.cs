using System;
using System.IO;
using System.Linq;
using TeklaMcp.Core.Checkpoints;
using TeklaMcp.Core.Models;
using TeklaMcp.Mock;
using Xunit;

namespace TeklaMcp.Tests;

/// <summary>Fork lot 5: balance before/after, checkpoints, welds deleted by part pair.</summary>
public class CheckpointTests : IDisposable
{
    private readonly string _root;
    private readonly MockTeklaModelService _model = new MockTeklaModelService();

    public CheckpointTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "teklamcp-checkpoint-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    private void Write(string folder, string relative, string text)
    {
        var path = Path.Combine(folder, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    [Fact]
    public void Balance_delta_counts_and_weighs()
    {
        var before = new ModelBalance { Parts = 10, BoltGroups = 4, Welds = 3, WeightKg = 1000 };
        var after = new ModelBalance { Parts = 11, BoltGroups = 4, Welds = 2, WeightKg = 1035.2 };
        var delta = Balance.Compare(before, after);
        Assert.Equal(1, delta.Parts);
        Assert.Equal(-1, delta.Welds);
        Assert.Equal(35.2, delta.WeightKg!.Value, 1);
        Assert.True(delta.Changed);
        Assert.Contains("parts +1", delta.Summary);

        Assert.False(Balance.Compare(before, before).Changed);
        Assert.StartsWith("no change", Balance.Compare(before, before).Summary);
        var partial = Balance.Compare(before, new ModelBalance { Parts = 10, BoltGroups = 4, Welds = 3, WeightComplete = false });
        Assert.Null(partial.WeightKg);
        Assert.Contains("not compared", partial.Summary);
    }

    [Fact]
    public void A_checkpoint_copies_the_model_and_leaves_outputs_out()
    {
        var model = Path.Combine(_root, "Parking V5");
        Write(model, "Parking V5.db1", "db-1");
        Write(model, "attributes/standard.prt", "attr");
        Write(model, "drawings/A1.dg", "drawing");
        Write(model, "PlotFiles/A1.pdf", "pdf");
        Write(model, "logs/session.log", "log");
        Write(model, "Archi.ifc", "ifc");

        var files = CheckpointFiles.Select(model);
        Assert.Equal(new[] { "attributes" + Path.DirectorySeparatorChar + "standard.prt",
                             "drawings" + Path.DirectorySeparatorChar + "A1.dg", "Parking V5.db1" }, files);

        var copy = CheckpointFiles.FolderFor(Path.Combine(_root, "checkpoints"), "Parking V5", "20261220-100000");
        CheckpointFiles.Copy(model, files, copy);
        var info = new CheckpointInfo
        {
            Id = "20261220-100000", ModelName = "Parking V5", ModelPath = model, Folder = copy, Files = files.Count,
            Balance = new ModelBalance { Parts = 1973, BoltGroups = 740, Welds = 12, WeightKg = 268380.5 },
        };
        CheckpointFiles.WriteManifest(info);
        Assert.Throws<IOException>(() => CheckpointFiles.Copy(model, files, copy)); // never into a used folder

        var listed = Assert.Single(CheckpointFiles.List(Path.Combine(_root, "checkpoints"), "Parking V5", model));
        Assert.Equal(268380.5, listed.Balance!.WeightKg);
        Assert.Equal(740, listed.Balance.BoltGroups);
        Assert.Empty(CheckpointFiles.List(Path.Combine(_root, "checkpoints"), "Parking V5", Path.Combine(_root, "other")));

        // Work after the checkpoint: the database changes, a drawing appears, a plot file too.
        Write(model, "Parking V5.db1", "db-2");
        Write(model, "drawings/A2.dg", "new drawing");
        Write(model, "PlotFiles/A2.pdf", "new pdf");

        CheckpointFiles.Restore(copy, model);
        Assert.Equal("db-1", File.ReadAllText(Path.Combine(model, "Parking V5.db1")));
        Assert.False(File.Exists(Path.Combine(model, "drawings", "A2.dg")));
        Assert.True(File.Exists(Path.Combine(model, "PlotFiles", "A2.pdf")));  // outputs untouched
        Assert.True(File.Exists(Path.Combine(model, "Archi.ifc")));
        Assert.False(File.Exists(Path.Combine(model, CheckpointFiles.ManifestName)));
    }

    [Fact]
    public void Mock_checkpoint_then_restore_brings_the_model_back()
    {
        var before = _model.GetModelBalance(10);
        Assert.True(before.Parts > 0 && before.BoltGroups > 0 && before.Welds > 0);

        var preview = _model.CreateCheckpoint("before shift", false);
        Assert.Null(preview.Checkpoint);
        Assert.Empty(_model.ListCheckpoints());

        var created = _model.CreateCheckpoint("before shift", true);
        Assert.Equal("committed", created.Outcome);
        var id = created.Checkpoint!.Id;

        var column = _model.FindObjects(new ObjectQuery(), 100000).First(o => o.Name == "COLUMN");
        var columnTop = column.EndZ!.Value;
        _model.ShiftStructure(new ShiftRequest
        {
            Vector = new Point3D(0, 0, 300), Apply = true,
            Fixed = StructureToolsTests.Filter("name:BASE PLATE"), Stretch = StructureToolsTests.Filter("name:COLUMN"),
        });
        _model.MarkUnsaved();
        Assert.NotEqual(before.WeightKg, _model.GetModelBalance(10).WeightKg);

        var refused = _model.RestoreCheckpoint(id, false, true);
        Assert.Equal("not_written", refused.Outcome);

        var restored = _model.RestoreCheckpoint(id, true, true);
        Assert.Equal("committed", restored.Outcome);
        Assert.NotNull(restored.PreRestore);
        Assert.Equal(before.WeightKg, _model.GetModelBalance(10).WeightKg);
        Assert.Equal(columnTop, _model.GetObjectByGuid(column.Guid)!.EndZ!.Value, 3);
        Assert.Equal(2, _model.ListCheckpoints().Count);
        Assert.Throws<ArgumentException>(() => _model.RestoreCheckpoint("nope", true, false));
    }

    [Fact]
    public void Welds_between_a_pair_go_and_the_other_welds_of_the_parts_stay()
    {
        var all = _model.FindObjects(new ObjectQuery(), 100000).ToList();
        var column = all.First(o => o.Name == "COLUMN");
        var plate = all.Where(o => o.Name == "BASE PLATE")
            .OrderBy(p => Math.Abs((p.CenterX ?? 0) - (column.StartX ?? 0)) + Math.Abs((p.CenterY ?? 0) - (column.StartY ?? 0))).First();
        var welds = _model.GetModelBalance(10).Welds;

        var preview = _model.DeleteWeldsBetween(plate.Guid, column.Guid, false);
        Assert.Single(preview.Welds);
        Assert.NotEmpty(preview.OtherWelds); // the column's weld to its beam
        Assert.Equal(welds, _model.GetModelBalance(10).Welds);

        var deleted = _model.DeleteWeldsBetween(plate.Guid, column.Guid, true);
        Assert.Equal(1, deleted.Write.DeletedCount);
        Assert.Empty(deleted.OtherWeldsLost);
        Assert.Equal(welds - 1, _model.GetModelBalance(10).Welds);
        Assert.Empty(_model.DeleteWeldsBetween(plate.Guid, column.Guid, false).Welds);
        Assert.Throws<ArgumentException>(() => _model.DeleteWeldsBetween("nope", column.Guid, false));
    }
}
