using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using LdesServer.Core.Extensions;
using LdesServer.Core.Namespaces;
using VDS.RDF;
using VDS.RDF.Nodes;

namespace LdesServer.Core.Models;

public class LdesNode : IDisposable
{
    internal const string RepresentationVersion = "LDES-node-v1";
    
    public class Info(DateTime? updatedAt, TimeSpan validityPeriod, bool open)
    {
        public DateTime? UpdatedAt { get; } = updatedAt;
        public TimeSpan ValidityPeriod { get; } = validityPeriod;
        public bool Open { get; } = open;

        public string CacheControl
        {
            get
            {
                var maxAge = ValidityPeriod.TotalSeconds;
                var cacheControl = $"public, max-age={maxAge:0}";
                if (!Open)
                {
                    cacheControl += ", immutable";
                }
                return cacheControl;
            }
        }

        public string? LastModified => UpdatedAt is { Kind: not DateTimeKind.Unspecified } date
            ? date.ToUniversalTime().ToString("R", CultureInfo.InvariantCulture)
            : null;

        public string ETag { get; internal set; } = string.Empty;
    }

    private readonly IGraph _graph;
    private readonly IEnumerable<Member> _members;
    private readonly IUriNode _eventStreamUri;
    private readonly IUriNode _versionOfPredicate;
    private readonly IUriNode _timestampPredicate;
    private readonly IUriNode _treeMemberPredicate;

    // Create an LDES node
    public LdesNode(IGraph graph, IEnumerable<Member> members, Info metadata, string? nodeUri, IEnumerable<PageRelation>? relations,
        IEnumerable<string>? viewUris = null)
    {
        _graph = graph;
        _members = [.. members];
        Metadata = new Info(metadata.UpdatedAt, metadata.ValidityPeriod, metadata.Open)
        {
            ETag = CreateETag(nodeUri, _members, relations ?? [], viewUris ?? [], metadata.Open)
        };

        var rdfType = graph.CreateUriNode(QNames.rdf.type);
        var ldesEventStream = graph.CreateUriNode(QNames.ldes.EventStream);
        _eventStreamUri = (graph.GetSubjectByPredicateObject(rdfType, ldesEventStream) as IUriNode)!;

        var versionOfPath = graph.CreateUriNode(QNames.ldes.versionOfPath);
        _versionOfPredicate = (graph.GetObjectBySubjectPredicate(_eventStreamUri, versionOfPath) as IUriNode)!;

        var timestampPath = graph.CreateUriNode(QNames.ldes.timestampPath);
        _timestampPredicate = (graph.GetObjectBySubjectPredicate(_eventStreamUri, timestampPath) as IUriNode)!;

        _treeMemberPredicate = graph.CreateUriNode(QNames.tree.member);

        // Set ldes:immutable flag on the tree:Node if needed
        if (!metadata.Open)
        {
            var treeNode = graph.CreateUriNode(QNames.tree.Node);
            if (graph.GetSubjectByPredicateObject(rdfType, treeNode) is IUriNode treeNodeUri)
            {
                var ldesImmutable = graph.CreateUriNode(QNames.ldes.immutable);
                graph.Assert(new Triple(treeNodeUri, ldesImmutable, new BooleanNode(true)));
            }
        }
    }

    public LdesNode(IGraph graph, IEnumerable<Member> members, Info metadata)
        : this(graph, members, metadata, null, null)
    {
    }

    public void Dispose() => _graph.Dispose();

    public Info Metadata { get; }

    private static string CreateETag(string? nodeUri, IEnumerable<Member> members,
        IEnumerable<PageRelation> relations, IEnumerable<string> viewUris, bool open)
    {
        var records = members.Select(x => "M" + Field(x.MemberId))
            .Concat(relations.Select(x => "R" + Field(x.Link) + Field(x.Type) + Field(x.Path) + Field(x.Value)))
            .Concat(viewUris.Select(x => "V" + Field(x)))
            .OrderBy(x => x, StringComparer.Ordinal);
        var input = RepresentationVersion + Field(nodeUri) + (open ? "T" : "F") + string.Concat(records.Select(Field));
        return $"W/\"{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input)))}\"";

        static string Field(string? value) => value is null ? "-1:" :
            Encoding.UTF8.GetByteCount(value).ToString(CultureInfo.InvariantCulture) + ":" + value;
    }

    private IEnumerable<Triple> FlattenEntity(Member member, UriNode memberUri, UriNode entityUri)
    {
        // NOTE: when a member is serialized as version triples, we need to exclude the
        //       version-of and timestamp predicates to prevent duplicate definitions for
        //       these predicates (as there can only be one!)
        return member
            .ToTriples()
            .Where(x => !(x.Subject.Equals(entityUri) &&
                          (x.Predicate.Equals(_versionOfPredicate) || x.Predicate.Equals(_timestampPredicate))))
            .Select(x => x.Subject.Equals(entityUri) ? new Triple(memberUri, x.Predicate, x.Object) : x);
    }
    
    public TripleStore Store
    {
        get
        {
            var store = new TripleStore();
            var g = new Graph().WithBaseUri(_graph.BaseUri).WithTriples(_graph.Triples);
            g.NamespaceMap.Import(_graph.NamespaceMap);
            store.Add(g);

            foreach (var member in _members)
            {
                var memberUri = new UriNode(new Uri(member.MemberId));
                var entityUri = new UriNode(new Uri(member.EntityId));
                var timestamp = new DateTimeNode(member.CreatedAt);
                var metadata = new Triple[]
                {
                    new(_eventStreamUri, _treeMemberPredicate, memberUri),
                    new(memberUri, _versionOfPredicate, entityUri),
                    new(memberUri, _timestampPredicate, timestamp)
                };

                g.WithTriples(metadata);
                store.Add(new Graph(memberUri).WithTriples(member.ToTriples()));
            }

            return store;
        }
    }

    public IEnumerable<Quad> Quads
    {
        get
        {
            // Add members using TREE profile specification (https://treecg.github.io/specification/profile)
            // This allows streaming parsing of the line formats (application/n-quads and application/n-triples).
            var quads = new List<Quad>();
            quads.AddRange(_graph.Triples.Select(x => new Quad(x, null)));

            foreach (var member in _members)
            {
                var memberUri = new UriNode(new Uri(member.MemberId));
                var entityUri = new UriNode(new Uri(member.EntityId));
                var timestamp = new DateTimeNode(member.CreatedAt);
                var metadata = new Quad[]
                {
                    new(_eventStreamUri, _treeMemberPredicate, memberUri, null),
                    new(memberUri, _versionOfPredicate, entityUri, null),
                    new(memberUri, _timestampPredicate, timestamp, null)
                };

                quads.AddRange(metadata);
                quads.AddRange(member.ToTriples().Select(x => new Quad(x, memberUri)));
            }

            return quads;
        }
    }


    public IGraph Graph
    {
        get
        {
            var g = new Graph().WithBaseUri(_graph.BaseUri).WithTriples(_graph.Triples);
            g.NamespaceMap.Import(_graph.NamespaceMap);

            foreach (var member in _members)
            {
                var memberUri = new UriNode(new Uri(member.MemberId));
                var entityUri = new UriNode(new Uri(member.EntityId));
                var timestamp = new DateTimeNode(member.CreatedAt);
                var metadata = new Triple[]
                {
                    new(_eventStreamUri, _treeMemberPredicate, memberUri),
                    new(memberUri, _versionOfPredicate, entityUri),
                    new(memberUri, _timestampPredicate, timestamp)
                };

                g.WithTriples(metadata);
                g.WithTriples(FlattenEntity(member, memberUri, entityUri));
            }

            return g;
        }
    }


    public IEnumerable<Triple> Triples
    {
        get
        {
            // Add members using TREE profile specification (https://treecg.github.io/specification/profile)
            // This allows streaming parsing of the line formats (application/n-quads and application/n-triples).
            var triples = new List<Triple>();
            triples.AddRange(_graph.Triples);

            foreach (var member in _members)
            {
                var memberUri = new UriNode(new Uri(member.MemberId));
                var entityUri = new UriNode(new Uri(member.EntityId));
                var timestamp = new DateTimeNode(member.CreatedAt);
                var metadata = new Triple[]
                {
                    new(_eventStreamUri, _treeMemberPredicate, memberUri),
                    new(memberUri, _versionOfPredicate, entityUri),
                    new(memberUri, _timestampPredicate, timestamp)
                };

                triples.AddRange(metadata);
                triples.AddRange(FlattenEntity(member, memberUri, entityUri));
            }

            return triples;
        }
    }
}