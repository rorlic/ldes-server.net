using System.Security.Cryptography;
using System.Text;
using LdesServer.Core.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.Net.Http.Headers;

namespace LdesServer.Core.Extensions;

public static class HeaderDictionaryExtensions
{
    private static IHeaderDictionary ExtendWith(this IHeaderDictionary headers, LdesNode.Info metadata)
    {
        headers.CacheControl = metadata.CacheControl;
        headers.LastModified = metadata.LastModified;
        headers.ETag = metadata.ETag;
        return headers;
    }

    public static bool HandleNodeConditionalRequest(this HttpContext context, LdesNode node, string representation)
    {
        var response = context.Response;
        response.Headers.ExtendWith(node.Metadata);
        
        var contentType = NormalizeContentType(response.ContentType);
        var input = $"{LdesNode.RepresentationVersion}:{node.Metadata.ETag.Length}:{node.Metadata.ETag}:{representation.Length}:{representation}:{contentType.Length}:{contentType}";
        var tag = EntityTagHeaderValue.Parse($"W/\"{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input)))}\"");
        response.Headers.ETag = tag.ToString();

        var request = context.Request;
        var isGet = HttpMethods.IsGet(request.Method);
        var isHead = HttpMethods.IsHead(request.Method);
        if (request.Headers.ContainsKey(HeaderNames.IfMatch) && EntityTagHeaderValue.TryParseList(
                [.. request.Headers.IfMatch.Where(x => x != null).Select(x => x!)], out var matches) &&
            !matches.Any(condition => condition.Equals(EntityTagHeaderValue.Any) || condition.Compare(tag, true)))
        {
            response.StatusCode = StatusCodes.Status412PreconditionFailed;
            response.ContentType = null;
            response.ContentLength = null;
            node.Dispose();
            return true;
        }
        if ((isGet || isHead) && EntityTagHeaderValue.TryParseList(
                [.. request.Headers.IfNoneMatch.Where(x => x != null).Select(x => x!)], out var conditions) &&
            conditions.Any(condition => condition.Equals(EntityTagHeaderValue.Any) || condition.Compare(tag, false)))
        {
            response.StatusCode = StatusCodes.Status304NotModified;
            response.ContentType = null;
            response.ContentLength = null;
            node.Dispose();
            return true;
        }

        if ((isGet || isHead) && !request.Headers.ContainsKey(HeaderNames.IfNoneMatch) &&
            HeaderUtilities.TryParseDate(request.Headers.IfModifiedSince.ToString(), out var since) &&
            HeaderUtilities.TryParseDate(node.Metadata.LastModified, out var modified) && modified <= since)
        {
            response.StatusCode = StatusCodes.Status304NotModified;
            response.ContentType = null;
            response.ContentLength = null;
            node.Dispose();
            return true;
        }

        if (!isHead) return false;
        node.Dispose();
        return true;
    }

    private static string NormalizeContentType(string? contentType)
    {
        if (!MediaTypeHeaderValue.TryParse(contentType, out var mediaType)) return string.Empty;

        var parameters = mediaType.Parameters
            .Where(x => !string.Equals(x.Name.Value, "q", StringComparison.OrdinalIgnoreCase))
            .Select(x => (Name: x.Name.ToString().ToLowerInvariant(), Value: x.Value.ToString()))
            .Select(x => (x.Name, Value: x.Name == "charset" ? x.Value.ToLowerInvariant() : x.Value))
            .OrderBy(x => x.Name, StringComparer.Ordinal)
            .ThenBy(x => x.Value, StringComparer.Ordinal);
        return mediaType.MediaType.ToString().ToLowerInvariant() +
               string.Concat(parameters.Select(x => $";{x.Name}={x.Value}"));
    }
}