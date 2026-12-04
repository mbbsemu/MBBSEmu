using MBBSEmu.Memory;
using System;

namespace MBBSEmu.HostProcess.Structs
{
    /// <summary>
    ///     Struct used to define entry points for a MajorBBS/Worldgroup Module
    /// </summary>
    public class ModuleStruct
    {
        public byte[] descrp;
        public FarPtr lonrou { get; set; }
        public FarPtr sttrou { get; set; }
        public FarPtr stsrou { get; set; }
        public FarPtr injrou { get; set; }
        public FarPtr lofrou { get; set; }
        public FarPtr huprou { get; set; }
        public FarPtr mcurou { get; set; }
        public FarPtr dlarou { get; set; }
        public FarPtr finrou { get; set; }

        public const ushort Size = 61;
        public const ushort Size32 = 64;
        public const ushort DESCRP_SIZE = 25;

        public static ushort GetSize(bool is32Bit) => is32Bit ? Size32 : Size;

        public static ModuleStruct From32Bit(ReadOnlySpan<byte> data)
        {
            var m = new ModuleStruct();
            m.descrp = data[..DESCRP_SIZE].ToArray();
            // 3 bytes padding after descrp[25] for 4-byte pointer alignment in Win32 PE32
            m.lonrou = FarPtr.FromUInt32(BitConverter.ToUInt32(data.Slice(28, 4)));
            m.sttrou = FarPtr.FromUInt32(BitConverter.ToUInt32(data.Slice(32, 4)));
            m.stsrou = FarPtr.FromUInt32(BitConverter.ToUInt32(data.Slice(36, 4)));
            m.injrou = FarPtr.FromUInt32(BitConverter.ToUInt32(data.Slice(40, 4)));
            m.lofrou = FarPtr.FromUInt32(BitConverter.ToUInt32(data.Slice(44, 4)));
            m.huprou = FarPtr.FromUInt32(BitConverter.ToUInt32(data.Slice(48, 4)));
            m.mcurou = FarPtr.FromUInt32(BitConverter.ToUInt32(data.Slice(52, 4)));
            m.dlarou = FarPtr.FromUInt32(BitConverter.ToUInt32(data.Slice(56, 4)));
            m.finrou = FarPtr.FromUInt32(BitConverter.ToUInt32(data.Slice(60, 4)));
            return m;
        }

        public byte[] To32BitData()
        {
            var buf = new byte[Size32];
            Array.Copy(descrp, 0, buf, 0, Math.Min(descrp.Length, DESCRP_SIZE));
            Array.Copy(lonrou.Data, 0, buf, 28, FarPtr.Size);
            Array.Copy(sttrou.Data, 0, buf, 32, FarPtr.Size);
            Array.Copy(stsrou.Data, 0, buf, 36, FarPtr.Size);
            Array.Copy(injrou.Data, 0, buf, 40, FarPtr.Size);
            Array.Copy(lofrou.Data, 0, buf, 44, FarPtr.Size);
            Array.Copy(huprou.Data, 0, buf, 48, FarPtr.Size);
            Array.Copy(mcurou.Data, 0, buf, 52, FarPtr.Size);
            Array.Copy(dlarou.Data, 0, buf, 56, FarPtr.Size);
            Array.Copy(finrou.Data, 0, buf, 60, FarPtr.Size);
            return buf;
        }

        private readonly byte[] _data = new byte[Size];

        public byte[] Data
        {
            get
            {

                Array.Copy(descrp, 0, _data, 0, descrp.Length);
                Array.Copy(lonrou.Data, 0, _data, 25, FarPtr.Size);
                Array.Copy(sttrou.Data, 0, _data, 29, FarPtr.Size);
                Array.Copy(stsrou.Data, 0, _data, 33, FarPtr.Size);
                Array.Copy(injrou.Data, 0, _data, 37, FarPtr.Size);
                Array.Copy(lofrou.Data, 0, _data, 41, FarPtr.Size);
                Array.Copy(huprou.Data, 0, _data, 45, FarPtr.Size);
                Array.Copy(mcurou.Data, 0, _data, 49, FarPtr.Size);
                Array.Copy(dlarou.Data, 0, _data, 53, FarPtr.Size);
                Array.Copy(finrou.Data, 0, _data, 57, FarPtr.Size);
                return _data;
            }
            set
            {
                var valueSpan = new ReadOnlySpan<byte>(value);
                descrp = valueSpan[..DESCRP_SIZE].ToArray();
                lonrou.FromSpan(valueSpan.Slice(25, FarPtr.Size));
                sttrou.FromSpan(valueSpan.Slice(29, FarPtr.Size));
                stsrou.FromSpan(valueSpan.Slice(33, FarPtr.Size));
                injrou.FromSpan(valueSpan.Slice(37, FarPtr.Size));
                lofrou.FromSpan(valueSpan.Slice(41, FarPtr.Size));
                huprou.FromSpan(valueSpan.Slice(45, FarPtr.Size));
                mcurou.FromSpan(valueSpan.Slice(49, FarPtr.Size));
                dlarou.FromSpan(valueSpan.Slice(53, FarPtr.Size));
                finrou.FromSpan(valueSpan.Slice(57, FarPtr.Size));
            }
        }

        public ModuleStruct()
        {
            descrp = new byte[DESCRP_SIZE];
            lonrou = new FarPtr();
            sttrou = new FarPtr();
            stsrou = new FarPtr();
            injrou = new FarPtr();
            lofrou = new FarPtr();
            huprou = new FarPtr();
            mcurou = new FarPtr();
            dlarou = new FarPtr();
            finrou = new FarPtr();
        }

        public ModuleStruct(ReadOnlySpan<byte> data) : this()
        {
            Data = data.ToArray();
        }
    }
}
