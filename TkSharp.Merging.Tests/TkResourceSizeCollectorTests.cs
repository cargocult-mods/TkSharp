using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using RstbLibrary;
using RstbLibrary.Helpers;
using TkSharp.Core;
using TkSharp.Core.IO.Buffers;
using TkSharp.Core.IO.Parsers;
using TkSharp.Merging.ResourceSizeTable;
using Xunit;

namespace TkSharp.Merging.Tests;

public sealed class TkResourceSizeCollectorTests
{
    private const string VanillaCollisionPathA = "Actor/TwnObj_HatenoObj_A_12.engine__actor__ActorParam.bgyml";
    private const string VanillaCollisionPathB = "Game/BSA/ActionSeqContainer/Toby_Escape.game__bsa__ActionSeqContainer.bgyml";
    private const uint VanillaCollisionCrc = 0x434D1491u;
    private static string? ResolveExtractedRomfsFile(params string[] relativeParts)
    {
        string? root = Environment.GetEnvironmentVariable("TOTK_EXTRACTED_ROMFS");
        if (string.IsNullOrWhiteSpace(root)) {
            return null;
        }
        string fullPath = Path.Combine([root, .. relativeParts]);
        return File.Exists(fullPath) ? fullPath : null;
    }

    private sealed class CapturingStream(Action<byte[]> onClose) : MemoryStream
    {
        private bool _captured;

        protected override void Dispose(bool disposing)
        {
            if (!_captured) {
                _captured = true;
                onClose(ToArray());
            }
            base.Dispose(disposing);
        }
    }

    internal sealed class InMemoryModWriter : ITkModWriter
    {
        public System.Collections.Concurrent.ConcurrentDictionary<string, byte[]> Files { get; } = new(StringComparer.Ordinal);

        public Stream OpenWrite(string filePath)
        {
            return new CapturingStream(bytes => Files[filePath] = bytes);
        }

        public void SetRelativeFolder(string rootFolder) { }
    }

    internal sealed class FakeTkRom : ITkRom
    {
        private readonly byte[] _vanillaRstb;
        private readonly string _expectedPath;
        private readonly Dictionary<string, string>? _eventFlowVersions;
        private readonly Dictionary<string, string>? _effectVersions;

        public FakeTkRom(
            byte[] vanillaRstb,
            int gameVersion = 121,
            IDictionary<string, string>? addressTable = null,
            Dictionary<string, string>? eventFlowVersions = null,
            Dictionary<string, string>? effectVersions = null)
        {
            _vanillaRstb = vanillaRstb;
            GameVersion = gameVersion;
            AddressTable = addressTable ?? new Dictionary<string, string>();
            _eventFlowVersions = eventFlowVersions;
            _effectVersions = effectVersions;
            _expectedPath = gameVersion >= 140
                ? $"System/Resource/ResourceSizeTable.Product.{gameVersion}.Nin_NX_NVN.rsizetable.zs"
                : $"System/Resource/ResourceSizeTable.Product.{gameVersion}.rsizetable.zs";
        }

        public int GameVersion { get; }
        public string NsoBinaryId => string.Empty;
        public TkZstd Zstd { get; } = new(new MemoryStream());
        public IDictionary<string, string> AddressTable { get; }
        public Dictionary<string, string>.AlternateLookup<ReadOnlySpan<char>> EventFlowVersions =>
            _eventFlowVersions is null ? default : _eventFlowVersions.GetAlternateLookup<ReadOnlySpan<char>>();
        public Dictionary<string, string>.AlternateLookup<ReadOnlySpan<char>> EffectVersions =>
            _effectVersions is null ? default : _effectVersions.GetAlternateLookup<ReadOnlySpan<char>>();
        private readonly Dictionary<string, string> _emptyVersions = new(StringComparer.Ordinal);
        public Dictionary<string, string>.AlternateLookup<ReadOnlySpan<char>> AiVersions => _emptyVersions.GetAlternateLookup<ReadOnlySpan<char>>();
        public Dictionary<string, string>.AlternateLookup<ReadOnlySpan<char>> LogicVersions => _emptyVersions.GetAlternateLookup<ReadOnlySpan<char>>();
        public Dictionary<string, string>.AlternateLookup<ReadOnlySpan<char>> SequenceVersions => default;

        public Dictionary<string, byte[]> ExtraFiles { get; } = new();

        public RentedBuffer<byte> GetVanilla(string relativeFilePath, out bool isFoundMissing)
        {
            if (ExtraFiles.TryGetValue(relativeFilePath, out var bytes)) {
                isFoundMissing = false;
                var file = RentedBuffer<byte>.Allocate(bytes.Length);
                bytes.CopyTo(file.Span);
                return file;
            }
            if (!string.Equals(relativeFilePath, _expectedPath, StringComparison.Ordinal)) {
                isFoundMissing = true;
                return default;
            }
            isFoundMissing = false;
            var buf = RentedBuffer<byte>.Allocate(_vanillaRstb.Length);
            _vanillaRstb.CopyTo(buf.Span);
            return buf;
        }

        public bool IsVanilla(ReadOnlySpan<char> canonical, Span<byte> src, int fileVersion) => false;
        public bool IsVanillaAnyVersion(ReadOnlySpan<char> canonical, Span<byte> src) => false;

        public void Dispose()
        {
            Zstd.Dispose();
        }
    }

    private sealed record ParsedRestbl(
        uint Version,
        uint StrSize,
        (uint Hash, uint Size)[] CrcEntries,
        (byte[] KeyBytes, uint Size)[] NameEntries,
        byte[] RawBytes);

    internal static byte[] MakeRestbl(
        IReadOnlyList<(uint Hash, uint Size)> crcs,
        IReadOnlyList<(string Key, uint Size)> names,
        int strSize = 160,
        uint version = 1u)
    {
        var sortedCrcs = crcs.OrderBy(x => x.Hash).ToArray();
        var sortedNames = names
            .Select(x => (KeyBytes: Encoding.UTF8.GetBytes(x.Key), x.Size))
            .ToList();
        sortedNames.Sort((a, b) => a.KeyBytes.AsSpan().SequenceCompareTo(b.KeyBytes.AsSpan()));

        int stride = strSize + 4;
        byte[] buf = new byte[22 + sortedCrcs.Length * 8 + sortedNames.Count * stride];
        "RESTBL"u8.CopyTo(buf.AsSpan(0, 6));
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(6, 4), version);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(10, 4), (uint)strSize);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(14, 4), (uint)sortedCrcs.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(18, 4), (uint)sortedNames.Count);

        int off = 22;
        foreach (var (h, sz) in sortedCrcs) {
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(off, 4), h);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(off + 4, 4), sz);
            off += 8;
        }
        foreach (var (kb, sz) in sortedNames) {
            if (kb.Length >= strSize) {
                throw new ArgumentException($"Test key exceeds {strSize}: {kb.Length}");
            }
            kb.CopyTo(buf.AsSpan(off, kb.Length));
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(off + strSize, 4), sz);
            off += stride;
        }
        return buf;
    }

    private static ParsedRestbl ParseRestbl(byte[] raw)
    {
        Assert.True(raw.Length >= 22, $"RESTBL too short: {raw.Length}");
        Assert.True(raw.AsSpan(0, 6).SequenceEqual("RESTBL"u8), "Bad RESTBL magic");
        uint ver = BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(6, 4));
        uint strSize = BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(10, 4));
        uint crcCnt = BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(14, 4));
        uint nameCnt = BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(18, 4));

        int stride = checked((int)strSize + 4);
        int expectedLen = checked(22 + (int)crcCnt * 8 + (int)nameCnt * stride);
        Assert.Equal(expectedLen, raw.Length);

        var crcs = new (uint, uint)[crcCnt];
        int off = 22;
        for (int i = 0; i < crcCnt; i++) {
            crcs[i] = (
                BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(off, 4)),
                BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(off + 4, 4)));
            if (i > 0) {
                Assert.True(crcs[i - 1].Item1 < crcs[i].Item1, "CrcTable not strictly sorted");
            }
            off += 8;
        }

        var names = new (byte[], uint)[nameCnt];
        for (int i = 0; i < nameCnt; i++) {
            var slot = raw.AsSpan(off, (int)strSize);
            int nul = slot.IndexOf((byte)0);
            Assert.True(nul >= 0, $"NameTable entry {i} missing NUL terminator");
            byte[] keyBytes = slot[..nul].ToArray();
            uint sz = BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(off + (int)strSize, 4));
            names[i] = (keyBytes, sz);
            if (i > 0) {
                Assert.True(
                    names[i - 1].Item1.AsSpan().SequenceCompareTo(keyBytes) < 0,
                    $"NameTable not strictly unsigned-byte sorted at index {i}");
            }
            off += stride;
        }

        return new ParsedRestbl(ver, strSize, crcs, names, raw);
    }

    /// <summary>
    /// Exact simulation of TOTK 1.2.1 ares::ResourceSizeTable::findResourceSize (VMA 0x00d56084):
    /// CrcTable binary search returning on signed int32 > 0, then NameTable binary search with hardcoded
    /// stride 164 (0xa4), unsigned-byte strcmp (ldrb), size at +160, returning 0 if bit 31 is set.
    /// </summary>
    private static (uint Size, string Source) SimulateTotk121Lookup(byte[] raw, string path)
    {
        uint crcCnt = BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(14, 4));
        uint nameCnt = BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(18, 4));
        byte[] targetBytes = Encoding.UTF8.GetBytes(path);
        uint targetHash = ComputeIeeeCrc32(targetBytes);

        // 1. CrcTable binary search
        int lo = 0, hi = (int)crcCnt - 1;
        while (lo <= hi) {
            int mid = lo + ((hi - lo) >> 1);
            int off = 22 + mid * 8;
            uint h = BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(off, 4));
            if (h == targetHash) {
                uint sz = BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(off + 4, 4));
                if ((int)sz > 0) {
                    return (sz, "crc");
                }
                break;
            }
            if (h < targetHash) lo = mid + 1;
            else hi = mid - 1;
        }

        // 2. NameTable binary search with HARDCODED 164-byte stride (TOTK 1.2.1 movz w13, #0xa4)
        const int hardcodedStride = 164;
        const int hardcodedStrSize = 160;
        int nameBase = 22 + (int)crcCnt * 8;
        lo = 0;
        hi = (int)nameCnt - 1;
        while (lo <= hi) {
            int mid = lo + ((hi - lo) >> 1);
            int off = nameBase + mid * hardcodedStride;
            if (off + hardcodedStride > raw.Length) {
                return (0, "name_oob");
            }
            var slot = raw.AsSpan(off, hardcodedStrSize);
            int nul = slot.IndexOf((byte)0);
            var entryBytes = nul >= 0 ? slot[..nul] : slot;
            int cmp = entryBytes.SequenceCompareTo(targetBytes);
            if (cmp == 0) {
                uint sz = BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(off + hardcodedStrSize, 4));
                return ((sz & 0x80000000u) != 0) ? (0u, "name_neg") : (sz, "name");
            }
            if (cmp < 0) lo = mid + 1;
            else hi = mid - 1;
        }

        return (0, "miss");
    }

    private static uint ComputeIeeeCrc32(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFFu;
        foreach (byte b in data) {
            crc ^= b;
            for (int k = 0; k < 8; k++) {
                crc = (crc & 1u) != 0 ? (crc >> 1) ^ 0xEDB88320u : (crc >> 1);
            }
        }
        return crc ^ 0xFFFFFFFFu;
    }

    /// <summary>
    /// Deterministic GF(2) CRC32 collision solver producing a printable ASCII path whose IEEE CRC32 equals targetCrc.
    /// </summary>
    private static string ForgeAsciiCollision(uint targetCrc, string prefix)
    {
        uint[] fwd = new uint[256];
        int[] invTop = new int[256];
        for (int i = 0; i < 256; i++) {
            uint c = (uint)i;
            for (int k = 0; k < 8; k++) {
                c = (c & 1u) != 0 ? (c >> 1) ^ 0xEDB88320u : (c >> 1);
            }
            fwd[i] = c;
            invTop[c >> 24] = i;
        }

        for (int n = 0; n < 50000; n++) {
            byte[] candPrefix = Encoding.ASCII.GetBytes($"{prefix}_{n:D4}_");
            uint cInit = ComputeIeeeCrc32(candPrefix) ^ 0xFFFFFFFFu;
            uint cur = targetCrc ^ 0xFFFFFFFFu;
            int[] idxs = new int[4];
            for (int k = 3; k >= 0; k--) {
                int idx = invTop[cur >> 24];
                idxs[k] = idx;
                cur = (cur ^ fwd[idx]) << 8;
            }
            byte[] suffix = new byte[4];
            uint state = cInit;
            bool allAlnum = true;
            for (int k = 0; k < 4; k++) {
                byte b = (byte)((state & 0xFFu) ^ (uint)idxs[k]);
                suffix[k] = b;
                state = (state >> 8) ^ fwd[idxs[k]];
                bool ok = (b >= '0' && b <= '9') || (b >= 'A' && b <= 'Z') || (b >= 'a' && b <= 'z');
                if (!ok) allAlnum = false;
            }
            if (allAlnum) {
                string full = Encoding.ASCII.GetString(candPrefix) + Encoding.ASCII.GetString(suffix);
                Assert.Equal(targetCrc, ComputeIeeeCrc32(Encoding.ASCII.GetBytes(full)));
                Assert.Equal(targetCrc, Crc32.Compute(full));
                return full;
            }
        }
        throw new InvalidOperationException("Failed to forge ASCII CRC32 collision");
    }

    private static byte[] WriteAndDecompress(TkResourceSizeCollector collector, FakeTkRom rom, InMemoryModWriter writer)
    {
        collector.Write();
        string relPath = rom.GameVersion >= 140
            ? $"System/Resource/ResourceSizeTable.Product.{rom.GameVersion}.Nin_NX_NVN.rsizetable.zs"
            : $"System/Resource/ResourceSizeTable.Product.{rom.GameVersion}.rsizetable.zs";
        string key = Path.Combine("romfs", relPath);
        Assert.True(writer.Files.TryGetValue(key, out byte[]? zstdBytes), $"Expected written file {key}");
        return rom.Zstd.Decompress(zstdBytes!);
    }

    [Fact]
    public void EditExistingVanillaCollisionPath_PreservesBothVanillaPartnersAtStride160()
    {
        Assert.Equal(VanillaCollisionCrc, Crc32.Compute(VanillaCollisionPathA));
        Assert.Equal(VanillaCollisionCrc, Crc32.Compute(VanillaCollisionPathB));

        byte[] vanilla = MakeRestbl([], [(VanillaCollisionPathA, 6184u), (VanillaCollisionPathB, 8432u)]);
        using var rom = new FakeTkRom(vanilla);
        var writer = new InMemoryModWriter();
        var collector = new TkResourceSizeCollector(writer, rom);

        collector.Collect(100, 200, VanillaCollisionPathA + ".zs", [], resourceSizeOverride: 9000u);

        byte[] raw = WriteAndDecompress(collector, rom, writer);
        var parsed = ParseRestbl(raw);

        Assert.Equal(160u, parsed.StrSize);
        Assert.Empty(parsed.CrcEntries);
        Assert.Equal(2, parsed.NameEntries.Length);
        Assert.Equal((9000u, "name"), SimulateTotk121Lookup(raw, VanillaCollisionPathA));
        Assert.Equal((8432u, "name"), SimulateTotk121Lookup(raw, VanillaCollisionPathB));
    }

    [Fact]
    public void NewCustomPathCollidingWithVanillaPair_PreservesAllThreeInOverflowTable()
    {
        string customX = ForgeAsciiCollision(VanillaCollisionCrc, "Actor/CustomMod_CollideVanilla");
        byte[] vanilla = MakeRestbl([], [(VanillaCollisionPathA, 6184u), (VanillaCollisionPathB, 8432u)]);
        using var rom = new FakeTkRom(vanilla);
        var writer = new InMemoryModWriter();
        var collector = new TkResourceSizeCollector(writer, rom);

        collector.Collect(100, 200, customX + ".zs", [], resourceSizeOverride: 1234u);

        byte[] raw = WriteAndDecompress(collector, rom, writer);
        var parsed = ParseRestbl(raw);

        Assert.Equal(160u, parsed.StrSize);
        Assert.Empty(parsed.CrcEntries);
        Assert.Equal(3, parsed.NameEntries.Length);
        Assert.Equal((6184u, "name"), SimulateTotk121Lookup(raw, VanillaCollisionPathA));
        Assert.Equal((8432u, "name"), SimulateTotk121Lookup(raw, VanillaCollisionPathB));
        Assert.Equal((1234u, "name"), SimulateTotk121Lookup(raw, customX));
    }

    [Fact]
    public void TwoCustomPathsColliding_PromotesBothToOverflowAndUnshadowsHashTable()
    {
        const string customA = "Actor/CustomMod_A.engine__actor__ActorParam.bgyml";
        uint targetCrc = Crc32.Compute(customA);
        string customB = ForgeAsciiCollision(targetCrc, "Actor/CustomMod_B");
        string customC = ForgeAsciiCollision(targetCrc, "Actor/CustomMod_C");

        byte[] vanilla = MakeRestbl([], []);
        using var rom = new FakeTkRom(vanilla);
        var writer = new InMemoryModWriter();
        var collector = new TkResourceSizeCollector(writer, rom);

        collector.Collect(100, 200, customA + ".zs", [], resourceSizeOverride: 1000u);
        collector.Collect(100, 200, customB + ".zs", [], resourceSizeOverride: 9000u);
        // Re-collect customA larger, then smaller (must keep max 1500)
        collector.Collect(100, 200, customA + ".zs", [], resourceSizeOverride: 1500u);
        collector.Collect(100, 200, customA + ".zs", [], resourceSizeOverride: 500u);
        // Third colliding custom path also routes to OverflowTable
        collector.Collect(100, 200, customC + ".zs", [], resourceSizeOverride: 3333u);

        byte[] raw = WriteAndDecompress(collector, rom, writer);
        var parsed = ParseRestbl(raw);

        Assert.Equal(160u, parsed.StrSize);
        Assert.Empty(parsed.CrcEntries);
        Assert.Equal(3, parsed.NameEntries.Length);
        Assert.Equal((1500u, "name"), SimulateTotk121Lookup(raw, customA));
        Assert.Equal((9000u, "name"), SimulateTotk121Lookup(raw, customB));
        Assert.Equal((3333u, "name"), SimulateTotk121Lookup(raw, customC));
    }

    [Fact]
    public void RepeatCustomPathAndVanillaHashUpdate_NoOverflowBloatAndFirstEditShrinkAllowed()
    {
        const string vanillaPath = "Actor/VanillaFile.bgyml";
        uint vanillaHash = Crc32.Compute(vanillaPath);
        const string customShared = "Actor/CustomShared.bgyml";

        byte[] vanilla = MakeRestbl([(vanillaHash, 5000u)], []);
        using var rom = new FakeTkRom(vanilla);
        var writer = new InMemoryModWriter();
        var collector = new TkResourceSizeCollector(writer, rom);

        // Repeat collection of same custom path across multiple packs -> stays in HashTable, max size, 0 overflow bloat
        collector.Collect(100, 200, customShared + ".zs", [], resourceSizeOverride: 2000u);
        collector.Collect(100, 200, customShared + ".zs", [], resourceSizeOverride: 3500u);
        collector.Collect(100, 200, customShared + ".zs", [], resourceSizeOverride: 1500u);

        // First edit to vanilla path can shrink (5000 -> 4000); subsequent repeat in same merge keeps max (4000 -> 4500)
        collector.Collect(100, 200, vanillaPath + ".zs", [], resourceSizeOverride: 4000u);
        collector.Collect(100, 200, vanillaPath + ".zs", [], resourceSizeOverride: 3000u);
        collector.Collect(100, 200, vanillaPath + ".zs", [], resourceSizeOverride: 4500u);

        byte[] raw = WriteAndDecompress(collector, rom, writer);
        var parsed = ParseRestbl(raw);

        Assert.Equal(160u, parsed.StrSize);
        Assert.Empty(parsed.NameEntries);
        Assert.Equal((3500u, "crc"), SimulateTotk121Lookup(raw, customShared));
        Assert.Equal((4500u, "crc"), SimulateTotk121Lookup(raw, vanillaPath));
    }

    [Fact]
    public void OverflowKeyLengthAtOrAboveFixed160_ThrowsInsteadOfSilentWiden()
    {
        string tooLongA = "Actor/" + new string('X', 154); // 160 UTF-8 bytes (>= 160, no room for NUL)
        Assert.Equal(160, Encoding.UTF8.GetByteCount(tooLongA));
        string partnerB = ForgeAsciiCollision(Crc32.Compute(tooLongA), "Actor/ShortPartner");

        byte[] vanilla = MakeRestbl([], []);
        using var rom = new FakeTkRom(vanilla);
        var writer = new InMemoryModWriter();
        var collector = new TkResourceSizeCollector(writer, rom);

        collector.Collect(100, 200, tooLongA, [], resourceSizeOverride: 2000u);
        collector.Collect(100, 200, partnerB, [], resourceSizeOverride: 3000u);

        var ex = Assert.Throws<InvalidOperationException>(() => collector.Write());
        Assert.Contains("160", ex.Message);

        // Exact max 159-byte path (leaves 1 byte for NUL terminator) MUST succeed at str_sz=160
        string exact159 = "Actor/" + new string('Y', 153);
        Assert.Equal(159, Encoding.UTF8.GetByteCount(exact159));
        string partner159 = ForgeAsciiCollision(Crc32.Compute(exact159), "Actor/Partner159");

        using var rom2 = new FakeTkRom(vanilla);
        var writer2 = new InMemoryModWriter();
        var collector2 = new TkResourceSizeCollector(writer2, rom2);
        collector2.Collect(100, 200, exact159, [], resourceSizeOverride: 2222u);
        collector2.Collect(100, 200, partner159, [], resourceSizeOverride: 3333u);

        byte[] raw2 = WriteAndDecompress(collector2, rom2, writer2);
        var parsed2 = ParseRestbl(raw2);
        Assert.Equal(160u, parsed2.StrSize);
        Assert.Equal((2222u, "name"), SimulateTotk121Lookup(raw2, exact159));
        Assert.Equal((3333u, "name"), SimulateTotk121Lookup(raw2, partner159));
    }

    [Fact]
    public void WriteRestblWithFixedKeySize_ExactDupDroppedAndCollisionGroupUnshadowed()
    {
        const string pExactDup = "Actor/ExactSingleDup.bgyml";
        const string pUnshadowed = "Actor/UnshadowedSingle.bgyml";
        uint hDup = Crc32.Compute(pExactDup);

        var hashTable = new Dictionary<uint, uint> {
            // Exact positive signed int32 single duplicate -> safe to drop from OverflowTable
            [hDup] = 5000u,
            // Stray HashTable shadow on genuine 2-path vanilla collision -> MUST unshadow HashTable and keep both
            [VanillaCollisionCrc] = 6184u,
        };
        var overflowTable = new Dictionary<string, uint>(StringComparer.Ordinal) {
            [pExactDup] = 5000u,
            [pUnshadowed] = 7777u,
            [VanillaCollisionPathA] = 6184u,
            [VanillaCollisionPathB] = 8432u,
        };

        using var ms = new MemoryStream();
        TkResourceSizeCollector.WriteRestblWithFixedKeySize(hashTable, overflowTable, ms, 160, 1u);
        byte[] raw = ms.ToArray();
        var parsed = ParseRestbl(raw);

        Assert.Equal(1u, parsed.Version);
        Assert.Equal(160u, parsed.StrSize);
        Assert.DoesNotContain(parsed.CrcEntries, e => e.Hash == VanillaCollisionCrc);
        Assert.Equal((6184u, "name"), SimulateTotk121Lookup(raw, VanillaCollisionPathA));
        Assert.Equal((8432u, "name"), SimulateTotk121Lookup(raw, VanillaCollisionPathB));
        Assert.Equal((5000u, "crc"), SimulateTotk121Lookup(raw, pExactDup));
        Assert.DoesNotContain(parsed.NameEntries, e => Encoding.UTF8.GetString(e.KeyBytes) == pExactDup);
        Assert.Equal((7777u, "name"), SimulateTotk121Lookup(raw, pUnshadowed));
    }

    [Fact]
    public void OverflowTableSortedByUnsignedUtf8Bytes_MatchesArm64LdrbBinarySearch()
    {
        // Keys whose CurrentCulture ordering differs from unsigned UTF-8 byte ordering (uppercase/lowercase/hyphen/non-ASCII)
        string[] keys = [
            "Actor/z_last.bgyml",
            "Actor/A_upper.bgyml",
            "Actor/a_lower.bgyml",
            "Actor/a-hyphen.bgyml",
            "Actor/a_0.bgyml",
            "Actor/\u00e9_utf8.bgyml"
        ];
        var hashTable = new Dictionary<uint, uint>();
        var overflowTable = new Dictionary<string, uint>(StringComparer.Ordinal);
        for (int i = 0; i < keys.Length; i++) {
            overflowTable[keys[i]] = (uint)(1000 + i * 100);
        }

        using var ms = new MemoryStream();
        TkResourceSizeCollector.WriteRestblWithFixedKeySize(hashTable, overflowTable, ms, 160, 1u);
        byte[] raw = ms.ToArray();
        var parsed = ParseRestbl(raw); // Asserts strict unsigned UTF-8 sort

        Assert.Equal(keys.Length, parsed.NameEntries.Length);
        for (int i = 0; i < keys.Length; i++) {
            Assert.Equal(((uint)(1000 + i * 100), "name"), SimulateTotk121Lookup(raw, keys[i]));
        }
    }

    [Fact]
    public void ConcurrentCollectCalls_AreThreadSafeAndDeterministic()
    {
        string customCollideVanilla = ForgeAsciiCollision(VanillaCollisionCrc, "Actor/ParallelCollideVanilla");
        const string customA = "Actor/ParallelCustomA.bgyml";
        string customB = ForgeAsciiCollision(Crc32.Compute(customA), "Actor/ParallelCustomB");

        byte[] vanilla = MakeRestbl([], [(VanillaCollisionPathA, 6184u), (VanillaCollisionPathB, 8432u)]);
        using var rom = new FakeTkRom(vanilla);
        var writer = new InMemoryModWriter();
        var collector = new TkResourceSizeCollector(writer, rom);

        Parallel.For(0, 64, i => {
            collector.Collect(10, 20, VanillaCollisionPathA + ".zs", [], resourceSizeOverride: (uint)(7000 + i));
            collector.Collect(10, 20, customCollideVanilla + ".zs", [], resourceSizeOverride: (uint)(2000 + i));
            collector.Collect(10, 20, customA + ".zs", [], resourceSizeOverride: (uint)(3000 + i));
            collector.Collect(10, 20, customB + ".zs", [], resourceSizeOverride: (uint)(4000 + i));
            collector.Collect(10, 20, $"Actor/ParallelUnique_{i % 8}.bgyml.zs", [], resourceSizeOverride: (uint)(5000 + i));
        });

        byte[] raw = WriteAndDecompress(collector, rom, writer);
        var parsed = ParseRestbl(raw);

        Assert.Equal(160u, parsed.StrSize);
        Assert.Equal(5, parsed.NameEntries.Length);
        Assert.Equal(8, parsed.CrcEntries.Length);
        Assert.Equal((7063u, "name"), SimulateTotk121Lookup(raw, VanillaCollisionPathA));
        Assert.Equal((8432u, "name"), SimulateTotk121Lookup(raw, VanillaCollisionPathB));
        Assert.Equal((2063u, "name"), SimulateTotk121Lookup(raw, customCollideVanilla));
        Assert.Equal((3063u, "name"), SimulateTotk121Lookup(raw, customA));
        Assert.Equal((4063u, "name"), SimulateTotk121Lookup(raw, customB));
    }

    [Fact]
    public void RealVanilla112RestblRoundTrip_PreservesStride160AndAllCollisions()
    {
        string? vanilla112Path = ResolveExtractedRomfsFile(
            "System", "Resource", "ResourceSizeTable.Product.112.rsizetable.zs");
        if (vanilla112Path is null) {
            return;
        }

        using var zstd = new TkZstd(new MemoryStream());
        byte[] vanillaRaw = zstd.Decompress(File.ReadAllBytes(vanilla112Path));
        var vanillaParsed = ParseRestbl(vanillaRaw);
        Assert.Equal(160u, vanillaParsed.StrSize);
        Assert.Equal(32, vanillaParsed.NameEntries.Length);

        string customCollideVanilla = ForgeAsciiCollision(VanillaCollisionCrc, "Actor/Real112CollideVanilla");
        const string customA = "Actor/Real112CustomA.bgyml";
        string customB = ForgeAsciiCollision(Crc32.Compute(customA), "Actor/Real112CustomB");

        using var rom = new FakeTkRom(vanillaRaw, gameVersion: 121);
        var writer = new InMemoryModWriter();
        var collector = new TkResourceSizeCollector(writer, rom);

        collector.Collect(100, 200, VanillaCollisionPathA + ".zs", [], resourceSizeOverride: 9500u);
        collector.Collect(100, 200, customCollideVanilla + ".zs", [], resourceSizeOverride: 1777u);
        collector.Collect(100, 200, customA + ".zs", [], resourceSizeOverride: 2111u);
        collector.Collect(100, 200, customB + ".zs", [], resourceSizeOverride: 8222u);

        byte[] outRaw = WriteAndDecompress(collector, rom, writer);
        var outParsed = ParseRestbl(outRaw);

        Assert.Equal(160u, outParsed.StrSize);
        Assert.Equal(vanillaParsed.CrcEntries.Length, outParsed.CrcEntries.Length);
        Assert.Equal(35, outParsed.NameEntries.Length);

        foreach (var (keyBytes, expectedSize) in outParsed.NameEntries) {
            string key = Encoding.UTF8.GetString(keyBytes);
            Assert.Equal((expectedSize, "name"), SimulateTotk121Lookup(outRaw, key));
        }
        Assert.Equal((9500u, "name"), SimulateTotk121Lookup(outRaw, VanillaCollisionPathA));
        Assert.Equal((8432u, "name"), SimulateTotk121Lookup(outRaw, VanillaCollisionPathB));
        Assert.Equal((1777u, "name"), SimulateTotk121Lookup(outRaw, customCollideVanilla));
        Assert.Equal((2111u, "name"), SimulateTotk121Lookup(outRaw, customA));
        Assert.Equal((8222u, "name"), SimulateTotk121Lookup(outRaw, customB));
    }

    [Fact]
    public void OverflowFirstShrinkAllowedThenRepeatKeepsMax_AndPromotedCustomNeverShrinks()
    {
        byte[] vanilla = MakeRestbl([], [(VanillaCollisionPathA, 6184u), (VanillaCollisionPathB, 8432u)]);
        using var rom = new FakeTkRom(vanilla);
        var writer = new InMemoryModWriter();
        var collector = new TkResourceSizeCollector(writer, rom);

        // First edit of vanilla overflow path intentionally shrinks (6184 -> 3000)
        collector.Collect(100, 200, VanillaCollisionPathA + ".zs", [], resourceSizeOverride: 3000u);
        // Smaller repeat in same merge keeps 3000
        collector.Collect(100, 200, VanillaCollisionPathA + ".zs", [], resourceSizeOverride: 2000u);

        byte[] raw1 = WriteAndDecompress(collector, rom, writer);
        Assert.Equal((3000u, "name"), SimulateTotk121Lookup(raw1, VanillaCollisionPathA));
        Assert.Equal((8432u, "name"), SimulateTotk121Lookup(raw1, VanillaCollisionPathB));

        // Larger repeat raises to 5000, then smaller repeat keeps 5000
        collector.Collect(100, 200, VanillaCollisionPathA + ".zs", [], resourceSizeOverride: 5000u);
        collector.Collect(100, 200, VanillaCollisionPathA + ".zs", [], resourceSizeOverride: 4000u);

        byte[] raw2 = WriteAndDecompress(collector, rom, writer);
        Assert.Equal((5000u, "name"), SimulateTotk121Lookup(raw2, VanillaCollisionPathA));
        Assert.Equal((8432u, "name"), SimulateTotk121Lookup(raw2, VanillaCollisionPathB));

        // Promoted custom-vs-custom collision marks both as collected so repeat never shrinks either
        const string ca = "Actor/PromotedNoShrinkA.bgyml";
        string cb = ForgeAsciiCollision(Crc32.Compute(ca), "Actor/PromotedNoShrinkB");
        collector.Collect(100, 200, ca + ".zs", [], resourceSizeOverride: 5000u);
        collector.Collect(100, 200, cb + ".zs", [], resourceSizeOverride: 9000u);
        collector.Collect(100, 200, ca + ".zs", [], resourceSizeOverride: 1000u);
        collector.Collect(100, 200, cb + ".zs", [], resourceSizeOverride: 2000u);

        byte[] raw3 = WriteAndDecompress(collector, rom, writer);
        Assert.Equal((5000u, "name"), SimulateTotk121Lookup(raw3, ca));
        Assert.Equal((9000u, "name"), SimulateTotk121Lookup(raw3, cb));
    }

    [Fact]
    public void NonPositiveSigned32Sizes_RejectedInCollectAndWrite()
    {
        const string existingVanilla = "Actor/ExistingVanilla.bgyml";
        uint existingHash = Crc32.Compute(existingVanilla);
        byte[] vanilla = MakeRestbl([(existingHash, 4096u)], []);
        using var rom = new FakeTkRom(vanilla);
        var writer = new InMemoryModWriter();
        var collector = new TkResourceSizeCollector(writer, rom);

        // Calculated size == 0 via zeroed .mc header (flags == 0 => size == 0)
        byte[] zeroMc = new byte[12];
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            collector.Collect(12, 12, "Model/ZeroCalc.bfres.mc", zeroMc, resourceSizeOverride: 0u));

        // High-bit-set sizes (signed int32 <= 0) rejected before mutating table state
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            collector.Collect(100, 200, existingVanilla + ".zs", [], resourceSizeOverride: 0x80000000u));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            collector.Collect(100, 200, existingVanilla + ".zs", [], resourceSizeOverride: 0x80000001u));

        // Table state remains intact after rejected Collect calls
        byte[] raw = WriteAndDecompress(collector, rom, writer);
        Assert.Equal((4096u, "crc"), SimulateTotk121Lookup(raw, existingVanilla));
        Assert.Equal((0u, "miss"), SimulateTotk121Lookup(raw, "Model/ZeroCalc.bfres"));

        // WriteRestblWithFixedKeySize guards both HashTable and OverflowTable for 0 and >= 0x80000000
        using var ms = new MemoryStream();
        Assert.Throws<InvalidOperationException>(() =>
            TkResourceSizeCollector.WriteRestblWithFixedKeySize(
                new Dictionary<uint, uint> { [0x12345678u] = 0u },
                new Dictionary<string, uint>(StringComparer.Ordinal),
                ms, 160, 1u));
        Assert.Throws<InvalidOperationException>(() =>
            TkResourceSizeCollector.WriteRestblWithFixedKeySize(
                new Dictionary<uint, uint> { [0x12345678u] = 0x80000001u },
                new Dictionary<string, uint>(StringComparer.Ordinal),
                ms, 160, 1u));
        Assert.Throws<InvalidOperationException>(() =>
            TkResourceSizeCollector.WriteRestblWithFixedKeySize(
                new Dictionary<uint, uint>(),
                new Dictionary<string, uint>(StringComparer.Ordinal) { ["Actor/ZeroOverflow.bgyml"] = 0u },
                ms, 160, 1u));
        Assert.Throws<InvalidOperationException>(() =>
            TkResourceSizeCollector.WriteRestblWithFixedKeySize(
                new Dictionary<uint, uint>(),
                new Dictionary<string, uint>(StringComparer.Ordinal) { ["Actor/NegOverflow.bgyml"] = 0x80000001u },
                ms, 160, 1u));
    }

    [Fact]
    public void NonOneHeaderVersion_PreservedAcrossRoundTrip()
    {
        const string customPath = "Actor/Ver2Preserved.bgyml";
        byte[] vanillaVer2 = MakeRestbl([], [], strSize: 160, version: 2u);
        using var rom = new FakeTkRom(vanillaVer2, gameVersion: 140);
        var writer = new InMemoryModWriter();
        var collector = new TkResourceSizeCollector(writer, rom);

        collector.Collect(100, 200, customPath + ".zs", [], resourceSizeOverride: 4096u);

        byte[] raw = WriteAndDecompress(collector, rom, writer);
        var parsed = ParseRestbl(raw);

        Assert.Equal(2u, parsed.Version);
        Assert.Equal(160u, parsed.StrSize);
        Assert.Equal((4096u, "crc"), SimulateTotk121Lookup(raw, customPath));
    }

    [Fact]
    public void ShadowedSinglePathMismatch_ThrowsInvalidOperationException()
    {
        const string pMismatch = "Actor/SingleShadowedMismatch.bgyml";
        uint hMis = Crc32.Compute(pMismatch);

        var hashTable = new Dictionary<uint, uint> { [hMis] = 4096u };
        var overflowTable = new Dictionary<string, uint>(StringComparer.Ordinal) { [pMismatch] = 9999u };

        using var ms = new MemoryStream();
        var ex = Assert.Throws<InvalidOperationException>(() =>
            TkResourceSizeCollector.WriteRestblWithFixedKeySize(hashTable, overflowTable, ms, 160, 1u));
        Assert.Contains(pMismatch, ex.Message);
        Assert.Contains("9999", ex.Message);
        Assert.Contains("4096", ex.Message);
    }

    [Fact]
    public void StrictOrdinalOverflowKeys_CaseSimilarAndCultureSensitivePathsStayDistinct()
    {
        // Under CurrentCulture (e.g., en-US ICU), soft-hyphen paths compare equal to non-hyphenated
        // paths and case-similar paths sort differently than unsigned UTF-8 bytes.
        // Force all four paths into OverflowTable via custom-vs-custom CRC32 collisions and verify
        // strict Ordinal key preservation and unsigned UTF-8 byte order.
        const string softHyphenPath = "Actor/Ordinal_ab\u00adcd.bgyml";
        const string plainPath = "Actor/Ordinal_abcd.bgyml";
        const string upperPath = "Actor/Ordinal_Case.bgyml";
        const string lowerPath = "Actor/ordinal_case.bgyml";

        string softPartner = ForgeAsciiCollision(Crc32.Compute(softHyphenPath), "Actor/SoftPartner");
        string plainPartner = ForgeAsciiCollision(Crc32.Compute(plainPath), "Actor/PlainPartner");
        string upperPartner = ForgeAsciiCollision(Crc32.Compute(upperPath), "Actor/UpperPartner");
        string lowerPartner = ForgeAsciiCollision(Crc32.Compute(lowerPath), "Actor/LowerPartner");

        var prevCulture = CultureInfo.CurrentCulture;
        try {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");

            byte[] vanilla = MakeRestbl([], []);
            using var rom = new FakeTkRom(vanilla);
            var writer = new InMemoryModWriter();
            var collector = new TkResourceSizeCollector(writer, rom);

            collector.Collect(100, 200, softHyphenPath + ".zs", [], resourceSizeOverride: 2100u);
            collector.Collect(100, 200, softPartner + ".zs", [], resourceSizeOverride: 2200u);
            collector.Collect(100, 200, plainPath + ".zs", [], resourceSizeOverride: 3100u);
            collector.Collect(100, 200, plainPartner + ".zs", [], resourceSizeOverride: 3200u);
            collector.Collect(100, 200, upperPath + ".zs", [], resourceSizeOverride: 4100u);
            collector.Collect(100, 200, upperPartner + ".zs", [], resourceSizeOverride: 4200u);
            collector.Collect(100, 200, lowerPath + ".zs", [], resourceSizeOverride: 5100u);
            collector.Collect(100, 200, lowerPartner + ".zs", [], resourceSizeOverride: 5200u);

            byte[] raw = WriteAndDecompress(collector, rom, writer);
            var parsed = ParseRestbl(raw); // Verifies strict unsigned UTF-8 sort order

            Assert.Empty(parsed.CrcEntries);
            Assert.Equal(8, parsed.NameEntries.Length);
            Assert.Equal((2100u, "name"), SimulateTotk121Lookup(raw, softHyphenPath));
            Assert.Equal((2200u, "name"), SimulateTotk121Lookup(raw, softPartner));
            Assert.Equal((3100u, "name"), SimulateTotk121Lookup(raw, plainPath));
            Assert.Equal((3200u, "name"), SimulateTotk121Lookup(raw, plainPartner));
            Assert.Equal((4100u, "name"), SimulateTotk121Lookup(raw, upperPath));
            Assert.Equal((4200u, "name"), SimulateTotk121Lookup(raw, upperPartner));
            Assert.Equal((5100u, "name"), SimulateTotk121Lookup(raw, lowerPath));
            Assert.Equal((5200u, "name"), SimulateTotk121Lookup(raw, lowerPartner));
        }
        finally {
            CultureInfo.CurrentCulture = prevCulture;
        }
    }

    [Fact]
    public void CustomPathCollidingWithKnownVanillaHashTablePath_PromotesBothWithoutShrinkingVanilla()
    {
        // Real AddressTable orientation: Key = unversioned canonical, Value = versioned RESTBL path
        const string unversionedKey = "ELink2/elink2.Product.belnk";
        const string versionedVanillaPath = "ELink2/elink2.Product.110.belnk";
        uint vanHash = Crc32.Compute(versionedVanillaPath);
        string customColl = ForgeAsciiCollision(vanHash, "Actor/CustomTinyCollideVanilla");

        // Also test EventFlowVersions seeding + vanilla-edited-first collision promotion
        const string efName = "Test_VanillaFlow";
        const string efVersion = "101";
        const string efRestblPath = "Event/EventFlow/Test_VanillaFlow.101.bfevfl";
        uint efHash = Crc32.Compute(efRestblPath);
        string customCollEf = ForgeAsciiCollision(efHash, "Actor/CustomCollideEventFlow");

        byte[] vanilla = MakeRestbl([(vanHash, 500000u), (efHash, 600000u)], []);
        var addressTable = new Dictionary<string, string> {
            [unversionedKey] = versionedVanillaPath
        };
        var eventFlowVersions = new Dictionary<string, string> {
            [efName] = efVersion
        };

        using var rom = new FakeTkRom(vanilla, addressTable: addressTable, eventFlowVersions: eventFlowVersions);
        var writer = new InMemoryModWriter();
        var collector = new TkResourceSizeCollector(writer, rom);

        // Case A: Custom colliding path collected BEFORE vanilla path -> promotes both, preserves vanilla 500000
        collector.Collect(100, 200, customColl + ".zs", [], resourceSizeOverride: 1200u);
        byte[] raw1 = WriteAndDecompress(collector, rom, writer);
        var parsed1 = ParseRestbl(raw1);
        Assert.DoesNotContain(parsed1.CrcEntries, e => e.Hash == vanHash);
        Assert.Equal((500000u, "name"), SimulateTotk121Lookup(raw1, versionedVanillaPath));
        Assert.Equal((1200u, "name"), SimulateTotk121Lookup(raw1, customColl));

        // Vanilla partner was not yet edited in this merge, so its first edit can still shrink (500000 -> 450000),
        // and a subsequent smaller edit (400000) keeps 450000.
        collector.Collect(100, 200, versionedVanillaPath + ".zs", [], resourceSizeOverride: 450000u);
        collector.Collect(100, 200, versionedVanillaPath + ".zs", [], resourceSizeOverride: 400000u);

        // Case B: Vanilla EventFlow path edited FIRST (600000 -> 550000), THEN custom colliding path arrives ->
        // both promote, and vanilla is already marked collected so a later smaller edit (300000) does NOT shrink it.
        collector.Collect(100, 200, efRestblPath + ".zs", [], resourceSizeOverride: 550000u);
        collector.Collect(100, 200, customCollEf + ".zs", [], resourceSizeOverride: 1800u);
        collector.Collect(100, 200, efRestblPath + ".zs", [], resourceSizeOverride: 300000u);

        byte[] raw2 = WriteAndDecompress(collector, rom, writer);
        var parsed2 = ParseRestbl(raw2);
        Assert.Empty(parsed2.CrcEntries);
        Assert.Equal(4, parsed2.NameEntries.Length);
        Assert.Equal((450000u, "name"), SimulateTotk121Lookup(raw2, versionedVanillaPath));
        Assert.Equal((1200u, "name"), SimulateTotk121Lookup(raw2, customColl));
        Assert.Equal((550000u, "name"), SimulateTotk121Lookup(raw2, efRestblPath));
        Assert.Equal((1800u, "name"), SimulateTotk121Lookup(raw2, customCollEf));
    }

    [Fact]
    public void RealVanilla112AddressTable_ProtectsAddressedVanillaPathAgainstCustomCollision()
    {
        string? vanilla112Path = ResolveExtractedRomfsFile(
            "System", "Resource", "ResourceSizeTable.Product.112.rsizetable.zs");
        string? vanilla112AddressTablePath = ResolveExtractedRomfsFile(
            "System", "AddressTable", "Product.112.Nin_NX_NVN.atbl.byml.zs");
        if (vanilla112Path is null || vanilla112AddressTablePath is null) {
            return;
        }

        using var zstd = new TkZstd(new MemoryStream());
        byte[] vanillaRaw = zstd.Decompress(File.ReadAllBytes(vanilla112Path));
        var addressTable = AddressTableParser.ParseAddressTable(File.ReadAllBytes(vanilla112AddressTablePath), zstd);

        const string targetKey = "ELink2/elink2.Product.belnk";
        Assert.True(addressTable.TryGetValue(targetKey, out string? versionedTarget));
        Assert.Equal("ELink2/elink2.Product.110.belnk", versionedTarget);

        var (vanillaSize, vanillaSrc) = SimulateTotk121Lookup(vanillaRaw, versionedTarget!);
        Assert.Equal("crc", vanillaSrc);
        Assert.True(vanillaSize > 10000u);

        string customColl = ForgeAsciiCollision(Crc32.Compute(versionedTarget!), "Actor/Real112AtblCollide");
        using var rom = new FakeTkRom(vanillaRaw, gameVersion: 121, addressTable: addressTable);
        var writer = new InMemoryModWriter();
        var collector = new TkResourceSizeCollector(writer, rom);

        collector.Collect(100, 200, customColl + ".zs", [], resourceSizeOverride: 1234u);

        byte[] outRaw = WriteAndDecompress(collector, rom, writer);
        var outParsed = ParseRestbl(outRaw);

        Assert.Equal(160u, outParsed.StrSize);
        Assert.Equal((vanillaSize, "name"), SimulateTotk121Lookup(outRaw, versionedTarget!));
        Assert.Equal((1234u, "name"), SimulateTotk121Lookup(outRaw, customColl));
    }
}
