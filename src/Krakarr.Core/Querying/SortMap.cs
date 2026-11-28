using System.Linq.Expressions;

namespace Krakarr.Core.Querying;

/// <summary>
/// A page of a server-side list: <c>page</c> (1-based) and <c>pageSize</c> from the query string, clamped so a request
/// can never ask for an unbounded page.
/// </summary>
public readonly record struct PageRequest(int Page, int PageSize)
{
    public int Skip => (Page - 1) * PageSize;

    public static PageRequest From(int? page, int? pageSize, int defaultSize, int maxSize) =>
        new(Math.Max(1, page ?? 1), Math.Clamp(pageSize ?? defaultSize, 1, maxSize));
}

/// <summary>
/// The sort keys one endpoint accepts (<c>sort</c> and <c>desc</c> query parameters), mapped onto an
/// <see cref="IQueryable{T}"/>. Only keys added here are ever applied, never a raw column name. Every sort ends with a
/// tiebreak on the id, so paging is stable. Values that can be null always go last, whatever the direction, the same
/// as the client-side table sort. For text, add a lower-cased value (<c>x =&gt; x.Name.ToLower()</c>) so SQLite and
/// PostgreSQL order it the same way regardless of their collations.
/// </summary>
public sealed class SortMap<T>
{
    private sealed record Entry(bool DefaultDesc, Func<IQueryable<T>, bool, IOrderedQueryable<T>> Apply);

    private readonly Dictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly Expression<Func<T, int>> _id;
    private readonly string _defaultKey;

    /// <param name="id">The id tiebreak, applied after every key in the same direction.</param>
    /// <param name="defaultKey">The key used when the request names none; it must be added.</param>
    public SortMap(Expression<Func<T, int>> id, string defaultKey)
    {
        _id = id;
        _defaultKey = defaultKey;
    }

    public IReadOnlyCollection<string> Keys => _entries.Keys;

    /// <summary>Adds a key sorting by <paramref name="value"/>; <paramref name="defaultDesc"/> is its direction when <c>desc</c> is not given.</summary>
    public SortMap<T> Add<TKey>(string key, Expression<Func<T, TKey>> value, bool defaultDesc = false)
    {
        var nullable = !typeof(TKey).IsValueType || Nullable.GetUnderlyingType(typeof(TKey)) is not null;
        Expression<Func<T, int>>? nullsLast = null;
        if (nullable)
        {
            var body = Expression.Condition(
                Expression.Equal(value.Body, Expression.Constant(null, value.Body.Type)), Expression.Constant(1), Expression.Constant(0));
            nullsLast = Expression.Lambda<Func<T, int>>(body, value.Parameters);
        }

        var id = _id;
        _entries[key] = new Entry(defaultDesc, (query, desc) =>
        {
            if (nullsLast is null)
                return desc ? query.OrderByDescending(value).ThenByDescending(id) : query.OrderBy(value).ThenBy(id);
            var known = query.OrderBy(nullsLast);
            return desc ? known.ThenByDescending(value).ThenByDescending(id) : known.ThenBy(value).ThenBy(id);
        });
        return this;
    }

    /// <summary>
    /// Sorts by <paramref name="key"/> (the default key when empty), descending when <paramref name="desc"/> says so or,
    /// when it is null, in the key's own default direction. False for a key this map doesn't allow.
    /// </summary>
    public bool TryApply(IQueryable<T> query, string? key, bool? desc, out IOrderedQueryable<T> ordered)
    {
        if (!_entries.TryGetValue(string.IsNullOrWhiteSpace(key) ? _defaultKey : key.Trim(), out var entry))
        {
            ordered = null!;
            return false;
        }

        ordered = entry.Apply(query, desc ?? entry.DefaultDesc);
        return true;
    }

    /// <summary>The problem detail for an unknown key.</summary>
    public string UnknownKeyMessage(string? key) => $"Unknown sort '{key}'. Use one of: {string.Join(", ", _entries.Keys)}.";
}
