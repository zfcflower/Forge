using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace Forge.App.Prerequisites;

/// <summary>
/// Reads a PE, Mach-O or ELF executable's architecture from its header. The probe needs it because the wrong-architecture
/// runtime is worse than a missing one: <c>jit/</c> carries this RID's native SQLite, so a host launched through an x64
/// muxer on an arm64 machine would fail at native-library load long after startup said everything was fine. Failures
/// return null — an unreadable header is "unknown", never "matches".
/// </summary>
internal static class ExecutableArchitecture
{
    /// <summary>Machine values from the PE/COFF, ELF and Mach-O headers that mean one of the architectures this app ships.</summary>
    private const ushort PeMachineI386 = 0x014C;

    private const ushort PeMachineAmd64 = 0x8664;

    private const ushort PeMachineArm64 = 0xAA64;

    private const ushort ElfMachineAmd64 = 0x3E;

    private const ushort ElfMachineArm64 = 0xB7;

    private const uint MachCpuTypeX64 = 0x0100_0007;

    private const uint MachCpuTypeArm64 = 0x0100_000C;

    /// <summary>Every architecture the file can run as, or an empty list when the header is not one we know.</summary>
    public static IReadOnlyList<Architecture> Read(string path)
    {
        byte[] head;
        try
        {
            using var stream = File.OpenRead(path);
            head = new byte[4096];
            var read = stream.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
            if (read < 20)
            {
                return [];
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return [];
        }

        return head[0] == (byte)'M' && head[1] == (byte)'Z'
            ? ReadPe(head)
            : head[0] == 0x7F && head[1] == (byte)'E' && head[2] == (byte)'L' && head[3] == (byte)'F'
                ? ReadElf(head)
                : ReadMachO(head);
    }

    /// <summary>Whether the file can run on this machine's architecture.</summary>
    public static bool RunsHere(string path, Architecture architecture) =>
        Read(path).Contains(architecture);

    private static IReadOnlyList<Architecture> ReadPe(byte[] head)
    {
        var lfanew = BinaryPrimitives.ReadInt32LittleEndian(head.AsSpan(0x3C));
        if (lfanew < 0x40 || lfanew + 6 > head.Length ||
            head[lfanew] != (byte)'P' || head[lfanew + 1] != (byte)'E' ||
            head[lfanew + 2] != 0 || head[lfanew + 3] != 0)
        {
            return [];
        }

        var machine = BinaryPrimitives.ReadUInt16LittleEndian(head.AsSpan(lfanew + 4));
        return Map(machine switch
        {
            PeMachineAmd64 => (Architecture?)Architecture.X64,
            PeMachineArm64 => Architecture.Arm64,
            PeMachineI386 => Architecture.X86,
            _ => null,
        });
    }

    private static IReadOnlyList<Architecture> ReadElf(byte[] head)
    {
        // e_ident[EI_DATA]: 1 = little endian, 2 = big endian; e_machine is the 2 bytes at offset 18.
        var little = head[5] != 2;
        var machine = little
            ? BinaryPrimitives.ReadUInt16LittleEndian(head.AsSpan(18))
            : BinaryPrimitives.ReadUInt16BigEndian(head.AsSpan(18));
        return Map(machine switch
        {
            ElfMachineAmd64 => (Architecture?)Architecture.X64,
            ElfMachineArm64 => Architecture.Arm64,
            _ => null,
        });
    }

    private static IReadOnlyList<Architecture> ReadMachO(byte[] head)
    {
        var magic = BinaryPrimitives.ReadUInt32BigEndian(head.AsSpan(0));
        return magic switch
        {
            // Thin 64-bit: cputype right after the magic, in the file's own endianness.
            0xFEED_FACF => MapCpu(MachCpuType(head, bigEndian: true)),
            0xCFFA_EDFE => MapCpu(MachCpuType(head, bigEndian: false)),

            // Universal ("fat") binaries: nfat_arch, then one 20-byte descriptor per slice.
            0xCAFE_BABE => ReadFat(head, bigEndian: true),
            0xBEBA_FECA => ReadFat(head, bigEndian: false),
            _ => [],
        };
    }

    private static uint MachCpuType(byte[] head, bool bigEndian) =>
        bigEndian
            ? BinaryPrimitives.ReadUInt32BigEndian(head.AsSpan(4))
            : BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(4));

    private static IReadOnlyList<Architecture> ReadFat(byte[] head, bool bigEndian)
    {
        var count = bigEndian
            ? BinaryPrimitives.ReadUInt32BigEndian(head.AsSpan(4))
            : BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(4));
        if (count == 0 || count > 16)
        {
            return [];
        }

        var architectures = new List<Architecture>(2);
        for (var index = 0; index < count; index++)
        {
            var at = 8 + (index * 20);
            if (at + 4 > head.Length)
            {
                break;
            }

            var cpu = bigEndian
                ? BinaryPrimitives.ReadUInt32BigEndian(head.AsSpan(at))
                : BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(at));
            Add(architectures, cpu);
        }

        return architectures;
    }

    private static IReadOnlyList<Architecture> Map(Architecture? architecture) =>
        architecture is { } single ? [single] : [];

    private static IReadOnlyList<Architecture> MapCpu(uint cpuType) =>
        Map(cpuType switch { MachCpuTypeX64 => (Architecture?)Architecture.X64, MachCpuTypeArm64 => Architecture.Arm64, _ => null });

    private static void Add(List<Architecture> architectures, uint cpuType)
    {
        var architecture = cpuType switch
        {
            MachCpuTypeX64 => (Architecture?)Architecture.X64,
            MachCpuTypeArm64 => Architecture.Arm64,
            _ => null,
        };
        if (architecture is { } value && !architectures.Contains(value))
        {
            architectures.Add(value);
        }
    }
}
