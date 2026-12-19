using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using TeklaMcp.Core.FileExchange;
using TeklaMcp.Core.Models;
using TeklaMcp.Mock;
using Xunit;

namespace TeklaMcp.Tests;

/// <summary>
/// tekla_create_connections_from_file: row parsing (component number or name, typed attributes,
/// part references "NAME@x,y,z"), reference resolution to the nearest part of that name, the
/// preview/apply gate, replace of the same component only, and the per-row status colour.
/// </summary>
public class ConnectionFileImportTests : IDisposable
{
    private readonly string _root;
    private readonly MockTeklaModelService _model;
    private readonly string _arba, _rib1, _rib2;

    private static Point3D P(double x, double y, double z) => new Point3D(x, y, z);

    public ConnectionFileImportTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "teklamcp-conn-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _model = new MockTeklaModelService { FilePolicyOverride = new FilePathPolicy(new[] { _root }) };
        var created = _model.CreateParts(new[]
        {
            new PartSpec { Kind = "beam", Name = "ARBALETRIER", Profile = "IPE300", Start = P(0, 0, 0), End = P(4000, 0, 0) },
            new PartSpec { Kind = "beam", Name = "NERVURE", Profile = "IPE160", Start = P(1000, 2000, 0), End = P(1000, 100, 0) },
            new PartSpec { Kind = "beam", Name = "NERVURE", Profile = "IPE160", Start = P(3000, 2000, 0), End = P(3000, 100, 0) },
        }, apply: true);
        _arba = created.CreatedGuids[0];
        _rib1 = created.CreatedGuids[1];
        _rib2 = created.CreatedGuids[2];
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    private string Write(params string[] lines)
    {
        var path = Path.Combine(_root, "connections.jsonl");
        File.WriteAllLines(path, lines);
        return path;
    }

    private ConnectionFileCreateResult Run(string path, bool apply, bool replace = false) =>
        _model.CreateConnectionsFromFile(new ConnectionFileCreateRequest { Path = path, Apply = apply, Replace = replace });

    // ------------------------------------------------------------------- parsing --

    private static DataFileRow Row(string component, params (string Key, string Value)[] values) =>
        new DataFileRow
        {
            LineNumber = 1,
            Guid = component,
            Values = values.Select(v => new KeyValuePair<string, string>(v.Key, v.Value)).ToList(),
        };

    [Fact]
    public void Parse_NumberedComponent_TypedAttributes()
    {
        var ok = ConnectionFileRowParser.TryParse(
            Row("144", ("primary", "ARBALETRIER@0,0,0"), ("secondaries", "NERVURE@1000,100,0;" + Guid.Empty),
                ("attr:tpl1", "20"), ("attrInt:nb", "3"), ("attr:mat", "S355"), ("upVector", "0,0,1")),
            out var row, out var error);
        Assert.True(ok, error);
        Assert.Equal(144, row.Spec.Number);
        Assert.Equal("ARBALETRIER@0,0,0", row.PrimaryRef);
        Assert.Equal(2, row.SecondaryRefs.Count);
        Assert.Equal(1, row.Spec.UpVector!.Z);
        var attrs = row.Spec.Attributes.ToDictionary(a => a.Name);
        Assert.Equal("double", attrs["tpl1"].Type);
        Assert.Equal("int", attrs["nb"].Type);
        Assert.Equal("string", attrs["mat"].Type);
    }

    [Fact]
    public void Parse_NamedComponent_IsCustom()
    {
        Assert.True(ConnectionFileRowParser.TryParse(
            Row("Platine TDA", ("primary", Guid.NewGuid().ToString()), ("secondaries", Guid.NewGuid().ToString())),
            out var row, out var error), error);
        Assert.Equal(-1, row.Spec.Number);
        Assert.Equal("Platine TDA", row.Spec.Name);
    }

    [Theory]
    [InlineData("primary", "", "primary")]
    [InlineData("secondaries", "", "secondar")]
    [InlineData("bogus", "1", "Unknown column")]
    [InlineData("attrInt:nb", "2.5", "integer")]
    [InlineData("upVector", "0,0", "upVector")]
    public void Parse_Errors(string key, string value, string expected)
    {
        var values = new List<(string, string)> { ("primary", Guid.NewGuid().ToString()), ("secondaries", Guid.NewGuid().ToString()) };
        values.RemoveAll(v => v.Item1 == key);
        values.Add((key, value));
        Assert.False(ConnectionFileRowParser.TryParse(Row("144", values.ToArray()), out _, out var error));
        Assert.Contains(expected, error, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("STATUS_OK", "green")]
    [InlineData("OK", "green")]
    [InlineData("STATUS_WARNING", "yellow")]
    [InlineData("STATUS_ERROR", "red")]
    [InlineData("STATUS_UNKNOWN", "unknown")]
    [InlineData("", "unknown")]
    public void StatusColours(string status, string colour) =>
        Assert.Equal(colour, ConnectionStatusColors.Color(status));

    // ----------------------------------------------------------- references ------

    [Fact]
    public void Reference_NearestPartOfThatName()
    {
        var resolver = new PartReferenceResolver(name => _model.FindObjects(new ObjectQuery { NameContains = name }, 5000), 500);
        Assert.True(resolver.TryResolve("NERVURE@1010,150,20", out var guid, out var note, out var error), error);
        Assert.Equal(_rib1, guid);
        Assert.Contains("NERVURE", note);
        // A plain GUID passes through untouched.
        Assert.True(resolver.TryResolve(_arba, out guid, out _, out _));
        Assert.Equal(_arba, guid);
    }

    [Fact]
    public void Reference_TooFarOrAmbiguousOrUnknown()
    {
        var resolver = new PartReferenceResolver(name => _model.FindObjects(new ObjectQuery { NameContains = name }, 5000), 500);
        Assert.False(resolver.TryResolve("NERVURE@1000,100,5000", out _, out _, out var far));
        Assert.Contains("500", far);
        var wide = new PartReferenceResolver(name => _model.FindObjects(new ObjectQuery { NameContains = name }, 5000), 1500);
        Assert.False(wide.TryResolve("NERVURE@2000,1000,0", out _, out _, out var ambiguous));
        Assert.Contains("ambiguous", ambiguous, StringComparison.OrdinalIgnoreCase);
        Assert.False(resolver.TryResolve("POTEAU@0,0,0", out _, out _, out var none));
        Assert.Contains("POTEAU", none);
        Assert.False(resolver.TryResolve("NERVURE@1,2", out _, out _, out var bad));
        Assert.Contains("x,y,z", bad);
    }

    // --------------------------------------------------------------- runner ------

    private string Row144(string secondaryRef = "NERVURE@1000,100,0") =>
        "{\"component\":\"144\",\"primary\":\"ARBALETRIER@1000,0,0\",\"secondaries\":\"" + secondaryRef + "\",\"attr:tpl1\":\"20\"}";

    [Fact]
    public void Preview_ResolvesAndWritesNothing()
    {
        var path = Write(Row144(), Row144("NERVURE@3000,100,0"));
        var result = Run(path, apply: false);
        Assert.Equal(2, result.ValidRows);
        Assert.Equal(0, result.InvalidRows);
        Assert.False(result.Write.Applied);
        Assert.Equal(0, result.Write.CreatedCount);
        Assert.Empty(_model.GetConnections(_arba));
        Assert.Equal(_arba, result.Rows[0].PrimaryGuid);
        Assert.Equal(_rib2, result.Rows[1].SecondaryGuids.Single());
        Assert.All(result.Rows, r => Assert.Equal("planned", r.Outcome));
        Assert.Contains("PREVIEW", result.Message);
    }

    [Fact]
    public void Apply_CreatesAndReportsGreen()
    {
        var path = Write(Row144(), Row144("NERVURE@3000,100,0"));
        var result = Run(path, apply: true);
        Assert.Equal(2, result.Write.CreatedCount);
        Assert.Equal(2, result.Green);
        Assert.All(result.Rows, r => Assert.Equal("created", r.Outcome));
        Assert.All(result.Rows, r => Assert.Equal("green", r.Color));
        Assert.Equal(2, _model.GetConnections(_arba).Count);
    }

    [Fact]
    public void InvalidRow_NothingCreated()
    {
        var path = Write(Row144(), Row144("NERVURE@9999,9999,0"));
        var result = Run(path, apply: false);
        Assert.Equal(1, result.InvalidRows);
        Assert.Contains("line 2", result.Message);
        Assert.Empty(_model.GetConnections(_arba));
        Assert.Equal(0, Run(path, apply: true).Write.CreatedCount);
        Assert.Empty(_model.GetConnections(_arba));
    }

    [Fact]
    public void Replace_DeletesTheSameComponentOnly()
    {
        _model.CreateConnections(new[]
        {
            new ConnectionSpec { Number = 144, PrimaryGuid = _arba, SecondaryGuids = { _rib1 } },
            new ConnectionSpec { Number = 11, PrimaryGuid = _arba, SecondaryGuids = { _rib1 } },
        }, apply: true);
        var before = _model.GetConnections(_rib1).Select(c => c.Guid).ToList();

        var path = Write(Row144());
        var preview = Run(path, apply: false, replace: true);
        Assert.Equal(1, preview.Rows[0].Replaced);

        var result = Run(path, apply: true, replace: true);
        Assert.Equal(1, result.Write.CreatedCount);
        Assert.Equal(1, result.Write.DeletedCount);
        var after = _model.GetConnections(_rib1);
        Assert.Equal(2, after.Count);
        Assert.Contains(after, c => c.Number == 11 && before.Contains(c.Guid));
        Assert.Contains(after, c => c.Number == 144 && !before.Contains(c.Guid));
    }

    [Fact]
    public void Paging_MaxObjectsAndCursor()
    {
        var path = Write(Row144(), Row144("NERVURE@3000,100,0"));
        var first = _model.CreateConnectionsFromFile(new ConnectionFileCreateRequest { Path = path, MaxObjects = 1 });
        Assert.True(first.Truncated);
        Assert.Equal("1", first.NextCursor);
        var second = _model.CreateConnectionsFromFile(new ConnectionFileCreateRequest { Path = path, MaxObjects = 1, Cursor = first.NextCursor });
        Assert.False(second.Truncated);
        Assert.Equal(_rib2, second.Rows.Single().SecondaryGuids.Single());
    }

    [Fact]
    public void PathOutsideRoot_IsRefused()
    {
        var result = Run(Path.Combine(Path.GetTempPath(), "elsewhere.jsonl"), apply: false);
        Assert.Equal(0, result.RowsRead);
        Assert.False(string.IsNullOrEmpty(result.Message));
    }
}
