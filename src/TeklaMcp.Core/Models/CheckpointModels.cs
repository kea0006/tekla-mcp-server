using System.Collections.Generic;

namespace TeklaMcp.Core.Models;

// DTOs behind fork lot 5: model balance before/after, checkpoints, weld deletion by part pair.

/// <summary>What the model holds: counts and total weight, to compare before and after a change.</summary>
public sealed class ModelBalance
{
    public int Parts { get; set; }
    public int BoltGroups { get; set; }
    public int Welds { get; set; }
    /// <summary>Sum of the parts' WEIGHT report property (kg); null when it could not be read in time.</summary>
    public double? WeightKg { get; set; }
    /// <summary>False when the time budget ran out before every part was weighed.</summary>
    public bool WeightComplete { get; set; } = true;
    public int WeighedParts { get; set; }
    public double Seconds { get; set; }
    public string TakenAt { get; set; } = "";
    public string Backend { get; set; } = "";
    public string? Message { get; set; }
}

/// <summary>After minus before.</summary>
public sealed class BalanceDelta
{
    public int Parts { get; set; }
    public int BoltGroups { get; set; }
    public int Welds { get; set; }
    /// <summary>Null when one of the two weights is incomplete.</summary>
    public double? WeightKg { get; set; }
    public bool Changed { get; set; }
    /// <summary>One line, e.g. "parts +2, bolt groups 0, welds -1, weight +35.2 kg".</summary>
    public string Summary { get; set; } = "";
}

/// <summary>A saved copy of the model folder to come back to.</summary>
public sealed class CheckpointInfo
{
    public string Id { get; set; } = "";
    /// <summary>"manual" or "pre-restore" (taken automatically before a restore).</summary>
    public string Kind { get; set; } = "manual";
    public string ModelName { get; set; } = "";
    public string ModelPath { get; set; } = "";
    public string CreatedAt { get; set; } = "";
    public string? Comment { get; set; }
    /// <summary>Folder holding the copy.</summary>
    public string Folder { get; set; } = "";
    public int Files { get; set; }
    public long Bytes { get; set; }
    public ModelBalance? Balance { get; set; }
}

public sealed class CheckpointResult
{
    /// <summary>"create_checkpoint" or "restore_checkpoint".</summary>
    public string Operation { get; set; } = "";
    public bool Applied { get; set; }
    public string Outcome { get; set; } = WriteOutcome.Planned;
    public WriteTarget? Target { get; set; }
    public CheckpointInfo? Checkpoint { get; set; }
    /// <summary>Restore only: the copy of the model taken just before it was overwritten.</summary>
    public CheckpointInfo? PreRestore { get; set; }
    public bool? ModelSavedBefore { get; set; }
    /// <summary>Files the copy would hold / held, and their size.</summary>
    public int Files { get; set; }
    public long Bytes { get; set; }
    /// <summary>Folders and file types left out of the copy (outputs, reference files).</summary>
    public List<string> Excluded { get; set; } = new List<string>();
    public ModelBalance? BalanceBefore { get; set; }
    public ModelBalance? BalanceAfter { get; set; }
    public BalanceDelta? BalanceDelta { get; set; }
    public string? Message { get; set; }
    public List<string> Warnings { get; set; } = new List<string>();
    public string Backend { get; set; } = "";
}

public sealed class WeldInfo
{
    public string Guid { get; set; } = "";
    public int Id { get; set; }
    /// <summary>Weld or PolygonWeld.</summary>
    public string Type { get; set; } = "";
    public string MainPartGuid { get; set; } = "";
    public string SecondaryPartGuid { get; set; } = "";
    public double? SizeAbove { get; set; }
    public double? SizeBelow { get; set; }
}

/// <summary>Welds between exactly one pair of parts, deleted without touching the parts' other welds.</summary>
public sealed class WeldDeleteResult
{
    public WriteResult Write { get; set; } = new WriteResult { Operation = "delete_welds" };
    public string PartA { get; set; } = "";
    public string PartB { get; set; } = "";
    /// <summary>The welds joining A and B (either way round): the ones deleted with apply=true.</summary>
    public List<WeldInfo> Welds { get; set; } = new List<WeldInfo>();
    /// <summary>The other welds of A and B, which must survive.</summary>
    public List<WeldInfo> OtherWelds { get; set; } = new List<WeldInfo>();
    /// <summary>After apply: other welds that disappeared anyway (a cascade) — should be empty.</summary>
    public List<string> OtherWeldsLost { get; set; } = new List<string>();
    public List<string> Warnings { get; set; } = new List<string>();
}
