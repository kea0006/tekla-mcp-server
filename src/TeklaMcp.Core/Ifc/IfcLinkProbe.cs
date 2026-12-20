using System;
using System.Collections.Generic;
using System.Linq;

namespace TeklaMcp.Core.Ifc;

/// <summary>
/// How Tekla links its reference objects to the GlobalIds of the IFC file, found on a small
/// sample before the whole file is mapped (kea.9 field report: the batch mapping "did not line
/// up" on a 719 MB Archicad IFC2X3 and every type and name stayed empty). The backend fills the
/// observations; <see cref="Choose"/> picks the cheapest link that worked on most of the sample,
/// and <see cref="Describe"/> says what was tried, so a failure still tells what to look at.
/// </summary>
public sealed class IfcLinkProbe
{
    /// <summary>Link kinds, cheapest first.</summary>
    public const string ObjectGuid = "object-guid";   // the reference object's own GUID is the GlobalId
    public const string Property = "property";        // a report property of the object holds the GlobalId
    public const string Batch = "batch";               // GetReferenceModelObjectGuidsByExternalGuids, in order
    public const string Direct = "direct";             // GetReferenceModelObjectByExternalGuid, one by one

    /// <summary>Candidates from the custom (IFC) attributes: reported, never used as a link (one slow read per object).</summary>
    public const string CustomPrefix = "custom:";

    /// <summary>Reference objects sampled on the Tekla side.</summary>
    public int TeklaSampled { get; set; }

    /// <summary>Per candidate ("object-guid" or a property name): sampled objects whose value is a GlobalId of the file.</summary>
    public Dictionary<string, int> TeklaMatches { get; } = new Dictionary<string, int>(StringComparer.Ordinal);

    /// <summary>First value read per candidate, for the report.</summary>
    public Dictionary<string, string> TeklaExamples { get; } = new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>GlobalIds of the file sampled on the file side.</summary>
    public int FileSampled { get; set; }

    /// <summary>Per GUID form ("ifc", "guid", "GUID", "{guid}"): file GlobalIds found one by one.</summary>
    public Dictionary<string, int> DirectHits { get; } = new Dictionary<string, int>(StringComparer.Ordinal);

    /// <summary>Per GUID form: did the batch answer follow the request (same count, same objects as the direct lookups)?</summary>
    public Dictionary<string, bool> BatchAligned { get; } = new Dictionary<string, bool>(StringComparer.Ordinal);

    /// <summary>Per GUID form: what the batch call did, for the report.</summary>
    public Dictionary<string, string> BatchNotes { get; } = new Dictionary<string, string>(StringComparer.Ordinal);

    public List<string> Errors { get; } = new List<string>();

    /// <summary>The share of a sample that has to agree before a link is used for the whole file.</summary>
    public const double Quorum = 0.75;

    /// <summary>The link to use: kind and its argument (property name or GUID form); null when none worked.</summary>
    public (string Kind, string Argument)? Choose()
    {
        bool Enough(int hits, int sampled) => sampled > 0 && hits >= Math.Max(1, Math.Ceiling(sampled * Quorum));
        if (TeklaMatches.TryGetValue(ObjectGuid, out var own) && Enough(own, TeklaSampled)) return (ObjectGuid, "");
        var property = TeklaMatches.Where(kv => kv.Key != ObjectGuid && !kv.Key.StartsWith(CustomPrefix, StringComparison.Ordinal) &&
                                                Enough(kv.Value, TeklaSampled))
                                   .OrderByDescending(kv => kv.Value).Select(kv => kv.Key).FirstOrDefault();
        if (property != null) return (Property, property);
        var batch = BatchAligned.Where(kv => kv.Value && DirectHits.TryGetValue(kv.Key, out var h) && Enough(h, FileSampled))
                                .Select(kv => kv.Key).FirstOrDefault();
        if (batch != null) return (Batch, batch);
        var direct = DirectHits.Where(kv => Enough(kv.Value, FileSampled)).OrderByDescending(kv => kv.Value)
                               .Select(kv => kv.Key).FirstOrDefault();
        if (direct != null) return (Direct, direct);
        return null;
    }

    /// <summary>One line: what was tried on how many objects and what matched.</summary>
    public string Describe()
    {
        var parts = new List<string>();
        if (TeklaSampled > 0)
            parts.Add("Tekla side " + TeklaSampled + " object(s): " + string.Join(", ", TeklaMatches.Select(kv =>
                kv.Key + " " + kv.Value + "/" + TeklaSampled +
                (TeklaExamples.TryGetValue(kv.Key, out var e) ? " (e.g. '" + e + "')" : ""))));
        if (FileSampled > 0)
            parts.Add("file side " + FileSampled + " GlobalId(s), one by one: " + string.Join(", ", DirectHits.Select(kv =>
                kv.Key + " " + kv.Value + "/" + FileSampled)));
        if (BatchNotes.Count > 0)
            parts.Add("batch: " + string.Join(", ", BatchNotes.Select(kv => kv.Key + " " + kv.Value)));
        if (Errors.Count > 0) parts.Add("errors: " + string.Join("; ", Errors.Take(3)));
        return "probe — " + string.Join("; ", parts) + ".";
    }

    /// <summary>A GlobalId written in one of the probed forms.</summary>
    public static string InForm(string globalId, string form)
    {
        if (form == "ifc" || !IfcGuid.TryExpand(globalId, out var guid)) return globalId;
        switch (form)
        {
            case "guid": return guid.ToString("D");
            case "GUID": return guid.ToString("D").ToUpperInvariant();
            case "{guid}": return guid.ToString("B");
            default: return globalId;
        }
    }

    public static readonly string[] Forms = { "ifc", "guid", "GUID", "{guid}" };

    /// <summary>Up to <paramref name="count"/> items spread over the list (not only its head).</summary>
    public static List<T> Spread<T>(IReadOnlyList<T> items, int count)
    {
        var picked = new List<T>();
        if (items.Count == 0 || count <= 0) return picked;
        var step = Math.Max(1, items.Count / count);
        for (var i = 0; i < items.Count && picked.Count < count; i += step) picked.Add(items[i]);
        return picked;
    }
}
