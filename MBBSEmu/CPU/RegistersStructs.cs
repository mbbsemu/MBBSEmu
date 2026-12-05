using Iced.Intel;
using MBBSEmu.Extensions;
using MBBSEmu.Memory;
using System;
using System.Runtime.InteropServices;
using System.Text;

namespace MBBSEmu.CPU
{
    /// <summary>
    ///     FPU registers as a struct.
    /// </summary>
    public struct FpuRegistersStruct
    {
        /// <summary>
        ///     The status word: exception flags (bits 0-5), condition codes C0-C3 and the stack top (bits 11-13).
        ///     A field, so the x87 operations (Float80) can record their flags in it directly.
        /// </summary>
        public ushort StatusWord;

        public ushort ControlWord { get; set; }

        public void SetFlag(EnumFpuStatusFlags statusFlag) => StatusWord = (ushort)(StatusWord | (ushort)statusFlag);

        public void ClearFlag(EnumFpuStatusFlags statusFlag) => StatusWord = (ushort)(StatusWord & ~(ushort)statusFlag);

        public byte GetStackTop() => (byte)((StatusWord >> 11) & 0x7);

        /// <summary>
        ///     Gets the FPU Rounding Control by getting the Rounding Control bits from the Control Word and convert it to a C# MidpointRounding enum
        /// </summary>
        public MidpointRounding GetRoundingControl()
        {
            var roundingControl = (ControlWord >> 10) & 0x3;
            return roundingControl switch
            {
                0 => MidpointRounding.ToEven,
                1 => MidpointRounding.ToNegativeInfinity,
                2 => MidpointRounding.ToPositiveInfinity,
                3 => MidpointRounding.ToZero,
                _ => throw new ArgumentOutOfRangeException()
            };
        }

        public void SetStackTop(byte value)
        {
            StatusWord &= unchecked((ushort)(~0x3800)); //Zero out the previous value
            StatusWord |= (ushort)((value & 0x7) << 11); //Write new one
        }

        /// <summary>
        ///     Returns the Pointer in the Stack Array for the Specified Index
        ///
        ///     Example: If there are three values in the FPU stack and ST(0) is FpuStack[3],
        ///              GetStackPointer(Registers.ST1) will return FpuStack[2] for the value of ST(1).
        /// </summary>
        /// <param name="register"></param>
        /// <returns></returns>
        public int GetStackPointer(Register register)
        {
            var registerOffset = register switch
            {
                Register.ST0 => 0,
                Register.ST1 => 1,
                Register.ST2 => 2,
                Register.ST3 => 3,
                Register.ST4 => 4,
                Register.ST5 => 5,
                Register.ST6 => 6,
                Register.ST7 => 7,
                _ => throw new Exception($"Unsupported FPU Register: {register}")
            };

            //Wrap around the circular 8-slot stack instead of going negative
            return (GetStackTop() - registerOffset) & 0x7;
        }

        public void PopStackTop()
        {
            var stackTop = GetStackTop();
            unchecked
            {
                stackTop--;
            }

            if (stackTop > 7)
                stackTop = 7;

            SetStackTop(stackTop);
        }

        public void PushStackTop()
        {
            var stackTop = GetStackTop();

            //If this causes the stack to overflow, set it back to the base (top) address
            unchecked
            {
                stackTop++;
            }

            if (stackTop > 7)
                stackTop = 0;

            SetStackTop(stackTop);
        }

        /// <summary>
        ///     Clears the exception flags, the stack fault, error summary and busy bits of the Status Word (FCLEX). The
        ///     Control Word, which holds the exception masks, is not changed.
        /// </summary>
        public void ClearExceptions()
        {
            StatusWord &= 0x7F00;
        }

        public static FpuRegistersStruct Create()
        {
            var t = new FpuRegistersStruct();
            t.ControlWord = 0x37F;
            t.StatusWord = 0;
            t.SetStackTop(7);
            return t;
        }
    }

    [StructLayout(LayoutKind.Explicit)]
    public struct CpuRegistersStruct
    {
        public static CpuRegistersStruct Create()
        {
            var t = new CpuRegistersStruct();
            t.Fpu.ControlWord = 0x37F;
            t.Fpu.StatusWord = 0;
            t.Fpu.SetStackTop(7);
            return t;
        }

        [FieldOffset(0)]
        public uint EAX;

        [FieldOffset(0)]
        public ushort AX;

        [FieldOffset(1)]
        public byte AH;

        [FieldOffset(0)]
        public byte AL;

        // EBX
        [FieldOffset(4)]
        public uint EBX;

        [FieldOffset(4)]
        public ushort BX;

        [FieldOffset(5)]
        public byte BH;

        [FieldOffset(4)]
        public byte BL;

        // ECX
        [FieldOffset(8)]
        public uint ECX;

        [FieldOffset(8)]
        public ushort CX;

        [FieldOffset(9)]
        public byte CH;

        [FieldOffset(8)]
        public byte CL;

        // EDX
        [FieldOffset(12)]
        public uint EDX;

        [FieldOffset(12)]
        public ushort DX;

        [FieldOffset(13)]
        public byte DH;

        [FieldOffset(12)]
        public byte DL;

        // ESP
        [FieldOffset(16)]
        public uint ESP;

        [FieldOffset(16)]
        public ushort SP;

        // EBP
        [FieldOffset(20)]
        public uint EBP;

        [FieldOffset(20)]
        public ushort BP;

        // ESI
        [FieldOffset(24)]
        public uint ESI;

        [FieldOffset(24)]
        public ushort SI;

        // EDI
        [FieldOffset(28)]
        public uint EDI;

        [FieldOffset(28)]
        public ushort DI;

        [FieldOffset(32)]
        public ushort DS;
        [FieldOffset(34)]
        public ushort ES;
        [FieldOffset(36)]
        public ushort SS;
        [FieldOffset(38)]
        public ushort CS;
        [FieldOffset(40)]
        public uint EIP;
        [FieldOffset(40)]
        public ushort IP;

        [FieldOffset(44)]
        public bool CarryFlag;
        [FieldOffset(45)]
        public bool SignFlag;
        [FieldOffset(46)]
        public bool OverflowFlag;
        [FieldOffset(47)]
        public bool ZeroFlag;
        [FieldOffset(48)]
        public bool DirectionFlag;
        [FieldOffset(49)]
        public bool AuxiliaryCarryFlag;
        [FieldOffset(50)]
        public bool InterruptFlag;
        [FieldOffset(51)]
        public bool Halt;

        [FieldOffset(52)]
        public FpuRegistersStruct Fpu;
        [FieldOffset(56)]
        public bool ParityFlag;
        [FieldOffset(58)]
        public ushort FS;
        [FieldOffset(60)]
        public ushort GS;
        [FieldOffset(64)]
        public uint EFlagsHigh;

        public ushort F()
        {
            ushort f = 0;

            if (CarryFlag) f |= (ushort)EnumFlags.CF;
            if (OverflowFlag) f |= (ushort)EnumFlags.OF;
            if (AuxiliaryCarryFlag) f |= (ushort)EnumFlags.AF;
            if (DirectionFlag) f |= (ushort)EnumFlags.DF;
            if (SignFlag) f |= (ushort)EnumFlags.SF;
            if (ZeroFlag) f |= (ushort)EnumFlags.ZF;
            if (InterruptFlag) f |= (ushort)EnumFlags.IF;
            if (ParityFlag) f |= (ushort)EnumFlags.PF;

            return f;
        }

        public uint EF() => F();

        /// <summary>
        ///     EFLAGS for the 32-bit core, including the modifiable AC (bit 18) and ID (bit 21) bits. Only CpuCore32 uses
        ///     these: it implements CPUID, so letting software toggle ID is correct there, while the 16-bit core (no CPUID)
        ///     must keep ID fixed so CPUID detection fails as on a pre-CPUID processor.
        /// </summary>
        public uint EF32() => F() | EFlagsHigh;

        public void SetF(ushort flags)
        {
            CarryFlag = flags.IsFlagSet((ushort)EnumFlags.CF);
            OverflowFlag = flags.IsFlagSet((ushort)EnumFlags.OF);
            AuxiliaryCarryFlag = flags.IsFlagSet((ushort)EnumFlags.AF);
            DirectionFlag = flags.IsFlagSet((ushort)EnumFlags.DF);
            SignFlag = flags.IsFlagSet((ushort)EnumFlags.SF);
            ZeroFlag = flags.IsFlagSet((ushort)EnumFlags.ZF);
            InterruptFlag = flags.IsFlagSet((ushort)EnumFlags.IF);
            ParityFlag = flags.IsFlagSet((ushort)EnumFlags.PF);
        }

        public void SetEF(uint flags) => SetF((ushort)flags);

        /// <summary>
        ///     Sets EFLAGS for the 32-bit core, keeping the modifiable AC and ID bits (see <see cref="EF32"/>)
        /// </summary>
        public void SetEF32(uint flags)
        {
            SetF((ushort)flags);
            EFlagsHigh = flags & 0x00240000u;
        }

        /// <summary>
        ///     Gets Value based on the specified Register
        /// </summary>
        /// <param name="register"></param>
        /// <returns></returns>
        public ushort GetValue(Register register)
        {
            return register switch
            {
                Register.AX => AX,
                Register.AL => AL,
                Register.AH => AH,
                Register.CL => CL,
                Register.DL => DL,
                Register.BL => BL,
                Register.CH => CH,
                Register.DH => DH,
                Register.BH => BH,
                Register.CX => CX,
                Register.DX => DX,
                Register.BX => BX,
                Register.SP => SP,
                Register.BP => BP,
                Register.SI => SI,
                Register.DI => DI,
                Register.ES => ES,
                Register.CS => CS,
                Register.SS => SS,
                Register.DS => DS,
                Register.EIP => IP,
                _ => throw new ArgumentOutOfRangeException(nameof(register), register, null)
            };
        }

        public uint GetValue32(Register register)
        {
            return register switch
            {
                Register.EAX => EAX,
                Register.EBX => EBX,
                Register.ECX => ECX,
                Register.EDX => EDX,
                Register.ESP => ESP,
                Register.EBP => EBP,
                Register.EDI => EDI,
                Register.ESI => ESI,
                Register.EIP => EIP,
                _ => throw new ArgumentOutOfRangeException(nameof(register), register, null)
            };
        }

        /// <summary>
        ///     Sets the specified Register to the specified 8-bit value
        /// </summary>
        /// <param name="register"></param>
        /// <param name="value"></param>
        public void SetValue(Register register, byte value)
        {
            switch (register)
            {
                case Register.AL:
                    AL = value;
                    break;
                case Register.AH:
                    AH = value;
                    break;
                case Register.BH:
                    BH = value;
                    break;
                case Register.BL:
                    BL = value;
                    break;
                case Register.CH:
                    CH = value;
                    break;
                case Register.CL:
                    CL = value;
                    break;
                case Register.DH:
                    DH = value;
                    break;
                case Register.DL:
                    DL = value;
                    break;
                default:
                    SetValue(register, (ushort)value);
                    break;
            }
        }

        /// <summary>
        ///     Sets the specified Register to the specified 16-bit value
        /// </summary>
        /// <param name="register"></param>
        /// <param name="value"></param>
        public void SetValue(Register register, ushort value)
        {
            switch (register)
            {
                case Register.AX:
                    AX = value;
                    break;
                case Register.CX:
                    CX = value;
                    break;
                case Register.DX:
                    DX = value;
                    break;
                case Register.BX:
                    BX = value;
                    break;
                case Register.SP:
                    SP = value;
                    break;
                case Register.BP:
                    BP = value;
                    break;
                case Register.SI:
                    SI = value;
                    break;
                case Register.DI:
                    DI = value;
                    break;
                case Register.ES:
                    ES = value;
                    break;
                case Register.CS:
                    CS = value;
                    break;
                case Register.SS:
                    SS = value;
                    break;
                case Register.DS:
                    DS = value;
                    break;
                case Register.EIP:
                    IP = value;
                    break;
                default:
                    SetValue(register, (uint)value);
                    break;
            }
        }

        /// <summary>
        ///     Sets the specified Register to the specified 32-bit value
        /// </summary>
        /// <param name="register"></param>
        /// <param name="value"></param>
        public void SetValue(Register register, uint value)
        {
            switch (register)
            {
                case Register.EAX:
                    EAX = value;
                    break;
                case Register.EBX:
                    EBX = value;
                    break;
                case Register.ECX:
                    ECX = value;
                    break;
                case Register.EDX:
                    EDX = value;
                    break;
                case Register.ESP:
                    ESP = value;
                    break;
                case Register.EBP:
                    EBP = value;
                    break;
                case Register.ESI:
                    ESI = value;
                    break;
                case Register.EDI:
                    EDI = value;
                    break;
                case Register.EIP:
                    EIP = value;
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(register), register, null);
            }
        }

        /// <summary>
        ///     Returns a 32-bit long from DX:AX
        /// </summary>
        public int GetLong() => DX << 16 | AX;

        /// <summary>
        ///     Returns a FarPtr from DX:AX
        /// </summary>
        public FarPtr GetPointer() => new FarPtr(segment: DX, offset: AX);

        public void SetPointer(FarPtr ptr)
        {
            DX = ptr.Segment;
            AX = ptr.Offset;
        }

        /// <summary>
        ///     Sets all Register values to Zero
        /// </summary>
        public void Zero()
        {
            EAX = 0;
            EBX = 0;
            ECX = 0;
            EDX = 0;
            ESI = 0;
            EDI = 0;
            ESP = 0;
            EBP = 0;
            EIP = 0;
            CS = 0;
            DS = 0;
            ES = 0;
            SS = 0;
            FS = 0;
            GS = 0;
            EFlagsHigh = 0;
            Fpu.ControlWord = 0x37F;
            Fpu.StatusWord = 0;
            Fpu.SetStackTop(7);
        }

        /// <summary>
        ///     Returns a DOS.H compatible struct for register values (WORDREGS, BYTEREGS)
        /// </summary>
        /// <returns></returns>
        public ReadOnlySpan<byte> ToRegs()
        {
            var output = new byte[16];
            Array.Copy(BitConverter.GetBytes(AX), 0, output, 0, 2);
            Array.Copy(BitConverter.GetBytes(BX), 0, output, 2, 2);
            Array.Copy(BitConverter.GetBytes(CX), 0, output, 4, 2);
            Array.Copy(BitConverter.GetBytes(DX), 0, output, 6, 2);
            Array.Copy(BitConverter.GetBytes(SI), 0, output, 8, 2);
            Array.Copy(BitConverter.GetBytes(DI), 0, output, 10, 2);
            Array.Copy(BitConverter.GetBytes(CarryFlag ? 1 : 0), 0, output, 12, 2);
            Array.Copy(BitConverter.GetBytes(F()), 0, output, 14, 2);
            return output;
        }

        /// <summary>
        ///     Loads this CpuRegisters instance with values from a DOS.H compatible struct for register values
        /// </summary>
        /// <param name="regs"></param>
        public void FromRegs(ReadOnlySpan<byte> regs)
        {
            AX = BitConverter.ToUInt16(regs.Slice(0, 2));
            BX = BitConverter.ToUInt16(regs.Slice(2, 2));
            CX = BitConverter.ToUInt16(regs.Slice(4, 2));
            DX = BitConverter.ToUInt16(regs.Slice(6, 2));
            SI = BitConverter.ToUInt16(regs.Slice(8, 2));
            DI = BitConverter.ToUInt16(regs.Slice(10, 2));
            SetF(BitConverter.ToUInt16(regs.Slice(14, 2)));
        }

        /// <summary>
        ///     Override of .ToString() to display all register values
        /// </summary>
        /// <returns></returns>
        public override string ToString()
        {
            var output = new StringBuilder();

            output.Append($"AX={this.AX:X4}  ");
            output.Append($"BX={this.BX:X4}  ");
            output.Append($"CX={this.CX:X4}  ");
            output.Append($"DX={this.DX:X4}  ");
            output.Append($"CS={this.CS:X4}  ");
            output.Append($"DS={this.DS:X4}  ");
            output.AppendLine($"ES={this.ES:X4} ");
            output.Append($"SI={this.SI:X4}  ");
            output.Append($"DI={this.DI:X4}  ");
            output.Append($"SS={this.SS:X4}  ");
            output.Append($"IP={this.IP:X4}  ");
            output.Append($"SP={this.SP:X4}  ");
            output.AppendLine($"BP={this.BP:X4} ");
            output.Append("F=");
            output.Append(this.CarryFlag ? "C" : "c");
            output.Append(this.ParityFlag ? "P" : "p");
            output.Append(this.ZeroFlag ? "Z" : "z");
            output.Append(this.SignFlag ? "S" : "s");
            output.Append(this.OverflowFlag ? "O" : "o");

            return output.ToString();
        }
    }
}
