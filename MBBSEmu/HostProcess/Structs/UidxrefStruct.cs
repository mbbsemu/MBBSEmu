using System;

namespace MBBSEmu.HostProcess.Structs
{
    /// <summary>
    ///     User-id cross reference structure (USRACC.H).
    ///
    ///     Supports both 16-bit (GCV2, 52 bytes including spare[6]) and 32-bit MajorBBS v10 (!GCV2, 46 bytes):
    ///       +0x00 ( 0): CHAR xrfstg[16]
    ///       +0x10 (16): CHAR userid[30]
    ///       +0x2E (46): [16-bit GCV2 only: CHAR spare[6]]
    /// </summary>
    public class UidxrefStruct
    {
        public const int XRFSIZ = 15; // user-id search string size
        public const int UIDSIZ = 30; // user-id size (including trailing zero)
        public const int SPARESIZ = 6; // spare (16-bit GCV2 only)

        public bool Is32Bit { get; }

        public byte[] xrfstg
        {
            get => new ReadOnlySpan<byte>(Data).Slice(0, XRFSIZ + 1).ToArray();
            set => Array.Copy(value, 0, Data, 0, value.Length);
        }

        public byte[] userid
        {
            get => new ReadOnlySpan<byte>(Data).Slice(16, UIDSIZ).ToArray();
            set => Array.Copy(value, 0, Data, 16, value.Length);
        }

        public byte[] xrfspare
        {
            get => Is32Bit ? Array.Empty<byte>() : new ReadOnlySpan<byte>(Data).Slice(46, SPARESIZ).ToArray();
            set
            {
                if (!Is32Bit)
                    Array.Copy(value, 0, Data, 46, value.Length);
            }
        }

        public const ushort Size = 52;
        public const ushort Size32 = 46;

        public static ushort GetSize(bool is32Bit) => is32Bit ? Size32 : Size;

        public readonly byte[] Data;

        public UidxrefStruct(bool is32Bit = false)
        {
            Is32Bit = is32Bit;
            Data = new byte[GetSize(is32Bit)];
        }

        public UidxrefStruct(ReadOnlySpan<byte> UidxrefStruct, bool is32Bit = false)
        {
            Is32Bit = is32Bit;
            Data = UidxrefStruct.ToArray();
        }
    }
}
