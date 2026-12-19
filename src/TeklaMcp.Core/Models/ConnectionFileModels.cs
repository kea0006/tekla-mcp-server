using System.Collections.Generic;

namespace TeklaMcp.Core.Models;

/// <summary>Arguments of <c>tekla_create_connections_from_file</c>.</summary>
public sealed class ConnectionFileCreateRequest
{
    /// <summary>Absolute path of the input file. Must sit under an allowed root.</summary>
    public string Path { get; set; } = "";

    /// <summary>"jsonl", "csv", or null to infer from the extension.</summary>
    public string? Format { get; set; }

    /// <summary>False (default) = preview: rows parsed, parts resolved, nothing inserted.</summary>
    public bool Apply { get; set; }

    /// <summary>Delete components of the same component already on the same pair first (rows may override).</summary>
    public bool Replace { get; set; }

    /// <summary>A "NAME@x,y,z" reference must find a part of that name within this distance, mm.</summary>
    public double ReferenceToleranceMm { get; set; } = 500;

    /// <summary>Cap on rows processed in this call.</summary>
    public int? MaxObjects { get; set; }

    /// <summary>Continuation cursor from the previous page's NextCursor (a row offset).</summary>
    public string? Cursor { get; set; }
}

/// <summary>What happened to one row.</summary>
public sealed class ConnectionFileRowResult
{
    public long Line { get; set; }
    public string Component { get; set; } = "";
    public string PrimaryGuid { get; set; } = "";
    public List<string> SecondaryGuids { get; set; } = new List<string>();

    /// <summary>How each "NAME@x,y,z" reference was resolved (part found, distance).</summary>
    public List<string>? References { get; set; }

    /// <summary>planned | created | failed.</summary>
    public string Outcome { get; set; } = "";

    /// <summary>Existing components of the same component on the pair: to delete (preview) / deleted (apply).</summary>
    public int? Replaced { get; set; }

    public int? ComponentId { get; set; }
    public string? ComponentGuid { get; set; }

    /// <summary>Tekla's connection status after insertion (STATUS_OK / WARNING / ERROR / UNKNOWN).</summary>
    public string? Status { get; set; }

    /// <summary>green | yellow | red | unknown — the colour of the connection symbol in the model.</summary>
    public string? Color { get; set; }

    public string? Error { get; set; }
}

/// <summary>Outcome of one <c>tekla_create_connections_from_file</c> call (one page).</summary>
public sealed class ConnectionFileCreateResult
{
    public string Path { get; set; } = "";
    public long RowsRead { get; set; }
    public long ValidRows { get; set; }
    public long InvalidRows { get; set; }

    /// <summary>Connections by status colour after apply.</summary>
    public int Green { get; set; }
    public int Yellow { get; set; }
    public int Red { get; set; }
    public int StatusUnknown { get; set; }

    /// <summary>Rows Tekla refused (apply) or that would fail (preview).</summary>
    public int Failed { get; set; }

    /// <summary>One entry per row (capped at 200; RowsOmitted counts the rest).</summary>
    public List<ConnectionFileRowResult> Rows { get; set; } = new List<ConnectionFileRowResult>();
    public int RowsOmitted { get; set; }

    public bool Truncated { get; set; }
    public string? NextCursor { get; set; }
    public double Seconds { get; set; }

    /// <summary>Totals for the page: planned/created/deleted counts, outcome, errors.</summary>
    public WriteResult Write { get; set; } = new WriteResult { Operation = "create_connections_from_file" };

    public string? Message { get; set; }
}
