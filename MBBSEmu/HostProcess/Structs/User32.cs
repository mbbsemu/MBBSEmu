using MBBSEmu.Memory;
using System;

namespace MBBSEmu.HostProcess.Structs
{
    /// <summary>
    ///     32-bit Worldgroup USER struct layout (WGSERVER.EXE).
    ///
    ///     Verified against 32-bit Worldgroup modules:
    ///       +0x00: int class
    ///       +0x04..+0x17: keys / padding (20 bytes)
    ///       +0x18: int state
    ///       +0x1C: int substt
    ///       +0x20: int lofstt
    ///       +0x24: int usetmr
    ///       +0x28: int minut4
    ///       +0x2C: int countr
    ///       +0x30: int pfnacc
    ///       +0x34: unsigned long flags
    ///       +0x38: unsigned int baud
    ///       +0x3C: int crdrat
    ///       +0x40: int nazapc
    ///       +0x44: int linlim
    ///       +0x48: void *clsptr
    ///       +0x4C: void (*polrou)()
    ///       +0x50: char lcstat
    /// </summary>
    public class User32
    {
        public const ushort Size = 96;

        public byte[] Data { get; set; }

        public User32()
        {
            Data = new byte[Size];
        }

        public User32(ReadOnlySpan<byte> data)
        {
            Data = data.ToArray();
        }

        public int UserClass
        {
            get => BitConverter.ToInt32(Data, 0x00);
            set => Array.Copy(BitConverter.GetBytes(value), 0, Data, 0x00, 4);
        }

        public int State
        {
            get => BitConverter.ToInt32(Data, 0x18);
            set => Array.Copy(BitConverter.GetBytes(value), 0, Data, 0x18, 4);
        }

        public int Substt
        {
            get => BitConverter.ToInt32(Data, 0x1C);
            set => Array.Copy(BitConverter.GetBytes(value), 0, Data, 0x1C, 4);
        }

        public int Lofstt
        {
            get => BitConverter.ToInt32(Data, 0x20);
            set => Array.Copy(BitConverter.GetBytes(value), 0, Data, 0x20, 4);
        }

        public int Usetmr
        {
            get => BitConverter.ToInt32(Data, 0x24);
            set => Array.Copy(BitConverter.GetBytes(value), 0, Data, 0x24, 4);
        }

        public int Minut4
        {
            get => BitConverter.ToInt32(Data, 0x28);
            set => Array.Copy(BitConverter.GetBytes(value), 0, Data, 0x28, 4);
        }

        public int Countr
        {
            get => BitConverter.ToInt32(Data, 0x2C);
            set => Array.Copy(BitConverter.GetBytes(value), 0, Data, 0x2C, 4);
        }

        public int Pfnacc
        {
            get => BitConverter.ToInt32(Data, 0x30);
            set => Array.Copy(BitConverter.GetBytes(value), 0, Data, 0x30, 4);
        }

        public uint Flags
        {
            get => BitConverter.ToUInt32(Data, 0x34);
            set => Array.Copy(BitConverter.GetBytes(value), 0, Data, 0x34, 4);
        }

        public uint Baud
        {
            get => BitConverter.ToUInt32(Data, 0x38);
            set => Array.Copy(BitConverter.GetBytes(value), 0, Data, 0x38, 4);
        }

        public int Crdrat
        {
            get => BitConverter.ToInt32(Data, 0x3C);
            set => Array.Copy(BitConverter.GetBytes(value), 0, Data, 0x3C, 4);
        }

        public int Nazapc
        {
            get => BitConverter.ToInt32(Data, 0x40);
            set => Array.Copy(BitConverter.GetBytes(value), 0, Data, 0x40, 4);
        }

        public int Linlim
        {
            get => BitConverter.ToInt32(Data, 0x44);
            set => Array.Copy(BitConverter.GetBytes(value), 0, Data, 0x44, 4);
        }

        public FarPtr Clsptr
        {
            get => new FarPtr(new ReadOnlySpan<byte>(Data).Slice(0x48, 4));
            set => Array.Copy(value.Data, 0, Data, 0x48, FarPtr.Size);
        }

        public FarPtr Polrou
        {
            get => new FarPtr(new ReadOnlySpan<byte>(Data).Slice(0x4C, 4));
            set => Array.Copy(value.Data, 0, Data, 0x4C, FarPtr.Size);
        }

        public byte Lcstat
        {
            get => Data[0x50];
            set => Data[0x50] = value;
        }

        public static User32 FromUser(User u)
        {
            var user32 = new User32();
            user32.CopyFrom(u);
            return user32;
        }

        /// <summary>
        ///     Updates only the fields that map to the 16-bit USER struct, leaving the rest of the record
        ///     (keys at +0x04..+0x17 and the bytes after lcstat) untouched
        /// </summary>
        public void CopyFrom(User u)
        {
            UserClass = u.UserClass;
            State = u.State;
            Substt = u.Substt;
            Lofstt = u.Lofstt;
            Usetmr = u.Usetmr;
            Minut4 = u.Minut4;
            Countr = u.Countr;
            Pfnacc = u.Pfnacc;
            Flags = u.Flags;
            Baud = u.Baud;
            Crdrat = u.Crdrat;
            Nazapc = u.Nazapc;
            Linlim = u.Linlim;
            Clsptr = u.Clsptr;
            Polrou = u.Polrou;
            Lcstat = u.lcstat;
        }

        public void CopyTo(User u)
        {
            u.UserClass = (short)UserClass;
            u.State = (short)State;
            u.Substt = (short)Substt;
            u.Lofstt = (short)Lofstt;
            u.Usetmr = (short)Usetmr;
            u.Minut4 = (short)Minut4;
            u.Countr = (short)Countr;
            u.Pfnacc = (short)Pfnacc;
            u.Flags = Flags;
            u.Baud = (ushort)Baud;
            u.Crdrat = (short)Crdrat;
            u.Nazapc = (short)Nazapc;
            u.Linlim = (short)Linlim;
            u.Clsptr = Clsptr;
            u.Polrou = Polrou;
            u.lcstat = Lcstat;
        }
    }
}
