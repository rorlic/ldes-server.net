using System.Text;
using FluentAssertions;
using LdesServer.Core.InputFormatters;
using LdesServer.Core.Models;
using LdesServer.Core.OutputFormatters;
using Microsoft.AspNetCore.Mvc.Formatters;

namespace LdesServer.Core.Test.OutputFormatters;

public class ConditionalNodeFormatterTest
{
    public static IEnumerable<object[]> Formatters =>
    [
        [RdfMimeTypes.Turtle, new TurtleOutputFormatter()],
        [RdfMimeTypes.NQuads, new NQuadsOutputFormatter()],
        [RdfMimeTypes.NTriples, new NodeAsTreeProfileOutputFormatter()]
    ];

    private static async Task<OutputFormatterWriteContext> Write(string contentType, TextOutputFormatter formatter,
        string method = "GET", string? condition = null)
    {
        var node = LoadResource.FromTrigAsLdesNode("Data.ExamplePage.trig");
        var context = OutputFormatterContextFactory.BuildContext(node, contentType, typeof(LdesNode));
        context.HttpContext.Request.Method = method;
        if (condition != null) context.HttpContext.Request.Headers.IfNoneMatch = condition;
        await formatter.WriteResponseBodyAsync(context, Encoding.Default);
        return context;
    }

    [Theory]
    [MemberData(nameof(Formatters))]
    public async Task HandlesConditionsAndHead(string contentType, TextOutputFormatter formatter)
    {
        var initial = await Write(contentType, formatter);
        var initialResponse = initial.HttpContext.Response;
        var tag = initialResponse.Headers.ETag.ToString();
        tag.Should().StartWith("W/\"");
        
        var matched = await Write(contentType, formatter, condition: "\"other\", " + tag[2..]);
        var conditionalResponse = matched.HttpContext.Response;
        conditionalResponse.StatusCode.Should().Be(304);
        conditionalResponse.Body.Length.Should().Be(0);
        conditionalResponse.Headers.ETag.ToString().Should().Be(tag);
        conditionalResponse.Headers.CacheControl.ToString().Should().Be(initialResponse.Headers.CacheControl.ToString());
        conditionalResponse.ContentType.Should().BeNull();
        
        var wildcard = await Write(contentType, formatter, "HEAD", "*");
        wildcard.HttpContext.Response.StatusCode.Should().Be(304);
        
        var head = await Write(contentType, formatter, "HEAD", "\"other\"");
        var headResponse = head.HttpContext.Response;
        headResponse.StatusCode.Should().Be(200);
        headResponse.Body.Length.Should().Be(0);
        headResponse.ContentType.Should().Be(initialResponse.ContentType);
        headResponse.Headers.LastModified.ToString().Should().Be(initialResponse.Headers.LastModified.ToString());
        
        var post = await Write(contentType, formatter, "POST", "*");
        var postResponse = post.HttpContext.Response;
        postResponse.StatusCode.Should().Be(200);
        postResponse.Body.Length.Should().BeGreaterThan(0);
    }

    [Theory]
    [InlineData("application/unsupported", 304)]
    [InlineData("text/*", 304)]
    [InlineData("text/turtle;q=0", 304)]
    public async Task WildcardMatchesSelectedRepresentationRegardlessOfAccept(string accept, int expected)
    {
        var node = LoadResource.FromTrigAsLdesNode("Data.ExamplePage.trig");
        var context = OutputFormatterContextFactory.BuildContext(node, RdfMimeTypes.Turtle, typeof(LdesNode));
        context.HttpContext.Request.Method = "GET";
        context.HttpContext.Request.Headers.Accept = accept;
        context.HttpContext.Request.Headers.IfNoneMatch = "*";
        await new TurtleOutputFormatter().WriteResponseBodyAsync(context, Encoding.Default);
        context.HttpContext.Response.StatusCode.Should().Be(expected);
    }

    [Fact]
    public async Task RepresentationFamiliesHaveDifferentTags()
    {
        var tags = new List<string>();
        foreach (var item in Formatters)
        {
            var response = await Write((string)item[0], (TextOutputFormatter)item[1]);
            tags.Add(response.HttpContext.Response.Headers.ETag.ToString());
        }
        tags.Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public async Task NormalizesMediaTypesButKeepsRepresentationParameters()
    {
        var formatter = new TurtleOutputFormatter();
        var first = await Write("text/turtle; charset=utf-8; profile=\"https://example.com/a\"", formatter);
        var equivalent = await Write("TEXT/TURTLE; PROFILE=\"https://example.com/a\"; CHARSET=UTF-8", formatter);
        var different = await Write("text/turtle; charset=utf-8; profile=\"https://example.com/b\"", formatter);

        var tag = first.HttpContext.Response.Headers.ETag.ToString();
        equivalent.HttpContext.Response.Headers.ETag.ToString().Should().Be(tag);
        different.HttpContext.Response.Headers.ETag.ToString().Should().NotBe(tag);
    }

    [Theory]
    [InlineData("GET")]
    [InlineData("HEAD")]
    public async Task IfMatchUsesStrongComparisonAndTakesPrecedence(string method)
    {
        var initial = await Write(RdfMimeTypes.Turtle, new TurtleOutputFormatter());
        var tag = initial.HttpContext.Response.Headers.ETag.ToString();
        foreach (var condition in new[] { tag, tag[2..], "\"other\"" })
        {
            var node = LoadResource.FromTrigAsLdesNode("Data.ExamplePage.trig");
            var context = OutputFormatterContextFactory.BuildContext(node, RdfMimeTypes.Turtle, typeof(LdesNode));
            context.HttpContext.Request.Method = method;
            context.HttpContext.Request.Headers.IfMatch = condition;
            context.HttpContext.Request.Headers.IfNoneMatch = "*";
            await new TurtleOutputFormatter().WriteResponseBodyAsync(context, Encoding.Default);
            context.HttpContext.Response.StatusCode.Should().Be(412);
            context.HttpContext.Response.Body.Length.Should().Be(0);
        }

        var wildcardNode = LoadResource.FromTrigAsLdesNode("Data.ExamplePage.trig");
        var wildcard = OutputFormatterContextFactory.BuildContext(wildcardNode, RdfMimeTypes.Turtle, typeof(LdesNode));
        wildcard.HttpContext.Request.Method = method;
        wildcard.HttpContext.Request.Headers.IfMatch = "*";
        wildcard.HttpContext.Request.Headers.IfNoneMatch = "*";
        await new TurtleOutputFormatter().WriteResponseBodyAsync(wildcard, Encoding.Default);
        wildcard.HttpContext.Response.StatusCode.Should().Be(304);
    }

    [Fact]
    public async Task IfModifiedSinceIsUsedOnlyWhenIfNoneMatchIsAbsent()
    {
        var initial = await Write(RdfMimeTypes.Turtle, new TurtleOutputFormatter());
        var lastModified = initial.HttpContext.Response.Headers.LastModified.ToString();
        lastModified.Should().NotBeNullOrEmpty();
        foreach (var (ifNoneMatch, expected) in new[] { ((string?)null, 304), ("\"different\"", 200) })
        {
            var node = LoadResource.FromTrigAsLdesNode("Data.ExamplePage.trig");
            var context = OutputFormatterContextFactory.BuildContext(node, RdfMimeTypes.Turtle, typeof(LdesNode));
            context.HttpContext.Request.Method = "GET";
            context.HttpContext.Request.Headers.IfModifiedSince = lastModified;
            if (ifNoneMatch != null) context.HttpContext.Request.Headers.IfNoneMatch = ifNoneMatch;
            await new TurtleOutputFormatter().WriteResponseBodyAsync(context, Encoding.Default);
            context.HttpContext.Response.StatusCode.Should().Be(expected);
        }
    }
}