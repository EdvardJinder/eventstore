using Microsoft.EntityFrameworkCore;

namespace EventStoreCore;

internal static class StreamIdentity
{
    internal const string OrdinalCollation = "EventStoreCore:StreamType:OrdinalCollation";

    // Keep the equality predicate on the index. Providers with padded equality
    // also compare in a binary collation with a terminator after trailing spaces.
    internal static IQueryable<DbStream> MatchingStreams(
        this DbContext db, string streamType, Guid streamId, Guid tenantId)
    {
        var streams = db.Set<DbStream>()
            .Where(s => s.Id == streamId && s.StreamType == streamType && s.TenantId == tenantId);
        if (db.Model.FindAnnotation(OrdinalCollation)?.Value is not string collation)
        {
            return streams;
        }

        var terminated = streamType + ".";
        return streams.Where(s => EF.Functions.Collate(s.StreamType + ".", collation) == terminated);
    }

    internal static IQueryable<DbEvent> WithEventNames(
        this IQueryable<DbEvent> events, DbContext db, string[] names)
    {
        var matches = events.Where(e => names.Contains(e.TypeName));
        if (db.Model.FindAnnotation(OrdinalCollation)?.Value is not string collation)
        {
            return matches;
        }

        // Match the persisted-name filters used by subscriptions and inline projections.
        var terminated = names.Select(name => name + ".").ToArray();
        return matches.Where(e => terminated.Contains(EF.Functions.Collate(e.TypeName + ".", collation)));
    }

    internal static IQueryable<DbEvent> WithStreamTypes(
        this IQueryable<DbEvent> events, DbContext db, string[] names)
    {
        var matches = events.Where(e => names.Contains(e.StreamType));
        if (db.Model.FindAnnotation(OrdinalCollation)?.Value is not string collation)
        {
            return matches;
        }

        var terminated = names.Select(name => name + ".").ToArray();
        return matches.Where(e => terminated.Contains(EF.Functions.Collate(e.StreamType + ".", collation)));
    }
}
