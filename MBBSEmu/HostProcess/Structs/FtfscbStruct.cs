using System;

namespace MBBSEmu.HostProcess.Structs
{
    /// <summary>
    ///     File Transfer Session Control Block (FTF.H).
    ///
    ///     Supports both 16-bit packed (77 bytes) and 32-bit MajorBBS v10 aligned (88 bytes, MSVC /Zp8):
    ///       +0x00 ( 0): CHAR fname[13], CHAR isopen, USHORT dosdat, USHORT dostim, [2B pad]
    ///       +0x14 (20): LONG unxtim..retrys (9*4 = 36B)
    ///       +0x38 (56): USHORT stecnt, [2B pad], LONG window, USHORT paksiz/tryfil/actfil, [2B pad]
    ///       +0x48 (72): INT state (4B), USHORT tckbyt/tckstt/tckfil/tckact (8B), CHAR *abwhy (4B)
    ///       Total sizeof(struct ftfscb) = 88 (0x58) in 32-bit, 77 in 16-bit
    /// </summary>
    public class FtfscbStruct
    {
        public bool Is32Bit { get; }

        public byte[] fname
        {
            get
            {
                ReadOnlySpan<byte> dataSpan = Data;
                return dataSpan.Slice(0, 13).ToArray();
            }
            set => Array.Copy(value, 0, Data, 0, 13);
        }

        public byte[] Data;

        public const ushort Size = 77;
        public const ushort Size32 = 88;

        public static ushort GetSize(bool is32Bit) => is32Bit ? Size32 : Size;

        public FtfscbStruct(bool is32Bit = false)
        {
            Is32Bit = is32Bit;
            Data = new byte[GetSize(is32Bit)];
        }

        public FtfscbStruct(byte[] data, bool is32Bit = false)
        {
            Is32Bit = is32Bit;
            Data = data;
        }

        public FtfscbStruct(ReadOnlySpan<byte> data, bool is32Bit = false)
        {
            Is32Bit = is32Bit;
            Data = data.ToArray();
        }
    }
}
