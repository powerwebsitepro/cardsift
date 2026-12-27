namespace Cardsift.Scanning;

/// <summary>Files recognized by their first bytes and skipped. On disk they are counted, not listed; inside an archive, neither.</summary>
internal enum MediaKind
{
    None,
    Image,
    Video,
    Audio,
    Font,
}

/// <summary>Recognizes the files cardsift skips because they hold no readable text.</summary>
internal static class MediaFormats
{
    public static MediaKind Detect(ReadOnlySpan<byte> start) =>
        ImageFormats.IsImage(start) ? MediaKind.Image
        : VideoFormats.IsVideo(start) ? MediaKind.Video
        : AudioFormats.IsAudio(start) ? MediaKind.Audio
        : FontFormats.IsFont(start) ? MediaKind.Font
        : MediaKind.None;
}
