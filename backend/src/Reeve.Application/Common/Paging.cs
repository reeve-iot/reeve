namespace Reeve.Application.Common;

public static class Paging
{
    public const int MaxPage = 1_000_000;

    public static (int Page, int PageSize) ClampPage(int page, int pageSize, int maxPageSize)
        => (Math.Clamp(page, 1, MaxPage), Math.Clamp(pageSize, 1, maxPageSize));

    public static (int PageIndex, int PageSize) ClampPageIndex(int pageIndex, int pageSize, int maxPageSize)
        => (Math.Clamp(pageIndex, 0, MaxPage), Math.Clamp(pageSize, 1, maxPageSize));

    public static (int Skip, int Take) ClampSkipTake(int skip, int take, int maxTake)
    {
        var maxSkip = (int)Math.Min(int.MaxValue, (long)MaxPage * maxTake);
        return (Math.Clamp(skip, 0, maxSkip), Math.Clamp(take, 1, maxTake));
    }

    public static IQueryable<T> ApplyPage<T>(this IQueryable<T> source, int page, int pageSize, int maxPageSize)
    {
        var (p, ps) = ClampPage(page, pageSize, maxPageSize);
        return source.Skip((p - 1) * ps).Take(ps);
    }

    public static IEnumerable<T> ApplyPage<T>(this IEnumerable<T> source, int page, int pageSize, int maxPageSize)
    {
        var (p, ps) = ClampPage(page, pageSize, maxPageSize);
        return source.Skip((p - 1) * ps).Take(ps);
    }

    public static IQueryable<T> ApplyPageIndex<T>(this IQueryable<T> source, int pageIndex, int pageSize, int maxPageSize)
    {
        var (pi, ps) = ClampPageIndex(pageIndex, pageSize, maxPageSize);
        return source.Skip(pi * ps).Take(ps);
    }

    public static IQueryable<T> ApplySkipTake<T>(this IQueryable<T> source, int skip, int take, int maxTake)
    {
        var (s, t) = ClampSkipTake(skip, take, maxTake);
        return source.Skip(s).Take(t);
    }
}
