using MBBSEmu.Memory;
using System;

namespace MBBSEmu.HostProcess.Structs
{
    /// <summary>
    ///     32-bit MajorBBS v10 / Worldgroup struct user layout (MAJORBBS.H, #ifndef GCV2, MSVC /Zp8).
    ///
    ///     Exact byte offsets from MajorBBS v10 SDK (inc/MAJORBBS.H):
    ///       +0x00 ( 0): ULONG flags                (4B)
    ///       +0x04 ( 4): ULONG tckrst               (4B)
    ///       +0x08 ( 8): ULONG tckonl               (4B)
    ///       +0x0C (12): LONG baud                  (4B)
    ///       +0x10 (16): INT usrcls                 (4B)
    ///       +0x14 (20): INT *keys                  (4B)
    ///       +0x18 (24): INT state                  (4B)
    ///       +0x1C (28): INT substt                 (4B)
    ///       +0x20 (32): INT lofstt                 (4B)
    ///       +0x24 (36): INT usetmr                 (4B)
    ///       +0x28 (40): INT minut4                 (4B)
    ///       +0x2C (44): INT countr                 (4B)
    ///       +0x30 (48): INT pfnacc                 (4B)
    ///       +0x34 (52): INT nazapc                 (4B)
    ///       +0x38 (56): INT linlim                 (4B)
    ///       +0x3C (60): INT lingo                  (4B)
    ///       +0x40 (64): INT entstt                 (4B)
    ///       +0x44 (68): struct clstab *cltptr      (4B)
    ///       +0x48 (72): VOID (*polrou)()           (4B)
    ///       +0x4C (76): SHORT crdrat               (2B)
    ///       +0x4E (78): USHORT tspxt               (2B)
    ///       +0x50 (80): CHAR col                   (1B)
    ///       +0x51 (81): CHAR wid                   (1B)
    ///       +0x52 (82): CHAR ech                   (1B)
    ///       +0x53 (83): CHAR byecnt                (1B)
    ///       +0x54 (84): CHAR lcstat                (1B)
    ///       +0x55..57 : tail padding               (3B)
    ///       Total sizeof(struct user) = 88 (0x58)
    /// </summary>
    public class User32
    {
        public const ushort Size = 88;

        public byte[] Data { get; set; }

        public User32()
        {
            Data = new byte[Size];
        }

        public User32(ReadOnlySpan<byte> data)
        {
            Data = data.ToArray();
        }

        public uint Flags
        {
            get => BitConverter.ToUInt32(Data, 0x00);
            set => Array.Copy(BitConverter.GetBytes(value), 0, Data, 0x00, 4);
        }

        public uint Tckrst
        {
            get => BitConverter.ToUInt32(Data, 0x04);
            set => Array.Copy(BitConverter.GetBytes(value), 0, Data, 0x04, 4);
        }

        public uint Tckonl
        {
            get => BitConverter.ToUInt32(Data, 0x08);
            set => Array.Copy(BitConverter.GetBytes(value), 0, Data, 0x08, 4);
        }

        public uint Baud
        {
            get => BitConverter.ToUInt32(Data, 0x0C);
            set => Array.Copy(BitConverter.GetBytes(value), 0, Data, 0x0C, 4);
        }

        public int UserClass
        {
            get => BitConverter.ToInt32(Data, 0x10);
            set => Array.Copy(BitConverter.GetBytes(value), 0, Data, 0x10, 4);
        }

        public FarPtr Keys
        {
            get => FarPtr.FromUInt32(BitConverter.ToUInt32(Data, 0x14));
            set => Array.Copy(value.Data, 0, Data, 0x14, FarPtr.Size);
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

        public int Nazapc
        {
            get => BitConverter.ToInt32(Data, 0x34);
            set => Array.Copy(BitConverter.GetBytes(value), 0, Data, 0x34, 4);
        }

        public int Linlim
        {
            get => BitConverter.ToInt32(Data, 0x38);
            set => Array.Copy(BitConverter.GetBytes(value), 0, Data, 0x38, 4);
        }

        public int Lingo
        {
            get => BitConverter.ToInt32(Data, 0x3C);
            set => Array.Copy(BitConverter.GetBytes(value), 0, Data, 0x3C, 4);
        }

        public int Entstt
        {
            get => BitConverter.ToInt32(Data, 0x40);
            set => Array.Copy(BitConverter.GetBytes(value), 0, Data, 0x40, 4);
        }

        public FarPtr Clsptr
        {
            get => FarPtr.FromUInt32(BitConverter.ToUInt32(Data, 0x44));
            set => Array.Copy(value.Data, 0, Data, 0x44, FarPtr.Size);
        }

        public FarPtr Polrou
        {
            get => FarPtr.FromUInt32(BitConverter.ToUInt32(Data, 0x48));
            set => Array.Copy(value.Data, 0, Data, 0x48, FarPtr.Size);
        }

        public short Crdrat
        {
            get => BitConverter.ToInt16(Data, 0x4C);
            set => Array.Copy(BitConverter.GetBytes(value), 0, Data, 0x4C, 2);
        }

        public ushort Tspxt
        {
            get => BitConverter.ToUInt16(Data, 0x4E);
            set => Array.Copy(BitConverter.GetBytes(value), 0, Data, 0x4E, 2);
        }

        public byte Col
        {
            get => Data[0x50];
            set => Data[0x50] = value;
        }

        public byte Wid
        {
            get => Data[0x51];
            set => Data[0x51] = value;
        }

        public byte Ech
        {
            get => Data[0x52];
            set => Data[0x52] = value;
        }

        public byte Byecnt
        {
            get => Data[0x53];
            set => Data[0x53] = value;
        }

        public byte Lcstat
        {
            get => Data[0x54];
            set => Data[0x54] = value;
        }

        public static User32 FromUser(User u, ExtUser ext = null)
        {
            var user32 = new User32();
            user32.CopyFrom(u, ext);
            return user32;
        }

        /// <summary>
        ///     Updates only the fields that map from the 16-bit USER (and optional EXTUSR) struct,
        ///     leaving 32-bit-only pointers/fields (such as Keys) untouched.
        /// </summary>
        public void CopyFrom(User u, ExtUser ext = null)
        {
            Flags = u.Flags;
            // The 16-bit record holds at most 65535: keep a larger 32-bit value unless the session changed it
            if (Math.Min(Baud, ushort.MaxValue) != u.Baud)
                Baud = u.Baud;
            UserClass = u.UserClass;
            State = u.State;
            Substt = u.Substt;
            Lofstt = u.Lofstt;
            Usetmr = u.Usetmr;
            Minut4 = u.Minut4;
            Countr = u.Countr;
            Pfnacc = u.Pfnacc;
            Nazapc = u.Nazapc;
            Linlim = u.Linlim;
            Clsptr = u.Clsptr;
            Polrou = u.Polrou;
            Crdrat = u.Crdrat;
            Lcstat = u.lcstat;

            if (ext != null)
            {
                Lingo = ext.lingo;
                Entstt = ext.entstt;
                Col = ext.col;
                Wid = ext.wid;
                Ech = ext.ech;
                Byecnt = ext.byecnt;
                Tckrst = ext.tckrst;
                Tckonl = ext.tckonl;
                // ExtUser.tspxt is 1 byte while User32.Tspxt is 2 bytes: keep the high byte unless the low byte changed
                if ((byte)Tspxt != ext.tspxt)
                    Tspxt = ext.tspxt;
                // Only promote ext.baud when it matches u.Baud (clamped to ushort), so a newer session change to u.Baud isn't clobbered
                if (ext.baud != 0 && u.Baud == (ushort)Math.Min((uint)ext.baud, ushort.MaxValue))
                    Baud = (uint)ext.baud;
            }
        }

        public void CopyTo(User u, ExtUser ext = null)
        {
            u.Flags = Flags;
            u.Baud = (ushort)Math.Min(Baud, ushort.MaxValue);
            u.UserClass = (short)UserClass;
            u.State = (short)State;
            u.Substt = (short)Substt;
            u.Lofstt = (short)Lofstt;
            u.Usetmr = (short)Usetmr;
            u.Minut4 = (short)Minut4;
            u.Countr = (short)Countr;
            u.Pfnacc = (short)Pfnacc;
            u.Nazapc = (short)Nazapc;
            u.Linlim = (short)Linlim;
            u.Clsptr = Clsptr;
            u.Polrou = Polrou;
            u.Crdrat = Crdrat;
            u.lcstat = Lcstat;

            if (ext != null)
            {
                Array.Copy(BitConverter.GetBytes((short)Lingo), 0, ext.Data, 0, 2);
                ext.Data[2] = Col;
                ext.wid = Wid;
                ext.ech = Ech;
                Array.Copy(BitConverter.GetBytes((int)Baud), 0, ext.Data, 5, 4);
                ext.Data[9] = (byte)Tspxt;
                Array.Copy(BitConverter.GetBytes(Tckrst), 0, ext.Data, 10, 4);
                Array.Copy(BitConverter.GetBytes(Tckonl), 0, ext.Data, 14, 4);
                ext.Data[18] = Byecnt;
                Array.Copy(BitConverter.GetBytes((short)Entstt), 0, ext.Data, 19, 2);
            }
        }
    }
}
