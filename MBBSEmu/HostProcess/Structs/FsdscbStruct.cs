using MBBSEmu.Memory;
using System;

namespace MBBSEmu.HostProcess.Structs
{
    /// <summary>
    ///     Full-Screen Display Session Control Block
    ///
    ///     FSD.H — supports both 16-bit packed (166 bytes) and 32-bit aligned (192 bytes) layouts.
    /// </summary>
    public class FsdscbStruct
    {
        public bool Is32Bit { get; }

        /// <summary>
        ///     32-bit layouts hold flat addresses, so their pointers are flat (arithmetic carries past 64KB)
        /// </summary>
        private FarPtr ReadPointer(int offset) => Is32Bit
            ? FarPtr.FromUInt32(BitConverter.ToUInt32(Data, offset))
            : new FarPtr(Data, offset);

        public FarPtr fldspc
        {
            get => ReadPointer(0);
            set => Array.Copy(value.Data, 0, Data, 0, FarPtr.Size);
        }

        public FarPtr flddat
        {
            get => ReadPointer(4);
            set => Array.Copy(value.Data, 0, Data, 4, FarPtr.Size);
        }

        public FarPtr mbpunc
        {
            get => ReadPointer(8);
            set => Array.Copy(value.Data, 0, Data, 8, FarPtr.Size);
        }

        public FarPtr newans
        {
            get => ReadPointer(12);
            set => Array.Copy(value.Data, 0, Data, 12, FarPtr.Size);
        }

        public FarPtr fldvfy
        {
            get => ReadPointer(16);
            set => Array.Copy(value.Data, 0, Data, 16, FarPtr.Size);
        }

        public byte crsatr
        {
            get => Data[20];
            set => Data[20] = value;
        }

        public ushort numfld
        {
            get => Is32Bit ? (ushort)BitConverter.ToInt32(Data, 24) : BitConverter.ToUInt16(Data, 21);
            set
            {
                if (Is32Bit) Array.Copy(BitConverter.GetBytes((int)value), 0, Data, 24, 4);
                else Array.Copy(BitConverter.GetBytes(value), 0, Data, 21, 2);
            }
        }

        public ushort numtpl
        {
            get => Is32Bit ? (ushort)BitConverter.ToInt32(Data, 28) : BitConverter.ToUInt16(Data, 23);
            set
            {
                if (Is32Bit) Array.Copy(BitConverter.GetBytes((int)value), 0, Data, 28, 4);
                else Array.Copy(BitConverter.GetBytes(value), 0, Data, 23, 2);
            }
        }

        public ushort mbleng
        {
            get => Is32Bit ? (ushort)BitConverter.ToInt32(Data, 32) : BitConverter.ToUInt16(Data, 25);
            set
            {
                if (Is32Bit) Array.Copy(BitConverter.GetBytes((int)value), 0, Data, 32, 4);
                else Array.Copy(BitConverter.GetBytes(value), 0, Data, 25, 2);
            }
        }

        public ushort maxans
        {
            get => Is32Bit ? (ushort)BitConverter.ToInt32(Data, 36) : BitConverter.ToUInt16(Data, 27);
            set
            {
                if (Is32Bit) Array.Copy(BitConverter.GetBytes((int)value), 0, Data, 36, 4);
                else Array.Copy(BitConverter.GetBytes(value), 0, Data, 27, 2);
            }
        }

        public byte hlplen
        {
            get => Data[Is32Bit ? 40 : 29];
            set => Data[Is32Bit ? 40 : 29] = value;
        }

        public byte[] hlpgto
        {
            get => new ReadOnlySpan<byte>(Data).Slice(Is32Bit ? 41 : 30, 9).ToArray();
            set => Array.Copy(value, 0, Data, Is32Bit ? 41 : 30, Math.Min(value.Length, 9));
        }

        public byte hlpatr
        {
            get => Data[Is32Bit ? 50 : 39];
            set => Data[Is32Bit ? 50 : 39] = value;
        }

        public ushort hlpoff
        {
            get => Is32Bit ? (ushort)BitConverter.ToInt32(Data, 52) : BitConverter.ToUInt16(Data, 40);
            set
            {
                if (Is32Bit) Array.Copy(BitConverter.GetBytes((int)value), 0, Data, 52, 4);
                else Array.Copy(BitConverter.GetBytes(value), 0, Data, 40, 2);
            }
        }

        public ushort allans
        {
            get => Is32Bit ? (ushort)BitConverter.ToInt32(Data, 56) : BitConverter.ToUInt16(Data, 42);
            set
            {
                if (Is32Bit) Array.Copy(BitConverter.GetBytes((int)value), 0, Data, 56, 4);
                else Array.Copy(BitConverter.GetBytes(value), 0, Data, 42, 2);
            }
        }

        public byte state
        {
            get => Data[Is32Bit ? 60 : 44];
            set => Data[Is32Bit ? 60 : 44] = value;
        }

        public byte[] ansbuf
        {
            get => new ReadOnlySpan<byte>(Data).Slice(Is32Bit ? 61 : 45, 81).ToArray();
            set => Array.Copy(value, 0, Data, Is32Bit ? 61 : 45, Math.Min(value.Length, 81));
        }

        public byte anslen
        {
            get => Data[Is32Bit ? 142 : 126];
            set => Data[Is32Bit ? 142 : 126] = value;
        }

        public byte ansptr
        {
            get => Data[Is32Bit ? 143 : 127];
            set => Data[Is32Bit ? 143 : 127] = value;
        }

        public byte[] typahd
        {
            get => new ReadOnlySpan<byte>(Data).Slice(Is32Bit ? 144 : 128, 20).ToArray();
            set => Array.Copy(value, 0, Data, Is32Bit ? 144 : 128, Math.Min(value.Length, 20));
        }

        public byte ahdptr
        {
            get => Data[Is32Bit ? 164 : 148];
            set => Data[Is32Bit ? 164 : 148] = value;
        }

        public byte hdladh
        {
            get => Data[Is32Bit ? 165 : 149];
            set => Data[Is32Bit ? 165 : 149] = value;
        }

        public byte entfld
        {
            get => Data[Is32Bit ? 166 : 150];
            set => Data[Is32Bit ? 166 : 150] = value;
        }

        public byte crsfld
        {
            get => Data[Is32Bit ? 167 : 151];
            set => Data[Is32Bit ? 167 : 151] = value;
        }

        public byte shffld
        {
            get => Data[Is32Bit ? 168 : 152];
            set => Data[Is32Bit ? 168 : 152] = value;
        }

        public FarPtr ftmptr
        {
            get => ReadPointer(Is32Bit ? 172 : 153);
            set => Array.Copy(value.Data, 0, Data, Is32Bit ? 172 : 153, FarPtr.Size);
        }

        public byte flags
        {
            get => Data[Is32Bit ? 176 : 157];
            set => Data[Is32Bit ? 176 : 157] = value;
        }

        public FarPtr altptr
        {
            get => ReadPointer(Is32Bit ? 180 : 158);
            set => Array.Copy(value.Data, 0, Data, Is32Bit ? 180 : 158, FarPtr.Size);
        }

        public ushort xitkey
        {
            get => Is32Bit ? (ushort)BitConverter.ToInt32(Data, 184) : BitConverter.ToUInt16(Data, 162);
            set
            {
                if (Is32Bit) Array.Copy(BitConverter.GetBytes((int)value), 0, Data, 184, 4);
                else Array.Copy(BitConverter.GetBytes(value), 0, Data, 162, 2);
            }
        }

        public byte chgcnt
        {
            get => Data[Is32Bit ? 188 : 164];
            set => Data[Is32Bit ? 188 : 164] = value;
        }

        public byte maxy
        {
            get => Data[Is32Bit ? 189 : 165];
            set => Data[Is32Bit ? 189 : 165] = value;
        }

        public const ushort Size = 166;
        public const ushort Size32 = 192;

        public static ushort GetSize(bool is32Bit) => is32Bit ? Size32 : Size;

        public readonly byte[] Data;

        public FsdscbStruct(ReadOnlySpan<byte> structData, bool is32Bit = false)
        {
            Is32Bit = is32Bit;
            var expectedSize = GetSize(is32Bit);
            if (structData.Length != expectedSize)
                throw new Exception($"Invalid size for Fsdscb ({structData.Length} bytes, expected {expectedSize} length)");

            Data = structData.ToArray();
        }
    }
}
