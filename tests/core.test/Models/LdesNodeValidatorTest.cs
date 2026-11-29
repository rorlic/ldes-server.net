using FluentAssertions;
using LdesServer.Core.Extensions;
using LdesServer.Core.Models;
using VDS.RDF;

namespace LdesServer.Core.Test.Models;

public class LdesNodeValidatorTest
{
    [Fact]
    public void LastModifiedRequiresKnownTimezoneAndUsesUtc()
    {
        var utc = new DateTime(2024, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        new LdesNode.Info(utc, TimeSpan.Zero, true).LastModified.Should().Be("Tue, 02 Jan 2024 03:04:05 GMT");
        new LdesNode.Info(utc.ToLocalTime(), TimeSpan.Zero, true).LastModified.Should().Be("Tue, 02 Jan 2024 03:04:05 GMT");
        new LdesNode.Info(DateTime.SpecifyKind(utc, DateTimeKind.Unspecified), TimeSpan.Zero, true)
            .LastModified.Should().BeNull();
    }
    private static string Tag(IEnumerable<Member>? members = null, IEnumerable<PageRelation>? relations = null,
        IEnumerable<string>? views = null, bool open = true, string uri = "https://example.com/node",
        DateTime? updated = null)
    {
        var graph = new Graph().WithStandardPrefixes();
        var stream = graph.CreateUriNode(new Uri("https://example.com/stream"));
        graph.Assert(stream, graph.CreateUriNode(new Uri("http://www.w3.org/1999/02/22-rdf-syntax-ns#type")),
            graph.CreateUriNode(new Uri("https://w3id.org/ldes#EventStream")));
        graph.Assert(stream, graph.CreateUriNode("ldes:versionOfPath"), graph.CreateUriNode(new Uri("https://example.com/version")));
        graph.Assert(stream, graph.CreateUriNode("ldes:timestampPath"), graph.CreateUriNode(new Uri("https://example.com/time")));
        graph.Assert(graph.CreateUriNode(new Uri(uri)), graph.CreateUriNode("rdf:type"), graph.CreateUriNode("tree:Node"));
        using var node = new LdesNode(graph, members ?? [],
            new LdesNode.Info(updated ?? DateTime.UnixEpoch, TimeSpan.Zero, open), uri, relations ?? [], views ?? []);
        return node.Metadata.ETag;
    }

    private static Member Member(string id) => new()
    {
        MemberId = "https://example.com/" + id, EntityId = "https://example.com/entity",
        EntityModel = [], CreatedAt = DateTimeOffset.UnixEpoch
    };

    [Fact]
    public void IsWeakQuotedAndIndependentOfTimestamp()
    {
        Tag().Should().MatchRegex("^W/\"[0-9A-F]{64}\"$");
        Tag(updated: DateTime.UtcNow).Should().Be(Tag());
    }

    [Fact]
    public void TracksNodeIdentity()
    {
        var empty = Tag();
        Tag(uri: "https://example.com/other").Should().NotBe(empty);
    }

    [Fact]
    public void SortsRecordsAndRetainsDuplicates()
    {
        var a = new PageRelation { Link = "a", Path = "x" };
        var b = new PageRelation { Link = "b", Path = "y" };
        Tag(members: [Member("one"), Member("two")], relations: [a, b], views: ["a", "b"])
            .Should().Be(Tag(members: [Member("two"), Member("one")], relations: [b, a], views: ["b", "a"]));
        Tag(relations: [a, a]).Should().NotBe(Tag(relations: [a]));
    }

    [Fact]
    public void EncodesCompleteRelationFieldsWithoutAmbiguity()
    {
        var original = new PageRelation { Link = "same", Type = "ab", Path = "c", Value = null };
        Tag(relations: [original]).Should().NotBe(Tag(relations: [new PageRelation { Link = "same", Type = "a", Path = "bc" }]));
        Tag(relations: [original]).Should().NotBe(Tag(relations: [new PageRelation { Link = "same", Type = "ab", Path = "c", Value = "" }]));
        Tag(relations: [original]).Should().NotBe(Tag(relations: [original, new PageRelation { Link = "same", Value = "other" }]));
    }
}