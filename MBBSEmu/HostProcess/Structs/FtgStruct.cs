using MBBSEmu.Memory;
using System;

namespace MBBSEmu.HostProcess.Structs
{
    /// <summary>
    ///     File Tagspec Handling Structure (FTG.H).
    ///
    ///     Supports both 16-bit packed (22 bytes) and 32-bit MajorBBS v10 aligned (24 bytes, MSVC /Zp8):
    ///       +0x00 ( 0): CHAR tagspc[17]        (17B)
    ///       +0x11 (17): CHAR flags             (1B)
    ///       +0x12..13 : [32-bit pad 2B]
    ///       +0x14 (20): INT (*tshndl)(INT)     (4B; at +18 in 16-bit)
    ///       Total sizeof(struct ftg) = 24 (0x18) in 32-bit, 22 in 16-bit
    /// </summary>
    public class FtgStruct
    {
        public bool Is32Bit { get; }

        /// <summary>
        ///     Application-specific tagspec
        /// </summary>
        public byte[] tagspc
        {
            get
            {
                ReadOnlySpan<byte> dataSpan = Data;
                return dataSpan.Slice(0, 17).ToArray();
            }
            set => Array.Copy(value, 0, Data, 0, 17);
        }

        /// <summary>
        ///     tagspec flags
        /// </summary>
        public byte flags
        {
            get => Data[17];
            set => Data[17] = value;
        }

        /// <summary>
        ///     application's tagspec handler routine
        /// </summary>
        public FarPtr tshndl
        {
            get
            {
                var offset = Is32Bit ? 20 : 18;
                return Is32Bit
                    ? FarPtr.FromUInt32(BitConverter.ToUInt32(Data, offset))
                    : new FarPtr(((ReadOnlySpan<byte>)Data).Slice(offset, 4));
            }
            set => Array.Copy(value.Data, 0, Data, Is32Bit ? 20 : 18, FarPtr.Size);
        }

        public readonly byte[] Data;

        public const ushort Size = 22;
        public const ushort Size32 = 24;

        public static ushort GetSize(bool is32Bit) => is32Bit ? Size32 : Size;

        public FtgStruct(bool is32Bit = false)
        {
            Is32Bit = is32Bit;
            Data = new byte[GetSize(is32Bit)];
        }

        public FtgStruct(ReadOnlySpan<byte> data, bool is32Bit = false)
        {
            Is32Bit = is32Bit;
            Data = data.ToArray();
        }

        [Flags]
        public enum TagSpecFlags
        {
            /// <summary>
            ///     wild? yes=multi-file no=single file
            /// </summary>
            FTGWLD = 1,

            /// <summary>
            ///     taggable? no=download now or never
            /// </summary>
            FTGABL = 1 << 1

        }

        public enum TagSpecFunctionCodes
        {
            /// <summary>
            /// describe tagspec in English (store in tshmsg)
            /// </summary>
            TSHDSC = 1,

            /// <summary>
            /// is individual file visible? (rc=1 yes, rc=0 no)
            /// </summary>
            TSHVIS = 2,

            /// <summary>
            /// initiate scan
            /// </summary>
            TSHSCN = 3,

            /// <summary>
            ///  break down into next non-wild, visible, tagspec
            /// </summary>
            TSHNXT = 4,

            /// <summary>
            /// check download permission &amp; begin (1=ok 0=denied)
            /// </summary>
            TSHBEG = 5,

            /// <summary>
            /// end complete download
            /// </summary>
            TSHEND = 6,

            /// <summary>
            /// abort incomplete download, unreserve etc
            /// </summary>
            TSHSKP = 7,

            /// <summary>
            /// finished downloading or tagging files
            /// </summary>
            TSHFIN = 8,

            /// <summary>
            /// user disconnected (called in place of TSHFIN)
            /// </summary>
            TSHHUP = 9,

            /// <summary>
            /// untag a file that was tagged
            /// </summary>
            TSHUNT = 10
        }
    }
}
