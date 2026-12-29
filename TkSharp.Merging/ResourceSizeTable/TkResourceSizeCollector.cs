using System.Buffers.Binary;
using System.Diagnostics.Contracts;
using System.Text;
using Revrs;
using RstbLibrary;
using RstbLibrary.Helpers;
using TkSharp.Core;
using TkSharp.Core.Extensions;
using TkSharp.Core.IO.Buffers;
using TkSharp.Merging.ResourceSizeTable.Calculators;

namespace TkSharp.Merging.ResourceSizeTable;

// ReSharper disable StringLiteralTypo
public sealed class TkResourceSizeCollector
{
    private const int TOTK_MIN_RESTBL_STR_SIZE = 160;
    private const int TOTK_RESTBL_HEADER_SIZE = 22;

    private readonly ITkModWriter _writer;
    private readonly ITkRom _rom;
    private readonly string _relativePath;
    private readonly Rstb _result;
    private readonly uint _vanillaVersion;
    private readonly int _fixedOverflowKeySize;
    // Guarded by lock (_result). All string keys use strict Ordinal comparison
    // (never Rstb.OverflowTable's default CurrentCulture comparer).
    private readonly Dictionary<string, uint> _overflowEntries;
    private readonly HashSet<uint> _overflowHashes;
    private readonly HashSet<string> _collectedOverflowPaths = new(StringComparer.Ordinal);
    private readonly Dictionary<uint, string> _customHashToPath = new();
    private readonly HashSet<uint> _collectedVanillaHashes = new();
    // Reverse map from CRC32 -> vanilla RESTBL resource name for vanilla paths discoverable
    // from _rom's metadata tables (AddressTable values + FileEntry version tables).
    // Residual limitation: those tables cover only version-redirected vanilla files (~298 of
    // 379,605 vanilla HashTable hashes on 1.1.2). Unindexed loose vanilla files and
    // pack-internal vanilla members cannot be reverse-mapped from ITkRom alone because
    // TkChecksums and TkPackFileLookup store hashes, not path strings.
    private readonly Dictionary<uint, string> _vanillaHashToKnownPath = new();

    public TkResourceSizeCollector(ITkModWriter writer, ITkRom rom)
    {
        _writer = writer;
        _rom = rom;

        _relativePath = _rom.GameVersion >= 140
            ? $"System/Resource/ResourceSizeTable.Product.{_rom.GameVersion}.Nin_NX_NVN.rsizetable.zs"
            : $"System/Resource/ResourceSizeTable.Product.{_rom.GameVersion}.rsizetable.zs";
        
        using var vanillaRstb = _rom.GetVanilla(_relativePath);
        _result = Rstb.FromBinary(vanillaRstb.Span);

        _vanillaVersion = 1u;
        _fixedOverflowKeySize = TOTK_MIN_RESTBL_STR_SIZE;
        if (vanillaRstb.Span.Length >= TOTK_RESTBL_HEADER_SIZE &&
            vanillaRstb.Span[..6].SequenceEqual("RESTBL"u8)) {
            uint parsedVersion = BinaryPrimitives.ReadUInt32LittleEndian(vanillaRstb.Span.Slice(6, 4));
            if (parsedVersion > 0) {
                _vanillaVersion = parsedVersion;
            }
            uint vanillaStrSize = BinaryPrimitives.ReadUInt32LittleEndian(vanillaRstb.Span.Slice(10, 4));
            if (vanillaStrSize >= TOTK_MIN_RESTBL_STR_SIZE && vanillaStrSize <= 4096) {
                _fixedOverflowKeySize = (int)vanillaStrSize;
            }
        }

        _overflowEntries = new Dictionary<string, uint>(
            _result.OverflowTable.Count, StringComparer.Ordinal);
        foreach (var (k, v) in _result.OverflowTable) {
            _overflowEntries[k] = v;
        }
        _overflowHashes = new HashSet<uint>(
            _overflowEntries.Keys.Select(k => Crc32.Compute(k)));

        SeedKnownVanillaPaths();
    }

    private void SeedKnownVanillaPaths()
    {
        // AddressTable maps unversioned canonical -> versioned RESTBL path (e.g.,
        // "ELink2/elink2.Product.belnk" -> "ELink2/elink2.Product.110.belnk").
        // Real vanilla RESTBL hashes match AddressTable.Values (68/68 on 1.1.2), not Keys (0/68).
        if (_rom.AddressTable is not null) {
            foreach (var versionedPath in _rom.AddressTable.Values) {
                TrySeedKnownVanillaPath(versionedPath);
            }
        }

        if (_rom.EventFlowVersions.Dictionary is { } eventFlowDict) {
            foreach (var (name, version) in eventFlowDict) {
                TrySeedKnownVanillaPath($"Event/EventFlow/{name}.{version}.bfevfl");
            }
        }

        if (_rom.EffectVersions.Dictionary is { } effectDict) {
            foreach (var effectFileName in effectDict.Values) {
                TrySeedKnownVanillaPath($"Effect/{effectFileName}.Nin_NX_NVN.esetb.byml");
            }
        }

        if (_rom.AiVersions.Dictionary is { } aiDict) {
            foreach (var aiPath in aiDict.Values) {
                TrySeedKnownVanillaPath(aiPath);
            }
        }

        if (_rom.LogicVersions.Dictionary is { } logicDict) {
            foreach (var logicPath in logicDict.Values) {
                TrySeedKnownVanillaPath(logicPath);
            }
        }

        if (_rom.SequenceVersions.Dictionary is { } sequenceDict) {
            foreach (var sequencePath in sequenceDict.Values) {
                TrySeedKnownVanillaPath(sequencePath);
            }
        }
    }

    private void TrySeedKnownVanillaPath(string? path)
    {
        if (string.IsNullOrEmpty(path)) {
            return;
        }

        var canonical = GetResourceName(path);
        uint vh = Crc32.Compute(canonical);
        if (_result.HashTable.ContainsKey(vh) && !_overflowHashes.Contains(vh)) {
            _vanillaHashToKnownPath.TryAdd(vh, canonical);
        }
    }
    
    public void Write()
    {
        using MemoryStream ms = new();
        lock (_result) {
            WriteRestblWithFixedKeySize(
                _result.HashTable, _overflowEntries, ms, _fixedOverflowKeySize, _vanillaVersion);
        }

        var buffer = ms.GetSpan();
        using var compressed = _rom.Zstd.Compress(buffer);

        using var output = _writer.OpenWrite(Path.Combine("romfs", _relativePath));
        output.Write(compressed.Span);
    }

    public void Collect(int fileSizeCompressed, int fileSizeDecompressed, string path, in Span<byte> data, uint resourceSizeOverride = 0)
    {
        var canonical = GetResourceName(path);
        var extension = GetResourceExtension(path);
        
        if (canonical is "Pack/ZsDic.pack" || extension is ".rsizetable" or ".bwav" or ".webm") {
            return;
        }

        if (!data.IsEmpty) {
            var checksumCanonical = path.GetCanonical(out var fileVersion, out _);
            if (_rom.IsVanilla(checksumCanonical, data, fileVersion)) {
                return;
            }
        }
        
        fileSizeCompressed += fileSizeCompressed.AlignUp(0x20);
        fileSizeDecompressed += fileSizeDecompressed.AlignUp(0x20);
        
        var size = resourceSizeOverride == 0
            ? GetResourceSize((uint)fileSizeCompressed, (uint)fileSizeDecompressed, path, canonical, extension, data)
            : resourceSizeOverride;

        // TOTK 1.2.1 findResourceSize treats sizes as signed 32-bit integers:
        // CrcTable checks `cmp w8, #0; b.gt` and NameTable checks `tbz w8, #31`.
        // Reject size == 0 or >= 0x80000000 before mutating table state.
        if ((int)size <= 0) {
            throw new ArgumentOutOfRangeException(
                nameof(resourceSizeOverride),
                $"RESTBL size must be a positive signed 32-bit int (> 0 and <= {int.MaxValue}), got {size} (0x{size:X8}) for '{canonical}'.");
        }

        var hash = Crc32.Compute(canonical);
        lock (_result) {
            // 1. Any hash already owned by OverflowTable (all 16 vanilla collision hashes,
            //    plus any promoted collision) stays strictly in OverflowTable.
            //    First collection of a path uses '=' (allowing intentional shrink per RT1);
            //    subsequent collections of that path in the same merge keep Math.Max.
            if (_overflowHashes.Contains(hash)) {
                if (_collectedOverflowPaths.Add(canonical)) {
                    _overflowEntries[canonical] = size;
                }
                else if (!_overflowEntries.TryGetValue(canonical, out var existingOverflow) || size > existingOverflow) {
                    _overflowEntries[canonical] = size;
                }
                return;
            }

            // 2. Brand-new custom hash (absent from both vanilla and prior custom entries).
            if (_result.HashTable.TryAdd(hash, size)) {
                _customHashToPath[hash] = canonical;
                return;
            }

            // 3. Hash belongs to a custom path added earlier in this merge.
            if (_customHashToPath.TryGetValue(hash, out var existingCustomPath)) {
                if (StringComparer.Ordinal.Equals(existingCustomPath, canonical)) {
                    if (size > _result.HashTable[hash]) {
                        _result.HashTable[hash] = size;
                    }
                    return;
                }

                // True custom-vs-custom CRC32 collision: unshadow HashTable and move BOTH
                // paths to OverflowTable. Mark both as collected so repeat collections keep max.
                var existingCustomSize = _result.HashTable[hash];
                _result.HashTable.Remove(hash);
                _customHashToPath.Remove(hash);
                _overflowHashes.Add(hash);
                _collectedOverflowPaths.Add(existingCustomPath);
                _collectedOverflowPaths.Add(canonical);
                _overflowEntries[existingCustomPath] = existingCustomSize;
                _overflowEntries[canonical] = size;
                return;
            }

            // 4. Existing vanilla HashTable entry.
            //    4a. If we know the vanilla RESTBL path for this hash and it differs from
            //        `canonical`, this is a custom-vs-vanilla HashTable CRC32 collision:
            //        promote BOTH paths into OverflowTable and remove the HashTable shadow
            //        so the vanilla asset's size is never overwritten downward.
            if (_vanillaHashToKnownPath.TryGetValue(hash, out var knownVanillaPath) &&
                !StringComparer.Ordinal.Equals(knownVanillaPath, canonical)) {
                var existingVanillaSize = _result.HashTable[hash];
                _result.HashTable.Remove(hash);
                _overflowHashes.Add(hash);
                if (_collectedVanillaHashes.Contains(hash)) {
                    _collectedOverflowPaths.Add(knownVanillaPath);
                }
                _collectedOverflowPaths.Add(canonical);
                _overflowEntries[knownVanillaPath] = existingVanillaSize;
                _overflowEntries[canonical] = size;
                return;
            }

            //    4b. Genuine edit of the vanilla asset (or unindexed vanilla hash):
            //        first edit replaces (supports intentional shrink per RT1);
            //        subsequent collections in the same merge keep the max size.
            if (_collectedVanillaHashes.Add(hash)) {
                _result.HashTable[hash] = size;
            }
            else if (size > _result.HashTable[hash]) {
                _result.HashTable[hash] = size;
            }
        }
    }

    /// <summary>
    /// Serializes a TOTK RESTBL with exact fixed OverflowKeySize (160 B / stride 164 B on 1.1.2/1.2.1),
    /// preserved vanilla header version, strict unsigned UTF-8 byte sort order, positive signed
    /// int32 size validation, and collision-safe deduplication.
    /// </summary>
    internal static void WriteRestblWithFixedKeySize(
        IDictionary<uint, uint> sourceHashTable,
        IDictionary<string, uint> sourceOverflowTable,
        Stream output,
        int fixedStrSize,
        uint tableVersion)
    {
        var hashEntries = new Dictionary<uint, uint>(sourceHashTable.Count);
        foreach (var (h, sz) in sourceHashTable) {
            if ((int)sz <= 0) {
                throw new InvalidOperationException(
                    $"RESTBL HashTable entry 0x{h:X8} has invalid non-positive s32 size {sz} (0x{sz:X8}).");
            }
            hashEntries[h] = sz;
        }

        var groups = new Dictionary<uint, List<(byte[] KeyBytes, string Key, uint Size)>>();

        foreach (var (key, size) in sourceOverflowTable) {
            if ((int)size <= 0) {
                throw new InvalidOperationException(
                    $"RESTBL OverflowTable entry '{key}' has invalid non-positive s32 size {size} (0x{size:X8}).");
            }
            byte[] keyBytes = Encoding.UTF8.GetBytes(key);
            if (keyBytes.Length >= fixedStrSize) {
                throw new InvalidOperationException(
                    $"RESTBL overflow path exceeds fixed {fixedStrSize}-byte slot ({keyBytes.Length} B): {key}");
            }
            uint crc = Crc32.Compute(keyBytes);
            if (!groups.TryGetValue(crc, out var list)) {
                list = new List<(byte[], string, uint)>();
                groups[crc] = list;
            }
            list.Add((keyBytes, key, size));
        }

        var keptOverflow = new List<(byte[] KeyBytes, uint Size)>(sourceOverflowTable.Count);
        foreach (var (crc, group) in groups) {
            if (group.Count >= 2) {
                // Genuine CRC32 collision group: keep every member and unshadow any stray HashTable entry.
                hashEntries.Remove(crc);
                foreach (var item in group) {
                    keptOverflow.Add((item.KeyBytes, item.Size));
                }
            }
            else {
                var item = group[0];
                if (hashEntries.TryGetValue(crc, out var hSize)) {
                    if (hSize == item.Size) {
                        // Exact-size unreachable single duplicate: drop from NameTable.
                        continue;
                    }
                    // Never silently emit a shadowed single-path mismatch (returns hSize under 1.2.1
                    // and fails validation) and never silently delete an unknown HashTable partner.
                    throw new InvalidOperationException(
                        $"RESTBL single-path OverflowTable entry '{item.Key}' (size={item.Size}) is shadowed " +
                        $"by HashTable[0x{crc:X8}]={hSize} with mismatched size.");
                }
                keptOverflow.Add((item.KeyBytes, item.Size));
            }
        }

        var sortedHash = hashEntries.OrderBy(kv => kv.Key).ToArray();
        keptOverflow.Sort((a, b) => a.KeyBytes.AsSpan().SequenceCompareTo(b.KeyBytes.AsSpan()));

        int stride = fixedStrSize + 4;
        int totalLen = TOTK_RESTBL_HEADER_SIZE + sortedHash.Length * 8 + keptOverflow.Count * stride;
        byte[] buf = new byte[totalLen];
        "RESTBL"u8.CopyTo(buf.AsSpan(0, 6));
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(6, 4), tableVersion);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(10, 4), (uint)fixedStrSize);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(14, 4), (uint)sortedHash.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(18, 4), (uint)keptOverflow.Count);

        int off = TOTK_RESTBL_HEADER_SIZE;
        foreach (var (h, sz) in sortedHash) {
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(off, 4), h);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(off + 4, 4), sz);
            off += 8;
        }

        foreach (var (keyBytes, sz) in keptOverflow) {
            keyBytes.CopyTo(buf.AsSpan(off, keyBytes.Length));
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(off + fixedStrSize, 4), sz);
            off += stride;
        }

        output.Write(buf);
    }

    [Pure]
    public static bool RequiresDataForCalculation(ReadOnlySpan<char> path)
    {
        return GetResourceExtension(path) is ".ainb" or ".asb" or ".bstar" or ".mc";
    }

    [Pure]
    private static uint GetResourceSize(uint sizeCompressed, uint size, string path, ReadOnlySpan<char> canonical, ReadOnlySpan<char> extension, Span<byte> data)
    {
        if (path.EndsWith(".ta.zs")) {
            return sizeCompressed + 0x100;
        }
        
        return canonical switch {
            "Event/EventFlow/Dm_ED_0004.bfevfl" => size + 0x1E0,
            "Effect/static.Nin_NX_NVN.esetb.byml" => size + 0x1000,
            "Effect/static.Product.110.Nin_NX_NVN.esetb.byml" => size + 0x1000,
            "Lib/agl/agl_resource.Nin_NX_NVN.release.sarc" => size + 0x1000,
            "Lib/gsys/gsys_resource.Nin_NX_NVN.release.sarc" => size + 0x1000,
            "Lib/Terrain/tera_resource.Nin_NX_NVN.release.sarc" => size + 0x1000,
            "Shader/ApplicationPackage.Nin_NX_NVN.release.sarc" => size + 0x1000,
            _ => extension switch {
                ".ainb" => size + AinbResourceSizeCalculator.GetResourceSize(data),
                ".asb" => size + AsbResourceSizeCalculator.GetResourceSize(data),
                ".bgyml" => (size + 2000) * 8,
                ".baatarc" => size + 0x100,
                ".baev" => size + 0x120,
                ".bagst" => size + 0x100,
                ".bars" => size + 0x240,
                ".bcul" => size + 0x100,
                ".beco" => size + 0x100,
                ".belnk" => size + 0x100,
                ".bfarc" => size + 0x100,
                ".bfevfl" => size + 0x120,
                ".bfsha" => size + 0x100,
                ".bhtmp" => size + 0x100,
                ".blal" => size + 0x100,
                ".blarc" => size + 0x100,
                ".blwp" => size + 0x100,
                ".bnsh" => size + 0x100,
                ".bntx" => size + 0x100,
                ".bphcl" => size + 0x100,
                ".bphhb" => size + 0x100,
                ".bphnm" => size + 0x120,
                ".bphsh" => size + 0x170,
                ".bslnk" => size + 0x100,
                ".bstar" => size + BstarResourceSizeCalculator.GetResourceSize(data),
                ".byml" => size + 0x100,
                ".cai" => size + 0x100,
                ".casset.byml" => size + 0x1C0,
                ".chunk" => size + 0x100,
                ".crbin" => size + 0x100,
                ".cutinfo" => size + 0x100,
                ".dpi" => size + 0x100,
                ".genvb" => size + 0x180,
                ".jpg" => size + 0x100,
                ".mc" => ModelCodecResourceCalculator.GetResourceSize(data),
                ".pack" => size + 0x180,
                ".png" => size + 0x100,
                ".quad" => size + 0x100,
                ".sarc" => size + 0x180,
                ".tscb" => size + 0x100,
                ".txtg" => size + 0x100,
                ".txt" => size + 0x100,
                ".vsts" => size + 0x100,
                ".wbr" => size + 0x100,
                ".zs" => size + 0x100,
                _ => (size + 1500) * 4
            }
        };
    }

    [Pure]
    private static ReadOnlySpan<char> GetResourceExtension(ReadOnlySpan<char> path)
    {
        return path.Length switch {
            > 15 when path[^15..] is ".casset.byml.zs" => ".casset.byml",
            > 6 when path[^6..] is ".ta.zs" => Path.GetExtension(path),
            > 3 when path[^3..] is ".zs" => Path.GetExtension(path[..^3]),
            _ => Path.GetExtension(path)
        };
    }

    [Pure]
    private static unsafe string GetResourceName(ReadOnlySpan<char> path)
    {
        var size = path.Length switch {
            > 6 when path[^6..] is ".ta.zs" => path.Length,
            > 3 when path[^3..] is ".zs" or ".mc" => path.Length - 3,
            _ => path.Length
        };
        
        var result = path[..size].ToString();
        Span<char> canonical;

        fixed (char* ptr = result) {
            canonical = new Span<char>(ptr, size);
        }

        for (var i = 0; i < size; i++) {
            ref var @char = ref canonical[i];
            @char = @char switch {
                '\\' => '/',
                _ => @char
            };
        }

        return result;
    }
}