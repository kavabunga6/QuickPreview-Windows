namespace QuickPreview;

// Decoders own their cache entries. Window-level policy must apply to both stores.
internal static class PreviewCaches
{
    internal static bool UnderMemoryPressure()
    {
        var memory = GC.GetGCMemoryInfo();
        return memory.HighMemoryLoadThresholdBytes > 0 &&
            memory.MemoryLoadBytes >= memory.HighMemoryLoadThresholdBytes * 0.9;
    }

    internal static bool HasCandidate(string path) =>
        RenderedPreviewCache.Shared.HasCandidate(path) || NativePayloadCache.Shared.HasCandidate(path);

    internal static void Invalidate(string path)
    {
        RenderedPreviewCache.Shared.Invalidate(path);
        NativePayloadCache.Shared.Invalidate(path);
    }

    internal static void Trim(bool idle = false)
    {
        if (!idle && !UnderMemoryPressure()) return;
        RenderedPreviewCache.Shared.Clear();
        NativePayloadCache.Shared.Clear();
    }
}
