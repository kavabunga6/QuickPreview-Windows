using System.IO;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;

namespace QuickPreview;

internal static class TextPreviewService
{
    private const int MaxBytes = 2 * 1024 * 1024;

    internal static async Task<(string Text, string Status)> LoadAsync(string path, long length, CancellationToken token)
    {
        var buffer = await BoundedFileReader.ReadAsync(path, MaxBytes, token).ConfigureAwait(false);
        return await Task.Run(() => PrepareText(path, buffer, length, token), token).ConfigureAwait(false);
    }

    private static (string Text, string Status) PrepareText(string path, byte[] buffer, long length, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var text = FormatCatalog.DecodeText(buffer);
        var status = string.Empty;
        if (length <= MaxBytes)
        {
            try
            {
                var extension = Path.GetExtension(path);
                if (extension.Equals(".json", StringComparison.OrdinalIgnoreCase))
                {
                    text = FormatJson(text);
                    status = "форматировано";
                }
                else if (extension.Equals(".xml", StringComparison.OrdinalIgnoreCase))
                {
                    text = FormatXml(text, token);
                    status = "форматировано";
                }
            }
            catch (JsonException exception)
            {
                var line = exception.LineNumber is null ? string.Empty : $", строка {exception.LineNumber.Value + 1}";
                status = $"исходный текст — ошибка JSON{line}";
            }
            catch (XmlException exception)
            {
                var line = exception.LineNumber > 0 ? $", строка {exception.LineNumber}" : string.Empty;
                status = $"исходный текст — ошибка XML{line}";
            }
        }
        if (text.Length > MaxBytes)
        {
            text = text[..MaxBytes];
            status += " · форматированный текст ограничен";
        }
        if (length > MaxBytes)
            status = $"показаны первые {FileSize.Format(MaxBytes)} из {FileSize.Format(length)}";
        token.ThrowIfCancellationRequested();
        return (text, status);
    }

    private static string FormatJson(string text)
    {
        using var document = JsonDocument.Parse(text, new JsonDocumentOptions
        {
            AllowTrailingCommas = true,
            CommentHandling = JsonCommentHandling.Skip
        });
        return JsonSerializer.Serialize(document.RootElement, new JsonSerializerOptions
        {
            WriteIndented = true
        });
    }

    private static string FormatXml(string text, CancellationToken token)
    {
        using var stringReader = new StringReader(text);
        var document = SafeXmlDocument.Load(stringReader, MaxBytes, token,
            LoadOptions.PreserveWhitespace, preserveMarkup: true);
        var declaration = document.Declaration?.ToString();
        var body = document.ToString(SaveOptions.None);
        return string.IsNullOrWhiteSpace(declaration)
            ? body
            : $"{declaration}{Environment.NewLine}{body}";
    }

    internal static async Task<bool> LooksLikeTextAsync(string path, long length, CancellationToken token)
    {
        if (length == 0) return true;
        var bytes = await BoundedFileReader.ReadAsync(path, 4096, token);
        token.ThrowIfCancellationRequested();
        return bytes.Length == 0 || FormatCatalog.LooksLikeText(bytes, endOfFile: bytes.Length == length);
    }
}
