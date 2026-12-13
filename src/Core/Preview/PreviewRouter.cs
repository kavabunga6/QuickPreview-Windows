using System.IO;

namespace QuickPreview;

internal enum PreviewKind
{
    Folder, Pdf, Model3D, Drawing, Svg, Font, Document, Table, Technical, Archive,
    Spreadsheet, Office, ExtendedImage, NativeImage, Text, Audio, Video, Webm, SystemPreview
}

internal static class PreviewRouter
{
    // A null Rust result means "unsupported". Errors and cancellation still propagate.
    // ProbeText applies only on the managed path, before its binary fallback.
    internal readonly record struct Route(PreviewKind Fallback, string? RustKind = null, bool ProbeText = false);

    internal static Route Select(string path, bool isDirectory)
    {
        if (isDirectory) return new(PreviewKind.Folder);
        var extension = Path.GetExtension(path).ToLowerInvariant();
        // Interactive PDF owns its separate native page fallback.
        if (extension == ".pdf") return new(PreviewKind.Pdf);
        if (ModelPreviewService.Supports(path)) return new(PreviewKind.Model3D, "model");
        if (DrawingPreviewService.Supports(path)) return new(PreviewKind.Drawing);
        if (SvgPreviewService.Supports(path)) return new(PreviewKind.Svg, "image");
        if (ExtendedImagePreviewService.Supports(path)) return new(PreviewKind.ExtendedImage, "image");
        if (FormatCatalog.NativeImageExtensions.Contains(extension)) return new(PreviewKind.NativeImage, "native-image");
        if (FontPreviewService.Supports(path)) return new(PreviewKind.Font);
        if (DocumentPreviewService.Supports(path)) return new(PreviewKind.Document, "document");
        if (TabularPreviewService.Supports(path)) return new(PreviewKind.Table, "table");
        if (TechnicalPreviewService.Supports(path)) return new(PreviewKind.Technical, "technical");
        if (ArchivePreviewService.Supports(path)) return new(PreviewKind.Archive, "archive");
        if (SpreadsheetPreviewService.Supports(path)) return new(PreviewKind.Spreadsheet, "spreadsheet");
        if (OfficePreviewService.Supports(path)) return new(PreviewKind.Office, "office");

        var video = FormatCatalog.VideoExtensions.Contains(extension);
        var audio = FormatCatalog.AudioExtensions.Contains(extension);
        if (FormatCatalog.IsKnownText(path))
        {
            // TypeScript and MPEG transport streams share .ts and .mts.
            if (extension is ".ts" or ".mts")
                return new(PreviewKind.Video, ProbeText: true);
            if (extension is ".sub" or ".nc" or ".out")
                return new(PreviewKind.SystemPreview, "text", ProbeText: true);
            return new(PreviewKind.Text, audio || video ? null : "text");
        }
        if (audio) return new(PreviewKind.Audio);
        if (video) return new(extension == ".webm" ? PreviewKind.Webm : PreviewKind.Video);
        return new(PreviewKind.SystemPreview, ProbeText: true);
    }
}
