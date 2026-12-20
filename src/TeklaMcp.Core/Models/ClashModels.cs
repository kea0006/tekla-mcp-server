using System.Collections.Generic;

namespace TeklaMcp.Core.Models;

/// <summary>Lot 6: clash check with an exact confirmation of every box overlap.</summary>
public sealed class ClashRequest
{
    /// <summary>Parts to check.</summary>
    public PartFilter GroupA { get; set; } = new PartFilter();

    /// <summary>Parts to check A against; empty = A against itself.</summary>
    public PartFilter GroupB { get; set; } = new PartFilter();

    /// <summary>Overlaps up to this depth, and gaps up to it, are contacts (mm).</summary>
    public double ToleranceMm { get; set; } = 1;

    /// <summary>Rays per side of the grid cast along each axis through a box overlap (N×N per axis).</summary>
    public int RaysPerSide { get; set; } = 5;

    /// <summary>Report pairs joined by a bolt group or a weld (classified "linked" and not tested otherwise).</summary>
    public bool IncludeLinked { get; set; }

    /// <summary>Report box overlaps the exact test found clear (false alarms of the fast filter).</summary>
    public bool IncludeClear { get; set; }

    public int MaxParts { get; set; } = 2000;

    /// <summary>Box-overlap pairs tested exactly, deepest box overlap first; the rest are "unchecked".</summary>
    public int MaxPairs { get; set; } = 300;

    /// <summary>Budget for the exact tests, checked between pairs (a single remoting call is not bounded).</summary>
    public double MaxSeconds { get; set; } = 40;

    public int MaxResults { get; set; } = 200;
}

public sealed class ClashFinding
{
    /// <summary>overlap | contact | clear | linked | unchecked.</summary>
    public string Kind { get; set; } = "";
    public string PartAGuid { get; set; } = "";
    public string PartAName { get; set; } = "";
    public string PartAProfile { get; set; } = "";
    public string PartBGuid { get; set; } = "";
    public string PartBName { get; set; } = "";
    public string PartBProfile { get; set; } = "";

    /// <summary>Exact depth: the smallest of the per-axis depths that found steel of both parts (mm).</summary>
    public double? DepthMm { get; set; }

    /// <summary>Largest common length of A and B along rays parallel to X, Y and Z (mm).</summary>
    public Point3D? DepthByAxis { get; set; }

    /// <summary>The fast filter's estimate: smallest extent of the two boxes' intersection (mm).</summary>
    public double BoxOverlapMm { get; set; }

    /// <summary>Smallest gap found between the two solids along a ray (contacts and clear pairs, mm).</summary>
    public double? GapMm { get; set; }

    /// <summary>Middle of the deepest common stretch (overlap) or of the closest approach.</summary>
    public Point3D? At { get; set; }

    /// <summary>What joins the parts when Kind is linked ("bolt group …", "weld …").</summary>
    public string? Link { get; set; }

    /// <summary>Rays that crossed both solids.</summary>
    public int RaysThroughBoth { get; set; }
}

public sealed class ClashResult
{
    public int Parts { get; set; }
    /// <summary>Pairs whose boxes overlap (the fast filter).</summary>
    public int CandidatePairs { get; set; }
    public int Overlaps { get; set; }
    public int Contacts { get; set; }
    /// <summary>Box overlaps the exact test found clear: false alarms of the fast filter.</summary>
    public int Clear { get; set; }
    public int Linked { get; set; }
    /// <summary>Box overlaps not tested exactly (maxPairs or maxSeconds reached).</summary>
    public int Unchecked { get; set; }
    public int Rays { get; set; }
    public List<ClashFinding> Findings { get; set; } = new List<ClashFinding>();
    public bool Truncated { get; set; }
    public List<string> Warnings { get; set; } = new List<string>();
    public string Backend { get; set; } = "";
    public string Source { get; set; } = "";
    public double ElapsedSeconds { get; set; }
}
