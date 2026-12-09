using System.Linq.Expressions;

namespace Krakarr.Core.Querying;

/// <summary>Ordering in a direction chosen at run time.</summary>
public static class Ordering
{
    public static IOrderedQueryable<T> OrderByDirection<T, TKey>(this IQueryable<T> query, Expression<Func<T, TKey>> key, bool desc) =>
        desc ? query.OrderByDescending(key) : query.OrderBy(key);

    public static IOrderedQueryable<T> ThenByDirection<T, TKey>(this IOrderedQueryable<T> query, Expression<Func<T, TKey>> key, bool desc) =>
        desc ? query.ThenByDescending(key) : query.ThenBy(key);
}
