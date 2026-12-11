namespace Emenda.Domain.Models;

public static class MistakeListPaging
{
    /// <summary>The lowest page number a listing request may carry.</summary>
    private const int MinPage = 1;

    /// <summary>The number of rows one listing page carries when the request asks for none.</summary>
    private const int DefaultSize = 10;

    /// <summary>The highest number of rows one listing page may carry.</summary>
    private const int MaxSize = 100;

    public static (int Page, int Size) Normalize(int page, int size) =>
        (Math.Max(MinPage, page), size <= 0 ? DefaultSize : Math.Min(size, MaxSize));

    public static long Offset(int page, int size) => ((long)page - 1) * size;

    public static int TotalPages(int total, int size) =>
        total == 0 ? 0 : 1 + (total - 1) / size;
}
