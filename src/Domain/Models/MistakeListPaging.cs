namespace Emenda.Domain.Models;

public static class MistakeListPaging
{
    public static (int Page, int Size) Normalize(int page, int size) =>
        (Math.Max(1, page), size <= 0 ? 10 : Math.Min(size, 100));

    public static long Offset(int page, int size) => ((long)page - 1) * size;

    public static int TotalPages(int total, int size) =>
        total == 0 ? 0 : 1 + (total - 1) / size;
}
