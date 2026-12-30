using BymlLibrary;
using BymlLibrary.Nodes.Containers;
using Revrs;
using RstbLibrary;
using RstbLibrary.Helpers;
using TkSharp.Core;
using TkSharp.Core.Models;
using TkSharp.Merging.Mergers;
using Xunit;
using static TkSharp.Merging.Tests.TkResourceSizeCollectorTests;

namespace TkSharp.Merging.Tests;

public sealed class HeapDefTests
{
    private const string Heap = HeapDefMerger.Canonical;
    private const TkFileAttributes Flags = TkFileAttributes.HasZsExtension | TkFileAttributes.IsProductFile;

    private sealed class Source : ITkSystemSource
    {
        public Dictionary<string, byte[]> Files { get; } = new();
        public Stream OpenRead(string path) => new MemoryStream(Files[path]);
        public bool Exists(string path) => Files.ContainsKey(path);
        public ITkSystemSource GetRelative(string path) => throw new NotSupportedException();
    }

    private static byte[] Binary(Byml node, Endianness order = Endianness.Little)
    {
        using MemoryStream ms = new();
        node.WriteBinary(ms, order, 7);
        return ms.ToArray();
    }

    private static Byml Budget(int size) => new(new BymlMap { ["Size"] = size });
    private static byte[] Def(BymlMap heaps, Endianness order = Endianness.Little)
        => Binary(new Byml(new BymlMap { ["Heaps"] = new Byml(heaps) }), order);

    private static FakeTkRom Rom(int ai = 1980)
    {
        var rom = new FakeTkRom(MakeRestbl([], []));
        rom.ExtraFiles[Heap + ".zs"] = Def(new BymlMap {
            ["AI"] = Budget(ai), ["UI"] = Budget(45688), ["RSDB"] = Budget(9728),
            ["SceneHeapParent"] = new Byml(new BymlMap { ["Size"] = 14570, ["Parent"] = "Scene" }),
            ["Porter"] = Budget(0)
        });
        return rom;
    }

    private static TkChangelog Change(Source source)
        => new() { BuilderVersion = 1, GameVersion = 121, Source = source };

    private static TkChangelog FileChange(string path, byte[] bytes, ChangelogEntryType type = ChangelogEntryType.Changelog)
    {
        Source source = new();
        source.Files["romfs/" + path] = bytes;
        var change = Change(source);
        change.ChangelogFiles.Add(new TkChangelogEntry(path, type, Flags, 1));
        return change;
    }

    private static BymlMap ReadResult(FakeTkRom rom, InMemoryModWriter writer)
    {
        var raw = rom.Zstd.Decompress(writer.Files["romfs/" + Heap + ".zs"]);
        var restbl = Rstb.FromBinary(rom.Zstd.Decompress(writer.Files[
            "romfs/System/Resource/ResourceSizeTable.Product.121.rsizetable.zs"]));
        Assert.Equal((uint)(((raw.Length + 31) & ~31) + 0x100), restbl.HashTable[Crc32.Compute(Heap)]);
        return Byml.FromBinary(raw).GetMap()["Heaps"].GetMap();
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public void StaleRemovalsAndShrinksNeverWin(bool staleLast, bool porterInVanilla)
    {
        using var rom = Rom();
        if (!porterInVanilla) {
            rom.ExtraFiles[Heap + ".zs"] = Def(new BymlMap {
                ["AI"] = Budget(1980), ["UI"] = Budget(45688), ["RSDB"] = Budget(9728),
                ["SceneHeapParent"] = new Byml(new BymlMap { ["Size"] = 14528, ["Parent"] = "Scene" })
            });
        }
        InMemoryModWriter writer = new();
        var stale = FileChange(Heap, Def(new BymlMap {
            ["RSDB"] = Budget(15999), ["UI"] = Budget(45056), ["SceneHeapParent"] = Budget(14528),
            ["Porter"] = BymlChangeType.Remove, ["AI"] = new Byml(new BymlMap { ["Size"] = BymlChangeType.Remove })
        }));
        var high = FileChange(Heap, Def(new BymlMap {
            ["RSDB"] = Budget(40000), ["UI"] = Budget(49152), ["SceneHeapParent"] = Budget(14570),
            ["Porter"] = Budget(0), ["Extra"] = Budget(99)
        }));
        new TkMerger(writer, rom).Merge(staleLast ? [high, stale] : [stale, high]);
        var result = ReadResult(rom, writer);
        Assert.Equal(40000, result["RSDB"].GetMap()["Size"].Value);
        Assert.Equal(49152, result["UI"].GetMap()["Size"].Value);
        Assert.Equal(14570, result["SceneHeapParent"].GetMap()["Size"].Value);
        Assert.Equal("Scene", result["SceneHeapParent"].GetMap()["Parent"].Value);
        Assert.Equal(0, result["Porter"].GetMap()["Size"].Value);
        Assert.Equal(1980, result["AI"].GetMap()["Size"].Value);
        Assert.Equal(99, result["Extra"].GetMap()["Size"].Value);
    }

    [Fact]
    public void SingleCompressedCopyKeepsVanillaFloorAndByteOrder()
    {
        using var rom = Rom();
        rom.ExtraFiles[Heap + ".zs"] = Def(new BymlMap { ["UI"] = Budget(45688), ["Porter"] = Budget(0) }, Endianness.Big);
        using var copy = rom.Zstd.Compress(Def(new BymlMap { ["UI"] = Budget(45056), ["New"] = Budget(777) }));
        InMemoryModWriter writer = new();
        new TkMerger(writer, rom).Merge([FileChange(Heap, copy.Span.ToArray(), ChangelogEntryType.Copy)]);
        var raw = rom.Zstd.Decompress(writer.Files["romfs/" + Heap + ".zs"]);
        var result = Byml.FromBinary(raw, out var order, out var version).GetMap()["Heaps"].GetMap();
        Assert.Equal(Endianness.Big, order);
        Assert.Equal(7, version);
        Assert.Equal(45688, result["UI"].GetMap()["Size"].Value);
        Assert.Equal(777, result["New"].GetMap()["Size"].Value);
        Assert.True(result.ContainsKey("Porter"));
    }
}
