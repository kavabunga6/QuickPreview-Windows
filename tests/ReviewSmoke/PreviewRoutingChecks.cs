using System.IO;
using QuickPreview;

internal static class PreviewRoutingChecks
{
    internal static async Task CheckAsync(string fixtures, Func<string, Task> prepare,
        Func<string?> view, Func<string> text, Action<bool, string> check)
    {
        void Route(string name, PreviewKind fallback, string? rust = null, bool probe = false)
        {
            var route = PreviewRouter.Select(name, isDirectory: false);
            check(route == new PreviewRouter.Route(fallback, rust, probe), $"Unexpected route for {name}: {route}");
        }

        Route("manual.PDF", PreviewKind.Pdf);
        Route("part.StL", PreviewKind.Model3D, "model");
        Route("board.dxf", PreviewKind.Drawing);
        Route("icon.svgz", PreviewKind.Svg, "image");
        Route("scan.JPEG", PreviewKind.NativeImage, "native-image");
        Route("scan.JFIF", PreviewKind.ExtendedImage, "image");
        Route("photo.webp", PreviewKind.ExtendedImage, "image");
        Route("font.otf", PreviewKind.Font);
        Route("event.ics", PreviewKind.Document, "document");
        Route("book.epub", PreviewKind.Document, "document");
        Route("data.csv", PreviewKind.Table, "table");
        Route("data.xls", PreviewKind.Spreadsheet, "spreadsheet");
        Route("report.docx", PreviewKind.Office, "office");
        Route("log.evtx", PreviewKind.Technical, "technical");
        Route("archive.tar.gz", PreviewKind.Archive, "archive");
        Route("Dockerfile.dev", PreviewKind.Text, "text");
        Route("audio.mp3", PreviewKind.Audio);
        Route("movie.mts", PreviewKind.Video, probe: true);
        Route("movie.ts", PreviewKind.Video, probe: true);
        Route("movie.m2ts", PreviewKind.Video);
        Route("movie.WebM", PreviewKind.Webm);
        Route("simulation.out", PreviewKind.SystemPreview, "text", probe: true);
        Route("machine.nc", PreviewKind.SystemPreview, "text", probe: true);
        Route("subtitles.sub", PreviewKind.SystemPreview, "text", probe: true);
        Route("custom.unknown", PreviewKind.SystemPreview, probe: true);

        // Drive the same bounded content probe and display path used by Explorer.
        var folder = Directory.CreateDirectory(Path.Combine(fixtures, "folder.zip")).FullName;
        await prepare(folder);
        check(view() == "FolderView", "Directory metadata takes precedence over a file extension");
        foreach (var name in new[] { "module.TS", "module.mts", "build.unknown", ".env.test" })
        {
            var path = Path.Combine(folder, name);
            var contents = $"export const fixture = '{name}'";
            File.WriteAllText(path, contents);
            await prepare(path);
            check(view() == "TextView" && text() == contents, $"Expected readable source for {name}");
        }

        // A text-capable extension with a structured reader must still get a table.
        var saved = Environment.GetEnvironmentVariable("QUICKPREVIEW_RUST_WORKER");
        try
        {
            foreach (var mode in new[] { saved, "off" })
            {
                Environment.SetEnvironmentVariable("QUICKPREVIEW_RUST_WORKER", mode);
                var path = Path.Combine(folder, "values.tsv");
                File.WriteAllText(path, "Name\tQuantity\nCopper\t12\nSteel\t15");
                await prepare(path);
                check(view() == "TableView", "TSV uses its table reader with or without the native module");
            }
        }
        finally { Environment.SetEnvironmentVariable("QUICKPREVIEW_RUST_WORKER", saved); }
    }
}
