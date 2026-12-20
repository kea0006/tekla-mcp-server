using System;
using System.Linq;
using TeklaMcp.Core.Ifc;
using Xunit;

namespace TeklaMcp.Tests;

/// <summary>kea.10: linking Tekla reference objects to the GlobalIds of the IFC file.</summary>
public class IfcLinkTests
{
    [Fact]
    public void GlobalId_and_guid_convert_both_ways()
    {
        Assert.Equal("0000000000000000000000", IfcGuid.Compress(Guid.Empty));
        Assert.Equal("3$$$$$$$$$$$$$$$$$$$$$", IfcGuid.Compress(Guid.Parse("ffffffff-ffff-ffff-ffff-ffffffffffff")));
        var random = new Random(7);
        for (var i = 0; i < 200; i++)
        {
            var bytes = new byte[16];
            random.NextBytes(bytes);
            var guid = new Guid(bytes);
            var id = IfcGuid.Compress(guid);
            Assert.Equal(22, id.Length);
            Assert.True(IfcEntityIndex.IsGlobalId(id));
            Assert.True(IfcGuid.TryExpand(id, out var back));
            Assert.Equal(guid, back);
        }
        Assert.False(IfcGuid.TryExpand("not a global id at all", out _));
    }

    [Fact]
    public void Values_read_from_Tekla_become_GlobalIds_in_any_usual_form()
    {
        var guid = Guid.Parse("1e0e9a24-6e4d-4f16-8d7a-58b1e66ebc1e");
        var id = IfcGuid.Compress(guid);
        Assert.Equal("0U3feaRarF5erwMB7cRhmU", id); // IfcOpenShell's ifcopenshell.guid.compress gives the same
        Assert.Equal(id, IfcGuid.ToGlobalId(id));
        Assert.Equal(id, IfcGuid.ToGlobalId(guid.ToString("D").ToUpperInvariant()));
        Assert.Equal(id, IfcGuid.ToGlobalId(guid.ToString("B")));
        Assert.Equal(id, IfcGuid.ToGlobalId("ID" + guid.ToString("D").ToUpperInvariant()));
        Assert.Null(IfcGuid.ToGlobalId("C:\\models\\TSM-CHA-IFC.ifc"));
        Assert.Equal(guid.ToString("B"), IfcLinkProbe.InForm(id, "{guid}"));
        Assert.Equal(id, IfcLinkProbe.InForm(id, "ifc"));
    }

    [Fact]
    public void The_cheapest_link_that_most_of_the_sample_agrees_on_is_chosen()
    {
        var probe = new IfcLinkProbe { TeklaSampled = 20, FileSampled = 20 };
        probe.TeklaMatches[IfcLinkProbe.ObjectGuid] = 0;
        probe.TeklaMatches["EXTERNAL.GUID"] = 20;
        probe.DirectHits["guid"] = 20;
        probe.BatchAligned["guid"] = true;
        Assert.Equal((IfcLinkProbe.Property, "EXTERNAL.GUID"), probe.Choose());

        probe.TeklaMatches["EXTERNAL.GUID"] = 3;  // a few by chance is not a link
        Assert.Equal((IfcLinkProbe.Batch, "guid"), probe.Choose());
        probe.BatchAligned["guid"] = false;     // batch answers out of order (the kea.9 symptom)
        Assert.Equal((IfcLinkProbe.Direct, "guid"), probe.Choose());
        probe.DirectHits["guid"] = 2;
        Assert.Null(probe.Choose());
        Assert.Contains("EXTERNAL.GUID 3/20", probe.Describe());

        probe.TeklaMatches[IfcLinkProbe.ObjectGuid] = 19;
        Assert.Equal((IfcLinkProbe.ObjectGuid, ""), probe.Choose());
    }

    [Fact]
    public void Spread_takes_items_across_the_whole_list()
    {
        var picked = IfcLinkProbe.Spread(Enumerable.Range(0, 1000).ToList(), 20);
        Assert.Equal(20, picked.Count);
        Assert.Equal(0, picked[0]);
        Assert.True(picked.Last() >= 900);
    }
}
