using System;
using System.Collections.Generic;

namespace MBBSEmu.HostProcess.Structs
{
    /// <summary>
    ///     system-variable btrieve record layout (MAJORBBS.H).
    ///
    ///     Supports both 16-bit (GCV2, 1300 bytes) and 32-bit MajorBBS v10 (!GCV2, MSVC /Zp8, 464 bytes):
    ///       +0x000 (  0): CHAR key[4]       (4B)
    ///       +0x004 (  4): CHAR dspopt[6]    (6B)
    ///       +0x00A..0B  : [32-bit pad 2B]
    ///       +0x00C ( 12): LONG calls[8]     (32B; at +10 in 16-bit)
    ///       +0x02C ( 44): CHAR lonmsg[400]  (400B; at +42 in 16-bit)
    ///       +0x1BC (444): LONG dwnlds, LONG uplds, LONG msgtot (12B)
    ///       +0x1C8 (456): USHORT emlopn, USHORT sigopn, SHORT hisign, CHAR monmal, CHAR savmin (8B)
    ///       Total sizeof(struct sysvbl) = 464 (0x1D0) in 32-bit, 1300 in 16-bit
    /// </summary>
    public class SysvblStruct
    {
        public bool Is32Bit { get; }

        /// <summary>
        ///     4-character dummy key of "key"
        /// </summary>
        public byte[] key
        {
            get
            {
                Span<byte> dataSpan = Data;
                return dataSpan.Slice(0, 4).ToArray();
            }
            set => Array.Copy(value, 0, Data, 0, 4);
        }

        /// <summary>
        ///     display options by position number
        /// </summary>
        public byte[] dspopt
        {
            get
            {
                Span<byte> dataSpan = Data;
                return dataSpan.Slice(4, 6).ToArray();
            }
            set => Array.Copy(value, 0, Data, 4, 6);
        }

        public int[] calls
        {
            get
            {
                var baseOffset = Is32Bit ? 12 : 10;
                var result = new List<int>();
                for (var i = 0; i < 8; i++)
                {
                    result.Add(BitConverter.ToInt32(Data, baseOffset + (i * 4)));
                }

                return result.ToArray();
            }
            set
            {
                var baseOffset = Is32Bit ? 12 : 10;
                for (var i = 0; i < 8; i++)
                {
                    Array.Copy(BitConverter.GetBytes(value[i]), 0, Data, baseOffset + (i * 4), sizeof(int));
                }
            }
        }

        public byte[] lonmsg
        {
            get
            {
                Span<byte> dataSpan = Data;
                return dataSpan.Slice(Is32Bit ? 44 : 42, 400).ToArray();
            }
            set => Array.Copy(value, 0, Data, Is32Bit ? 44 : 42, 400);
        }

        public byte[] Data;

        public const ushort Size = 1300;
        public const ushort Size32 = 464;

        public static ushort GetSize(bool is32Bit) => is32Bit ? Size32 : Size;

        public SysvblStruct(bool is32Bit = false)
        {
            Is32Bit = is32Bit;
            Data = new byte[GetSize(is32Bit)];
        }

        public SysvblStruct(ReadOnlySpan<byte> data, bool is32Bit = false)
        {
            Is32Bit = is32Bit;
            Data = data.ToArray();
        }
    }
}
