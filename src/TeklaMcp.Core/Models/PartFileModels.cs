using System.Collections.Generic;

namespace TeklaMcp.Core.Models;

/// <summary>Arguments of <c>tekla_create_parts_from_file</c>.</summary>
public sealed class PartFileCreateRequest
{
    /// <summary>Absolute path of the input file. Must sit under an allowed root.</summary>
    public string Path { get; set; } = "";

    /// <summary>"jsonl", "csv", or null to infer from the extension.</summary>
    public string? Format { get; set; }

    /// <summary>Safety switch. False (default) = preview: rows are parsed and counted, nothing is created.</summary>
    public bool Apply { get; set; }

    /// <summary>Cap on rows processed in this call — the client-timeout safety valve.</summary>
    public int? MaxObjects { get; set; }

    /// <summary>Continuation cursor from the previous page's NextCursor (a row offset).</summary>
    public string? Cursor { get; set; }

    /// <summary>
    /// Comma-separated part names (exact, case-insensitive). On the FIRST page only, the parts
    /// carrying these names are deleted just before the file's parts are created.
    /// </summary>
    public string? ReplaceNames { get; set; }

    /// <summary>Return every created GUID. Default false: the first 20 only.</summary>
    public bool IncludeGuids { get; set; }
}

/// <summary>Outcome of one <c>tekla_create_parts_from_file</c> call (one page).</summary>
public sealed class PartFileCreateResult
{
    /// <summary>Canonical full path that was read.</summary>
    public string Path { get; set; } = "";

    /// <summary>Data rows consumed by this call.</summary>
    public long RowsRead { get; set; }

    /// <summary>Rows that parsed into a part specification.</summary>
    public long ValidRows { get; set; }

    /// <summary>Rows that could not be parsed; the first few are named in <see cref="Message"/>.</summary>
    public long InvalidRows { get; set; }

    /// <summary>Fitting planes requested by the valid rows.</summary>
    public long FittingsRequested { get; set; }

    /// <summary>Rows of kind "cut" in this page.</summary>
    public long CutsRequested { get; set; }

    /// <summary>Rows with a weldTo reference in this page.</summary>
    public long AssemblyLinksRequested { get; set; }

    /// <summary>Parts matched (preview) or deleted (apply) by replaceNames; null when not used.</summary>
    public int? ReplacedCount { get; set; }

    /// <summary>Created GUIDs left out of Write.CreatedGuids (includeGuids=false).</summary>
    public int CreatedGuidsOmitted { get; set; }

    /// <summary>True when maxObjects stopped the page before the end of the file.</summary>
    public bool Truncated { get; set; }

    /// <summary>Cursor for the next page when <see cref="Truncated"/> is true.</summary>
    public string? NextCursor { get; set; }

    /// <summary>Wall-clock seconds spent in this call.</summary>
    public double Seconds { get; set; }

    /// <summary>The create result for this page: counts, created GUIDs, outcome, preview, errors.</summary>
    public WriteResult Write { get; set; } = new WriteResult { Operation = "create_from_file" };

    /// <summary>Human-readable notes: parse problems, paging instructions, preview reminder.</summary>
    public string? Message { get; set; }
}
