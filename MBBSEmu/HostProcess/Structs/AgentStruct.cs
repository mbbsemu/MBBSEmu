using MBBSEmu.Memory;
using System;

namespace MBBSEmu.HostProcess.Structs
{
    /// <summary>
    ///     Agent Struct defined in GCSPSRV.H
    ///
    ///     Supports both 16-bit packed (25 bytes) and 32-bit MajorBBS v10 aligned (28 bytes, MSVC /Zp8):
    ///       +0x00 ( 0): CHAR appid[9]       (9B)
    ///       +0x09..0B : [32-bit pad 3B]
    ///       +0x0C (12): VOID (*read)(...)   (4B; at +9 in 16-bit)
    ///       +0x10 (16): VOID (*write)(...)  (4B; at +13 in 16-bit)
    ///       +0x14 (20): VOID (*xferdone)()  (4B; at +17 in 16-bit)
    ///       +0x18 (24): VOID (*abort)()     (4B; at +21 in 16-bit)
    ///       Total sizeof(struct agent) = 28 (0x1C) in 32-bit, 25 in 16-bit
    /// </summary>
    public class AgentStruct
    {
        public bool Is32Bit { get; }

        private FarPtr ReadPointer(int offset) => Is32Bit
            ? FarPtr.FromUInt32(BitConverter.ToUInt32(Data, offset))
            : new FarPtr(((ReadOnlySpan<byte>)Data).Slice(offset, 4));

        public ReadOnlySpan<byte> appid => ((ReadOnlySpan<byte>)Data).Slice(0, 9);
        public FarPtr read => ReadPointer(Is32Bit ? 12 : 9);
        public FarPtr write => ReadPointer(Is32Bit ? 16 : 13);
        public FarPtr xferdone => ReadPointer(Is32Bit ? 20 : 17);
        public FarPtr abort => ReadPointer(Is32Bit ? 24 : 21);

        public byte[] Data;

        public const ushort Size = 25;
        public const ushort Size32 = 28;

        public static ushort GetSize(bool is32Bit) => is32Bit ? Size32 : Size;

        public AgentStruct(bool is32Bit = false)
        {
            Is32Bit = is32Bit;
            Data = new byte[GetSize(is32Bit)];
        }

        public AgentStruct(ReadOnlySpan<byte> data, bool is32Bit = false)
        {
            Is32Bit = is32Bit;
            Data = data.ToArray();
        }
    }
}
