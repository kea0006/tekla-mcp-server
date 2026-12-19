using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using ModelContextProtocol.Server;
using TeklaMcp.Core;
using TeklaMcp.Core.Checks;
using TeklaMcp.Core.Models;

namespace TeklaMcp.Server.Tools;

/// <summary>
/// Model-quality (QA) tools. These run a battery of heuristic checks over the objects in scope
/// and report likely modeling problems for a human/agent to review. The checks are intentionally
/// conservative; tune the predicates to your team's conventions.
/// </summary>
[McpServerToolType]
[Toolset(ToolExposure.Analytics)]
public static class ModelQaTools
{
    [McpServerTool(Name = "tekla_find_modeling_issues", ReadOnly = true, OpenWorld = false)]
    [Description("Run model-quality checks over the objects in scope and report likely problems, " +
                 "grouped by issue with sample GUIDs. Checks: missing material, missing profile, " +
                 "missing class, zero/absent weight, and not-numbered (empty or '(?)' assembly position). " +
                 "Bolts and welds are excluded from part-property checks. Optional filters and " +
                 "useSelection narrow the scope.")]
    public static QaReport FindModelingIssues(
        ITeklaModelService model,
        [Description("Object type, exact match, e.g. 'Beam'.")] string? type = null,
        [Description("Tekla class, exact match, e.g. '20'.")] string? @class = null,
        [Description("Profile substring, e.g. 'IPE' or 'TUBE'.")] string? profile = null,
        [Description("Material substring, e.g. 'S355'.")] string? material = null,
        [Description("Substring of object name.")] string? nameContains = null,
        [Description("Scope to current Tekla UI selection instead of the whole model. Default false.")] bool useSelection = false,
        [Description("Safety cap on objects scanned. Default 20000.")] int limit = 20000)
    {
        var objects = model.FindObjects(
            new ObjectQuery
            {
                Type = type,
                Class = @class,
                Profile = profile,
                Material = material,
                NameContains = nameContains,
                UseSelection = useSelection,
            },
            limit);

        var groups = new Dictionary<string, QaIssueGroup>(StringComparer.Ordinal);
        var flagged = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Flag(string code, string description, ModelObjectInfo o)
        {
            if (!groups.TryGetValue(code, out var group))
            {
                group = new QaIssueGroup { Issue = code, Description = description };
                groups[code] = group;
            }
            group.Count++;
            if (group.SampleGuids.Count < 10) group.SampleGuids.Add(o.Guid);
            flagged.Add(o.Guid);
        }

        foreach (var o in objects)
        {
            if (IsBoltOrWeld(o)) continue; // bolts/welds don't carry these part properties
            if (!IsStructuralPart(o)) continue;

            if (string.IsNullOrWhiteSpace(o.Material))
                Flag("missing_material", "Part has no material grade assigned.", o);
            if (string.IsNullOrWhiteSpace(o.Profile))
                Flag("missing_profile", "Part has no profile assigned.", o);
            if (string.IsNullOrWhiteSpace(o.Class))
                Flag("missing_class", "Part has no class assigned.", o);
            if (!o.WeightKg.HasValue || o.WeightKg.Value <= 0)
                Flag("zero_weight", "Part has zero or unknown weight.", o);
            if (string.IsNullOrWhiteSpace(o.AssemblyPos) ||
                o.AssemblyPos!.IndexOf("(?)", StringComparison.Ordinal) >= 0)
                Flag("not_numbered", "Part has no final assembly position (empty or '(?)' — model not numbered).", o);
        }

        var report = new QaReport
        {
            ScannedObjects = objects.Count,
            FlaggedObjects = flagged.Count,
            Backend = SafeBackend(model),
        };
        foreach (var g in groups.Values)
            report.Issues.Add(g);
        report.Issues.Sort((a, b) => b.Count.CompareTo(a.Count));
        return report;
    }

    private static bool IsBoltOrWeld(ModelObjectInfo o)
    {
        var t = o.Type ?? "";
        return t.IndexOf("Bolt", StringComparison.OrdinalIgnoreCase) >= 0 ||
               t.IndexOf("Weld", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    /// <summary>Heuristic: an object worth checking for part properties.</summary>
    private static bool IsStructuralPart(ModelObjectInfo o)
    {
        if (!string.IsNullOrWhiteSpace(o.Profile)) return true;
        if (o.WeightKg.HasValue) return true;
        var t = o.Type ?? "";
        return t.IndexOf("Beam", StringComparison.OrdinalIgnoreCase) >= 0 ||
               t.IndexOf("Plate", StringComparison.OrdinalIgnoreCase) >= 0 ||
               t.IndexOf("Column", StringComparison.OrdinalIgnoreCase) >= 0 ||
               t.IndexOf("Part", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    private static string SafeBackend(ITeklaModelService model)
    {
        try { return model.GetConnectionInfo().Backend; }
        catch { return ""; }
    }
    private static PartFilter Filter(string? name, string? @class, string? profile, string? guids, bool useSelection) =>
        new PartFilter
        {
            Name = name,
            Class = @class,
            Profile = profile,
            Guids = (guids ?? "").Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(g => g.Trim()).Where(g => g.Length > 0).ToList(),
            UseSelection = useSelection,
        };

    [McpServerTool(Name = "tekla_check_member_ends", ReadOnly = true, OpenWorld = false)]
    [Description(
        "Setting-out check (contrôle d'épure) of member ends against their supports, on the real part " +
        "solids (cuts and fittings included). For every end of every member (a part with a reference " +
        "line, e.g. name NERVURE) it finds the nearest support (e.g. NOUE CENTRALE) and reports, in mm: " +
        "gap (end stops short of the support's profile outline), overlap (end runs into its steel), void " +
        "(part of the end face beyond the support's outline: overhang in mm and % of the face), level " +
        "(top of the member end above — or with levelCheck=both, below — the top of the support, when the " +
        "end meets a support side; levelMm is signed — what rises above the support is reported as level only, " +
        "not also as void), not_plumb (end face not parallel to the support " +
        "face: mm across the face and degrees), no_support (no support within searchDistance), crosses " +
        "(the member passes through a support or a neighbouring member: depth, volume), and open_flank " +
        "(severity info, not a fault: the end meets the open flank of an H/U section between its flanges " +
        "— plan a connection to the web). The support counts with its profile outline (envelope), so an " +
        "end against the flange tips of an H is not 'in the void'. Defects come sorted by severity (high " +
        "≥ 20 mm, medium ≥ 5 mm, low, info) then size, each with a one-line text, the end (start/end of " +
        "the reference line), the location and the other part. Names match EXACTLY (case-insensitive) " +
        "unless they contain '*' (e.g. 'NOUE*'); separate several names with commas " +
        "('NOUE CENTRALE,RIVE'). Read-only. " +
        "Each part costs one solid read: keep the families to a few hundred parts (maxParts).")]
    public static MemberEndCheckResult CheckMemberEnds(
        ITeklaModelService model,
        [Description("Member part name(s), exact or with '*' wildcards, comma-separated, e.g. 'NERVURE'.")] string? memberName = null,
        [Description("Member class, exact.")] string? memberClass = null,
        [Description("Member profile substring.")] string? memberProfile = null,
        [Description("Member GUIDs, comma-separated.")] string? memberGuids = null,
        [Description("Members = the current Tekla selection.")] bool membersFromSelection = false,
        [Description("Support part name(s), exact or with '*' wildcards, comma-separated, e.g. 'NOUE CENTRALE,RIVE'.")] string? supportName = null,
        [Description("Support class, exact.")] string? supportClass = null,
        [Description("Support profile substring.")] string? supportProfile = null,
        [Description("Support GUIDs, comma-separated.")] string? supportGuids = null,
        [Description("Below this a gap/overlap/overhang is ignored, mm. Default 1.")] double toleranceMm = 1.0,
        [Description("An end farther than this from every support rests on nothing, mm. Default 300.")] double searchDistanceMm = 300.0,
        [Description("Out-of-plumb across the end face above this is a defect, mm. Default 2.")] double plumbToleranceMm = 2.0,
        [Description("Also look for members passing through a support or a neighbour. Default true.")] bool checkCrossings = true,
        [Description("Level of the member top against the support top: 'above' (default, only a top rising above the support), 'both', 'off'.")] string levelCheck = "above",
        [Description("Cap on members and on supports read. Default 300.")] int maxParts = 300,
        [Description("Also list every end with its measured values. Default false.")] bool includeOkEnds = false)
    {
        return MemberEndChecker.Run(model, new MemberEndCheckRequest
        {
            Members = Filter(memberName, memberClass, memberProfile, memberGuids, membersFromSelection),
            Supports = Filter(supportName, supportClass, supportProfile, supportGuids, false),
            ToleranceMm = toleranceMm,
            SearchDistanceMm = searchDistanceMm,
            PlumbToleranceMm = plumbToleranceMm,
            CheckCrossings = checkCrossings,
            LevelCheck = levelCheck,
            MaxParts = maxParts,
            IncludeOkEnds = includeOkEnds,
        });
    }

    [McpServerTool(Name = "tekla_check_clashes", ReadOnly = true, OpenWorld = false)]
    [Description(
        "Clash check between two part filters (or among the parts of one filter when B is empty), on the " +
        "real part solids: for every pair whose boxes overlap, how deep one part goes into the other (mm) " +
        "and the overlapping volume (cm³), with a location. Faces that only touch are not clashes " +
        "(tolerance). Sorted deepest first. Names match EXACTLY unless they contain '*'. Read-only. " +
        "Depth and volume are sampled estimates; each part costs one solid read (maxParts).")]
    public static ClashCheckResult CheckClashes(
        ITeklaModelService model,
        [Description("Filter A: part name(s), exact or with '*', comma-separated.")] string? nameA = null,
        [Description("Filter A: class, exact.")] string? classA = null,
        [Description("Filter A: profile substring.")] string? profileA = null,
        [Description("Filter A: GUIDs, comma-separated.")] string? guidsA = null,
        [Description("Filter A = the current Tekla selection.")] bool aFromSelection = false,
        [Description("Filter B: part name(s), exact or with '*', comma-separated. Leave B empty to check A against itself.")] string? nameB = null,
        [Description("Filter B: class, exact.")] string? classB = null,
        [Description("Filter B: profile substring.")] string? profileB = null,
        [Description("Filter B: GUIDs, comma-separated.")] string? guidsB = null,
        [Description("Penetration below this is contact, mm. Default 1.")] double toleranceMm = 1.0,
        [Description("Cap on parts read per filter. Default 300.")] int maxParts = 300,
        [Description("Clashes listed (all are counted). Default 100.")] int maxResults = 100)
    {
        return ClashChecker.Run(model, new ClashCheckRequest
        {
            A = Filter(nameA, classA, profileA, guidsA, aFromSelection),
            B = Filter(nameB, classB, profileB, guidsB, false),
            ToleranceMm = toleranceMm,
            MaxParts = maxParts,
            MaxResults = maxResults,
        });
    }
}
