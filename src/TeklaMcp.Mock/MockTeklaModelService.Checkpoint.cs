using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using TeklaMcp.Core;
using TeklaMcp.Core.Checkpoints;
using TeklaMcp.Core.Models;
using TeklaMcp.Core.Structure;

namespace TeklaMcp.Mock;

/// <summary>Fork lot 5 on the mock: balance, in-memory checkpoints, welds between part pairs.</summary>
public sealed partial class MockTeklaModelService
{
    private sealed class MockWeld
    {
        public string Guid = "";
        public int Id;
        public string Main = "";
        public string Secondary = "";
    }

    private sealed class MockSnapshot
    {
        public CheckpointInfo Info = new CheckpointInfo();
        public List<ModelObjectInfo> Objects = new List<ModelObjectInfo>();
        public Dictionary<string, Dictionary<string, string>> Udas = new Dictionary<string, Dictionary<string, string>>();
        public List<MockBoltGroup> BoltGroups = new List<MockBoltGroup>();
        public List<ShiftChild> Fittings = new List<ShiftChild>();
        public List<MockWeld> Welds = new List<MockWeld>();
        public Point3D ArchStart = new Point3D(), ArchApex = new Point3D(), ArchEnd = new Point3D();
    }

    private List<MockWeld>? _welds;
    private readonly List<MockSnapshot> _checkpoints = new List<MockSnapshot>();

    /// <summary>One weld per column to its base plate, one per column to the beam on its head.</summary>
    private List<MockWeld> Welds()
    {
        if (_welds != null) return _welds;
        _welds = new List<MockWeld>();
        var plates = _objects.Where(o => o.Name == "BASE PLATE").ToList();
        var id = 70000;
        foreach (var group in BoltGroups().Where(g => g.Guid.StartsWith("bbbbbbbb", StringComparison.Ordinal) && g.Parts.Count == 2))
        {
            var column = _objects.First(o => Eq(o.Guid, group.Parts[0]));
            var plate = plates.OrderBy(p => Math.Abs((p.CenterX ?? 0) - (column.StartX ?? 0)) + Math.Abs((p.CenterY ?? 0) - (column.StartY ?? 0)))
                .FirstOrDefault();
            if (plate != null)
                _welds.Add(new MockWeld { Guid = "wwwwwwww-0000-0000-0000-" + id.ToString("D12"), Id = id++, Main = column.Guid, Secondary = plate.Guid });
            _welds.Add(new MockWeld { Guid = "wwwwwwww-0000-0000-0000-" + id.ToString("D12"), Id = id++, Main = column.Guid, Secondary = group.Parts[1] });
        }
        return _welds;
    }

    // ------------------------------------------------------------------ balance ----

    public ModelBalance GetModelBalance(double maxSeconds)
    {
        var parts = MockParts().ToList();
        return new ModelBalance
        {
            Parts = parts.Count,
            BoltGroups = BoltGroups().Count,
            Welds = Welds().Count,
            WeightKg = Math.Round(parts.Sum(o => o.WeightKg ?? 0), 1),
            WeighedParts = parts.Count,
            WeightComplete = true,
            TakenAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
            Backend = BackendName,
        };
    }

    // ------------------------------------------------------------------ checkpoints ----

    public CheckpointResult CreateCheckpoint(string? comment, bool apply)
    {
        var result = new CheckpointResult
        {
            Operation = "create_checkpoint", Applied = apply, Backend = BackendName, ModelSavedBefore = _modelSaved,
            Files = 1, Bytes = _objects.Count * 512L, Excluded = DescribeExclusions(),
            BalanceBefore = GetModelBalance(10),
        };
        if (!apply)
        {
            result.Message = (_modelSaved ? "" : "The model has unsaved changes: apply=true SAVES them first. ") +
                             "Mock: the checkpoint is kept in memory.";
            return result;
        }
        _modelSaved = true;
        var snapshot = TakeSnapshot("manual", comment);
        result.Checkpoint = snapshot.Info;
        result.Outcome = WriteOutcome.Committed;
        result.Message = "Mock: checkpoint kept in memory (lost when the server stops).";
        return result;
    }

    private MockSnapshot TakeSnapshot(string kind, string? comment)
    {
        BoltGroups();
        Welds();
        var now = DateTime.Now;
        var id = CheckpointFiles.NewId(now, kind);
        while (_checkpoints.Any(c => c.Info.Id == id)) id += "x";
        var snapshot = new MockSnapshot
        {
            Info = new CheckpointInfo
            {
                Id = id, Kind = kind, ModelName = _modelName, ModelPath = _modelPath,
                CreatedAt = now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture), Comment = comment,
                Folder = "mock://checkpoints/" + id, Files = 1, Bytes = _objects.Count * 512L, Balance = GetModelBalance(10),
            },
            Objects = _objects.Select(CloneObject).ToList(),
            Udas = _udasByGuid.ToDictionary(kv => kv.Key, kv => new Dictionary<string, string>(kv.Value, StringComparer.OrdinalIgnoreCase),
                StringComparer.OrdinalIgnoreCase),
            BoltGroups = _boltGroups!.Select(g => new MockBoltGroup { Guid = g.Guid, Parts = g.Parts.ToList(), Positions = g.Positions.Select(Vec.Copy).ToList() }).ToList(),
            Fittings = _fittings!.Select(f => new ShiftChild { Guid = f.Guid, FatherGuid = f.FatherGuid, Kind = f.Kind, Position = Vec.Copy(f.Position) }).ToList(),
            Welds = _welds!.Select(w => new MockWeld { Guid = w.Guid, Id = w.Id, Main = w.Main, Secondary = w.Secondary }).ToList(),
            ArchStart = Vec.Copy(_archStart), ArchApex = Vec.Copy(_archApex), ArchEnd = Vec.Copy(_archEnd),
        };
        _checkpoints.Add(snapshot);
        return snapshot;
    }

    public IReadOnlyList<CheckpointInfo> ListCheckpoints() =>
        _checkpoints.Where(c => ModelPaths.Same(c.Info.ModelPath, _modelPath))
            .Select(c => c.Info).OrderByDescending(i => i.Id, StringComparer.Ordinal).ToList();

    public CheckpointResult RestoreCheckpoint(string checkpointId, bool discardUnsavedChanges, bool apply)
    {
        var snapshot = _checkpoints.FirstOrDefault(c => c.Info.Id == (checkpointId ?? "").Trim() && ModelPaths.Same(c.Info.ModelPath, _modelPath))
                       ?? throw new ArgumentException("No checkpoint '" + checkpointId + "' for the open model. tekla_list_checkpoints lists them.");
        var result = new CheckpointResult
        {
            Operation = "restore_checkpoint", Applied = apply, Backend = BackendName, ModelSavedBefore = _modelSaved,
            Checkpoint = snapshot.Info, BalanceBefore = GetModelBalance(10), Files = 1, Bytes = snapshot.Info.Bytes,
            Excluded = DescribeExclusions(),
        };
        if (!_modelSaved && !discardUnsavedChanges)
        {
            result.Outcome = WriteOutcome.NotWritten;
            result.Message = "The open model has unsaved changes, and a restore DISCARDS them. Save first, or pass " +
                             "discardUnsavedChanges=true once the user agreed.";
            return result;
        }
        if (!apply)
        {
            result.Message = "Preview: apply=true copies the current saved model to a pre-restore checkpoint, then brings back '" +
                             snapshot.Info.Id + "'.";
            return result;
        }
        result.PreRestore = TakeSnapshot("pre-restore", "before restoring " + snapshot.Info.Id).Info;
        _objects.Clear();
        _objects.AddRange(snapshot.Objects.Select(CloneObject));
        _udasByGuid.Clear();
        foreach (var kv in snapshot.Udas) _udasByGuid[kv.Key] = new Dictionary<string, string>(kv.Value, StringComparer.OrdinalIgnoreCase);
        _boltGroups = snapshot.BoltGroups.Select(g => new MockBoltGroup { Guid = g.Guid, Parts = g.Parts.ToList(), Positions = g.Positions.Select(Vec.Copy).ToList() }).ToList();
        _fittings = snapshot.Fittings.Select(f => new ShiftChild { Guid = f.Guid, FatherGuid = f.FatherGuid, Kind = f.Kind, Position = Vec.Copy(f.Position) }).ToList();
        _welds = snapshot.Welds.Select(w => new MockWeld { Guid = w.Guid, Id = w.Id, Main = w.Main, Secondary = w.Secondary }).ToList();
        _archStart = Vec.Copy(snapshot.ArchStart);
        _archApex = Vec.Copy(snapshot.ArchApex);
        _archEnd = Vec.Copy(snapshot.ArchEnd);
        _modelSaved = true;
        result.BalanceAfter = GetModelBalance(10);
        result.BalanceDelta = Balance.Compare(result.BalanceBefore!, result.BalanceAfter);
        result.Outcome = WriteOutcome.Committed;
        result.Message = "Restored '" + snapshot.Info.Id + "'. The state before the restore is checkpoint '" + result.PreRestore.Id + "'.";
        return result;
    }

    private static List<string> DescribeExclusions() =>
        CheckpointFiles.ExcludedFolders.Select(f => f + "\\").Concat(CheckpointFiles.ExcludedExtensions.Select(e => "*" + e)).ToList();

    // ------------------------------------------------------------------ welds ----

    public WeldDeleteResult DeleteWeldsBetween(string partAGuid, string partBGuid, bool apply)
    {
        var a = (partAGuid ?? "").Trim();
        var b = (partBGuid ?? "").Trim();
        foreach (var g in new[] { a, b })
            if (!_objects.Any(o => Eq(o.Guid, g) && PartTypeNames.Contains(o.Type)))
                throw new ArgumentException("Part '" + g + "' not found.");
        bool Pair(MockWeld w) => (Eq(w.Main, a) && Eq(w.Secondary, b)) || (Eq(w.Main, b) && Eq(w.Secondary, a));
        bool Touches(MockWeld w) => Eq(w.Main, a) || Eq(w.Main, b) || Eq(w.Secondary, a) || Eq(w.Secondary, b);
        WeldInfo Map(MockWeld w) => new WeldInfo { Guid = w.Guid, Id = w.Id, Type = "Weld", MainPartGuid = w.Main, SecondaryPartGuid = w.Secondary, SizeAbove = 6 };

        var result = new WeldDeleteResult { PartA = a, PartB = b };
        var welds = Welds();
        result.Welds = welds.Where(Pair).Select(Map).ToList();
        result.OtherWelds = welds.Where(w => Touches(w) && !Pair(w)).Select(Map).ToList();
        var write = result.Write;
        write.Applied = apply;
        write.Backend = BackendName;
        write.PlannedCount = result.Welds.Count;
        if (result.Welds.Count == 0)
            write.Message = "No weld joins these two parts.";
        if (!apply || result.Welds.Count == 0) return result;

        foreach (var w in welds.Where(Pair).ToList())
        {
            welds.Remove(w);
            write.DeletedCount++;
        }
        var still = new HashSet<string>(welds.Select(w => w.Guid), StringComparer.OrdinalIgnoreCase);
        result.OtherWeldsLost = result.OtherWelds.Where(w => !still.Contains(w.Guid)).Select(w => w.Guid).ToList();
        _modelSaved = false;
        return result;
    }
}
