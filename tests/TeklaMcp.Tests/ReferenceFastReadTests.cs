using System;
using System.IO;
using System.Linq;
using System.Threading;
using TeklaMcp.Core;
using TeklaMcp.Core.FileExchange;
using TeklaMcp.Core.Ifc;
using TeklaMcp.Core.Models;
using TeklaMcp.Mock;
using Xunit;

namespace TeklaMcp.Tests;

/// <summary>Fork lot 4: IFC entity index, region filter, fast export, background placement jobs.</summary>
public class ReferenceFastReadTests : IDisposable
{
    private readonly string _root;
    private readonly MockTeklaModelService _model;

    public ReferenceFastReadTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "teklamcp-reference-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _model = new MockTeklaModelService { FilePolicyOverride = new FilePathPolicy(new[] { _root }) };
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    private const string Ifc =
        "ISO-10303-21;\n" +
        "HEADER;\nFILE_NAME('x.ifc','2026-01-01',(''),(''),'','','');\nENDSEC;\n" +
        "DATA;\n" +
        "#10=IFCBEAM('2X_m0ckRef000xxxxxxxxx',#2,'Poutre \\X2\\00E9\\X0\\ 1',$,'IPE300',#20,#30,'1');\n" +
        "#11=IFCCOLUMN('3Ab0ckRef001xxxxxxxxxx',#2,\n  'Poteau\n  P1',$,$,#21,#31,'2');\n" +
        "#12=IFCRELAGGREGATES('1Zz0ckRef002xxxxxxxxxx',#2,$,$,#10,(#11));\n" +
        "#13=IFCPROPERTYSINGLEVALUE('Name',$,IFCLABEL('x'),$);\n" +
        "#14=IFCPLATE('0Pl0ckRef003xxxxxxxxxx',#2,$,$,$,#22,#32,'3');\n" +
        "ENDSEC;\nEND-ISO-10303-21;\n";

    [Fact]
    public void Index_maps_globalids_to_entity_and_name()
    {
        var index = IfcEntityIndex.Read(new StringReader(Ifc));
        Assert.Equal(3, index.Count);
        Assert.True(index.TryGet("2X_m0ckRef000xxxxxxxxx", out var beam));
        Assert.Equal("IFCBEAM", beam.Entity);
        Assert.Equal("Poutre \u00e9 1", beam.Name);
        Assert.True(index.TryGet("3Ab0ckRef001xxxxxxxxxx", out var column));
        Assert.Equal("IFCCOLUMN", column.Entity);
        Assert.StartsWith("Poteau", column.Name);
        Assert.True(index.TryGet("0Pl0ckRef003xxxxxxxxxx", out var plate));
        Assert.Null(plate.Name);
        Assert.False(index.TryGet("1Zz0ckRef002xxxxxxxxxx", out _)); // relations are not objects
    }

    [Fact]
    public void Archicad_style_statements_that_only_look_like_objects_are_skipped()
    {
        const string ifc =
            "DATA;\n" +
            "#1=IFCMATERIAL('Acier galvanise S235JR');\n" +                       // 22 chars, no owner history
            "#2=IFCPRESENTATIONLAYERASSIGNMENT('STRUCTURE-METAL-00001',$,(#5),$);\n" +
            "#3=IFCBUILDINGELEMENTPROXY('0abc-def-ghi-jkl-mnopq',#9,'Bad',$,$,#20,#30,$);\n" + // '-' is not base 64
            "#4=IFCBEAM('1yNsrd6Vv1Ae4Yk3vqZpNq',#9,'IPE 300',$,'Poutre principale',#20,#30,'B1');\n" +
            "#5=IFCWALL('2yNsrd6Vv1Ae4Yk3vqZpNq',$,$,$,$,#20,#30,$);\n" +       // IFC4: owner history omitted
            "ENDSEC;\n";
        var index = IfcEntityIndex.Read(new StringReader(ifc));
        Assert.Equal(2, index.Count);
        Assert.Equal(1, index.Rejected);
        Assert.True(index.TryGet("1yNsrd6Vv1Ae4Yk3vqZpNq", out var beam));
        Assert.Equal("IPE 300", beam.Name);
        Assert.Equal("Poutre principale", beam.ObjectType);
        Assert.True(index.ObjectTypesFilled >= 1);
        Assert.True(index.TryGet("2yNsrd6Vv1Ae4Yk3vqZpNq", out var wall));
        Assert.Equal("IFCWALL", wall.Entity);
        Assert.Null(wall.Name);
        Assert.True(IfcEntityIndex.IsGlobalId("0VZkpIecn7$9mG$7iL8u45"));
        Assert.False(IfcEntityIndex.IsGlobalId("9VZkpIecn7$9mG$7iL8u45"));
    }

    [Fact]
    public void A_large_file_is_read_as_a_stream()
    {
        var path = Path.Combine(_root, "big.ifc");
        using (var w = new StreamWriter(path))
        {
            w.WriteLine("ISO-10303-21;\nHEADER;\nENDSEC;\nDATA;");
            for (var i = 0; i < 50000; i++)
            {
                var id = "1" + i.ToString("D21");
                w.WriteLine("#" + (i + 10) + "=IFCMEMBER('" + id + "',#2,'M" + i + "',$,$,#20,#30,$);");
                w.WriteLine("#" + (i + 100000) + "=IFCCARTESIANPOINT((" + i + ".,0.,0.));");
            }
            w.WriteLine("ENDSEC;\nEND-ISO-10303-21;");
        }
        var index = IfcEntityIndex.Read(path);
        Assert.Equal(50000, index.Count);
        Assert.True(index.TryGet("1" + 49999.ToString("D21"), out var last));
        Assert.Equal("M49999", last.Name);
    }

    [Fact]
    public void Step_escapes_are_decoded()
    {
        Assert.Equal("\u00e9t\u00e9", IfcEntityIndex.Decode("\\X2\\00E9\\X0\\t\\X2\\00E9\\X0\\"));
        Assert.Equal("\u00e9", IfcEntityIndex.Decode("\\X\\E9"));
        Assert.Equal("it's", IfcEntityIndex.Decode("it''s"));
    }

    [Fact]
    public void Region_keeps_only_objects_whose_box_meets_it()
    {
        var region = new Box3D(new Point3D(0, 0, 0), new Point3D(7000, 100, 100));
        Assert.True(ReferenceRegion.Meets(0, 0, 0, 5800, 200, 400, region));
        Assert.True(ReferenceRegion.Meets(6000, 0, 0, 11800, 200, 400, region));
        Assert.False(ReferenceRegion.Meets(12000, 0, 0, 17800, 200, 400, region));
        Assert.False(ReferenceRegion.Meets(new ReferenceGeometryInfo(), region)); // no box, no match
    }

    [Fact]
    public void Fast_export_in_a_region_lists_type_name_and_report_box()
    {
        var path = Path.Combine(_root, "zone.jsonl");
        var result = _model.ExportReferenceObjectsToFile(new ReferenceExportRequest
        {
            Path = path, Region = new Box3D(new Point3D(0, 0, 0), new Point3D(7000, 100, 100)),
        });
        Assert.Equal(2, result.Written);
        var lines = File.ReadAllLines(path);
        Assert.All(lines, l => Assert.Contains("tekla-report-bbox", l));
        Assert.Contains(lines, l => l.Contains("\"IFCBEAM\""));
        Assert.Contains(lines, l => l.Contains("\"IFCCOLUMN\""));
        Assert.DoesNotContain(lines, l => l.Contains("\"placementSource\":\"ifc-file\""));

        var detailed = _model.ExportReferenceObjectsToFile(new ReferenceExportRequest
        {
            Path = Path.Combine(_root, "full.jsonl"), Details = true,
        });
        Assert.Equal(6, detailed.Written);
        Assert.Contains("ifc-file", File.ReadAllText(Path.Combine(_root, "full.jsonl")));
    }

    [Fact]
    public void Job_store_reports_running_then_done_and_failed()
    {
        var store = new ReferenceJobStore();
        using var gate = new ManualResetEventSlim(false);
        var job = store.Start(new ReferenceModelJob { Kind = "insert" }, j =>
        {
            j.Outcome = WriteOutcome.Unknown;
            gate.Wait(5000);
            return true;
        }, 0);
        Assert.Equal("running", job.State);
        Assert.Contains("poll", job.Message ?? "", StringComparison.OrdinalIgnoreCase);
        gate.Set();
        ReferenceModelJob? polled = null;
        for (var i = 0; i < 100 && (polled = store.Get(job.JobId))!.State == "running"; i++) Thread.Sleep(20);
        Assert.Equal("done", polled!.State);
        Assert.Equal(WriteOutcome.Committed, polled.Outcome);

        var failed = store.Start(new ReferenceModelJob { Kind = "insert" }, j =>
        {
            j.Outcome = WriteOutcome.Unknown;
            throw new InvalidOperationException("Tekla refused the file");
        }, 5);
        Assert.Equal("failed", failed.State);
        Assert.Equal(WriteOutcome.Unknown, failed.Outcome); // the write had begun: never "not written"
        Assert.Contains("refused", failed.Message);
        Assert.Null(store.Get("ref-none"));
    }

    [Fact]
    public void Mock_places_and_moves_reference_models_through_jobs()
    {
        var before = _model.ListReferenceModels();
        Assert.Single(before);

        var preview = _model.PlaceReferenceModel(new ReferenceModelPlacement { File = @"C:\ifc\kmd.ifc" }, false, 5);
        Assert.Equal("planned", preview.State);
        Assert.Single(_model.ListReferenceModels());

        var insert = _model.PlaceReferenceModel(new ReferenceModelPlacement
        {
            File = @"C:\ifc\kmd.ifc", Position = new Point3D(1000, 0, 0), Title = "KMD",
        }, true, 5);
        Assert.Equal("done", insert.State);
        Assert.Equal(2, _model.ListReferenceModels().Count);
        Assert.Equal("done", _model.GetReferenceModelJob(insert.JobId)!.State);

        var move = _model.PlaceReferenceModel(new ReferenceModelPlacement
        {
            ReferenceModelId = 900, Position = new Point3D(0, 0, 200), RotationDeg = 90,
        }, true, 5);
        Assert.Equal("move", move.Kind);
        Assert.Equal(200, move.After!.Position.Z);
        Assert.Equal(90, _model.ListReferenceModels().First(r => r.Id == 900).RotationDeg);
        Assert.Throws<ArgumentException>(() =>
            _model.PlaceReferenceModel(new ReferenceModelPlacement { ReferenceModelId = 1 }, false, 0));
    }
}
