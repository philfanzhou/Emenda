using Emenda.Domain.Models;

namespace Emenda.Domain.Tests;

public class MistakeListPagingTests
{
    [Fact]
    public void LargePagesKeepTheirOffsetAndPageCount()
    {
        Assert.Equal(4_294_967_292L, MistakeListPaging.Offset(int.MaxValue, 2));
        Assert.Equal(1_073_741_824, MistakeListPaging.TotalPages(int.MaxValue, 2));
        Assert.Equal(0, MistakeListPaging.TotalPages(0, 2));
    }
}
