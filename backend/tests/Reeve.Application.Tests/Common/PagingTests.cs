using AwesomeAssertions;
using Reeve.Application.Common;

namespace Reeve.Application.Tests.Common;

public sealed class PagingTests
{
    [Theory]
    [InlineData(int.MaxValue, int.MaxValue, 100, Paging.MaxPage, 100)]
    [InlineData(0, 0, 100, 1, 1)]
    [InlineData(-7, -7, 100, 1, 1)]
    [InlineData(5, 25, 100, 5, 25)]
    [InlineData(5, 5000, 100, 5, 100)]
    public void ClampPage_bounds_page_and_pageSize(int page, int pageSize, int maxPageSize, int expectedPage, int expectedPageSize)
        => Paging.ClampPage(page, pageSize, maxPageSize).Should().Be((expectedPage, expectedPageSize));

    [Theory]
    [InlineData(int.MaxValue, int.MaxValue, 1000, Paging.MaxPage, 1000)]
    [InlineData(-1, 0, 1000, 0, 1)]
    [InlineData(3, 50, 1000, 3, 50)]
    public void ClampPageIndex_bounds_index_and_pageSize(int pageIndex, int pageSize, int maxPageSize, int expectedIndex, int expectedPageSize)
        => Paging.ClampPageIndex(pageIndex, pageSize, maxPageSize).Should().Be((expectedIndex, expectedPageSize));

    [Theory]
    [InlineData(-5, -5, 200, 0, 1)]
    [InlineData(15, 5, 200, 15, 5)]
    [InlineData(int.MaxValue, int.MaxValue, 200, Paging.MaxPage * 200, 200)]
    public void ClampSkipTake_bounds_skip_and_take(int skip, int take, int maxTake, int expectedSkip, int expectedTake)
        => Paging.ClampSkipTake(skip, take, maxTake).Should().Be((expectedSkip, expectedTake));

    [Fact]
    public void ClampPage_keeps_the_offset_within_Int32()
    {
        var (page, pageSize) = Paging.ClampPage(int.MaxValue, int.MaxValue, 1000);

        ((long)(page - 1) * pageSize).Should().BeInRange(0, int.MaxValue - 1);
    }

    [Fact]
    public void Unclamped_offset_overflows_but_the_clamped_one_does_not()
    {
        const int hostilePage = int.MaxValue;
        const int pageSize = 10;
        var unclampedOffset = unchecked((hostilePage - 1) * pageSize);
        unclampedOffset.Should().BeNegative("a huge page overflows Int32 in the unclamped (page-1)*pageSize");

        var (page, ps) = Paging.ClampPage(hostilePage, pageSize, 100);
        ((page - 1) * ps).Should().BeGreaterThanOrEqualTo(0);
    }

    [Fact]
    public void ApplyPage_returns_the_requested_window_in_memory()
        => Enumerable.Range(0, 100).ToList()
            .ApplyPage(2, 10, 50)
            .Should().Equal(Enumerable.Range(10, 10));

    [Fact]
    public void ApplyPage_returns_an_empty_window_for_an_overflowing_page_not_the_first_page()
    {
        Enumerable.Range(0, 100).ToList()
            .ApplyPage(int.MaxValue, 10, 50)
            .Should().BeEmpty();
    }

    [Fact]
    public void ApplyPage_returns_the_requested_window_on_a_queryable()
        => Enumerable.Range(0, 100).AsQueryable()
            .ApplyPage(3, 5, 50)
            .Should().Equal(Enumerable.Range(10, 5));

    [Fact]
    public void ApplyPageIndex_is_zero_based()
    {
        var source = Enumerable.Range(0, 100).AsQueryable();
        source.ApplyPageIndex(0, 10, 50).Should().Equal(Enumerable.Range(0, 10));
        source.ApplyPageIndex(2, 10, 50).Should().Equal(Enumerable.Range(20, 10));
    }

    [Fact]
    public void ApplySkipTake_applies_and_clamps_the_offset()
    {
        var source = Enumerable.Range(0, 100).AsQueryable();
        source.ApplySkipTake(15, 5, 200).Should().Equal(Enumerable.Range(15, 5));
        source.ApplySkipTake(-5, -5, 200).Should().Equal(Enumerable.Range(0, 1));
    }
}
