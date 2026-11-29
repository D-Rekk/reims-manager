using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace ReimsManager.Services;

internal static class NativeOpenCoreImage
{
    private const int SectorSize = 512;
    private const uint ReservedSectors = 32;
    private const uint NumFats = 2;
    private const ulong PartStartLba = 2048;
    private const ulong GptEntriesLba = 2;
    private const uint GptEntryCount = 128;
    private const uint GptEntrySize = 128;
    private const uint GptHeaderSize = 92;
    private const uint EndOfChain = 0x0FFFFFFF;
    private const uint FatClusterMask = 0x0FFFFFFF;

    private static readonly Guid EspTypeGuid = new("C12A7328-F81F-11D2-BA4B-00A0C93EC93B");
    private static readonly uint[] Crc32Table = BuildCrc32Table();

    private sealed class DirItem
    {
        public required string Name { get; init; }
        public required string RelPath { get; init; }
        public required bool IsDir { get; init; }
        public long FileSize { get; init; }
        public string? FullPath { get; init; }
        public List<DirItem> Children { get; } = [];
        public byte[] ShortName11 { get; set; } = new byte[11];
        public bool NeedsLfn { get; set; }
        public uint StartCluster { get; set; }
        public uint ClusterCount { get; set; }
    }

    internal static void BuildAndVerifyGptFat32(
        string sourceRoot, string destinationImage, string volumeLabel = "OPENCORE", CancellationToken cancellation = default)
    {
        string fullRoot = Path.GetFullPath(sourceRoot);
        if (!Directory.Exists(fullRoot))
            throw new DirectoryNotFoundException($"EFI source directory not found: {fullRoot}");

        var root = ScanDirectoryTree(fullRoot, "", cancellation);
        long totalPayloadBytes = ComputePayloadLowerBound(root);

        // Pick a power-of-two image size >= 64 MiB whose cluster count stays >= 65536 (FAT32 spec).
        (long imageBytes, uint secPerClus) = ChooseGeometry(totalPayloadBytes);
        ulong totalSectors = (ulong)(imageBytes / SectorSize);
        ulong lastUsableLba = totalSectors - 34; // 32 sectors backup entries + 1 backup header (LBA 0-indexed)
        ulong partEndLba = lastUsableLba;
        ulong partSectors64 = partEndLba - PartStartLba + 1;
        if (partSectors64 > uint.MaxValue)
            throw new InvalidDataException("EFI partition exceeds FAT32 32-bit sector limit.");
        uint partSectors = (uint)partSectors64;
        uint clusterBytes = secPerClus * SectorSize;

        var (fatSectors, dataClusters) = ComputeFat32Layout(partSectors, secPerClus);
        if (dataClusters < 65536 || dataClusters >= 0x0FFFFFF5)
            throw new InvalidDataException($"Invalid FAT32 cluster count {dataClusters}.");

        AssignShortNames(root);
        uint nextCluster = 2; // Cluster 2 is FAT32 root directory.
        AllocateTreeClusters(root, clusterBytes, ref nextCluster, isRoot: true);
        uint usedDataClusters = nextCluster - 2;
        if (usedDataClusters > dataClusters)
            throw new InvalidDataException($"OpenCore contents ({usedDataClusters} clusters) exceed ESP capacity ({dataClusters} clusters).");

        // Build contiguous FAT table in memory.
        uint[] fat = new uint[2 + dataClusters];
        fat[0] = 0x0FFFFFF8;
        fat[1] = 0x0FFFFFFF;
        PopulateFatChains(root, fat);

        byte[] volLabel11 = FormatVolumeLabel11(volumeLabel);
        byte[] contentHash = ComputeTreeDigest(root, imageBytes);
        Guid diskGuid = DeterministicGuid(contentHash, 0);
        Guid partGuid = DeterministicGuid(contentHash, 16);
        uint volumeId = BinaryPrimitives.ReadUInt32LittleEndian(contentHash.AsSpan(0, 4));

        string? destDir = Path.GetDirectoryName(Path.GetFullPath(destinationImage));
        if (!string.IsNullOrEmpty(destDir)) Directory.CreateDirectory(destDir);

        string partial = destinationImage + ".partial";
        if (File.Exists(partial)) File.Delete(partial);

        try {
            using (var fs = new FileStream(partial, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 65536)) {
                fs.SetLength(imageBytes);

                WriteProtectiveMbr(fs, totalSectors);
                WriteGptHeadersAndTables(fs, totalSectors, PartStartLba, partEndLba, diskGuid, partGuid);

                long partOffset = (long)PartStartLba * SectorSize;
                WriteFat32BootAndFsInfo(
                    fs, partOffset, partSectors, secPerClus, fatSectors, volumeId, volLabel11,
                    freeCount: dataClusters - usedDataClusters,
                    nextFree: usedDataClusters < dataClusters ? nextCluster : 0xFFFFFFFF);

                byte[] fatBytes = new byte[(long)fatSectors * SectorSize];
                for (int i = 0; i < fat.Length; i++)
                    BinaryPrimitives.WriteUInt32LittleEndian(fatBytes.AsSpan(i * 4, 4), fat[i]);

                long fat1Offset = partOffset + (long)ReservedSectors * SectorSize;
                long fat2Offset = fat1Offset + (long)fatSectors * SectorSize;
                fs.Seek(fat1Offset, SeekOrigin.Begin);
                fs.Write(fatBytes);
                fs.Seek(fat2Offset, SeekOrigin.Begin);
                fs.Write(fatBytes);

                long dataOffset = partOffset + (long)(ReservedSectors + NumFats * fatSectors) * SectorSize;
                WriteTreeData(fs, root, dataOffset, clusterBytes, volLabel11, parentCluster: 0, cancellation);
                fs.Flush(flushToDisk: true);
            }

            VerifyGptFat32(partial, fullRoot, cancellation);
            File.Move(partial, destinationImage, overwrite: true);
        } finally {
            if (File.Exists(partial)) try { File.Delete(partial); } catch { }
        }
    }

    internal static void VerifyGptFat32(string imagePath, string expectedSourceRoot, CancellationToken cancellation = default)
    {
        string fullRoot = Path.GetFullPath(expectedSourceRoot);
        var expectedFiles = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        foreach (string f in Directory.EnumerateFiles(fullRoot, "*", SearchOption.AllDirectories)) {
            string rel = Path.GetRelativePath(fullRoot, f).Replace('\\', '/');
            expectedFiles[rel] = SHA256.HashData(File.ReadAllBytes(f));
        }

        using var fs = new FileStream(imagePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        long fileLen = fs.Length;
        if (fileLen < 64L * 1024 * 1024 || fileLen % SectorSize != 0)
            throw new InvalidDataException("OpenCore GPT image has unexpected size.");
        ulong totalSectors = (ulong)(fileLen / SectorSize);

        // 1. Protective MBR check
        byte[] mbr = new byte[SectorSize];
        fs.Seek(0, SeekOrigin.Begin);
        fs.ReadExactly(mbr);
        if (mbr[510] != 0x55 || mbr[511] != 0xAA)
            throw new InvalidDataException("Protective MBR signature missing.");
        if (mbr[446 + 4] != 0xEE)
            throw new InvalidDataException("Protective MBR partition type 0xEE missing.");

        // 2. Primary + Backup GPT headers & partition arrays
        byte[] priHdr = ReadBytes(fs, SectorSize, SectorSize);
        byte[] priTbl = ReadBytes(fs, (long)GptEntriesLba * SectorSize, (int)(GptEntryCount * GptEntrySize));
        byte[] bakTbl = ReadBytes(fs, (long)(totalSectors - 33) * SectorSize, (int)(GptEntryCount * GptEntrySize));
        byte[] bakHdr = ReadBytes(fs, (long)(totalSectors - 1) * SectorSize, SectorSize);

        ValidateGptHeader(priHdr, expectedMyLba: 1, expectedAltLba: totalSectors - 1, expectedPartLba: GptEntriesLba, priTbl);
        ValidateGptHeader(bakHdr, expectedMyLba: totalSectors - 1, expectedAltLba: 1, expectedPartLba: totalSectors - 33, bakTbl);
        if (!priTbl.AsSpan().SequenceEqual(bakTbl))
            throw new InvalidDataException("Backup GPT partition table differs from primary.");

        Guid typeGuid = new(priTbl.AsSpan(0, 16));
        if (typeGuid != EspTypeGuid)
            throw new InvalidDataException($"GPT entry 0 is not an EFI System Partition ({typeGuid}).");
        ulong startLba = BinaryPrimitives.ReadUInt64LittleEndian(priTbl.AsSpan(32, 8));
        ulong endLba = BinaryPrimitives.ReadUInt64LittleEndian(priTbl.AsSpan(40, 8));
        if (startLba != PartStartLba || endLba != totalSectors - 34)
            throw new InvalidDataException("GPT ESP bounds mismatch.");

        // 3. FAT32 BPB + FSInfo + FAT1 == FAT2 + Full directory/file SHA256 walk
        long partOffset = (long)startLba * SectorSize;
        byte[] bpb = ReadBytes(fs, partOffset, SectorSize);
        byte[] bakBpb = ReadBytes(fs, partOffset + 6L * SectorSize, SectorSize);
        if (bpb[510] != 0x55 || bpb[511] != 0xAA || !bpb.AsSpan().SequenceEqual(bakBpb))
            throw new InvalidDataException("FAT32 boot sector / backup mismatch.");
        if (Encoding.ASCII.GetString(bpb, 82, 8) != "FAT32   ")
            throw new InvalidDataException("Missing FAT32 filesystem identifier.");

        uint bytesPerSec = BinaryPrimitives.ReadUInt16LittleEndian(bpb.AsSpan(11, 2));
        uint secPerClus = bpb[13];
        uint reserved = BinaryPrimitives.ReadUInt16LittleEndian(bpb.AsSpan(14, 2));
        uint numFats = bpb[16];
        uint fatSectors = BinaryPrimitives.ReadUInt32LittleEndian(bpb.AsSpan(36, 4));
        uint rootCluster = BinaryPrimitives.ReadUInt32LittleEndian(bpb.AsSpan(44, 4));
        if (bytesPerSec != SectorSize || numFats != NumFats)
            throw new InvalidDataException("Unexpected FAT32 geometry.");

        byte[] fsInfo = ReadBytes(fs, partOffset + SectorSize, SectorSize);
        if (BinaryPrimitives.ReadUInt32LittleEndian(fsInfo.AsSpan(0, 4)) != 0x41615252 ||
            BinaryPrimitives.ReadUInt32LittleEndian(fsInfo.AsSpan(484, 4)) != 0x61417272 ||
            BinaryPrimitives.ReadUInt32LittleEndian(fsInfo.AsSpan(508, 4)) != 0xAA550000)
            throw new InvalidDataException("Invalid FAT32 FSInfo signatures.");

        byte[] fat1 = ReadBytes(fs, partOffset + (long)reserved * SectorSize, (int)(fatSectors * SectorSize));
        byte[] fat2 = ReadBytes(fs, partOffset + (long)(reserved + fatSectors) * SectorSize, (int)(fatSectors * SectorSize));
        if (!fat1.AsSpan().SequenceEqual(fat2))
            throw new InvalidDataException("FAT1 and FAT2 mismatch.");

        long dataOffset = partOffset + (long)(reserved + numFats * fatSectors) * SectorSize;
        int clusterBytes = (int)(secPerClus * SectorSize);
        var actualFiles = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        VerifyDirectory(fs, fat1, dataOffset, clusterBytes, rootCluster, "", actualFiles, cancellation);

        if (actualFiles.Count != expectedFiles.Count ||
            expectedFiles.Any(kv => !actualFiles.TryGetValue(kv.Key, out var h) || !h.AsSpan().SequenceEqual(kv.Value))) {
            throw new InvalidDataException("OpenCore FAT32 image verification failed: extracted contents differ from staging directory.");
        }
    }

    private static DirItem ScanDirectoryTree(string dirPath, string relPrefix, CancellationToken cancellation)
    {
        var dirItem = new DirItem {
            Name = relPrefix.Length == 0 ? "" : Path.GetFileName(dirPath),
            RelPath = relPrefix,
            IsDir = true
        };
        var entries = new DirectoryInfo(dirPath).EnumerateFileSystemInfos()
            .OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        foreach (var entry in entries) {
            cancellation.ThrowIfCancellationRequested();
            if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException($"Reparse points are not allowed in OpenCore EFI tree: {entry.FullName}");
            string rel = relPrefix.Length == 0 ? entry.Name : $"{relPrefix}/{entry.Name}";
            if (entry is DirectoryInfo sub) {
                dirItem.Children.Add(ScanDirectoryTree(sub.FullName, rel, cancellation));
            } else if (entry is FileInfo fi) {
                if (fi.Length > 512L * 1024 * 1024)
                    throw new InvalidDataException($"OpenCore file exceeds size bound: {fi.FullName}");
                dirItem.Children.Add(new DirItem {
                    Name = fi.Name,
                    RelPath = rel,
                    IsDir = false,
                    FileSize = fi.Length,
                    FullPath = fi.FullName
                });
            }
        }
        return dirItem;
    }

    private static long ComputePayloadLowerBound(DirItem node)
    {
        long total = (node.Children.Count + 4L) * 128L;
        foreach (var child in node.Children) {
            total += child.IsDir ? ComputePayloadLowerBound(child) : Math.Max(4096L, child.FileSize + 4096L);
        }
        return total;
    }

    private static (long ImageBytes, uint SecPerClus) ChooseGeometry(long requiredBytes)
    {
        (long MiB, uint SecPerClus)[] tiers = [(64, 1), (128, 2), (256, 4), (512, 8), (1024, 16)];
        foreach (var (mib, spc) in tiers) {
            long bytes = mib * 1024L * 1024L;
            if (requiredBytes + 8L * 1024 * 1024 <= bytes)
                return (bytes, spc);
        }
        throw new InvalidDataException("OpenCore EFI staging directory is too large.");
    }

    private static (uint FatSectors, uint DataClusters) ComputeFat32Layout(uint partSectors, uint secPerClus)
    {
        uint fatSectors = 1;
        uint dataClusters = 0;
        for (int i = 0; i < 8; i++) {
            uint dataSectors = partSectors - ReservedSectors - NumFats * fatSectors;
            dataClusters = dataSectors / secPerClus;
            uint nextFatSectors = (uint)(((ulong)dataClusters + 2) * 4 + SectorSize - 1) / SectorSize;
            if (nextFatSectors == fatSectors) break;
            fatSectors = nextFatSectors;
        }
        return (fatSectors, dataClusters);
    }

    private static void AssignShortNames(DirItem dir)
    {
        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (var child in dir.Children) {
            var (s11, lfn) = BuildShortName(child.Name, used);
            child.ShortName11 = s11;
            child.NeedsLfn = lfn;
            if (child.IsDir) AssignShortNames(child);
        }
    }

    private static (byte[] Short11, bool NeedsLfn) BuildShortName(string name, HashSet<string> used)
    {
        bool exactUpper83 = TryFormatExactUpper83(name, out byte[] exact);
        if (exactUpper83) {
            string key = Encoding.ASCII.GetString(exact);
            if (used.Add(key)) return (exact, false);
        }

        string stemRaw, extRaw;
        int dot = name.LastIndexOf('.');
        if (dot > 0 && dot < name.Length - 1) {
            stemRaw = name[..dot];
            extRaw = name[(dot + 1)..];
        } else {
            stemRaw = name.TrimStart('.');
            extRaw = "";
        }

        string stem = Sanitize83Part(stemRaw);
        string ext = Sanitize83Part(extRaw);
        if (ext.Length > 3) ext = ext[..3];
        if (stem.Length == 0) stem = "FILE";

        bool needsLfn = !exactUpper83 || !string.Equals(name, name.ToUpperInvariant(), StringComparison.Ordinal);

        if (stem.Length <= 8 && !name.Contains(' ')) {
            byte[] candidate = Format83Bytes(stem, ext);
            string key = Encoding.ASCII.GetString(candidate);
            if (used.Add(key)) return (candidate, needsLfn || !string.Equals(stemRaw.ToUpperInvariant(), stem, StringComparison.Ordinal));
        }

        for (int n = 1; n < 100000; n++) {
            string suffix = $"~{n}";
            int maxBase = 8 - suffix.Length;
            string prefix = stem.Length > maxBase ? stem[..maxBase] : stem;
            byte[] candidate = Format83Bytes(prefix + suffix, ext);
            string key = Encoding.ASCII.GetString(candidate);
            if (used.Add(key)) return (candidate, true);
        }
        throw new InvalidDataException($"Too many 8.3 short name collisions for {name}.");
    }

    private static bool TryFormatExactUpper83(string name, out byte[] result)
    {
        result = new byte[11];
        Array.Fill(result, (byte)' ');
        if (string.IsNullOrEmpty(name) || name is "." or "..") return false;
        int firstDot = name.IndexOf('.');
        int lastDot = name.LastIndexOf('.');
        if (firstDot != lastDot) return false;
        string stem = firstDot >= 0 ? name[..firstDot] : name;
        string ext = firstDot >= 0 ? name[(firstDot + 1)..] : "";
        if (stem.Length == 0 || stem.Length > 8 || ext.Length > 3) return false;
        if (firstDot >= 0 && ext.Length == 0) return false;
        foreach (char c in stem) if (!IsExactUpper83Char(c)) return false;
        foreach (char c in ext) if (!IsExactUpper83Char(c)) return false;
        Encoding.ASCII.GetBytes(stem, result.AsSpan(0, stem.Length));
        Encoding.ASCII.GetBytes(ext, result.AsSpan(8, ext.Length));
        return true;
    }

    private static bool IsExactUpper83Char(char c) =>
        c is (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '!' or '#' or '$' or '%' or '&' or '\'' or '(' or ')' or '-' or '@' or '^' or '_' or '`' or '{' or '}' or '~';

    private static string Sanitize83Part(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (char ch in s) {
            char u = char.ToUpperInvariant(ch);
            if (IsExactUpper83Char(u)) sb.Append(u);
            else if (ch is ' ' or '.') continue;
            else sb.Append('_');
        }
        return sb.ToString();
    }

    private static byte[] Format83Bytes(string stem, string ext)
    {
        byte[] b = new byte[11];
        Array.Fill(b, (byte)' ');
        int sl = Math.Min(8, stem.Length);
        int el = Math.Min(3, ext.Length);
        Encoding.ASCII.GetBytes(stem.AsSpan(0, sl), b.AsSpan(0, sl));
        Encoding.ASCII.GetBytes(ext.AsSpan(0, el), b.AsSpan(8, el));
        return b;
    }

    private static void AllocateTreeClusters(DirItem dir, uint clusterBytes, ref uint nextCluster, bool isRoot)
    {
        int entryCount = isRoot ? 1 : 2; // Root has volume label; subdirs have '.' and '..'.
        foreach (var child in dir.Children) {
            int lfnCount = child.NeedsLfn ? (child.Name.Length + 12) / 13 : 0;
            entryCount += lfnCount + 1;
        }
        uint dirBytes = (uint)entryCount * 32;
        dir.StartCluster = nextCluster;
        dir.ClusterCount = Math.Max(1U, (dirBytes + clusterBytes - 1) / clusterBytes);
        nextCluster += dir.ClusterCount;

        foreach (var child in dir.Children) {
            if (child.IsDir) {
                AllocateTreeClusters(child, clusterBytes, ref nextCluster, isRoot: false);
            } else if (child.FileSize > 0) {
                child.StartCluster = nextCluster;
                child.ClusterCount = (uint)((child.FileSize + clusterBytes - 1) / clusterBytes);
                nextCluster += child.ClusterCount;
            }
        }
    }

    private static void PopulateFatChains(DirItem node, uint[] fat)
    {
        if (node.ClusterCount > 0) {
            for (uint i = 0; i < node.ClusterCount; i++) {
                uint c = node.StartCluster + i;
                fat[c] = (i + 1 < node.ClusterCount) ? (c + 1) : EndOfChain;
            }
        }
        foreach (var child in node.Children)
            PopulateFatChains(child, fat);
    }

    private static void WriteTreeData(
        FileStream fs, DirItem dir, long dataOffset, uint clusterBytes,
        byte[] volLabel11, uint parentCluster, CancellationToken cancellation)
    {
        byte[] dirBuf = new byte[(long)dir.ClusterCount * clusterBytes];
        int pos = 0;

        if (parentCluster == 0 && dir.StartCluster == 2) {
            // Root volume label entry
            volLabel11.CopyTo(dirBuf.AsSpan(pos, 11));
            dirBuf[pos + 11] = 0x08; // Volume ID
            pos += 32;
        } else {
            WriteDotEntry(dirBuf.AsSpan(pos, 32), ".          "u8, dir.StartCluster);
            pos += 32;
            WriteDotEntry(dirBuf.AsSpan(pos, 32), "..         "u8, parentCluster == 2 ? 0U : parentCluster);
            pos += 32;
        }

        foreach (var child in dir.Children) {
            if (child.NeedsLfn) {
                byte checksum = LfnChecksum(child.ShortName11);
                int count = (child.Name.Length + 12) / 13;
                for (int seq = count; seq >= 1; seq--) {
                    WriteLfnEntry(dirBuf.AsSpan(pos, 32), child.Name, seq, seq == count, checksum);
                    pos += 32;
                }
            }
            WriteShortEntry(dirBuf.AsSpan(pos, 32), child);
            pos += 32;
        }

        long dirOffset = dataOffset + (long)(dir.StartCluster - 2) * clusterBytes;
        fs.Seek(dirOffset, SeekOrigin.Begin);
        fs.Write(dirBuf);

        byte[] copyBuf = new byte[65536];
        foreach (var child in dir.Children) {
            cancellation.ThrowIfCancellationRequested();
            if (child.IsDir) {
                WriteTreeData(fs, child, dataOffset, clusterBytes, volLabel11, dir.StartCluster, cancellation);
            } else if (child.FileSize > 0) {
                long dstOffset = dataOffset + (long)(child.StartCluster - 2) * clusterBytes;
                fs.Seek(dstOffset, SeekOrigin.Begin);
                using var src = new FileStream(child.FullPath!, FileMode.Open, FileAccess.Read, FileShare.Read);
                int read;
                while ((read = src.Read(copyBuf, 0, copyBuf.Length)) > 0)
                    fs.Write(copyBuf, 0, read);
            }
        }
    }

    private static void WriteDotEntry(Span<byte> entry, ReadOnlySpan<byte> name11, uint cluster)
    {
        name11.CopyTo(entry[..11]);
        entry[11] = 0x10;
        WriteDosTimestamps(entry);
        BinaryPrimitives.WriteUInt16LittleEndian(entry[20..22], (ushort)(cluster >> 16));
        BinaryPrimitives.WriteUInt16LittleEndian(entry[26..28], (ushort)(cluster & 0xFFFF));
    }

    private static void WriteShortEntry(Span<byte> entry, DirItem item)
    {
        item.ShortName11.CopyTo(entry[..11]);
        entry[11] = item.IsDir ? (byte)0x10 : (byte)0x20;
        WriteDosTimestamps(entry);
        BinaryPrimitives.WriteUInt16LittleEndian(entry[20..22], (ushort)(item.StartCluster >> 16));
        BinaryPrimitives.WriteUInt16LittleEndian(entry[26..28], (ushort)(item.StartCluster & 0xFFFF));
        BinaryPrimitives.WriteUInt32LittleEndian(entry[28..32], item.IsDir ? 0U : (uint)item.FileSize);
    }

    private static void WriteDosTimestamps(Span<byte> entry)
    {
        // Deterministic timestamp 2026-01-01 00:00:00
        const ushort date = ((2026 - 1980) << 9) | (1 << 5) | 1;
        BinaryPrimitives.WriteUInt16LittleEndian(entry[14..16], 0);
        BinaryPrimitives.WriteUInt16LittleEndian(entry[16..18], date);
        BinaryPrimitives.WriteUInt16LittleEndian(entry[18..20], date);
        BinaryPrimitives.WriteUInt16LittleEndian(entry[22..24], 0);
        BinaryPrimitives.WriteUInt16LittleEndian(entry[24..26], date);
    }

    private static void WriteLfnEntry(Span<byte> entry, string name, int seq1Based, bool isLast, byte checksum)
    {
        entry.Clear();
        entry[0] = (byte)(seq1Based | (isLast ? 0x40 : 0));
        entry[11] = 0x0F;
        entry[12] = 0x00;
        entry[13] = checksum;
        BinaryPrimitives.WriteUInt16LittleEndian(entry[26..28], 0);

        int[] offsets = [1, 3, 5, 7, 9, 14, 16, 18, 20, 22, 24, 28, 30];
        int start = (seq1Based - 1) * 13;
        for (int i = 0; i < 13; i++) {
            int idx = start + i;
            ushort code = idx < name.Length ? name[idx] : (idx == name.Length ? (ushort)0x0000 : (ushort)0xFFFF);
            BinaryPrimitives.WriteUInt16LittleEndian(entry[offsets[i]..(offsets[i] + 2)], code);
        }
    }

    private static byte LfnChecksum(ReadOnlySpan<byte> short11)
    {
        byte sum = 0;
        for (int i = 0; i < 11; i++)
            sum = (byte)(((sum & 1) << 7) + (sum >> 1) + short11[i]);
        return sum;
    }

    private static void WriteProtectiveMbr(FileStream fs, ulong totalSectors)
    {
        byte[] mbr = new byte[SectorSize];
        int p = 446;
        mbr[p + 1] = 0x00;
        mbr[p + 2] = 0x02;
        mbr[p + 3] = 0x00;
        mbr[p + 4] = 0xEE;
        mbr[p + 5] = 0xFF;
        mbr[p + 6] = 0xFF;
        mbr[p + 7] = 0xFF;
        BinaryPrimitives.WriteUInt32LittleEndian(mbr.AsSpan(p + 8, 4), 1);
        uint sizeLba = (uint)Math.Min(totalSectors - 1, uint.MaxValue);
        BinaryPrimitives.WriteUInt32LittleEndian(mbr.AsSpan(p + 12, 4), sizeLba);
        mbr[510] = 0x55;
        mbr[511] = 0xAA;
        fs.Seek(0, SeekOrigin.Begin);
        fs.Write(mbr);
    }

    private static void WriteGptHeadersAndTables(
        FileStream fs, ulong totalSectors, ulong partStartLba, ulong partEndLba, Guid diskGuid, Guid partGuid)
    {
        byte[] table = new byte[GptEntryCount * GptEntrySize];
        EspTypeGuid.TryWriteBytes(table.AsSpan(0, 16));
        partGuid.TryWriteBytes(table.AsSpan(16, 16));
        BinaryPrimitives.WriteUInt64LittleEndian(table.AsSpan(32, 8), partStartLba);
        BinaryPrimitives.WriteUInt64LittleEndian(table.AsSpan(40, 8), partEndLba);
        BinaryPrimitives.WriteUInt64LittleEndian(table.AsSpan(48, 8), 0);
        Encoding.Unicode.GetBytes("EFI System Partition", table.AsSpan(56, 40));

        uint tableCrc = ComputeCrc32(table);

        byte[] priHeader = BuildGptHeader(
            myLba: 1, altLba: totalSectors - 1, firstUsable: 34, lastUsable: totalSectors - 34,
            diskGuid, partEntryLba: GptEntriesLba, tableCrc);
        byte[] bakHeader = BuildGptHeader(
            myLba: totalSectors - 1, altLba: 1, firstUsable: 34, lastUsable: totalSectors - 34,
            diskGuid, partEntryLba: totalSectors - 33, tableCrc);

        fs.Seek(SectorSize, SeekOrigin.Begin);
        fs.Write(priHeader);
        fs.Seek((long)GptEntriesLba * SectorSize, SeekOrigin.Begin);
        fs.Write(table);
        fs.Seek((long)(totalSectors - 33) * SectorSize, SeekOrigin.Begin);
        fs.Write(table);
        fs.Seek((long)(totalSectors - 1) * SectorSize, SeekOrigin.Begin);
        fs.Write(bakHeader);
    }

    private static byte[] BuildGptHeader(
        ulong myLba, ulong altLba, ulong firstUsable, ulong lastUsable,
        Guid diskGuid, ulong partEntryLba, uint tableCrc)
    {
        byte[] h = new byte[SectorSize];
        "EFI PART"u8.CopyTo(h.AsSpan(0, 8));
        BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(8, 4), 0x00010000);
        BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(12, 4), GptHeaderSize);
        BinaryPrimitives.WriteUInt64LittleEndian(h.AsSpan(24, 8), myLba);
        BinaryPrimitives.WriteUInt64LittleEndian(h.AsSpan(32, 8), altLba);
        BinaryPrimitives.WriteUInt64LittleEndian(h.AsSpan(40, 8), firstUsable);
        BinaryPrimitives.WriteUInt64LittleEndian(h.AsSpan(48, 8), lastUsable);
        diskGuid.TryWriteBytes(h.AsSpan(56, 16));
        BinaryPrimitives.WriteUInt64LittleEndian(h.AsSpan(72, 8), partEntryLba);
        BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(80, 4), GptEntryCount);
        BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(84, 4), GptEntrySize);
        BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(88, 4), tableCrc);
        uint hdrCrc = ComputeCrc32(h.AsSpan(0, (int)GptHeaderSize));
        BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(16, 4), hdrCrc);
        return h;
    }

    private static void WriteFat32BootAndFsInfo(
        FileStream fs, long partOffset, uint partSectors, uint secPerClus, uint fatSectors,
        uint volumeId, byte[] volLabel11, uint freeCount, uint nextFree)
    {
        byte[] boot = new byte[SectorSize];
        boot[0] = 0xEB; boot[1] = 0x58; boot[2] = 0x90;
        "MSDOS5.0"u8.CopyTo(boot.AsSpan(3, 8));
        BinaryPrimitives.WriteUInt16LittleEndian(boot.AsSpan(11, 2), SectorSize);
        boot[13] = (byte)secPerClus;
        BinaryPrimitives.WriteUInt16LittleEndian(boot.AsSpan(14, 2), (ushort)ReservedSectors);
        boot[16] = (byte)NumFats;
        boot[21] = 0xF8;
        BinaryPrimitives.WriteUInt16LittleEndian(boot.AsSpan(24, 2), 63);
        BinaryPrimitives.WriteUInt16LittleEndian(boot.AsSpan(26, 2), 255);
        BinaryPrimitives.WriteUInt32LittleEndian(boot.AsSpan(28, 4), (uint)PartStartLba);
        BinaryPrimitives.WriteUInt32LittleEndian(boot.AsSpan(32, 4), partSectors);
        BinaryPrimitives.WriteUInt32LittleEndian(boot.AsSpan(36, 4), fatSectors);
        BinaryPrimitives.WriteUInt32LittleEndian(boot.AsSpan(44, 4), 2); // RootCluster
        BinaryPrimitives.WriteUInt16LittleEndian(boot.AsSpan(48, 2), 1); // FSInfo
        BinaryPrimitives.WriteUInt16LittleEndian(boot.AsSpan(50, 2), 6); // BackupBoot
        boot[64] = 0x80;
        boot[66] = 0x29;
        BinaryPrimitives.WriteUInt32LittleEndian(boot.AsSpan(67, 4), volumeId);
        volLabel11.CopyTo(boot.AsSpan(71, 11));
        "FAT32   "u8.CopyTo(boot.AsSpan(82, 8));
        boot[510] = 0x55; boot[511] = 0xAA;

        byte[] fsInfo = new byte[SectorSize];
        BinaryPrimitives.WriteUInt32LittleEndian(fsInfo.AsSpan(0, 4), 0x41615252);
        BinaryPrimitives.WriteUInt32LittleEndian(fsInfo.AsSpan(484, 4), 0x61417272);
        BinaryPrimitives.WriteUInt32LittleEndian(fsInfo.AsSpan(488, 4), freeCount);
        BinaryPrimitives.WriteUInt32LittleEndian(fsInfo.AsSpan(492, 4), nextFree);
        BinaryPrimitives.WriteUInt32LittleEndian(fsInfo.AsSpan(508, 4), 0xAA550000);

        fs.Seek(partOffset, SeekOrigin.Begin);
        fs.Write(boot);
        fs.Seek(partOffset + SectorSize, SeekOrigin.Begin);
        fs.Write(fsInfo);
        fs.Seek(partOffset + 6L * SectorSize, SeekOrigin.Begin);
        fs.Write(boot);
        fs.Seek(partOffset + 7L * SectorSize, SeekOrigin.Begin);
        fs.Write(fsInfo);
    }

    private static void ValidateGptHeader(
        byte[] header, ulong expectedMyLba, ulong expectedAltLba, ulong expectedPartLba, byte[] table)
    {
        if (!header.AsSpan(0, 8).SequenceEqual("EFI PART"u8))
            throw new InvalidDataException("Invalid GPT signature.");
        uint size = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(12, 4));
        if (size != GptHeaderSize) throw new InvalidDataException("Unexpected GPT header size.");
        uint recordedCrc = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(16, 4));
        byte[] copy = (byte[])header.Clone();
        Array.Clear(copy, 16, 4);
        if (ComputeCrc32(copy.AsSpan(0, (int)GptHeaderSize)) != recordedCrc)
            throw new InvalidDataException("GPT header CRC32 mismatch.");
        if (BinaryPrimitives.ReadUInt64LittleEndian(header.AsSpan(24, 8)) != expectedMyLba ||
            BinaryPrimitives.ReadUInt64LittleEndian(header.AsSpan(32, 8)) != expectedAltLba ||
            BinaryPrimitives.ReadUInt64LittleEndian(header.AsSpan(72, 8)) != expectedPartLba)
            throw new InvalidDataException("GPT header LBA pointers mismatch.");
        uint tableCrc = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(88, 4));
        if (tableCrc != ComputeCrc32(table))
            throw new InvalidDataException("GPT partition entry array CRC32 mismatch.");
    }

    private static void VerifyDirectory(
        FileStream fs, byte[] fat, long dataOffset, int clusterBytes,
        uint startCluster, string relPrefix, Dictionary<string, byte[]> files, CancellationToken cancellation)
    {
        byte[] dirBytes = ReadClusterChain(fs, fat, dataOffset, clusterBytes, startCluster, expectedSize: -1);
        var lfnParts = new SortedDictionary<int, string>();
        for (int off = 0; off + 32 <= dirBytes.Length; off += 32) {
            cancellation.ThrowIfCancellationRequested();
            ReadOnlySpan<byte> e = dirBytes.AsSpan(off, 32);
            byte first = e[0];
            if (first == 0x00) break;
            if (first == 0xE5) { lfnParts.Clear(); continue; }
            byte attr = e[11];
            if (attr == 0x0F) {
                int seq = first & 0x1F;
                lfnParts[seq] = ReadLfnChars(e);
                continue;
            }
            if ((attr & 0x08) != 0) { lfnParts.Clear(); continue; }

            string shortName = ReadShortName(e);
            string name = lfnParts.Count > 0 ? string.Concat(lfnParts.Values) : shortName;
            lfnParts.Clear();
            if (name is "." or "..") continue;

            uint clus = ((uint)BinaryPrimitives.ReadUInt16LittleEndian(e[20..22]) << 16) |
                        BinaryPrimitives.ReadUInt16LittleEndian(e[26..28]);
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(e[28..32]);
            string rel = relPrefix.Length == 0 ? name : $"{relPrefix}/{name}";

            if ((attr & 0x10) != 0) {
                VerifyDirectory(fs, fat, dataOffset, clusterBytes, clus, rel, files, cancellation);
            } else {
                byte[] data = clus == 0 && size == 0
                    ? []
                    : ReadClusterChain(fs, fat, dataOffset, clusterBytes, clus, (int)size);
                files[rel] = SHA256.HashData(data);
            }
        }
    }

    private static byte[] ReadClusterChain(
        FileStream fs, byte[] fat, long dataOffset, int clusterBytes, uint startCluster, int expectedSize)
    {
        if (startCluster < 2) return [];
        using var ms = expectedSize >= 0 ? new MemoryStream(expectedSize) : new MemoryStream();
        byte[] buf = new byte[clusterBytes];
        uint c = startCluster;
        int maxHops = fat.Length / 4;
        int hops = 0;
        while (c >= 2 && c < 0x0FFFFFF7) {
            if (++hops > maxHops) throw new InvalidDataException("Cycle detected in FAT32 chain.");
            fs.Seek(dataOffset + (long)(c - 2) * clusterBytes, SeekOrigin.Begin);
            fs.ReadExactly(buf);
            if (expectedSize >= 0) {
                int take = (int)Math.Min(buf.Length, expectedSize - ms.Length);
                if (take > 0) ms.Write(buf, 0, take);
            } else {
                ms.Write(buf);
            }
            uint next = BinaryPrimitives.ReadUInt32LittleEndian(fat.AsSpan((int)c * 4, 4)) & FatClusterMask;
            if (next >= 0x0FFFFFF8) break;
            c = next;
        }
        if (expectedSize >= 0 && ms.Length != expectedSize)
            throw new InvalidDataException("Truncated FAT32 file cluster chain.");
        return ms.ToArray();
    }

    private static string ReadLfnChars(ReadOnlySpan<byte> e)
    {
        int[] offsets = [1, 3, 5, 7, 9, 14, 16, 18, 20, 22, 24, 28, 30];
        var sb = new StringBuilder(13);
        foreach (int o in offsets) {
            ushort code = BinaryPrimitives.ReadUInt16LittleEndian(e.Slice(o, 2));
            if (code is 0x0000 or 0xFFFF) break;
            sb.Append((char)code);
        }
        return sb.ToString();
    }

    private static string ReadShortName(ReadOnlySpan<byte> e)
    {
        string stem = Encoding.ASCII.GetString(e[..8]).TrimEnd(' ');
        string ext = Encoding.ASCII.GetString(e.Slice(8, 3)).TrimEnd(' ');
        return ext.Length > 0 ? $"{stem}.{ext}" : stem;
    }

    private static byte[] FormatVolumeLabel11(string label)
    {
        byte[] b = new byte[11];
        Array.Fill(b, (byte)' ');
        string up = label.Trim().ToUpperInvariant();
        int len = Math.Min(11, up.Length);
        for (int i = 0; i < len; i++)
            b[i] = up[i] is >= ' ' and <= '~' ? (byte)up[i] : (byte)'_';
        return b;
    }

    private static byte[] ComputeTreeDigest(DirItem root, long imageBytes)
    {
        using var inc = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] sz = new byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(sz, imageBytes);
        inc.AppendData(sz);
        void Walk(DirItem node)
        {
            inc.AppendData(Encoding.UTF8.GetBytes(node.RelPath));
            if (!node.IsDir) {
                BinaryPrimitives.WriteInt64LittleEndian(sz, node.FileSize);
                inc.AppendData(sz);
            }
            foreach (var c in node.Children) Walk(c);
        }
        Walk(root);
        return inc.GetHashAndReset();
    }

    private static Guid DeterministicGuid(byte[] hash32, int offset)
    {
        byte[] g = hash32.AsSpan(offset, 16).ToArray();
        g[7] = (byte)((g[7] & 0x0F) | 0x40); // Version 4
        g[8] = (byte)((g[8] & 0x3F) | 0x80); // RFC 4122 variant
        return new Guid(g);
    }

    private static byte[] ReadBytes(FileStream fs, long offset, int count)
    {
        byte[] buf = new byte[count];
        fs.Seek(offset, SeekOrigin.Begin);
        fs.ReadExactly(buf);
        return buf;
    }

    private static uint[] BuildCrc32Table()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++) {
            uint c = i;
            for (int k = 0; k < 8; k++)
                c = (c & 1) != 0 ? (0xEDB88320U ^ (c >> 1)) : (c >> 1);
            table[i] = c;
        }
        return table;
    }

    private static uint ComputeCrc32(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFFU;
        foreach (byte b in data)
            crc = Crc32Table[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return ~crc;
    }
}
