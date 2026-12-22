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

    public int MaxParts { get; set; } = 5000;

    /// <summary>Pairs whose two parts BOTH match one of these are skipped (e.g. wood against wood). Kinds: name, class, material.</summary>
    public List<PartFamily> SkipBetween { get; set; } = new List<PartFamily>();

    /// <summary>Pairs with at least one part matching come first. Kinds: name, class, material.</summary>
    public List<PartFamily> Priority { get; set; } = new List<PartFamily>();

    /// <summary>Index in the ordered list of candidate pairs to resume from (the previous page's nextCursor).</summary>
    public int Cursor { get; set; }

    /// <summary>Pairs tested with rays in this page; the rest go to the next page.</summary>
    public int MaxPairs { get; set; } = 1000;

    /// <summary>Overlap needs at least this many rays, on one axis, with common material deeper than the tolerance.</summary>
    public int MinConfirmingRays { get; set; } = 2;

    /// <summary>Budget for the exact tests, checked between pairs (a single remoting call is not bounded).</summary>
    public double MaxSeconds { get; set; } = 40;

    public int MaxResults { get; set; } = 200;
}

public sealed class ClashFinding
{
    /// <summary>overlap | contact | clear | linked.</summary>
    public string Kind { get; set; } = "";
    public string PartAGuid { get; set; } = "";
    public string PartAName { get; set; } = "";
    public string PartAProfile { get; set; } = "";
    public string PartBGuid { get; set; } = "";
    public string PartBName { get; set; } = "";
    public string PartBProfile { get; set; } = "";

    /// <summary>Depth of the overlap: the largest common length along the decisive axis (mm).</summary>
    public double? DepthMm { get; set; }

    /// <summary>Largest common length of A and B along rays parallel to the frame part's own x, y and z axes (mm).</summary>
    public Point3D? DepthByAxis { get; set; }

    /// <summary>The decisive axis (global unit vector): an axis of the smaller part, thinnest side of the overlap first.</summary>
    public Point3D? DepthDirection { get; set; }

    /// <summary>GUID of the part whose own axes the rays followed (the smaller of the two).</summary>
    public string FramePartGuid { get; set; } = "";

    /// <summary>Rays on the decisive axis with common material deeper than the tolerance.</summary>
    public int ConfirmingRays { get; set; }

    /// <summary>Why the pair is classified so, when it is not obvious (one ray only, oriented boxes apart…).</summary>
    public string? Note { get; set; }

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
    /// <summary>Pairs whose global boxes meet, after skipBetween, over all pages.</summary>
    public int CandidatePairs { get; set; }
    public int Overlaps { get; set; }
    public int Contacts { get; set; }
    /// <summary>Box overlaps the rays found clear: false alarms of the box filter.</summary>
    public int Clear { get; set; }
    /// <summary>Box overlaps whose ORIENTED boxes are apart: clear without a ray.</summary>
    public int ClearByOrientedBoxes { get; set; }
    public int Linked { get; set; }
    /// <summary>Pairs left out by skipBetween.</summary>
    public int Skipped { get; set; }
    /// <summary>Pairs tested with rays in this page.</summary>
    public int Tested { get; set; }
    /// <summary>Candidate pairs after this page, for the next pages.</summary>
    public int Unchecked { get; set; }
    public int Cursor { get; set; }
    /// <summary>Where the next page starts; null when every candidate pair has been handled.</summary>
    public int? NextCursor { get; set; }
    public int Rays { get; set; }
    public List<ClashFinding> Findings { get; set; } = new List<ClashFinding>();
    public bool Truncated { get; set; }
    public List<string> Warnings { get; set; } = new List<string>();
    public string Backend { get; set; } = "";
    public string Source { get; set; } = "";
    public double ElapsedSeconds { get; set; }

    /// <summary>Solid.Intersect calls (one per part per ray; B is skipped when the ray misses A).</summary>
    public int IntersectCalls { get; set; }

    /// <summary>Axes that got a fine grid after the coarse one.</summary>
    public int RefinedAxes { get; set; }

    /// <summary>Where the page's time went.</summary>
    public ClashTimings Timings { get; set; } = new ClashTimings();
}

/// <summary>Time per stage of a clash page (s). Solid reads are counted apart from the stage that triggered them.</summary>
public sealed class ClashTimings
{
    /// <summary>Reading the parts and their global boxes (backend).</summary>
    public double BoxesSeconds { get; set; }
    /// <summary>Candidate pairs: sweep, skipBetween, ordering.</summary>
    public double CandidatesSeconds { get; set; }
    /// <summary>Bolt groups and welds of the candidate parts.</summary>
    public double LinksSeconds { get; set; }
    /// <summary>GetSolid() calls (live) and how many.</summary>
    public double SolidsSeconds { get; set; }
    public int SolidsRead { get; set; }
    /// <summary>Oriented boxes: the solids' vertices projected on the part axes, plus the separating axis tests (solid reads excluded).</summary>
    public double OrientedBoxesSeconds { get; set; }
    /// <summary>Rays: Solid.Intersect and classification (solid reads excluded).</summary>
    public double RaysSeconds { get; set; }
}
