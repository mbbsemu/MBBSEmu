using System;

namespace MBBSEmu.HostProcess.Structs
{
    /// <summary>
    ///     FSDFLD Struct — FSD internal field information structure, per field (FSD.H).
    ///
    ///     Supports both 16-bit packed (23 bytes) and 32-bit MajorBBS v10 aligned (36 bytes, MSVC /Zp8):
    ///       +0x00 ( 0): CHAR ansgto[9]   (9B)
    ///       +0x09 ( 9): CHAR width       (1B)
    ///       +0x0A (10): CHAR xwidth      (1B)
    ///       +0x0B (11): CHAR attr        (1B)
    ///       +0x0C (12): CHAR flags       (1B)
    ///       +0x0D (13): CHAR fldtyp      (1B)
    ///       +0x0E..0F : [32-bit pad 2B]
    ///       +0x10 (16): INT fspoff       (4B in 32-bit; 2B at +14 in 16-bit)
    ///       +0x14 (20): INT tmpoff       (4B in 32-bit; 2B at +16 in 16-bit)
    ///       +0x18 (24): INT mbpoff       (4B in 32-bit; 2B at +18 in 16-bit)
    ///       +0x1C (28): INT ansoff       (4B in 32-bit; 2B at +20 in 16-bit)
    ///       +0x20 (32): CHAR anslen      (1B in 32-bit; 1B at +22 in 16-bit)
    ///       +0x21..23 : [32-bit tail pad 3B] -> Size32 = 36 (0x24)
    /// </summary>
    public class FsdfldStruct
    {
        public bool Is32Bit { get; }

        /// <summary>
        ///     ANSI command to go to field start
        /// </summary>
        public byte[] ansgto
        {
            get => new ReadOnlySpan<byte>(Data).Slice(0, 9).ToArray();
            set => Array.Copy(value, 0, Data, 0, value.Length);
        }

        /// <summary>
        ///     max chars in this answer (width &lt;= ANSLEN)
        /// </summary>
        public byte width
        {
            get => Data[9];
            set => Data[9] = value;
        }

        /// <summary>
        ///     width incl embedded punct (xwidth &lt;= ANSLEN)
        /// </summary>
        public byte xwidth
        {
            get => Data[10];
            set => Data[10] = value;
        }

        /// <summary>
        ///     display attribute (when cursor not on field)
        /// </summary>
        public byte attr
        {
            get => Data[11];
            set => Data[11] = value;
        }

        /// <summary>
        ///     fsdfld flags
        /// </summary>
        public byte flags
        {
            get => Data[12];
            set => Data[12] = value;
        }

        /// <summary>
        ///     field type: ? $ # Y
        /// </summary>
        public byte fldtyp
        {
            get => Data[13];
            set => Data[13] = value;
        }

        /// <summary>
        ///     offset of field name in field specifications string
        /// </summary>
        public ushort fspoff
        {
            get => Is32Bit ? (ushort)BitConverter.ToInt32(Data, 16) : BitConverter.ToUInt16(Data, 14);
            set
            {
                if (Is32Bit) Array.Copy(BitConverter.GetBytes((int)value), 0, Data, 16, 4);
                else Array.Copy(BitConverter.GetBytes(value), 0, Data, 14, sizeof(ushort));
            }
        }

        /// <summary>
        ///     offset of first char of field in template string
        /// </summary>
        public ushort tmpoff
        {
            get => Is32Bit ? (ushort)BitConverter.ToInt32(Data, 20) : BitConverter.ToUInt16(Data, 16);
            set
            {
                if (Is32Bit) Array.Copy(BitConverter.GetBytes((int)value), 0, Data, 20, 4);
                else Array.Copy(BitConverter.GetBytes(value), 0, Data, 16, sizeof(ushort));
            }
        }

        /// <summary>
        ///     offset field template in mbpunc array (or -1=no mbpunc)
        /// </summary>
        public ushort mbpoff
        {
            get => Is32Bit ? (ushort)BitConverter.ToInt32(Data, 24) : BitConverter.ToUInt16(Data, 18);
            set
            {
                if (Is32Bit) Array.Copy(BitConverter.GetBytes((int)value), 0, Data, 24, 4);
                else Array.Copy(BitConverter.GetBytes(value), 0, Data, 18, sizeof(ushort));
            }
        }

        /// <summary>
        ///     offset of answer (after '=') in new answer string
        /// </summary>
        public ushort ansoff
        {
            get => Is32Bit ? (ushort)BitConverter.ToInt32(Data, 28) : BitConverter.ToUInt16(Data, 20);
            set
            {
                if (Is32Bit) Array.Copy(BitConverter.GetBytes((int)value), 0, Data, 28, 4);
                else Array.Copy(BitConverter.GetBytes(value), 0, Data, 20, sizeof(ushort));
            }
        }

        /// <summary>
        ///     length of answer in answer string
        /// </summary>
        public byte anslen
        {
            get => Data[Is32Bit ? 32 : 22];
            set => Data[Is32Bit ? 32 : 22] = value;
        }

        public readonly byte[] Data;

        public const ushort Size = 23;
        public const ushort Size32 = 36;

        public static ushort GetSize(bool is32Bit) => is32Bit ? Size32 : Size;

        public FsdfldStruct(bool is32Bit = false)
        {
            Is32Bit = is32Bit;
            Data = new byte[GetSize(is32Bit)];
        }

        public FsdfldStruct(ReadOnlySpan<byte> data, bool is32Bit = false)
        {
            Is32Bit = is32Bit;
            Data = data.ToArray();
        }
    }
}
