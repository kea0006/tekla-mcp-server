using System.Collections.Generic;
using System.Linq;

namespace TeklaMcp.Core.Models;

/// <summary>
/// Which parts a check reads. Name is matched EXACTLY (case-insensitive) unless it holds '*'
/// wildcards ("NOUE*"); several names are separated by commas ("NOUE CENTRALE,RIVE"). Class is
/// exact, Profile a substring — as in the other filter tools.
/// </summary>
public sealed class CheckPartFilter
{
    public string? Name { get; set; }
    public string? Class { get; set; }
    public string? Profile { get; set; }
    public List<string> Guids { get; set; } = new List<string>();
    public bool UseSelection { get; set; }

    public bool IsEmpty =>
        string.IsNullOrWhiteSpace(Name) && string.IsNullOrWhiteSpace(Class) &&
        string.IsNullOrWhiteSpace(Profile) && Guids.Count == 0 && !UseSelection;

    /// <summary>The comma-separated name patterns, trimmed; empty when there is no name filter.</summary>
    public static List<string> SplitNames(string? names) =>
        (names ?? "").Split(',').Select(n => n.Trim()).Where(n => n.Length > 0)
            .Distinct(System.StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>Any of the comma-separated patterns matches: exact (case-insensitive) or '*' wildcard.</summary>
    public static bool NameMatches(string? patterns, string? name)
    {
        var list = SplitNames(patterns);
        return list.Count == 0 || list.Any(p => PatternMatches(p, name));
    }

    private static bool PatternMatches(string pattern, string? name)
    {
        var p = pattern.Trim().ToUpperInvariant();
        var n = (name ?? "").Trim().ToUpperInvariant();
        if (p.IndexOf('*') < 0) return p == n;
        var parts = p.Split('*');
        var pos = 0;
        for (var i = 0; i < parts.Length; i++)
        {
            var piece = parts[i];
            if (piece.Length == 0) continue;
            if (i == 0)
            {
                if (!n.StartsWith(piece, System.StringComparison.Ordinal)) return false;
                pos = piece.Length;
                continue;
            }
            if (i == parts.Length - 1)
                return n.Length - piece.Length >= pos && n.EndsWith(piece, System.StringComparison.Ordinal);
            var at = n.IndexOf(piece, pos, System.StringComparison.Ordinal);
            if (at < 0) return false;
            pos = at + piece.Length;
        }
        return true;
    }

    /// <summary>The longest literal piece of one name pattern — a cheap backend pre-filter.</summary>
    public static string? NameFragment(string? pattern) =>
        string.IsNullOrWhiteSpace(pattern) ? null
            : pattern!.Trim().Split('*').OrderByDescending(s => s.Length).FirstOrDefault(s => s.Length > 0);

    public override string ToString()
    {
        var bits = new List<string>();
        if (!string.IsNullOrWhiteSpace(Name)) bits.Add("name=" + Name!.Trim());
        if (!string.IsNullOrWhiteSpace(Class)) bits.Add("class=" + Class!.Trim());
        if (!string.IsNullOrWhiteSpace(Profile)) bits.Add("profile~" + Profile!.Trim());
        if (Guids.Count > 0) bits.Add(Guids.Count + " GUID(s)");
        if (UseSelection) bits.Add("selection");
        return bits.Count == 0 ? "(no filter)" : string.Join(", ", bits);
    }
}

/// <summary>Arguments of <c>tekla_check_member_ends</c>.</summary>
public sealed class MemberEndCheckRequest
{
    public CheckPartFilter Members { get; set; } = new CheckPartFilter();
    public CheckPartFilter Supports { get; set; } = new CheckPartFilter();

    /// <summary>Gap/overlap/overhang below this are ignored, mm.</summary>
    public double ToleranceMm { get; set; } = 1.0;

    /// <summary>An end farther than this from every support is reported as resting on nothing, mm.</summary>
    public double SearchDistanceMm { get; set; } = 300.0;

    /// <summary>Out-of-plumb of the end face across its width/height above this is a defect, mm.</summary>
    public double PlumbToleranceMm { get; set; } = 2.0;

    /// <summary>Also look for members passing through a support or a neighbouring member.</summary>
    public bool CheckCrossings { get; set; } = true;

    /// <summary>
    /// Level of the member's top against the support's top, for ends meeting a support side:
    /// "above" (default: only a member top rising above the support top), "both", "off".
    /// </summary>
    public string LevelCheck { get; set; } = "above";

    /// <summary>Cap on members and on supports read (each is one GetSolid()).</summary>
    public int MaxParts { get; set; } = 300;

    /// <summary>Also list ends without any defect.</summary>
    public bool IncludeOkEnds { get; set; }
}

/// <summary>One end to rework: its defects gathered, worst first, with ONE proposed cut (a proposal, never applied by the check).</summary>
public sealed class MemberEndAction
{
    public string MemberGuid { get; set; } = "";
    public string? MemberName { get; set; }
    public string? AssemblyPos { get; set; }
    /// <summary>start | end.</summary>
    public string End { get; set; } = "";
    public string? SupportGuid { get; set; }
    public string? SupportName { get; set; }
    /// <summary>Worst severity among the defects of this end.</summary>
    public string Severity { get; set; } = "";
    /// <summary>The defects of this end, worst first, one line each.</summary>
    public List<string> Findings { get; set; } = new List<string>();
    public MemberEndFix? Fix { get; set; }
}

/// <summary>
/// A cut proposed for one defect, as arguments of <c>tekla_fit_to_part</c> (which previews by default).
/// A proposal, not a decision: nothing is written by the check.
/// </summary>
public sealed class MemberEndFix
{
    public string Tool { get; set; } = "tekla_fit_to_part";
    public string PartGuid { get; set; } = "";
    public string AgainstGuid { get; set; } = "";
    /// <summary>start | end.</summary>
    public string End { get; set; } = "";
    /// <summary>square (cut perpendicular to the member) or parallel (cut along the support face).</summary>
    public string Mode { get; set; } = "square";
    public double GapMm { get; set; }
    /// <summary>One line: what the cut does and why this mode.</summary>
    public string Text { get; set; } = "";
}
/// <summary>One defect found at a member end, or between a member and another part.</summary>
public sealed class MemberEndDefect
{
    /// <summary>high (≥ 20 mm), medium (≥ 5 mm), low; info = a remark, not a fault (open_flank).</summary>
    public string Severity { get; set; } = "";

    /// <summary>gap | overlap | void | level | not_plumb | open_flank | crosses | no_support | no_end_face.</summary>
    public string Kind { get; set; } = "";

    /// <summary>The size of the defect in mm (gap, overlap depth, overhang, out-of-plumb, penetration, distance).</summary>
    public double? ValueMm { get; set; }

    /// <summary>void: share of the end face that bears on nothing, %.</summary>
    public double? Percent { get; set; }

    /// <summary>not_plumb: angle between the end face and the support face, degrees.</summary>
    public double? Degrees { get; set; }

    /// <summary>level: member top minus support top, mm — positive above, negative below.</summary>
    public double? LevelMm { get; set; }

    /// <summary>crosses: overlapping volume, cm³ (estimate).</summary>
    public double? VolumeCm3 { get; set; }

    public string MemberGuid { get; set; } = "";
    public string MemberName { get; set; } = "";
    public string MemberProfile { get; set; } = "";
    public string? MemberAssemblyPos { get; set; }

    /// <summary>start | end of the member's reference line; null for crossings.</summary>
    public string? End { get; set; }

    /// <summary>Where: centre of the end face, or of the overlap (global mm).</summary>
    public Point3D? Location { get; set; }

    public string? OtherGuid { get; set; }
    public string? OtherName { get; set; }

    /// <summary>The cut proposed for this defect; null when the check has none to offer.</summary>
    public MemberEndFix? Fix { get; set; }

    /// <summary>One-line description with the values.</summary>
    public string Text { get; set; } = "";
}

/// <summary>Measured values of one member end (listed with includeOkEnds).</summary>
public sealed class MemberEndReport
{
    public string MemberGuid { get; set; } = "";
    public string MemberName { get; set; } = "";
    public string End { get; set; } = "";
    public Point3D? Location { get; set; }
    public string? SupportGuid { get; set; }
    public string? SupportName { get; set; }

    /// <summary>Smallest signed distance from the end face to the support: + gap, − overlap.</summary>
    public double? ClearanceMm { get; set; }
    public double? OverhangMm { get; set; }
    public double? VoidPercent { get; set; }
    public double? OutOfPlumbMm { get; set; }

    /// <summary>Member top minus support top, mm (ends meeting a support side).</summary>
    public double? LevelMm { get; set; }

    /// <summary>The end meets the support's profile envelope with no steel right behind (open flank of an H/U).</summary>
    public bool OpenFlank { get; set; }
    public double? AngleDegrees { get; set; }
    public bool Ok { get; set; }
}

public sealed class MemberEndCheckResult
{
    public string Backend { get; set; } = "";
    public string Members { get; set; } = "";
    public string Supports { get; set; } = "";
    public int MembersFound { get; set; }
    public int MembersChecked { get; set; }
    public int SupportsFound { get; set; }
    public int EndsChecked { get; set; }
    public int EndsOk { get; set; }

    /// <summary>True when MaxParts cut a list: the check is not complete.</summary>
    public bool Truncated { get; set; }

    /// <summary>Defects sorted by severity then size.</summary>
    public List<MemberEndDefect> Defects { get; set; } = new List<MemberEndDefect>();

    /// <summary>Every end measured (includeOkEnds=true only).</summary>
    public List<MemberEndReport>? Ends { get; set; }
    /// <summary>One row per end that has a defect at or above the requested severity: what is wrong and the single cut proposed.</summary>
    public List<MemberEndAction> ToFix { get; set; } = new List<MemberEndAction>();
    /// <summary>Defects below the requested severity, left out of <see cref="Defects"/>.</summary>
    public int DefectsBelowSeverity { get; set; }

    /// <summary>Parts that could not be checked, with the reason.</summary>
    public List<string> Skipped { get; set; } = new List<string>();

    public double Seconds { get; set; }
    public string? Message { get; set; }
}

