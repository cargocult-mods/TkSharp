using BymlLibrary;
using BymlLibrary.Nodes.Containers;
using TkSharp.Core;
using TkSharp.Core.IO.Buffers;
using TkSharp.Core.Models;
using TkSharp.Merging.Mergers.BinaryYaml;

namespace TkSharp.Merging.Mergers;

/// <summary>Keep each heap's largest budget, but use normal BYML semantics for metadata.</summary>
internal sealed class HeapDefMerger(ITkRom rom) : ITkMerger
{
    internal const string Canonical = "System/HeapSize/Product.Nin_NX_NVN.HeapDef.byml";

    public MergeResult Merge(TkChangelogEntry entry, RentedBuffers<byte> inputs, ArraySegment<byte> vanillaData, Stream output)
    {
        var segments = new ArraySegment<byte>[inputs.Count];
        for (int i = 0; i < inputs.Count; i++) {
            segments[i] = inputs[i].Segment;
        }
        return Merge(entry, segments, vanillaData, output);
    }

    public MergeResult MergeSingle(TkChangelogEntry entry, ArraySegment<byte> input, ArraySegment<byte> @base, Stream output)
        => Merge(entry, new[] { input }, @base, output);

    public MergeResult Merge(TkChangelogEntry entry, IEnumerable<ArraySegment<byte>> inputs, ArraySegment<byte> vanillaData, Stream output)
    {
        var merged = Byml.FromBinary(vanillaData, out var endianness, out var version);
        var heaps = merged.GetMap()["Heaps"].GetMap();
        BymlMergeTracking tracking = new(entry.Canonical);
        foreach (var input in inputs) {
            // A Copy can still be a complete compressed file, unlike a normal delta.
            var delta = TkZstd.IsCompressed(input)
                ? Byml.FromBinary(rom.Zstd.Decompress(input))
                : Byml.FromBinary(input);
            ProtectBudgets(heaps, delta.GetMap());
            BymlMerger.Merge(merged, delta, tracking);
        }

        tracking.Apply();
        merged.WriteBinary(output, endianness, version);
        return MergeResult.Default;
    }

    private static void ProtectBudgets(BymlMap heaps, BymlMap delta)
    {
        if (!delta.TryGetValue("Heaps", out var changes)) {
            return;
        }
        if (changes.Value is not BymlMap edits) {
            delta.Remove("Heaps");
            return;
        }

        // Filter before MergeMap queues removals. This also protects heaps introduced
        // by a previous mod when an old changelog tries to delete the entire entry.
        foreach (var (name, change) in edits.ToArray()) {
            if (change.Value is not BymlMap fields) {
                edits.Remove(name);
                continue;
            }
            if (!fields.TryGetValue("Size", out var size)) {
                continue;
            }
            if (!TrySize(size, out var proposed) ||
                (heaps.TryGetValue(name, out var heap) && heap.GetMap().TryGetValue("Size", out var current)
                 && TrySize(current, out var previous) && proposed <= previous)) {
                fields.Remove("Size");
            }
        }
    }

    internal static bool TrySize(Byml node, out decimal size)
    {
        // Preserve the winning node's BYML type. Decimal compares even UInt64 exactly.
        switch (node.Value) {
            case int or uint or long or ulong:
                size = Convert.ToDecimal(node.Value);
                return true;
            case float f when float.IsFinite(f) && Math.Abs(f) <= ulong.MaxValue:
                size = (decimal)f;
                return true;
            case double d when double.IsFinite(d) && Math.Abs(d) <= ulong.MaxValue:
                size = (decimal)d;
                return true;
            default:
                size = 0;
                return false;
        }
    }
}
