using Emenda.Common.Oss;

namespace Emenda.Service.Dtos;

/// <summary>Links for one authorized image route. Only an explicit original read needs the stored bytes.</summary>
public record ImageDisplayLinks(string OriginalUrl, string DisplaySize)
{
    public string DisplayUrl => $"{OriginalUrl}?size={DisplaySize}";
    public string ThumbnailUrl => $"{OriginalUrl}?size={ImageVariants.Thumbnail}";
    public string DetailUrl => $"{OriginalUrl}?size={ImageVariants.Small}";
    public string FullscreenUrl => $"{OriginalUrl}?size={ImageVariants.Medium}";
}
