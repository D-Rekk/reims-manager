using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;

namespace ReimsManager.Services;

internal static partial class HostTopologyService
{
    private const int RelationProcessorCore = 0;
    private const int ProcessPowerThrottlingClass = 4;
    private const uint ProcessPowerThrottlingCurrentVersion = 1;
    private const uint ProcessPowerThrottlingExecutionSpeed = 0x1;
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint ProcessSetInformation = 0x0200;

    internal sealed record CoreTopology(
        int PhysicalIndex,
        byte EfficiencyClass,
        string Tier,
        int[] LogicalIndices,
        ulong Group0Mask,
        bool HasSmt);

    internal sealed record HostCpuTopology(
        int PhysicalCount,
        int TotalLogical,
        int PLogicalCount,
        int ELogicalCount,
        int LpELogicalCount,
        bool IsHybrid,
        CoreTopology[] Cores,
        ulong SystemMask,
        ulong AllPMask,
        ulong AllPEMask);

    internal sealed record HostMemorySnapshot(
        int TotalPhysMiB,
        int AvailPhysMiB,
        int TotalCommitMiB,
        int AvailCommitMiB,
        int RecommendedMiB);

    internal sealed record PolicyApplyResult(
        bool Applied,
        ulong AppliedMask,
        bool EcoQosDisabled,
        string Message);

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint Length, MemoryLoad;
        public ulong TotalPhys, AvailPhys, TotalPageFile, AvailPageFile, TotalVirtual, AvailVirtual, AvailExtendedVirtual;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessPowerThrottlingState
    {
        public uint Version;
        public uint ControlMask;
        public uint StateMask;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileTime
    {
        public uint Low, High;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx buffer);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern unsafe bool GetLogicalProcessorInformationEx(
        int relationshipType,
        byte* buffer,
        ref uint returnedLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint OpenProcess(uint desiredAccess, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, int processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(nint handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessAffinityMask(nint processHandle, nuint affinityMask);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessAffinityMask(nint processHandle, out nuint processMask, out nuint systemMask);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessInformation(
        nint processHandle,
        int processInformationClass,
        ref ProcessPowerThrottlingState processInformation,
        uint processInformationSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessTimes(
        nint processHandle,
        out FileTime creation,
        out FileTime exit,
        out FileTime kernel,
        out FileTime user);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint GetCurrentProcess();

    internal static HostCpuTopology GetTopology()
    {
        var rawCores = QueryRawGroup0Cores();
        ulong sysMask = 0;
        if (GetProcessAffinityMask(GetCurrentProcess(), out _, out nuint hostSysMask)) {
            sysMask = hostSysMask;
        }
        return BuildTopology(rawCores, sysMask);
    }

    internal static unsafe List<(byte EfficiencyClass, ulong Group0Mask, bool HasSmt)> QueryRawGroup0Cores()
    {
        uint len = 0;
        GetLogicalProcessorInformationEx(RelationProcessorCore, null, ref len);
        int err = Marshal.GetLastWin32Error();
        if (len == 0 || err != 122 /* ERROR_INSUFFICIENT_BUFFER */) {
            return FallbackUniformCores();
        }

        byte[] buf = new byte[len];
        fixed (byte* ptr = buf) {
            if (!GetLogicalProcessorInformationEx(RelationProcessorCore, ptr, ref len)) {
                return FallbackUniformCores();
            }
        }

        var result = new List<(byte EfficiencyClass, ulong Group0Mask, bool HasSmt)>();
        int offset = 0;
        while (offset + 8 <= len) {
            int rel = BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(offset, 4));
            int size = BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(offset + 4, 4));
            if (size < 8 || offset + size > len) break;
            if (rel == RelationProcessorCore && offset + 32 <= len) {
                // SYSTEM_LOGICAL_PROCESSOR_INFORMATION_EX: [0..4] Relationship, [4..8] Size,
                // [8] Flags, [9] EfficiencyClass, [10..30] Reserved, [30..32] GroupCount, [32..] GroupMask[16 each]
                byte flags = buf[offset + 8];
                byte eff = buf[offset + 9];
                ushort groupCount = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(offset + 30, 2));
                ulong mask0 = 0;
                int gmOffset = offset + 32;
                for (ushort g = 0; g < groupCount && gmOffset + 16 <= offset + size; g++, gmOffset += 16) {
                    ulong gMask = BinaryPrimitives.ReadUInt64LittleEndian(buf.AsSpan(gmOffset, 8));
                    ushort groupNum = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(gmOffset + 8, 2));
                    if (groupNum == 0) mask0 |= gMask;
                }
                if (mask0 != 0) result.Add((eff, mask0, (flags & 1) != 0));
            }
            offset += size;
        }
        return result.Count > 0 ? result : FallbackUniformCores();
    }

    private static List<(byte EfficiencyClass, ulong Group0Mask, bool HasSmt)> FallbackUniformCores()
    {
        int count = Math.Clamp(Environment.ProcessorCount, 1, 64);
        var list = new List<(byte, ulong, bool)>(count);
        for (int i = 0; i < count; i++) list.Add((0, 1UL << i, false));
        return list;
    }

    internal static HostCpuTopology BuildTopology(
        IReadOnlyList<(byte EfficiencyClass, ulong Group0Mask, bool HasSmt)> rawCores,
        ulong systemMask = 0)
    {
        byte[] distinctClasses = rawCores
            .Select(c => c.EfficiencyClass)
            .Distinct()
            .OrderByDescending(c => c)
            .ToArray();
        bool isHybrid = distinctClasses.Length >= 2;

        string TierOf(byte eff)
        {
            if (distinctClasses.Length <= 1) return "P";
            if (eff == distinctClasses[0]) return "P";
            if (distinctClasses.Length >= 3 && eff == distinctClasses[^1]) return "LP-E";
            return "E";
        }

        var cores = new List<CoreTopology>(rawCores.Count);
        int phys = 0;
        int pCount = 0, eCount = 0, lpCount = 0;
        ulong pMask = 0, peMask = 0, unionMask = 0;

        foreach (var raw in rawCores) {
            if (raw.Group0Mask == 0) continue;
            string tier = TierOf(raw.EfficiencyClass);
            var indices = new List<int>(4);
            ulong rem = raw.Group0Mask;
            while (rem != 0) {
                int bit = BitOperations.TrailingZeroCount(rem);
                indices.Add(bit);
                rem &= rem - 1;
            }
            cores.Add(new CoreTopology(phys++, raw.EfficiencyClass, tier, [.. indices], raw.Group0Mask, raw.HasSmt));
            unionMask |= raw.Group0Mask;
            if (tier == "P") { pCount += indices.Count; pMask |= raw.Group0Mask; peMask |= raw.Group0Mask; }
            else if (tier == "E") { eCount += indices.Count; peMask |= raw.Group0Mask; }
            else { lpCount += indices.Count; }
        }

        ulong effectiveSysMask = systemMask != 0 ? systemMask : unionMask;
        int totalLogical = BitOperations.PopCount(unionMask);
        if (totalLogical == 0) totalLogical = Math.Clamp(Environment.ProcessorCount, 1, 64);

        return new HostCpuTopology(
            cores.Count,
            totalLogical,
            pCount,
            eCount,
            lpCount,
            isHybrid,
            [.. cores],
            effectiveSysMask,
            pMask,
            peMask);
    }

    internal static string NormalizeMode(string? raw) => raw?.Trim().ToLowerInvariant() switch {
        "off" => "off",
        "auto" => "auto",
        "p_only" or "p-only" => "p_only",
        "p_and_e" or "p-and-e" => "p_and_e",
        "manual" => "manual",
        _ => "auto"
    };

    internal static ulong ComputeAffinityMask(HostCpuTopology topo, int vCpus, string mode, string? manualMaskHex = null)
    {
        mode = NormalizeMode(mode);
        if (mode == "off") return 0;

        if (mode == "manual") {
            if (!TryParseMaskHex(manualMaskHex, out ulong parsed))
                throw new InvalidDataException("手動 CPU ピン留めマスクは 16 進数（例: 0xff）で指定してください。");
            ulong clamped = parsed & topo.SystemMask;
            if (clamped == 0)
                throw new InvalidDataException("手動 CPU ピン留めマスクに有効な論理 CPU が含まれていません。");
            return clamped;
        }

        if (mode == "p_only") {
            return (topo.AllPMask & topo.SystemMask) != 0 ? topo.AllPMask & topo.SystemMask : topo.SystemMask;
        }

        if (mode == "p_and_e") {
            return (topo.AllPEMask & topo.SystemMask) != 0 ? topo.AllPEMask & topo.SystemMask : topo.SystemMask;
        }

        // "auto": on hybrid CPUs, prefer all P-core logical CPUs when vCpus fits within P cores,
        // otherwise include P + E cores while avoiding LP-E unless required.
        if (!topo.IsHybrid) return 0;
        int requested = Math.Max(1, vCpus);
        ulong pEligible = topo.AllPMask & topo.SystemMask;
        if (pEligible != 0 && requested <= BitOperations.PopCount(pEligible)) {
            return pEligible;
        }
        ulong peEligible = topo.AllPEMask & topo.SystemMask;
        if (peEligible != 0 && requested <= BitOperations.PopCount(peEligible)) {
            return peEligible;
        }
        return topo.SystemMask;
    }

    internal static bool TryParseMaskHex(string? text, out ulong mask)
    {
        mask = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;
        string s = text.Trim();
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) s = s[2..];
        if (s.Length is 0 or > 16) return false;
        return ulong.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out mask) && mask != 0;
    }

    internal static (string Mode, string CustomMaskHex, bool DisableEcoQos) ReadPinningPolicy(JsonObject? config)
    {
        if (config?["cpu_pinning"] is JsonObject obj) {
            string mode = NormalizeMode(obj["mode"]?.GetValue<string>());
            string mask = obj["mask"]?.GetValue<string>() ?? "";
            bool eco = obj["disable_ecoqos"]?.GetValue<bool>() ?? true;
            return (mode, mask, eco);
        }
        return ("auto", "", true);
    }

    internal static PolicyApplyResult ApplyToProcess(
        int pid,
        long expectedStartTicks,
        ulong affinityMask,
        bool disableEcoQos)
    {
        if (pid <= 0) return new PolicyApplyResult(false, 0, false, "PID が不正です。");
        nint hProc = OpenProcess(ProcessSetInformation | ProcessQueryLimitedInformation, false, pid);
        if (hProc == 0) {
            int err = Marshal.GetLastWin32Error();
            return new PolicyApplyResult(false, 0, false, $"プロセスを開けません (Win32 {err})。");
        }
        try {
            if (!GetProcessTimes(hProc, out var created, out _, out _, out _)) {
                return new PolicyApplyResult(false, 0, false, "プロセスの開始時刻を確認できません。");
            }
            long actualTicks = DateTime.FromFileTimeUtc((long)(((ulong)created.High << 32) | created.Low)).Ticks;
            if (expectedStartTicks != 0 && actualTicks != expectedStartTicks) {
                return new PolicyApplyResult(false, 0, false, "対象の QEMU プロセスが既に終了しています。");
            }

            if (GetProcessAffinityMask(hProc, out _, out nuint sysMask)) {
                ulong targetMask = affinityMask != 0 ? (affinityMask & sysMask) : sysMask;
                if (targetMask != 0) {
                    if (!SetProcessAffinityMask(hProc, (nuint)targetMask)) {
                        int err = Marshal.GetLastWin32Error();
                        throw new Win32Exception(err, $"SetProcessAffinityMask failed (Win32 {err}).");
                    }
                    affinityMask = targetMask;
                }
            }

            bool ecoApplied = false;
            var throttling = new ProcessPowerThrottlingState {
                Version = ProcessPowerThrottlingCurrentVersion,
                ControlMask = ProcessPowerThrottlingExecutionSpeed,
                StateMask = disableEcoQos ? 0u : ProcessPowerThrottlingExecutionSpeed
            };
            if (SetProcessInformation(
                hProc,
                ProcessPowerThrottlingClass,
                ref throttling,
                (uint)Marshal.SizeOf<ProcessPowerThrottlingState>())) {
                ecoApplied = disableEcoQos;
            }

            return new PolicyApplyResult(true, affinityMask, ecoApplied,
                affinityMask != 0
                    ? $"CPU Affinity=0x{affinityMask:x}, EcoQoS={(disableEcoQos ? "OFF" : "Default")}"
                    : $"CPU Affinity=All, EcoQoS={(disableEcoQos ? "OFF" : "Default")}");
        } finally {
            CloseHandle(hProc);
        }
    }

    internal static PolicyApplyResult ApplyForVmConfig(JsonObject config, int pid, long startTicks)
    {
        var topo = GetTopology();
        var (mode, maskHex, disableEco) = ReadPinningPolicy(config);
        int vCpus = config["cpus"]?.GetValue<int>() ?? Environment.ProcessorCount;
        ulong mask = ComputeAffinityMask(topo, vCpus, mode, maskHex);
        if (mask == 0 && !disableEco) {
            return new PolicyApplyResult(false, 0, false, "デフォルト CPU スケジューリング");
        }
        return ApplyToProcess(pid, startTicks, mask, disableEco);
    }

    internal static HostMemorySnapshot QueryHostMemory()
    {
        var mem = new MemoryStatusEx { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
        if (!GlobalMemoryStatusEx(ref mem)) throw new InvalidOperationException("Cannot query host memory.");
        int totalPhysMiB = (int)Math.Min(int.MaxValue, mem.TotalPhys / (1024UL * 1024UL));
        int availPhysMiB = (int)Math.Min(int.MaxValue, mem.AvailPhys / (1024UL * 1024UL));
        int totalCommitMiB = (int)Math.Min(int.MaxValue, mem.TotalPageFile / (1024UL * 1024UL));
        int availCommitMiB = (int)Math.Min(int.MaxValue, mem.AvailPageFile / (1024UL * 1024UL));
        return new HostMemorySnapshot(
            totalPhysMiB,
            availPhysMiB,
            totalCommitMiB,
            availCommitMiB,
            ComputeRecommendedMemoryMiB(totalPhysMiB));
    }

    internal static int ComputeRecommendedMemoryMiB(int totalPhysMiB)
    {
        if (totalPhysMiB <= 8192) return 4096;
        // Target half of physical RAM while leaving at least 4096 MiB for Windows & Vulkan buffers, aligned to 4096 MiB up to 32 GiB.
        int maxAllowed = Math.Max(4096, totalPhysMiB - 4096);
        int halfAligned = ((totalPhysMiB / 2) / 4096) * 4096;
        return Math.Clamp(Math.Min(halfAligned, maxAllowed), 4096, 32768);
    }

    internal static async Task EnsureCommitHeadroomAsync(int requestedMemoryMiB, bool waitForReclaim = true, CancellationToken cancellation = default)
    {
        const int OverheadMiB = 512;
        int requiredCommitMiB = checked(requestedMemoryMiB + OverheadMiB);
        var deadline = DateTime.UtcNow.AddSeconds(waitForReclaim ? 6 : 0);
        HostMemorySnapshot snap = QueryHostMemory();
        while (snap.AvailCommitMiB < requiredCommitMiB && DateTime.UtcNow < deadline) {
            await Task.Delay(500, cancellation).ConfigureAwait(false);
            snap = QueryHostMemory();
        }
        if (snap.AvailCommitMiB < requiredCommitMiB) {
            throw new InvalidOperationException(
                $"Windows の空きコミットメモリ (ページファイル残量 {snap.AvailCommitMiB} MiB) が不足しているため、{requestedMemoryMiB} MiB (+ {OverheadMiB} MiB 管理領域 = {requiredCommitMiB} MiB) の VM を起動できません。" +
                $"不要なアプリを閉じるか、VM メモリを推奨値 {snap.RecommendedMiB} MiB 以下へ下げてください。");
        }
    }

    private static readonly Lazy<bool> WhvResetPartitionSupported = new(() => {
        try {
            if (!NativeLibrary.TryLoad(Path.Combine(Environment.SystemDirectory, "WinHvPlatform.dll"), out nint handle))
                return false;
            return NativeLibrary.TryGetExport(handle, "WHvResetPartition", out _);
        } catch {
            return false;
        }
    });

    internal static bool HasWhvResetPartition => WhvResetPartitionSupported.Value;
}
