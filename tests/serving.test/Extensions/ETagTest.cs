using System.Data;
using System.Net;
using FluentAssertions;
using LdesServer.Core.Interfaces;
using LdesServer.Core.Models;
using LdesServer.Core.Models.Configuration;
using LdesServer.Core.OutputFormatters;
using LdesServer.Serving.Controllers;
using LdesServer.Serving.Extensions;
using LdesServer.Serving.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Moq;
using VDS.RDF;

namespace LdesServer.Serving.Test.Extensions;

public class ETagTest
{
    private const string PageUrl = "/feed/collection/view/page";
    private const string StreamUrl = "/feed/collection";
    private const string Definition = "<https://example.com/feed/collection> a <https://w3id.org/ldes#EventStream> .";

    private sealed class State
    {
        public readonly Page Page = new() { Name = "page", Root = false, Open = true, Assigned = 0, UpdatedAt = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc) };
        public List<Member> Members = [];
        public List<PageRelation> Relations = [];
        public readonly List<View> Views = [];
    }

    private static async Task<IHost> StartHostAsync(State state)
    {
        var collections = new Mock<ICollectionRepository>();
        collections.Setup(x => x.GetCollectionAsync(It.IsAny<IDbTransaction>(), It.IsAny<string>()))
            .ReturnsAsync(() => new Collection { Name = "collection", Definition = Definition });
        
        var pages = new Mock<IPageRepository>();
        pages.Setup(x => x.GetPageAsync(It.IsAny<IDbTransaction>(), It.IsAny<Collection>(), It.IsAny<string>(), It.IsAny<string>()))
            .ReturnsAsync((IDbTransaction _, Collection _, string _, string name) => name == "page" ? state.Page : null);
        pages.Setup(x => x.GetPageMembersAsync(It.IsAny<IDbTransaction>(), It.IsAny<Page>()))
            .ReturnsAsync(() => state.Members.ToArray());
        pages.Setup(x => x.GetPageRelationsAsync(It.IsAny<IDbTransaction>(), It.IsAny<Page>()))
            .ReturnsAsync(() => state.Relations.ToArray());
        
        var views = new Mock<IViewRepository>();
        views.Setup(x => x.GetCollectionViewsAsync(It.IsAny<IDbTransaction>(), It.IsAny<Collection>()))
            .ReturnsAsync(() => state.Views.ToArray());

        return await new HostBuilder().ConfigureWebHost(web => web.UseTestServer(options => options.AllowSynchronousIO = true)
            .ConfigureServices(services =>
            {
                services.AddRouting();
                services.AddControllers().AddApplicationPart(typeof(NodeController).Assembly).AddMvcOptions(options =>
                {
                    options.OutputFormatters.Insert(0, new TurtleOutputFormatter());
                    options.OutputFormatters.Insert(1, new TriGOutputFormatter());
                    options.OutputFormatters.Insert(2, new JsonLdOutputFormatter());
                    options.OutputFormatters.Insert(3, new NQuadsOutputFormatter());
                    options.OutputFormatters.Insert(4, new NTriplesOutputFormatter());
                });
                var config = new ServingConfiguration();
                services.AddSingleton(config);
                services.AddServingRateLimiting(config);
                services.AddSingleton(new LdesServerConfiguration { BaseUri = "https://example.com/feed/" });
                services.AddTransient<IDbConnection>(_ =>
                {
                    var connection = new Mock<IDbConnection>();
                    connection.Setup(x => x.BeginTransaction()).Returns(new Mock<IDbTransaction>().Object);
                    return connection.Object;
                });
                services.AddSingleton(collections.Object);
                services.AddSingleton(pages.Object);
                services.AddSingleton(views.Object);
                services.AddScoped<NodeService>();
            })
            .Configure(app =>
            {
                app.UseVaryAccept("/feed");
                app.UseRouting();
                app.UseRateLimiter();
                app.UseEndpoints(endpoints => endpoints.MapControllers());
            })).StartAsync();
    }

    private static Member Member(string id)
    {
        using var graph = new Graph();
        var entity = graph.CreateUriNode(new Uri($"https://example.com/entity/{id}"));
        var member = graph.CreateUriNode(new Uri($"https://example.com/member/{id}"));
        var triple = new Triple(entity, graph.CreateUriNode(new Uri("https://example.com/value")), graph.CreateLiteralNode("value"));
        return Core.Models.Member.From([new Quad(triple, null)], member, entity, DateTimeOffset.UnixEpoch);
    }

    private static async Task<HttpResponseMessage> Send(HttpClient client, string path = PageUrl, string? tag = null,
        string method = "GET", string accept = "application/n-triples")
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        request.Headers.TryAddWithoutValidation("Accept", accept);
        if (tag != null) request.Headers.TryAddWithoutValidation("If-None-Match", tag);
        return await client.SendAsync(request);
    }

    private static string Tag(HttpResponseMessage response)
    {
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.TryGetValues("ETag", out var values).Should().BeTrue();
        return values!.Single();
    }

    [Fact]
    public async Task ReturnsQuotedEntityTag()
    {
        using var host = await StartHostAsync(new State());
        using var response = await Send(host.GetTestClient());
        Tag(response).Should().MatchRegex("^(W/)?\"[^\"]+\"$");
    }

    [Theory]
    [InlineData(PageUrl)]
    [InlineData(StreamUrl)]
    public async Task ReturnsStableETagForUnchangedNode(string path)
    {
        using var host = await StartHostAsync(new State());
        using var first = await Send(host.GetTestClient(), path);
        using var second = await Send(host.GetTestClient(), path);
        Tag(second).Should().Be(Tag(first));
    }

    [Fact]
    public async Task ChangesETagWhenMemberAdded()
    {
        var state = new State { Members = [Member("one")] };
        using var host = await StartHostAsync(state);
        using var first = await Send(host.GetTestClient());
        state.Members.Add(Member("two"));
        using var second = await Send(host.GetTestClient());
        Tag(second).Should().NotBe(Tag(first));
    }

    [Fact]
    public async Task ChangesETagWhenMemberRemoved()
    {
        var state = new State { Members = [Member("one")] };
        using var host = await StartHostAsync(state);
        using var first = await Send(host.GetTestClient());
        state.Members.Clear();
        using var second = await Send(host.GetTestClient());
        Tag(second).Should().NotBe(Tag(first));
    }

    [Fact]
    public async Task ChangesETagWhenRelationAdded()
    {
        var state = new State { Relations = [new() { Link = "next" }] };
        using var host = await StartHostAsync(state);
        using var first = await Send(host.GetTestClient());
        state.Relations.Add(new PageRelation { Link = "other" });
        using var second = await Send(host.GetTestClient());
        Tag(second).Should().NotBe(Tag(first));
    }

    [Fact]
    public async Task ChangesETagWhenRelationRemoved()
    {
        var state = new State { Relations = [new() { Link = "next" }] };
        using var host = await StartHostAsync(state);
        using var first = await Send(host.GetTestClient());
        state.Relations.Clear();
        using var second = await Send(host.GetTestClient());
        Tag(second).Should().NotBe(Tag(first));
    }

    [Fact]
    public async Task ChangesETagWhenRelationWithSameTargetAdded()
    {
        var state = new State { Relations = [new() { Link = "next" }] };
        using var host = await StartHostAsync(state);
        using var first = await Send(host.GetTestClient());
        state.Relations.Add(new PageRelation { Link = "next" });
        using var second = await Send(host.GetTestClient());
        Tag(second).Should().NotBe(Tag(first));
    }

    [Theory]
    [InlineData("type")]
    [InlineData("path")]
    [InlineData("value")]
    public async Task ChangesETagWhenSameRelationWithPropertyAddedOrRemoved(string property)
    {
        var original = new PageRelation
        {
            Link = "next", Type = "tree:GreaterThanRelation",
            Path = "https://example.com/path", Value = "\"one\""
        };
        var additional = new PageRelation
        {
            Link = original.Link,
            Type = property == "type" ? "tree:LessThanRelation" : original.Type,
            Path = property == "path" ? "https://example.com/other-path" : original.Path,
            Value = property == "value" ? "\"two\"" : original.Value
        };
        var state = new State { Relations = [original] };
        using var host = await StartHostAsync(state);
        using var first = await Send(host.GetTestClient());
        var originalTag = Tag(first);
        state.Relations.Add(additional);
        using var second = await Send(host.GetTestClient());
        Tag(second).Should().NotBe(originalTag);
        state.Relations.Remove(additional);
        using var third = await Send(host.GetTestClient());
        Tag(third).Should().Be(originalTag);
    }

    [Fact]
    public async Task IgnoresEnumerationOrder()
    {
        // Note: without a page, the order of relations and members does not matter
        var state = new State { Members = [Member("one"), Member("two")], Relations = [new() { Link = "a" }, new() { Link = "b" }] };
        using var host = await StartHostAsync(state);
        using var first = await Send(host.GetTestClient());
        state.Members.Reverse();
        state.Relations.Reverse();
        using var second = await Send(host.GetTestClient());
        Tag(second).Should().Be(Tag(first));
    }

    [Fact]
    public async Task ChangesETagWhenViewAdded()
    {
        var state = new State();
        using var host = await StartHostAsync(state);
        using var first = await Send(host.GetTestClient(), StreamUrl);
        state.Views.Add(new View { Name = "new-view" });
        using var second = await Send(host.GetTestClient(), StreamUrl);
        Tag(second).Should().NotBe(Tag(first));
    }

    [Fact]
    public async Task ChangesETagWhenViewRemoved()
    {
        var state = new State();
        state.Views.Add(new View { Name = "view" });
        using var host = await StartHostAsync(state);
        using var first = await Send(host.GetTestClient(), StreamUrl);
        state.Views.Clear();
        using var second = await Send(host.GetTestClient(), StreamUrl);
        Tag(second).Should().NotBe(Tag(first));
    }

    [Fact]
    public async Task ChangesETagWhenPageCloses()
    {
        var state = new State();
        using var host = await StartHostAsync(state);
        using var first = await Send(host.GetTestClient());
        state.Page.Open = false;
        using var second = await Send(host.GetTestClient());
        Tag(second).Should().NotBe(Tag(first));
    }

    [Theory]
    [InlineData("GET")]
    [InlineData("HEAD")]
    public async Task Returns304ForMatchingIfNoneMatch(string method)
    {
        using var host = await StartHostAsync(new State());
        using var first = await Send(host.GetTestClient());
        var tag = Tag(first);
        using var response = await Send(host.GetTestClient(), tag: tag, method: method);
        response.StatusCode.Should().Be(HttpStatusCode.NotModified);
        (await response.Content.ReadAsByteArrayAsync()).Should().BeEmpty();
        response.Headers.GetValues("ETag").Single().Should().Be(tag);
        response.Headers.CacheControl.Should().NotBeNull();
        response.Headers.Vary.Should().Contain("Accept");
    }

    [Theory]
    [InlineData("weak")]
    [InlineData("list")]
    public async Task MatchesWeakTagsAndTagLists(string kind)
    {
        using var host = await StartHostAsync(new State());
        using var first = await Send(host.GetTestClient());
        var tag = Tag(first);
        var opaque = tag.StartsWith("W/") ? tag[2..] : tag;
        var condition = kind == "weak" ? (tag.StartsWith("W/") ? opaque : "W/" + opaque) : $"\"other\", {tag}";
        using var response = await Send(host.GetTestClient(), tag: condition);
        response.StatusCode.Should().Be(HttpStatusCode.NotModified);
    }

    [Theory]
    [InlineData(PageUrl, HttpStatusCode.NotModified)]
    [InlineData("/feed/collection/view/missing", HttpStatusCode.NotFound)]
    public async Task MatchesWildcardOnlyForExistingNode(string path, HttpStatusCode expected)
    {
        using var host = await StartHostAsync(new State());
        using var response = await Send(host.GetTestClient(), path, "*");
        response.StatusCode.Should().Be(expected);
    }

    [Fact]
    public async Task Returns200ForNonmatchingIfNoneMatch()
    {
        using var host = await StartHostAsync(new State());
        const string? notCurrent = "\"not-current\"";
        using var response = await Send(host.GetTestClient(), tag: notCurrent);
        Tag(response).Should().NotBe(notCurrent);
        (await response.Content.ReadAsStringAsync()).Should().NotBeEmpty();
    }

    [Fact]
    public async Task Returns200AfterMemberAddition()
    {
        var state = new State { Members = [Member("one")] };
        using var host = await StartHostAsync(state);
        using var first = await Send(host.GetTestClient());
        var oldTag = Tag(first);
        state.Members.Add(Member("two"));

        using var response = await Send(host.GetTestClient(), tag: oldTag);
        Tag(response).Should().NotBe(oldTag);
        (await response.Content.ReadAsStringAsync()).Should().NotBeEmpty();
    }

    [Fact]
    public async Task Returns200AfterMemberRemoval()
    {
        var state = new State { Members = [Member("one")] };
        using var host = await StartHostAsync(state);
        using var first = await Send(host.GetTestClient());
        var oldTag = Tag(first);
        state.Members.Clear();

        using var response = await Send(host.GetTestClient(), tag: oldTag);
        Tag(response).Should().NotBe(oldTag);
        (await response.Content.ReadAsStringAsync()).Should().NotBeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PreservesCachePolicyOnConditionalResponses(bool open)
    {
        var state = new State
        {
            Page =
            {
                Open = open
            }
        };
        using var host = await StartHostAsync(state);
        using var first = await Send(host.GetTestClient());
        var cacheControl = first.Headers.CacheControl;
        cacheControl.Should().NotBeNull();
        cacheControl.MaxAge.Should().Be(TimeSpan.FromSeconds(open ? 60 : 604800));
        first.Headers.GetValues("Cache-Control").Single().Contains("immutable").Should().Be(!open);
        using var response = await Send(host.GetTestClient(), tag: Tag(first));
        response.StatusCode.Should().Be(HttpStatusCode.NotModified);
        response.Headers.GetValues("Cache-Control").Should().Equal(first.Headers.GetValues("Cache-Control"));
    }

    [Theory]
    [InlineData("text/turtle")]
    [InlineData("application/trig")]
    [InlineData("application/ld+json")]
    [InlineData("application/n-quads")]
    [InlineData("application/n-triples")]
    public async Task HandlesNegotiatedRepresentations(string accept)
    {
        using var host = await StartHostAsync(new State { Members = [Member("one")] });
        using var first = await Send(host.GetTestClient(), accept: accept);
        first.Content.Headers.ContentType!.MediaType.Should().Be(accept);
        first.Headers.Vary.Should().Contain("Accept");
        using var response = await Send(host.GetTestClient(), tag: Tag(first), accept: accept);
        response.StatusCode.Should().Be(HttpStatusCode.NotModified);
        response.Headers.Vary.Should().Contain("Accept");
    }

    [Fact]
    public async Task DifferentMediaTypesHaveDistinctETags()
    {
        using var host = await StartHostAsync(new State { Members = [Member("one")] });
        var tags = new List<string>();
        foreach (var mediaType in new[] { "text/turtle", "application/trig", "application/ld+json", "application/n-quads", "application/n-triples" })
        {
            using var response = await Send(host.GetTestClient(), accept: mediaType);
            response.Content.Headers.ContentType!.MediaType.Should().Be(mediaType);
            tags.Add(Tag(response));
        }

        tags.Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public async Task WildcardAndExplicitDefaultMediaTypeHaveSameETag()
    {
        using var host = await StartHostAsync(new State());
        using var wildcard = await Send(host.GetTestClient(), accept: "*/*");
        var mediaType = wildcard.Content.Headers.ContentType!.MediaType!;
        using var explicitType = await Send(host.GetTestClient(), accept: mediaType);
        Tag(explicitType).Should().Be(Tag(wildcard));
    }

    [Fact]
    public async Task AcceptQualityDoesNotChangeETag()
    {
        using var host = await StartHostAsync(new State());
        using var plain = await Send(host.GetTestClient(), accept: "text/turtle");
        using var weighted = await Send(host.GetTestClient(), accept: "text/turtle;q=0.8");
        Tag(weighted).Should().Be(Tag(plain));
    }

    [Fact]
    public async Task TurtleETagDoesNotValidateJsonLd()
    {
        using var host = await StartHostAsync(new State { Members = [Member("one")] });
        using var turtle = await Send(host.GetTestClient(), accept: "text/turtle");
        using var json = await Send(host.GetTestClient(), tag: Tag(turtle), accept: "application/ld+json");
        Tag(json).Should().NotBe(Tag(turtle));
        json.Content.Headers.ContentType!.MediaType.Should().Be("application/ld+json");
    }

    [Fact]
    public async Task ConditionalRequestAcrossFormatsRespectsValidatorSemantics()
    {
        using var host = await StartHostAsync(new State { Members = [Member("one")] });
        using var turtle = await Send(host.GetTestClient(), accept: "text/turtle");
        using var quads = await Send(host.GetTestClient(), accept: "application/n-quads");
        var turtleTag = Tag(turtle);
        var quadsTag = Tag(quads);
        using var response = await Send(host.GetTestClient(), tag: turtleTag, accept: "application/n-quads");
        turtleTag.Should().NotBe(quadsTag);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.Vary.Should().Contain("Accept");
    }

    [Fact]
    public async Task UnsupportedMediaTypeDoesNotReturnNotModified()
    {
        using var host = await StartHostAsync(new State());
        using var first = await Send(host.GetTestClient());
        using var response = await Send(host.GetTestClient(), tag: Tag(first), accept: "application/unsupported");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType.Should().NotBeNull();
        response.Content.Headers.ContentType!.MediaType.Should().NotBe("application/unsupported");
    }
}