using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace QuickPreview;

/// <summary>One contained worker, one bounded reply. Pixel data and JSON share
/// a binary pipe, so a text reader must never read ahead into the next frame.</summary>
internal sealed class WorkerPipe : IDisposable
{
    private readonly PreviewBitmapTransport.PixelSection _section = new();
    private const int MaxStatusBytes = 64 * 1024;
    private readonly byte[] _buffer = new byte[4096];
    private int _offset, _end;
    private byte[]? _raw, _payload;
    private int _width, _height;
    internal PreviewWorkerResult? Result { get; private set; }
    internal bool ReceivedData { get; private set; }

    internal async Task ReceiveAsync(Process child, string kind, CancellationToken token)
    {
        using var output = child.StandardOutput;
        var stream = output.BaseStream;
        var pixels = kind is "native-image" or "image" or "pdf";
        var requests = 0;
        while (true)
        {
            var line = await ReadHeaderAsync(stream, token).ConfigureAwait(false);
            if (line is null) return; // A pre-v1 binary exits with code 2 before the barrier.
            if (line.StartsWith("QPRESULT1 ", StringComparison.Ordinal))
            {
                Result = JsonSerializer.Deserialize<PreviewWorkerResult>(line.AsSpan(10)) ?? throw InvalidReply();
                if (Result.Success)
                {
                    var hasPixels = Result.SharedPixels || _raw is not null;
                    var needsPayload = kind is not ("image" or "native-image");
                    if (hasPixels != pixels || (Result.SharedPixels && _raw is not null) ||
                        needsPayload != (_payload is not null)) throw InvalidReply();
                }
                return;
            }

            var parts = line.Split(' ');
            if (parts.Length == 2 && parts[0] == "QPDATA01" && _payload is null &&
                kind is not ("image" or "native-image"))
            {
                var length = Positive(parts[1]);
                if (length > 16 * 1024 * 1024) throw InvalidReply();
                _payload = await ReadBinaryAsync(stream, length, token).ConfigureAwait(false);
                continue;
            }

            if (!pixels || parts.Length != 3 || _raw is not null || _payload is not null) throw InvalidReply();
            var width = Positive(parts[1]);
            var height = Positive(parts[2]);
            if (parts[0] == "QPBGR01" && ++requests <= 2)
            {
                _width = width;
                _height = height;
                var handle = _section.Offer(child, width, height);
                await child.StandardInput.WriteLineAsync(handle.ToString(CultureInfo.InvariantCulture)).ConfigureAwait(false);
            }
            else if (parts[0] == "QPRAW01" && width == _width && height == _height)
            {
                // DuplicateHandle or MapViewOfFile was unavailable. Never spill pixels to TEMP.
                _section.Dispose();
                var (_, bytes) = PreviewBitmapTransport.BufferSize(width, height);
                _raw = await ReadBinaryAsync(stream, bytes, token).ConfigureAwait(false);
            }
            else throw InvalidReply();
        }
    }

    internal PreviewWorkerResult Complete(PreviewWorkerResult status)
    {
        BitmapSource? image = null;
        if (status.SharedPixels) image = _section.Read();
        else if (_raw is not null)
        {
            image = BitmapSource.Create(_width, _height, 96, 96, PixelFormats.Pbgra32, null, _raw, _width * 4);
            image.Freeze();
        }
        return status with { SharedImage = image, Payload = _payload };
    }

    private async Task<string?> ReadHeaderAsync(Stream stream, CancellationToken token)
    {
        using var line = new MemoryStream(256);
        while (true)
        {
            if (_offset == _end)
            {
                _offset = 0;
                _end = await ReadAsync(stream, _buffer, token).ConfigureAwait(false);
                if (_end == 0)
                {
                    if (!ReceivedData) return null;
                    throw InvalidReply();
                }
                ReceivedData = true;
            }
            var newline = Array.IndexOf(_buffer, (byte)'\n', _offset, _end - _offset);
            var count = (newline < 0 ? _end : newline) - _offset;
            if (line.Length + count > MaxStatusBytes + 10) throw InvalidReply();
            line.Write(_buffer, _offset, count);
            _offset += count;
            if (newline < 0) continue;
            _offset++;
            return Encoding.UTF8.GetString(line.GetBuffer(), 0, (int)line.Length).TrimEnd('\r');
        }
    }

    private async Task<byte[]> ReadBinaryAsync(Stream stream, int length, CancellationToken token)
    {
        var bytes = GC.AllocateUninitializedArray<byte>(length);
        var copied = Math.Min(length, _end - _offset);
        Buffer.BlockCopy(_buffer, _offset, bytes, 0, copied);
        _offset += copied;
        while (copied < length)
        {
            var read = await ReadAsync(stream, bytes.AsMemory(copied), token).ConfigureAwait(false);
            if (read == 0) throw InvalidReply();
            copied += read;
        }
        return bytes;
    }

    private static Task<int> ReadAsync(Stream stream, Memory<byte> buffer, CancellationToken token) =>
        stream.ReadAsync(buffer, token).AsTask().WaitAsync(token);

    private static int Positive(string value) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n > 0
            ? n : throw InvalidReply();

    private static InvalidDataException InvalidReply() => new("Некорректный ответ обработчика предпросмотра.");
    public void Dispose() => _section.Dispose();
}
