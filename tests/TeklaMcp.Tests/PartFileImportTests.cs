using System;
using System.IO;
using System.Linq;
using TeklaMcp.Core.FileExchange;
using TeklaMcp.Core.Models;
using TeklaMcp.Mock;
using Xunit;

namespace TeklaMcp.Tests;

/// <summary>
/// tekla_create_parts_from_file: row parsing (beam, polybeam with arc points, fittings, UDAs,
/// position) and the runner's preview/apply gate, all-or-nothing page and paging — through the
/// mock, which shares PartFileImportRunner with the live backend.
/// </summary>
public class PartFileImportTests : IDisposable
{
    private readonly string _root;
    private readonly MockTeklaModelService _model;

    public PartFileImportTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "teklamcp-parts-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _model = new MockTeklaModelService { FilePolicyOverride = new FilePathPolicy(new[] { _root }) };
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    private string Write(string name, params string[] lines)
    {
        var path = Path.Combine(_root, name);
        File.WriteAllLines(path, lines);
        return path;
    }

    private const string Beam =
        "{\"kind\":\"beam\",\"sx\":0,\"sy\":0,\"sz\":3500,\"ex\":4000,\"ey\":0,\"ez\":3600," +
        "\"profile\":\"IPE160\",\"material\":\"S235JR\",\"name\":\"PANNE\",\"class\":\"6\"," +
        "\"plane\":\"middle\",\"rotation\":\"TOP\",\"depth\":\"BEHIND\",\"rotationOffset\":8.4," +
        "\"uda:COMMENT\":\"auto\"}";

    private const string Poly =
        "{\"kind\":\"polybeam\",\"points\":\"-16263,-4236,3928;-8569,-8239,3928,arc;-7,-9620,3928\"," +
        "\"profile\":\"PL80*8\",\"name\":\"RAMASSE CHEVRONS\"," +
        "\"fittings\":\"-7,-9620,3928,1,0,0,0,0,1\"}";

    private static DataFileRow Row(string json)
    {
        var reader = new DataFileReader(DataFileWriters.Jsonl, PartFileRowParser.KindColumn);
        return reader.Read(new StringReader(json)).Single();
    }

    [Fact]
    public void ParsesABeamWithPositionAndUda()
    {
        Assert.True(PartFileRowParser.TryParse(Row(Beam), out var spec, out var error), error);
        Assert.Equal("beam", spec.Kind);
        Assert.Equal(4000, spec.End!.X);
        Assert.Equal("MIDDLE", spec.Position!.Plane);
        Assert.Equal(8.4, spec.Position.RotationOffset);
        Assert.Equal("auto", spec.Udas["COMMENT"]);
    }

    [Fact]
    public void ParsesAPolybeamArcPointAndFitting()
    {
        Assert.True(PartFileRowParser.TryParse(Row(Poly), out var spec, out var error), error);
        Assert.Equal(3, spec.Contour.Count);
        Assert.Equal(new[] { 1 }, spec.ArcPointIndices);
        Assert.Single(spec.Fittings);
        Assert.Equal(-9620, spec.Fittings[0].Origin.Y);
    }

    [Theory]
    [InlineData("{\"kind\":\"truss\",\"profile\":\"IPE100\"}", "Unknown kind")]
    [InlineData("{\"kind\":\"beam\",\"profile\":\"IPE100\",\"sx\":0}", "Missing or invalid")]
    [InlineData("{\"kind\":\"beam\",\"sx\":0,\"sy\":0,\"sz\":0,\"ex\":1,\"ey\":0,\"ez\":0}", "Missing profile")]
    [InlineData("{\"kind\":\"beam\",\"profile\":\"IPE100\",\"sx\":0,\"sy\":0,\"sz\":0,\"ex\":1,\"ey\":0,\"ez\":0,\"colour\":\"red\"}", "Unknown column")]
    [InlineData("{\"kind\":\"polybeam\",\"profile\":\"PL8*80\",\"points\":\"0,0,0,arc;1,0,0;2,0,0\"}", "first or last")]
    [InlineData("{\"kind\":\"plate\",\"profile\":\"PL10\",\"points\":\"0,0,0;1,0,0;1,1,0,arc\"}", "4th field")]
    [InlineData("{\"kind\":\"polybeam\",\"profile\":\"PL8*80\",\"points\":\"0,0,0;1,0,0\",\"fittings\":\"0,0,0,1,0,0,2,0,0\"}", "parallel")]
    public void RejectsBadRows(string json, string expected)
    {
        Assert.False(PartFileRowParser.TryParse(Row(json), out _, out var error));
        Assert.Contains(expected, error);
    }

    [Fact]
    public void PreviewCreatesNothingAndApplyCreatesEveryRow()
    {
        var path = Write("parts.jsonl", Beam, Poly);
        var before = _model.GetAllObjects().Count;

        var preview = _model.CreatePartsFromFile(new PartFileCreateRequest { Path = path });
        Assert.Equal(2, preview.ValidRows);
        Assert.Equal(1, preview.FittingsRequested);
        Assert.Equal(2, preview.Write.PlannedCount);
        Assert.Equal(before, _model.GetAllObjects().Count);
        Assert.Contains("PREVIEW ONLY", preview.Message);

        var applied = _model.CreatePartsFromFile(new PartFileCreateRequest { Path = path, Apply = true });
        Assert.Equal(2, applied.Write.CreatedCount);
        Assert.Equal(before + 2, _model.GetAllObjects().Count);
        Assert.Contains(_model.GetAllObjects(), o => o.Type == "PolyBeam" && o.Name == "RAMASSE CHEVRONS");
    }

    [Fact]
    public void AnInvalidRowRefusesTheWholePage()
    {
        var path = Write("bad.jsonl", Beam, "{\"kind\":\"beam\",\"profile\":\"IPE100\"}");
        var before = _model.GetAllObjects().Count;

        var result = _model.CreatePartsFromFile(new PartFileCreateRequest { Path = path, Apply = true });
        Assert.Equal(1, result.InvalidRows);
        Assert.Equal(0, result.Write.CreatedCount);
        Assert.Equal(before, _model.GetAllObjects().Count);
        Assert.Contains("line 2", result.Message);
    }

    [Fact]
    public void PagesThroughTheFileWithTheCursor()
    {
        var path = Write("paged.jsonl", Beam, Beam, Beam);
        var first = _model.CreatePartsFromFile(new PartFileCreateRequest { Path = path, Apply = true, MaxObjects = 2 });
        Assert.True(first.Truncated);
        Assert.Equal("2", first.NextCursor);
        Assert.Equal(2, first.Write.CreatedCount);

        var second = _model.CreatePartsFromFile(new PartFileCreateRequest
        {
            Path = path, Apply = true, MaxObjects = 2, Cursor = first.NextCursor,
        });
        Assert.False(second.Truncated);
        Assert.Equal(1, second.Write.CreatedCount);
    }

    [Fact]
    public void RefusesAPathOutsideTheAllowedRoots()
    {
        var outside = Path.Combine(Path.GetTempPath(), "outside-" + Guid.NewGuid().ToString("N") + ".jsonl");
        var result = _model.CreatePartsFromFile(new PartFileCreateRequest { Path = outside });
        Assert.Equal(0, result.RowsRead);
        Assert.False(string.IsNullOrEmpty(result.Message));
    }

    private static string Named(string name, int i) =>
        "{\"kind\":\"beam\",\"sx\":" + i + ",\"sy\":0,\"sz\":0,\"ex\":" + i + ",\"ey\":1000,\"ez\":0," +
        "\"profile\":\"22*150\",\"name\":\"" + name + "\"}";

    [Fact]
    public void CutAndWeldToReferenceEarlierRows()
    {
        var path = Write("links.jsonl",
            "{\"kind\":\"polybeam\",\"id\":\"R1\",\"points\":\"0,0,0;500,100,0,arc;1000,0,0\",\"profile\":\"UPN180\",\"name\":\"RIVE\"}",
            "{\"kind\":\"polybeam\",\"weldTo\":\"R1\",\"points\":\"0,50,0;500,150,0,arc;1000,50,0\",\"profile\":\"PL80*8\"}",
            "{\"kind\":\"cut\",\"target\":\"R1\",\"sx\":0,\"sy\":0,\"sz\":0,\"ex\":0,\"ey\":400,\"ez\":0,\"profile\":\"HEA300\"}",
            "{\"kind\":\"cut\",\"target\":\"R1\",\"points\":\"0,0,0;10,0,0;10,10,0\",\"profile\":\"PL20\"}");
        var preview = _model.CreatePartsFromFile(new PartFileCreateRequest { Path = path });
        Assert.Equal(0, preview.InvalidRows);
        Assert.Equal(2, preview.CutsRequested);
        Assert.Equal(1, preview.AssemblyLinksRequested);
        Assert.Equal(2, preview.Write.PlannedCount);

        var applied = _model.CreatePartsFromFile(new PartFileCreateRequest { Path = path, Apply = true });
        Assert.Equal(2, applied.Write.CreatedCount);
        Assert.Equal(2, applied.Write.CutCount);
        Assert.Equal(1, applied.Write.AssemblyLinkCount);
        Assert.Empty(applied.Write.Errors);
    }

    [Fact]
    public void UnknownOrForwardReferenceIsAnInvalidRow()
    {
        var path = Write("badref.jsonl",
            "{\"kind\":\"cut\",\"target\":\"R9\",\"sx\":0,\"sy\":0,\"sz\":0,\"ex\":0,\"ey\":400,\"ez\":0,\"profile\":\"HEA300\"}",
            "{\"kind\":\"beam\",\"id\":\"R9\",\"sx\":0,\"sy\":0,\"sz\":0,\"ex\":0,\"ey\":400,\"ez\":0,\"profile\":\"HEA300\"}",
            "{\"kind\":\"beam\",\"id\":\"R9\",\"sx\":0,\"sy\":0,\"sz\":0,\"ex\":0,\"ey\":400,\"ez\":0,\"profile\":\"HEA300\"}");
        var result = _model.CreatePartsFromFile(new PartFileCreateRequest { Path = path, Apply = true });
        Assert.Equal(2, result.InvalidRows);
        Assert.Equal(0, result.Write.CreatedCount);
        Assert.Contains("earlier row", result.Message);
        Assert.Contains("Duplicate id", result.Message);
    }

    [Fact]
    public void PageNeverEndsBeforeACutRow()
    {
        var path = Write("page.jsonl",
            "{\"kind\":\"beam\",\"id\":\"A\",\"sx\":0,\"sy\":0,\"sz\":0,\"ex\":0,\"ey\":400,\"ez\":0,\"profile\":\"HEA300\"}",
            "{\"kind\":\"cut\",\"target\":\"A\",\"sx\":0,\"sy\":0,\"sz\":0,\"ex\":0,\"ey\":100,\"ez\":0,\"profile\":\"D50\"}",
            "{\"kind\":\"cut\",\"target\":\"A\",\"sx\":0,\"sy\":200,\"sz\":0,\"ex\":0,\"ey\":300,\"ez\":0,\"profile\":\"D50\"}",
            Named("X", 1));
        var first = _model.CreatePartsFromFile(new PartFileCreateRequest { Path = path, Apply = true, MaxObjects = 1 });
        Assert.Equal(3, first.RowsRead);
        Assert.True(first.Truncated);
        Assert.Equal("3", first.NextCursor);
        Assert.Equal(2, first.Write.CutCount);
    }

    [Fact]
    public void ReplaceNamesDeletesExactNamesOnTheFirstPageOnly()
    {
        var seed = Write("seed.jsonl", Named("VOLIGE", 1), Named("VOLIGE", 2), Named("VOLIGE RIVE", 3));
        _model.CreatePartsFromFile(new PartFileCreateRequest { Path = seed, Apply = true });

        var path = Write("new.jsonl", Named("VOLIGE", 10), Named("VOLIGE", 11), Named("VOLIGE", 12));
        var preview = _model.CreatePartsFromFile(new PartFileCreateRequest { Path = path, ReplaceNames = "volige" });
        Assert.Equal(2, preview.ReplacedCount);

        var first = _model.CreatePartsFromFile(new PartFileCreateRequest
        {
            Path = path, Apply = true, ReplaceNames = "VOLIGE", MaxObjects = 2,
        });
        Assert.Equal(2, first.ReplacedCount);
        Assert.Equal(2, first.Write.DeletedCount);
        var second = _model.CreatePartsFromFile(new PartFileCreateRequest
        {
            Path = path, Apply = true, ReplaceNames = "VOLIGE", MaxObjects = 2, Cursor = first.NextCursor,
        });
        Assert.Null(second.ReplacedCount);
        Assert.Equal(3, _model.DeletePartsByName(new[] { "VOLIGE" }, apply: false).PlannedCount);
        Assert.Equal(1, _model.DeletePartsByName(new[] { "VOLIGE RIVE" }, apply: false).PlannedCount);
    }

    [Fact]
    public void CreatedGuidsAreCappedUnlessAsked()
    {
        var path = Write("many.jsonl", Enumerable.Range(0, 25).Select(i => Named("N", i)).ToArray());
        var capped = _model.CreatePartsFromFile(new PartFileCreateRequest { Path = path, Apply = true });
        Assert.Equal(25, capped.Write.CreatedCount);
        Assert.Equal(20, capped.Write.CreatedGuids.Count);
        Assert.Equal(5, capped.CreatedGuidsOmitted);
        Assert.True(capped.Write.Preview.Count <= 5);

        var full = _model.CreatePartsFromFile(new PartFileCreateRequest { Path = path, Apply = true, IncludeGuids = true });
        Assert.Equal(25, full.Write.CreatedGuids.Count);
    }
}
