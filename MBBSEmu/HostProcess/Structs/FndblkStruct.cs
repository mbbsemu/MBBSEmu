using System;
using System.IO;
using System.Text;

namespace MBBSEmu.HostProcess.Structs
{
    /// <summary>
    ///     Representation of struct ffblk / fndblk.
    ///
    ///     Supports both 16-bit DOS (DOSFACE.H, 43 bytes) and 32-bit MajorBBS v10 (FIOAPI.H, 276 bytes):
    ///       16-bit: ff_reserved[21] (0), ff_attrib (21), ff_ftime (22), ff_fdate (24), ff_fsize (26), ff_name[13] (30)
    ///       32-bit: long ff_reserved (0), long ff_fsize (4), ulong ff_attrib (8),
    ///               ushort ff_ftime (12), ushort ff_fdate (14), char ff_name[260] (16) -> 276 (0x114)
    /// </summary>
    public class FndblkStruct
    {
        public bool Is32Bit { get; }

        public Guid Guid
        {
            get => Is32Bit ? default : new Guid(Data.AsSpan(0, 16));
            set
            {
                if (!Is32Bit)
                    Array.Copy(value.ToByteArray(), Data, 16);
            }
        }

        /// <summary>
        ///     32-bit ff_reserved handle at offset +0x00 (4 bytes).
        /// </summary>
        public int SearchHandle
        {
            get => BitConverter.ToInt32(Data, 0);
            set => Array.Copy(BitConverter.GetBytes(value), 0, Data, 0, 4);
        }

        [Flags]
        public enum AttributeFlags : byte
        {
            ReadOnly = 1,
            Hidden = 1 << 1,
            System = 1 << 2,
            VolumeId = 1 << 3,
            Directory = 1 << 4,
            Archive = 1 << 5
        }

        // File attribute flags, a bitmask from AttributeFlags
        public byte Attributes
        {
            get => Is32Bit ? (byte)BitConverter.ToUInt32(Data, 8) : Data[21];
            set
            {
                if (Is32Bit)
                    Array.Copy(BitConverter.GetBytes((uint)value), 0, Data, 8, 4);
                else
                    Data[21] = value;
            }
        }

        public void SetAttributes(FileAttributes fileAttributes)
        {
            AttributeFlags fndBlkAttributes = 0;

            if ((fileAttributes & FileAttributes.ReadOnly) == FileAttributes.ReadOnly)
                fndBlkAttributes |= AttributeFlags.ReadOnly;

            if ((fileAttributes & FileAttributes.Hidden) == FileAttributes.Hidden)
                fndBlkAttributes |= AttributeFlags.Hidden;

            if ((fileAttributes & FileAttributes.System) == FileAttributes.System)
                fndBlkAttributes |= AttributeFlags.System;

            if ((fileAttributes & FileAttributes.Directory) == FileAttributes.Directory)
                fndBlkAttributes |= AttributeFlags.Directory;

            if ((fileAttributes & FileAttributes.Archive) == FileAttributes.Archive)
                fndBlkAttributes |= AttributeFlags.Archive;

            Attributes = (byte)fndBlkAttributes;
        }

        public DateTime DateTime
        {
            get
            {
                var timeOff = Is32Bit ? 12 : 22;
                var dateOff = Is32Bit ? 14 : 24;
                var time = BitConverter.ToUInt16(Data, timeOff);
                var date = BitConverter.ToUInt16(Data, dateOff);

                var year = ((date >> 9) & 0x7F) + 1980;
                var month = (date >> 5) & 0xF;
                var day = date & 0x1F;

                var hours = (time >> 11) & 0x1F;
                var minutes = (time >> 5) & 0x3F;
                var seconds = (time << 1) & 0x3E;

                return new DateTime(year, month, day, hours, minutes, seconds);
            }
            set
            {
                var timeOff = Is32Bit ? 12 : 22;
                var dateOff = Is32Bit ? 14 : 24;
                var time = (ushort)((value.Hour << 11) | (value.Minute << 5) | (value.Second >> 1));
                var date = (ushort)(((value.Year - 1980) << 9) | (value.Month << 5) | value.Day);

                Array.Copy(BitConverter.GetBytes(time), 0, Data, timeOff, 2);
                Array.Copy(BitConverter.GetBytes(date), 0, Data, dateOff, 2);
            }
        }

        public Int32 Size
        {
            get => BitConverter.ToInt32(Data, Is32Bit ? 4 : 26);
            set => Array.Copy(BitConverter.GetBytes(value), 0, Data, Is32Bit ? 4 : 26, 4);
        }

        public const int FilenameSize = 13;
        public const int FilenameSize32 = 260;

        public static int GetFilenameSize(bool is32Bit) => is32Bit ? FilenameSize32 : FilenameSize;

        public byte[] NameBytes
        {
            get
            {
                var off = Is32Bit ? 16 : 30;
                var len = GetFilenameSize(Is32Bit);
                return new ReadOnlySpan<byte>(Data).Slice(off, len).ToArray();
            }
            set
            {
                var off = Is32Bit ? 16 : 30;
                var len = GetFilenameSize(Is32Bit);
                var copyLen = Math.Min(value.Length, len - 1);
                Array.Copy(value, 0, Data, off, copyLen);
                // null terminate to fill entire space
                for (var i = copyLen; i < len; ++i)
                    Data[off + i] = 0;
            }
        }

        public string Name
        {
            get => Encoding.ASCII.GetString(NameBytes).Replace("\0", "");
            set => NameBytes = Encoding.ASCII.GetBytes(value);
        }

        public const ushort StructSize = 43;
        public const ushort StructSize32 = 276;

        public static ushort GetStructSize(bool is32Bit) => is32Bit ? StructSize32 : StructSize;

        public byte[] Data;

        public FndblkStruct(bool is32Bit = false)
        {
            Is32Bit = is32Bit;
            Data = new byte[GetStructSize(is32Bit)];
        }

        public FndblkStruct(ReadOnlySpan<byte> structData, bool is32Bit = false)
        {
            Is32Bit = is32Bit;
            Data = structData.ToArray();
        }
    }
}
