using MBBSEmu.Memory;
using System;

namespace MBBSEmu.HostProcess.Structs
{

    /// <summary>
    ///     Representation of the BTVFILE struct
    ///
    ///     More Info: BTVSTF.H
    /// </summary>
    public class BtvFileStruct
    {
        private const int MAX_KEYS = 24;

        /// <summary>
        ///     Position Block
        /// </summary>
        public int[] posblk
        {
            get
            {
                var result = new int[32];
                for (var i = 0; i < 32; i++)
                {
                    result[i] = BitConverter.ToInt32(Data, (i * 4));
                }

                return result;
            }

            set
            {
                for (var i = 0; i < 32; i++)
                {
                    Array.Copy(BitConverter.GetBytes(value[i]), 0, Data, (i * 4), 4);
                }

            }
        }

        /// <summary>
        ///     file name
        /// </summary>
        public FarPtr filenam
        {
            get
            {
                return ReadPointer(128);
            }
            set => Array.Copy(value.Data, 0, Data, 128, 4);
        }

        /// <summary>
        ///     maximum record length
        /// </summary>
        public ushort reclen
        {
            get => BitConverter.ToUInt16(Data, 132);
            set => Array.Copy(BitConverter.GetBytes(value), 0, Data, 132, 2);
        }

        public bool Is32Bit { get; }

        /// <summary>
        ///     32-bit layouts hold flat addresses, so their pointers are flat (arithmetic carries past 64KB)
        /// </summary>
        private FarPtr ReadPointer(int offset) => Is32Bit
            ? FarPtr.FromUInt32(BitConverter.ToUInt32(Data, offset))
            : new FarPtr(Data, offset);

        private int KeyOffset => Is32Bit ? 136 : 134;
        private int DataOffset => Is32Bit ? 140 : 138;
        private int LastKnOffset => Is32Bit ? 144 : 142;
        // MajorBBS v10 SDK (DFAAPI.H, #elif defined(GCWINNT)):
        //   +0x00 (  0): LONG posblk[32]               (128B)
        //   +0x80 (128): CHAR *filnam                  (4B)
        //   +0x84 (132): USHORT reclen                 (2B) + 2B pad
        //   +0x88 (136): CHAR *key                     (4B)
        //   +0x8C (140): CHAR *data                    (4B)
        //   +0x90 (144): SHORT lastkn                  (2B)
        //   +0x92 (146): USHORT keylns[24]             (48B) + 2B pad at 194
        //   +0xC4 (196): struct flddef *flddefList[24] (96B)
        //   +0x124(292): USHORT unpackKeySiz[24]       (48B)
        //   Total sizeof(struct dfablk) = 340 (0x154)
        private int KeyLenOffset => Is32Bit ? 146 : 144;
        private const int UnpackKeySizeOffset32 = 292;

        /// <summary>
        ///     key for searching, etc.
        /// </summary>
        public FarPtr key
        {
            get
            {
                return ReadPointer(KeyOffset);
            }
            set => Array.Copy(value.Data, 0, Data, KeyOffset, 4);
        }

        /// <summary>
        ///     actual record contents
        /// </summary>
        public FarPtr data
        {
            get
            {
                return ReadPointer(DataOffset);
            }
            set => Array.Copy(value.Data, 0, Data, DataOffset, 4);
        }

        /// <summary>
        ///     last key used (SHORT in both 16-bit BTVSTF.H and 32-bit DFAAPI.H)
        /// </summary>
        public ushort lastkn
        {
            get => BitConverter.ToUInt16(Data, LastKnOffset);
            set => Array.Copy(BitConverter.GetBytes(value), 0, Data, LastKnOffset, 2);
        }

        public void SetKeyLength(ushort key, ushort keyLength)
        {
            if (key >= MAX_KEYS)
                throw new ArgumentException($"Max keys is {MAX_KEYS} but asked to set {key}.");

            Array.Copy(BitConverter.GetBytes(keyLength), 0, Data, KeyLenOffset + 2 * key, 2);
            if (Is32Bit)
                Array.Copy(BitConverter.GetBytes(keyLength), 0, Data, UnpackKeySizeOffset32 + 2 * key, 2);
        }

        public readonly byte[] Data;

        public const ushort Size = 192;
        public const ushort Size32 = 340;

        public static ushort GetSize(bool is32Bit) => is32Bit ? Size32 : Size;

        public BtvFileStruct(bool is32Bit = false)
        {
            Is32Bit = is32Bit;
            Data = new byte[GetSize(is32Bit)];
        }

        public BtvFileStruct(ReadOnlySpan<byte> btvFileStruct, bool is32Bit = false)
        {
            Is32Bit = is32Bit;
            Data = btvFileStruct.ToArray();
        }

    }
}
