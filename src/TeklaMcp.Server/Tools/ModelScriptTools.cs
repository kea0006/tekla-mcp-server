using System.ComponentModel;
using ModelContextProtocol.Server;
using TeklaMcp.Core;
using TeklaMcp.Core.Models;
using TeklaMcp.Scripting;

namespace TeklaMcp.Server.Tools;

/// <summary>
/// The scripting escape hatch: lets an agent run a short, policy-checked C# script against the
/// full Tekla Open API when no dedicated tool covers the need, plus offline API-reference
/// search so scripts are written against verified signatures instead of guessed ones.
/// Safety: scripts are read-only by default; allowMutations=true unlocks writes, and the tool
/// description obliges the agent to get the user's explicit go-ahead before setting it.
/// </summary>
[McpServerToolType]
[Toolset(ToolExposure.Scripting)]
public static class ModelScriptTools
{
    [McpServerTool(Name = "tekla_run_csharp", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false)]
    [Description(
        "ESCAPE HATCH — run a short C# script against the live Tekla model with the full Tekla Open API. " +
        "Use ONLY when no dedicated tekla_* tool covers the need; prefer dedicated tools (they are faster and safer). " +
        "If you use this for something recurring, ALSO call tekla_report_gap so it becomes a first-class tool.\n" +
        "\n" +
        "RECOMMENDED WORKFLOW: (1) verify type/member signatures with tekla_search_api / tekla_get_api_doc — do not " +
        "guess them; (2) validate the exact source with tekla_check_csharp; (3) run it. For a mutation, show the user the " +
        "exact script plus the check result's codeSha256, and after approval pass that hash as expectedSha256 — a " +
        "mutating run without it, or with a hash that no longer matches the source, is rejected unexecuted. " +
        "Instead of sending the source again, pass the check's checkId: the server runs exactly the checked text. " +
        "The hash ignores line endings and trailing whitespace; everything else counts.\n" +
        "TRUST SESSION (one call per mutation): when the user has opened a trust session for the model with " +
        "tekla_open_trust_session, pass its token as trustSessionToken with allowMutations=true — no separate " +
        "check and no expectedSha256 needed. The server still applies the policy and compiles before executing, " +
        "returns codeSha256 and logs the run. The session is refused once it expires, if another model is open, " +
        "or if Tekla was restarted: then ask the user, never reopen a session on your own.\n" +
        "\n" +
        "SCRIPT ENVIRONMENT:\n" +
        "- C# top-level statements (no class/Main needed). Pre-imported namespaces: System, System.Collections.Generic, " +
        "System.Linq, System.Text, Tekla.Structures, Tekla.Structures.Model, Tekla.Structures.Model.UI, " +
        "Tekla.Structures.Geometry3d, Tekla.Structures.Filtering.\n" +
        "- Drawing is available but NOT globally imported because Drawing.Part/View conflict with Model.Part/UI.View. " +
        "Use an explicit alias such as `using TSD = Tekla.Structures.Drawing;`.\n" +
        "- Connect yourself: `var model = new Model();` (attaches to the running Tekla).\n" +
        "- RETURN a value as the LAST EXPRESSION of the script — it is serialized to JSON (returnValueJson). Return " +
        "small aggregated values (numbers, strings, anonymous objects, lists, dictionaries), never raw model objects. " +
        "Up to 6 nested levels of lists/objects are expanded; anything deeper comes back as a " +
        "\"[depth limit reached: …]\" string — flatten deeper data. Public fields are serialized too: a Point is " +
        "{\"X\":…,\"Y\":…,\"Z\":…}, a tuple is {\"Item1\":…,\"Item2\":…} (element names do not survive compilation — " +
        "return an anonymous object for named keys). Lists are cut at 100 items and strings at 4000 " +
        "characters. ALWAYS check returnValueTruncated: when true the JSON is still valid but INCOMPLETE " +
        "(returnValueTruncation says which cap fired) — page the data across calls or use tekla_export_parts_file, " +
        "and never report a truncated value as the full result.\n" +
        "- `Print(...)` for intermediate output (capped at 500 lines / 64000 characters). Console does NOT exist here.\n" +
        "- Units are mm; coordinates are whatever work plane is current (dedicated tools use the GLOBAL plane).\n" +
        "- Enumerators: `var e = model.GetModelObjectSelector().GetAllObjectsWithType(...); while (e.MoveNext()) ...` " +
        "(AutoFetch is already enabled process-wide). Filter by type early — models can hold 400k+ objects.\n" +
        "- DO NOT call GetAllObjects() on a real model: ~50 s just to enumerate a 400k-object model (measured), " +
        "which alone blows the client's ~60 s request timeout. Use GetAllObjectsWithType(...). The MEASURED path is " +
        "one call per ModelObjectEnum type, chained — the physical part types are BEAM, POLYBEAM, CONTOURPLATE, " +
        "BENT_PLATE, LOFTED_PLATE, SPIRAL_BEAM, BREP, CUSTOM_PART (~5 s for all eight on the same model). A " +
        "System.Type[] overload also exists (e.g. new[] { typeof(Beam), typeof(PolyBeam) }) but is unmeasured; there " +
        "is no ArrayList overload.\n" +
        "- Need whole-model data OUT, or many GUID→UDA pairs back IN? Do not script it: use " +
        "tekla_export_parts_file / tekla_set_udas_from_file, which stream through a file instead of the response.\n" +
        "- Some APIs return a non-generic ArrayList, NOT an enumerator: `Connection.GetSecondaryObjects()` is read " +
        "with `foreach (var o in conn.GetSecondaryObjects()) { var mo = o as ModelObject; ... }`. " +
        "`Part.GetComponents()` IS an enumerator (use MoveNext).\n" +
        "- Reflection and `dynamic` are banned; the API is fully typed, so cast to the concrete type " +
        "(`if (e.Current is Beam b)`, `var c = mo as Connection;`) and confirm members with tekla_search_api. " +
        "Only `x.GetType().Name` / `.FullName` is allowed, to label output.\n" +
        "\n" +
        "EXAMPLE (count beams longer than 12 m):\n" +
        "var model = new Model();\n" +
        "var e = model.GetModelObjectSelector().GetAllObjectsWithType(ModelObject.ModelObjectEnum.BEAM);\n" +
        "var n = 0;\n" +
        "while (e.MoveNext()) { if (e.Current is Beam b && " +
        "Distance.PointToPoint(b.StartPoint, b.EndPoint) > 12000) n++; }\n" +
        "new { LongBeams = n }\n" +
        "\n" +
        "MUTATIONS: read-only by default — mutating members (Insert/Modify/Delete/CommitChanges/SetUserProperty/" +
        "Operation.*) are rejected unless allowMutations=true. Before setting it you MUST (1) prefer a dedicated " +
        "tekla_create_*/tekla_modify_*/tekla_delete_* tool if one fits (preview-by-default, safer); (2) show the user " +
        "the script and what it will change, and get their explicit go-ahead IN THIS CONVERSATION; (3) make the change " +
        "traceable/reversible: where practical set the MCP_ORIGIN UDA on created/modified objects " +
        "(obj.SetUserProperty(\"MCP_ORIGIN\", \"mcp-script\")) and tell the user committed changes are undoable with " +
        "Tekla's Ctrl+Z.\n" +
        "\n" +
        "LIMITS (enforced): script length max 32,000 characters (split longer batch work into smaller scripts), " +
        "no file/network/process/reflection/thread/Console access, no #r/#load, no await " +
        "(fully-qualified System.Diagnostics.Stopwatch is allowed for timing). " +
        "Execution deadline (default 60 s) with best-effort worker abort. On the Mock backend the script is " +
        "policy-checked, compiled only when TEKLA_MCP_SCRIPT_REF_DIR is configured, and NEVER executed — " +
        "do not fabricate results from it.\n" +
        "\n" +
        "TIMEOUT REALITY: timeoutSeconds only bounds the server-side worker. Most MCP clients abort the REQUEST " +
        "after ~60 s regardless, and an aborted request loses the result even though the script keeps running. " +
        "For big scans do NOT raise timeoutSeconds past ~55 — chunk the work instead (skip/take over a typed " +
        "enumerator, return per-chunk aggregates) or prefer the paged analytics tools " +
        "(tekla_group_weight_by / tekla_sum_weight with maxObjects + cursor).")]
    public static ScriptResult RunCsharp(
        ITeklaModelService model,
        [Description("The C# script (top-level statements; last expression = return value). Omit it when passing checkId.")] string? code = null,
        [Description("Allow mutating Tekla API calls. Set true ONLY after the user explicitly approved this " +
                     "specific change in this conversation (show them the script first). Prefer the dedicated " +
                     "write tools (preview-by-default).")]
        bool allowMutations = false,
        [Description("Execution deadline in seconds (default 60, max 600). Abort is best-effort around Tekla remoting.")]
        int timeoutSeconds = 60,
        [Description("codeSha256 of the exact script the user approved (from tekla_check_csharp). REQUIRED when " +
                     "allowMutations=true; optional otherwise. A mismatch means the source changed after approval " +
                     "and the run is rejected without compiling or executing.")]
        string? expectedSha256 = null,
        [Description(ToolHelpers.ExpectedModelPathDescription + " Checked before the script is compiled or run.")]
        string? expectedModelPath = null,
        [Description("checkId from tekla_check_csharp: run exactly the checked text instead of sending code. " +
                     "expectedSha256 still binds a mutating run to the approved version.")]
        string? checkId = null,
        [Description("Token from tekla_open_trust_session. With allowMutations=true it replaces expectedSha256: " +
                     "the run is accepted in one call while the session is valid for the open model. " +
                     "If expectedSha256 is passed too, it is still checked.")]
        string? trustSessionToken = null,
        [Description("With allowMutations=true: count parts, bolt groups and welds and sum the weight before and " +
                     "after the run, and return the difference (balanceDelta). Default true; weighing is capped " +
                     "at 10 s each side on big models (counts stay exact).")]
        bool balance = true)
    {
        if (!string.IsNullOrWhiteSpace(checkId))
        {
            var checkedCode = CheckedScripts.Get(checkId);
            if (checkedCode == null)
                return CheckIdProblem(code ?? "",
                    "checkId '" + checkId!.Trim() + "' is unknown or expired (checks live in server memory for " +
                    "a few hours and are lost on a restart). Check the script again with tekla_check_csharp.");
            if (!string.IsNullOrEmpty(code) &&
                ScriptEngine.ComputeCodeSha256(code!) != ScriptEngine.ComputeCodeSha256(checkedCode))
                return CheckIdProblem(code!,
                    "code and checkId name different scripts. Pass only checkId to run the checked text.");
            code = checkedCode;
        }
        code ??= "";
        // Read-only mode refuses every run, not only allowMutations=true: whether a script mutates is
        // decided by a syntax-level policy, which is not a guarantee read-only mode can stand on.
        if (ServerMode.ReadOnly)
            return new ScriptResult
            {
                Success = false,
                Stage = "policy",
                CodeSha256 = ScriptEngine.ComputeCodeSha256(code),
                Error = ToolExposure.ReadOnlyRefusal("tekla_run_csharp"),
                Guidance = "Nothing was compiled or executed. tekla_check_csharp still compiles a script without running it.",
            };

        if (!string.IsNullOrWhiteSpace(trustSessionToken))
            return RunUnderTrustSession(model, code, allowMutations, timeoutSeconds, expectedSha256,
                expectedModelPath, trustSessionToken!, balance);

        var rejected = ScriptApprovalGate.Check(code, allowMutations, expectedSha256);
        if (rejected != null) return rejected;

        // Which model the script will run against. With expectedModelPath a mismatch — or no way
        // to tell — refuses the run; without it, a connection problem is left to ExecuteScript,
        // which reports it in the result (scripts never throw).
        WriteTarget? target = null;
        try
        {
            target = ToolHelpers.ResolveTarget(model, expectedModelPath);
        }
        catch (Exception ex) when (!string.IsNullOrWhiteSpace(expectedModelPath))
        {
            return new ScriptResult
            {
                Stage = "policy",
                CodeSha256 = ScriptEngine.ComputeCodeSha256(code),
                Error = ex.Message,
                Guidance = "Nothing was compiled or executed: the target model could not be confirmed.",
            };
        }
        catch
        {
            // No expectedModelPath: run as before and let the backend report the connection.
        }

        var result = ExecuteWithBalance(model, code, allowMutations, timeoutSeconds, balance);
        result.Target = target;
        return result;
    }

    /// <summary>
    /// Fork lot 5: a mutating run is bracketed by a model balance, because the Open API has no
    /// transaction and checking a script's effect used to mean adding weights by hand.
    /// </summary>
    private static ScriptResult ExecuteWithBalance(
        ITeklaModelService model, string code, bool allowMutations, int timeoutSeconds, bool balance)
    {
        if (!allowMutations || !balance) return model.ExecuteScript(code, allowMutations, timeoutSeconds);
        ModelBalance? before = null;
        string? beforeError = null;
        try { before = model.GetModelBalance(10); }
        catch (Exception ex) { beforeError = ErrorText.Flatten(ex); }
        var result = model.ExecuteScript(code, allowMutations, timeoutSeconds);
        result.BalanceBefore = before;
        if (beforeError != null)
            result.Warnings.Add("Balance before the run not taken: " + beforeError);
        if (before == null || !result.ExecutionAttempted) return result;
        try
        {
            result.BalanceAfter = model.GetModelBalance(10);
            result.BalanceDelta = TeklaMcp.Core.Checkpoints.Balance.Compare(before, result.BalanceAfter);
        }
        catch (Exception ex)
        {
            result.Warnings.Add("Balance after the run not taken: " + ErrorText.Flatten(ex));
        }
        return result;
    }

    [McpServerTool(Name = "tekla_check_csharp", ReadOnly = true, OpenWorld = false)]
    [Description(
        "COMPILE-ONLY safety check for the exact C# source intended for tekla_run_csharp (max 32,000 characters). " +
        "Applies the same banned-API policy, resolves all installed Tekla.Structures*.dll references (including Drawing/Dialog when present), and " +
        "returns compiler diagnostics, a SHA-256 code hash, and detected mutating member names. It NEVER executes the " +
        "script, never connects to the model, and never changes a model or drawing. Mutating members are therefore " +
        "allowed during this check so a proposed write can be verified BEFORE asking the user to approve it. A " +
        "successful check is not approval to execute: show the user this exact script plus codeSha256 and only then " +
        "call tekla_run_csharp with allowMutations=true and expectedSha256=codeSha256 after explicit approval. " +
        "On a successful check only referenceSummary is returned by default (pass includeReferences=true for the full " +
        "per-assembly list; compile failures always include it). Inspect compiled=true; on a Mock " +
        "backend without TEKLA_MCP_SCRIPT_REF_DIR, compilation is unavailable and success=false.")]
    public static ScriptResult CheckCsharp(
        ITeklaModelService model,
        [Description("The exact C# script to policy-check and compile without executing.")] string code,
        [Description("Include the full per-assembly references list on a successful check (default false; always included on compile failure).")]
        bool includeReferences = false)
    {
        var result = model.ExecuteScript(code ?? "", allowMutations: true, timeoutSeconds: 60, compileOnly: true);
        // Only a script that passed the policy and compiled is worth running later by reference.
        if (result.Compiled && result.PolicyViolations.Count == 0)
        {
            result.CheckId = CheckedScripts.Add(code ?? "");
            if (!includeReferences) result.References.Clear();
        }
        return result;
    }

    /// <summary>
    /// The one-call path (fork lot 1). The target is resolved and the session validated against it
    /// BEFORE anything is compiled; then the ordinary pipeline (policy → compile → execute) runs, so
    /// the policy and the banned APIs apply exactly as on any other run. Every outcome is journaled.
    /// </summary>
    private static ScriptResult RunUnderTrustSession(
        ITeklaModelService model, string code, bool allowMutations, int timeoutSeconds,
        string? expectedSha256, string? expectedModelPath, string token, bool balance)
    {
        var sha = ScriptEngine.ComputeCodeSha256(code);
        WriteTarget target;
        try
        {
            target = ToolHelpers.ResolveTarget(model, expectedModelPath);
        }
        catch (Exception ex)
        {
            return TrustRefusal(code, sha, ex.Message, "-");
        }

        var session = TrustSessions.Validate(token, target, out var sessionError);
        if (session == null)
        {
            var active = TrustSessions.Active();
            return TrustRefusal(code, sha, sessionError!, active?.SessionId ?? "-");
        }

        // A hash the agent chose to send still binds the run (it guards against drift either way).
        if (!string.IsNullOrWhiteSpace(expectedSha256))
        {
            var mismatch = ScriptApprovalGate.Check(code, allowMutations, expectedSha256);
            if (mismatch != null)
            {
                mismatch.TrustSession = session;
                mismatch.TrustJournalPath = TrustJournal.Append(session.SessionId, "refused", "sha256=" + sha +
                    " expectedSha256 mismatch");
                return mismatch;
            }
        }

        var result = ExecuteWithBalance(model, code, allowMutations, timeoutSeconds, balance);
        result.Target = target;
        result.TrustSession = session;
        result.TrustJournalPath = TrustJournal.Append(session.SessionId, "run",
            "sha256=" + result.CodeSha256 + " model=" + target.ModelPath + " pid=" + target.TeklaPid +
            " allowMutations=" + allowMutations + " stage=" + result.Stage + " success=" + result.Success +
            " executed=" + result.Executed + " mutating=[" + string.Join(",", result.DetectedMutatingMembers) + "]" +
            " ms=" + result.DurationMs +
            (result.BalanceDelta != null ? " balance=[" + result.BalanceDelta.Summary + "]" : ""));
        return result;
    }

    private static ScriptResult TrustRefusal(string code, string sha, string message, string sessionId)
    {
        var result = new ScriptResult
        {
            Success = false,
            Stage = "policy",
            CodeSha256 = sha,
            Guidance = "Nothing was compiled or executed.",
        };
        result.PolicyViolations.Add(message);
        result.TrustJournalPath = TrustJournal.Append(sessionId, "refused", "sha256=" + sha + " " + message);
        return result;
    }

    /// <summary>The trust session for one-call mutating runs (fork lot 1), in memory.</summary>
    private static readonly TrustSessionStore TrustSessions = new TrustSessionStore();

    [McpServerTool(Name = "tekla_open_trust_session", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false)]
    [Description(
        "Open a TRUST SESSION so that mutating tekla_run_csharp scripts run in ONE call (no tekla_check_csharp, no " +
        "expectedSha256) for ONE model, in the Tekla process running now, for a limited time (default 120 min, " +
        "5–480). Call it ONLY when the user explicitly asked, in this conversation, to trust your scripts on this " +
        "model for a while — never on your own initiative, never to get past a refusal. Show the user the model path " +
        "and duration you will use. The policy (banned APIs), allowMutations=true, read-only mode and the target " +
        "check still apply to every run; each run is logged with its SHA-256 in " +
        "%LOCALAPPDATA%\\TeklaMcp\\trust-sessions.log. The session ends by itself on expiry, when another model is " +
        "opened, or when Tekla restarts; opening a new one replaces the previous one. Returns the token to pass as " +
        "trustSessionToken. Refused when the Tekla process cannot be identified (several instances open).")]
    public static TrustSessionResult OpenTrustSession(
        ITeklaModelService model,
        [Description("REQUIRED: the model folder (or .db1) the user trusts, e.g. modelPath from " +
                     "tekla_get_connection_info. Refused if the connected Tekla has another model open.")]
        string modelPath,
        [Description("REQUIRED: the user's own words granting the trust (quoted), recorded in the journal.")]
        string userRequest,
        [Description("Lifetime in minutes (default 120, min 5, max 480).")]
        int durationMinutes = 120)
    {
        if (string.IsNullOrWhiteSpace(modelPath))
            throw new ModelContextProtocol.McpException(
                "modelPath is required: a trust session is bound to one model. Pass the modelPath from " +
                "tekla_get_connection_info after the user confirmed it.");
        if (string.IsNullOrWhiteSpace(userRequest))
            throw new ModelContextProtocol.McpException(
                "userRequest is required: quote the user's own words asking for the trust session. " +
                "Do not open one without an explicit request.");

        // Refuses in read-only mode and on another model, before anything is stored.
        var target = ToolHelpers.ResolveTarget(model, modelPath);
        var info = TrustSessions.Open(target, TimeSpan.FromMinutes(durationMinutes <= 0 ? 120 : durationMinutes),
            out var token, out var error);
        if (info == null)
            return new TrustSessionResult { Success = false, Operation = "open", Error = error };

        var journal = TrustJournal.Append(info.SessionId, "open",
            "model=" + info.ModelPath + " pid=" + info.TeklaPid + " started=" + info.TeklaStartedAt +
            " minutes=" + info.DurationMinutes + (info.Replaced != null ? " replaces=" + info.Replaced : "") +
            " user=\"" + Clip(userRequest.Trim(), 300) + "\"");
        return new TrustSessionResult
        {
            Success = true,
            Operation = "open",
            Token = token,
            Session = info,
            JournalPath = journal,
            Guidance = "Pass token as trustSessionToken (with allowMutations=true) to tekla_run_csharp. Tell the user " +
                       "the session is open until " + info.ExpiresAtUtc + " UTC and that tekla_close_trust_session " +
                       "ends it. Still describe each change before running it, and set MCP_ORIGIN where practical.",
        };
    }

    [McpServerTool(Name = "tekla_close_trust_session", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description(
        "End the open trust session now (see tekla_open_trust_session). Without a token it ends whichever session " +
        "is open; with statusOnly=true it only reports the open session (model, minutes left, runs) and ends nothing. " +
        "After closing, mutating scripts need tekla_check_csharp + expectedSha256 again.")]
    public static TrustSessionResult CloseTrustSession(
        ITeklaModelService model,
        [Description("Token of the session to end (optional).")] string? token = null,
        [Description("Only report the open session, do not end it (default false).")] bool statusOnly = false)
    {
        if (statusOnly)
        {
            var active = TrustSessions.Active();
            return new TrustSessionResult
            {
                Success = true,
                Operation = "status",
                Session = active,
                Guidance = active == null ? "No trust session is open." : null,
            };
        }
        var info = TrustSessions.Close(token, out var error);
        if (info == null)
            return new TrustSessionResult { Success = false, Operation = "close", Error = error };
        return new TrustSessionResult
        {
            Success = true,
            Operation = "close",
            Session = info,
            JournalPath = TrustJournal.Append(info.SessionId, "close", "runs=" + info.Runs),
        };
    }

    private static string Clip(string s, int max) => s.Length <= max ? s : s.Substring(0, max);

    /// <summary>Scripts that passed tekla_check_csharp, by checkId (issue #40).</summary>
    private static readonly ScriptCheckStore CheckedScripts = new ScriptCheckStore();

    private static ScriptResult CheckIdProblem(string code, string message)
    {
        var result = new ScriptResult
        {
            Success = false,
            Stage = "policy",
            CodeSha256 = ScriptEngine.ComputeCodeSha256(code),
            Guidance = "Nothing was compiled or executed.",
        };
        result.PolicyViolations.Add(message);
        return result;
    }

    [McpServerTool(Name = "tekla_search_api", ReadOnly = true, OpenWorld = false)]
    [Description(
        "Search the local Tekla Open API reference by keywords (type names + member signature lines). " +
        "ALWAYS verify signatures here before writing a tekla_run_csharp script — do not guess API members. " +
        "Good queries are 1-3 short tokens: 'Beam StartPoint', 'GetReportProperty', 'ModelObjectSelector'. " +
        "Follow up with tekla_get_api_doc to read a matched type's full page. " +
        "Works offline: the reference is generated from the installed Tekla on first use (cached per Tekla " +
        "build); if that is still running, the result says to call again shortly.")]
    public static ApiSearchResult SearchApi(
        ITeklaModelService model,
        [Description("Search keywords (type and/or member name fragments), e.g. 'Beam profile'.")] string query,
        [Description("Max matching types to return (default 10, max 50).")] int limit = 10)
        => ApiReference.Search(query ?? "", limit, model.GetApiReferenceSource());

    [McpServerTool(Name = "tekla_get_api_doc", ReadOnly = true, OpenWorld = false)]
    [Description(
        "Read the full local reference page for ONE Tekla Open API type: every constructor/property/method " +
        "signature with summaries (Markdown). Accepts a short name ('Beam') or a full name " +
        "('Tekla.Structures.Model.Beam'). Use after tekla_search_api to confirm exact signatures before scripting.")]
    public static ApiTypeDoc GetApiDoc(
        ITeklaModelService model,
        [Description("Type name, short or fully qualified.")] string typeName,
        [Description("Truncate the page to this many characters (default 24000).")] int maxChars = 24_000)
        => ApiReference.GetTypeDoc(typeName ?? "", maxChars, model.GetApiReferenceSource());

    [McpServerTool(Name = "tekla_get_api_reference_status", ReadOnly = true, OpenWorld = false)]
    [Description("Check whether the offline Tekla Open API reference is available and return its " +
                 "resolved directory, origin (generated from the installed Tekla / configured / repository) " +
                 "or exact setup guidance. Call this before a scripting session — on the first call for a " +
                 "Tekla build it also starts generating the reference in the background (generating=true: " +
                 "call again shortly).")]
    public static ApiReferenceStatus GetApiReferenceStatus(ITeklaModelService model)
        => ApiReference.GetStatus(model.GetApiReferenceSource());
}
