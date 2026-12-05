using MBBSEmu.Memory;
using System.Runtime.CompilerServices;

namespace MBBSEmu.CPU
{
    /// <summary>
    ///     Raw-byte fast path for CpuCore32.
    ///
    ///     <see cref="ExecuteFast"/> decodes and executes the hot 32-bit integer opcodes that compilers emit (MOV, LEA,
    ///     ALU, INC/DEC, PUSH/POP, CALL/RET/JMP/Jcc, shifts, IMUL, MOVZX/MOVSX, SETcc, CMOVcc, TEST/NOT/NEG) directly
    ///     from the code page, with the general purpose registers held in a local array in x86 encoding order.
    ///
    ///     Anything else (prefixes, FPU/SSE, string ops, MUL/DIV, an instruction within 15 bytes of a 64KB page end,
    ///     an unmapped or thunk EIP, the halt sentinel) stops the loop with the registers written back and EIP on
    ///     that instruction, and <see cref="Run(long)"/> executes it with the Iced-decoded <see cref="Tick"/>.
    ///     Flag and result semantics come from the same helpers Tick uses (ExecAlu*, ExecShift*, ExecImul32), so the
    ///     two paths cannot diverge. A case must not change any state before it's certain it will complete.
    /// </summary>
    public unsafe partial class CpuCore32
    {
        private byte** _pages;

        /// <summary>
        ///     Caches the flat memory's pinned page pointer table, which the fast path reads code bytes through
        /// </summary>
        private void InitializeFastPath() => _pages = _memory.GetSegmentPointerTable();

        /// <summary>
        ///     Runs up to maxInstructions, or until the CPU halts
        /// </summary>
        public void Run(long maxInstructions)
        {
            long executed = 0;
            while (!Registers.Halt && executed < maxInstructions)
            {
                if (_pages != null)
                {
                    // Entering ExecuteFast costs a register load/store, so runs of instructions it never handles
                    // (x87, SSE, prefixed) go straight to Tick
                    var eip = Registers.EIP;
                    var page = _pages[eip >> 16];
                    if (page != null && (eip & 0xFFFF) <= 0xFFF0 && FastFirstByte[page[eip & 0xFFFF]])
                    {
                        executed += ExecuteFast(maxInstructions - executed);
                        if (Registers.Halt || executed >= maxInstructions)
                            break;
                    }
                }

                Tick();
                executed++;
            }
        }

        /// <summary>
        ///     First opcode bytes ExecuteFast handles (for some or all of their forms)
        /// </summary>
        private static readonly bool[] FastFirstByte = CreateFastFirstByteTable();

        private static bool[] CreateFastFirstByteTable()
        {
            var t = new bool[256];
            for (var aluOp = 0; aluOp < 8; aluOp++)
                for (var form = 0; form < 6; form++)
                    t[aluOp * 8 + form] = true;
            for (var op = 0x40; op <= 0x5F; op++) t[op] = true; // INC/DEC/PUSH/POP r32
            for (var op = 0x70; op <= 0x7F; op++) t[op] = true; // Jcc rel8
            for (var op = 0xB0; op <= 0xBF; op++) t[op] = true; // MOV r, imm
            foreach (var op in new[] { 0x0F, 0x68, 0x69, 0x6A, 0x6B, 0x80, 0x81, 0x83, 0x84, 0x85, 0x86, 0x87, 0x88, 0x89, 0x8A,
                         0x8B, 0x8D, 0x8F, 0x90, 0x98, 0x99, 0xA0, 0xA1, 0xA2, 0xA3, 0xA8, 0xA9, 0xC0, 0xC1, 0xC2, 0xC3, 0xC6,
                         0xC7, 0xC9, 0xD0, 0xD1, 0xD2, 0xD3, 0xE8, 0xE9, 0xEB, 0xF6, 0xF7, 0xFE, 0xFF,
                         0xD8, 0xD9, 0xDA, 0xDB, 0xDC, 0xDD, 0xDE, 0xDF })
                t[op] = true;
            return t;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static byte* Reg8(uint* g, int index) => (byte*)(g + (index & 3)) + (index >> 2);

        /// <summary>
        ///     Evaluates x86 condition code cc (0-15: O, NO, B, AE, E, NE, BE, A, S, NS, P, NP, L, GE, LE, G)
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool Condition(int cc)
        {
            bool result = (cc >> 1) switch
            {
                0 => Registers.OverflowFlag,
                1 => Registers.CarryFlag,
                2 => Registers.ZeroFlag,
                3 => Registers.CarryFlag || Registers.ZeroFlag,
                4 => Registers.SignFlag,
                5 => Registers.ParityFlag,
                6 => Registers.SignFlag != Registers.OverflowFlag,
                _ => Registers.ZeroFlag || Registers.SignFlag != Registers.OverflowFlag
            };
            return result ^ ((cc & 1) != 0);
        }

        /// <summary>
        ///     Computes a 32-bit ModR/M (+SIB, +displacement) effective address; modrm must be a memory form (mod != 3)
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static uint Ea32(byte* c, ref int p, uint* g, byte modrm)
        {
            var mod = modrm >> 6;
            var rm = modrm & 7;
            uint ea;

            if (rm == 4)
            {
                var sib = c[p++];
                var index = (sib >> 3) & 7;
                var baseReg = sib & 7;
                ea = index == 4 ? 0 : g[index] << (sib >> 6);
                if (baseReg == 5 && mod == 0)
                {
                    ea += Unsafe.ReadUnaligned<uint>(c + p);
                    p += 4;
                }
                else
                {
                    ea += g[baseReg];
                }
            }
            else if (rm == 5 && mod == 0)
            {
                ea = Unsafe.ReadUnaligned<uint>(c + p);
                p += 4;
                return ea;
            }
            else
            {
                ea = g[rm];
            }

            if (mod == 1)
            {
                ea += (uint)(sbyte)c[p++];
            }
            else if (mod == 2)
            {
                ea += Unsafe.ReadUnaligned<uint>(c + p);
                p += 4;
            }

            return ea;
        }

        /// <summary>
        ///     Physical FpuStack index of ST(i)
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private int St(int i) => (Registers.Fpu.GetStackTop() - i) & 7;

        /// <summary>
        ///     Maps the ModR/M reg field of a D8/DC memory or D8 register arithmetic form to an FpuArith kind
        ///     (0=add, 1=sub, 2=subr, 3=mul, 4=div, 5=divr); 2 and 3 (FCOM/FCOMP) return -1
        /// </summary>
        private static readonly int[] X87ArithKind = { 0, 3, -1, -1, 1, 2, 4, 5 };

        /// <summary>
        ///     DC/DE register forms (ST(i) = ST(i) op ST(0)) swap SUB/SUBR and DIV/DIVR relative to D8
        /// </summary>
        private static readonly int[] X87ArithKindReversed = { 0, 3, -1, -1, 2, 1, 5, 4 };

        /// <summary>
        ///     Executes one x87 instruction (opcode D8-DF at c[0], p = 1) for the forms compilers commonly emit: loads and
        ///     stores of float/double/int16/32/64, arithmetic with float, double, int16 and int32 memory operands and
        ///     with register operands (and the -P forms), FICOM/FICOMP,
        ///     FCOM/FCOMP/FCOMPP/FCOMI/FUCOMI(P), FXCH, FCHS, FABS, FLD1, FLDZ, FLDCW, FNSTCW and FNSTSW.
        ///     Returns false, without changing any state, for anything else so Tick handles it.
        ///     Semantics come from the helpers Tick uses (FpuPush, FpuArith, FpuCompare, FpuStore*).
        /// </summary>
        private bool ExecX87(byte* c, ref int p, uint* g, byte op)
        {
            var modrm = c[p];
            var sub = (modrm >> 3) & 7;
            var mem = _memory;

            if (modrm < 0xC0)
            {
                switch (op)
                {
                    case 0xD8: // arith m32
                    case 0xDC: // arith m64
                    case 0xDA: // integer arith m32 (FIADD, FIMUL, FICOM, FICOMP, FISUB, FISUBR, FIDIV, FIDIVR)
                    case 0xDE: // integer arith m16
                        break;
                    case 0xD9: // FLD m32, FST m32, FSTP m32, FLDCW, FNSTCW
                        if (sub != 0 && sub != 2 && sub != 3 && sub != 5 && sub != 7) return false;
                        break;
                    case 0xDB: // FILD m32, FIST m32, FISTP m32
                        if (sub != 0 && sub != 2 && sub != 3) return false;
                        break;
                    case 0xDD: // FLD m64, FST m64, FSTP m64, FNSTSW m16
                        if (sub != 0 && sub != 2 && sub != 3 && sub != 7) return false;
                        break;
                    case 0xDF: // FILD m16, FISTP m16, FILD m64, FISTP m64
                        if (sub != 0 && sub != 3 && sub != 5 && sub != 7) return false;
                        break;
                    default:
                        return false;
                }

                p++;
                var ea = Ea32(c, ref p, g, modrm);
                switch (op)
                {
                    case 0xD8:
                    case 0xDC:
                    case 0xDA:
                    case 0xDE:
                    {
                        var memDenormal = false;
                        var b = op switch
                        {
                            0xD8 => Float80.FromSingle(mem.GetDWord32(ea), out memDenormal),
                            0xDC => Float80.FromDouble(mem.GetQWord32(ea), out memDenormal),
                            0xDA => Float80.FromInt64((int)mem.GetDWord32(ea)),
                            _ => Float80.FromInt64((short)mem.GetWord32(ea))
                        };
                        var st0 = St(0);
                        if (sub == 2 || sub == 3)
                            FpuCompare(FpuStack[st0], b, sub == 3 ? 1 : 0, setEflags: false, unordered: false, memoryOperandDenormal: memDenormal);
                        else
                            FpuArith(X87ArithKind[sub], st0, FpuStack[st0], b, memDenormal);
                        return true;
                    }
                    case 0xD9:
                        switch (sub)
                        {
                            case 0:
                            {
                                var bits = mem.GetDWord32(ea);
                                FpuPush(Float80.FromSingle(bits, ref Registers.Fpu.StatusWord));
                                break;
                            }
                            case 2: FpuStoreSingle(ea, FpuStack[St(0)]); break;
                            case 3: FpuStoreSingle(ea, FpuStack[St(0)]); Registers.Fpu.PopStackTop(); break;
                            case 5: Registers.Fpu.ControlWord = mem.GetWord32(ea); break;
                            default: mem.SetWord32(ea, Registers.Fpu.ControlWord); break;
                        }
                        return true;
                    case 0xDB:
                        switch (sub)
                        {
                            case 0: FpuPush(Float80.FromInt64((int)mem.GetDWord32(ea))); break;
                            case 2: FpuStoreInt32(ea, FpuStack[St(0)]); break;
                            default: FpuStoreInt32(ea, FpuStack[St(0)]); Registers.Fpu.PopStackTop(); break;
                        }
                        return true;
                    case 0xDD:
                        switch (sub)
                        {
                            case 0:
                            {
                                var bits = mem.GetQWord32(ea);
                                FpuPush(Float80.FromDouble(bits, ref Registers.Fpu.StatusWord));
                                break;
                            }
                            case 2: FpuStoreDouble(ea, FpuStack[St(0)]); break;
                            case 3: FpuStoreDouble(ea, FpuStack[St(0)]); Registers.Fpu.PopStackTop(); break;
                            default: mem.SetWord32(ea, Registers.Fpu.StatusWord); break;
                        }
                        return true;
                    default: // 0xDF
                        switch (sub)
                        {
                            case 0: FpuPush(Float80.FromInt64((short)mem.GetWord32(ea))); break;
                            case 3: FpuStoreInt16(ea, FpuStack[St(0)]); Registers.Fpu.PopStackTop(); break;
                            case 5: FpuPush(Float80.FromInt64((long)mem.GetQWord32(ea))); break;
                            default: FpuStoreInt64(ea, FpuStack[St(0)]); Registers.Fpu.PopStackTop(); break;
                        }
                        return true;
                }
            }

            // Register forms
            var i = modrm & 7;
            switch (op)
            {
                case 0xD8: // ST(0) = ST(0) op ST(i); FCOM/FCOMP ST(i)
                {
                    p++;
                    var st0 = St(0);
                    if (sub == 2 || sub == 3)
                        FpuCompare(FpuStack[st0], FpuStack[St(i)], sub == 3 ? 1 : 0, setEflags: false);
                    else
                        FpuArith(X87ArithKind[sub], st0, FpuStack[st0], FpuStack[St(i)]);
                    return true;
                }
                case 0xDC: // ST(i) = ST(i) op ST(0)
                case 0xDE: // ...and pop; DE D9 = FCOMPP
                {
                    if (op == 0xDE && modrm == 0xD9)
                    {
                        p++;
                        FpuCompare(FpuStack[St(0)], FpuStack[St(1)], 2, setEflags: false);
                        return true;
                    }
                    if (sub == 2 || sub == 3)
                        return false;
                    p++;
                    var sti = St(i);
                    FpuArith(X87ArithKindReversed[sub], sti, FpuStack[sti], FpuStack[St(0)]);
                    if (op == 0xDE)
                        Registers.Fpu.PopStackTop();
                    return true;
                }
                case 0xD9:
                    switch (modrm)
                    {
                        case >= 0xC0 and <= 0xC7: // FLD ST(i)
                        {
                            p++;
                            FpuPush(FpuStack[St(i)]);
                            return true;
                        }
                        case >= 0xC8 and <= 0xCF: // FXCH ST(i)
                        {
                            p++;
                            int a = St(0), b = St(i);
                            (FpuStack[a], FpuStack[b]) = (FpuStack[b], FpuStack[a]);
                            return true;
                        }
                        case 0xE0: // FCHS
                        {
                            p++;
                            var st0 = St(0);
                            FpuStack[st0] = FpuStack[st0].Negate();
                            return true;
                        }
                        case 0xE1: // FABS
                        {
                            p++;
                            var st0 = St(0);
                            FpuStack[st0] = FpuStack[st0].Abs();
                            return true;
                        }
                        case 0xE8: p++; FpuPush(Float80.One); return true;  // FLD1
                        case 0xEE: p++; FpuPush(Float80.Zero); return true; // FLDZ
                        default: return false;
                    }
                case 0xDD: // FST ST(i) / FSTP ST(i)
                    if (sub != 2 && sub != 3)
                        return false;
                    p++;
                    FpuStack[St(i)] = FpuStack[St(0)];
                    if (sub == 3)
                        Registers.Fpu.PopStackTop();
                    return true;
                case 0xDB: // FUCOMI / FCOMI ST, ST(i)
                    if (sub != 5 && sub != 6)
                        return false;
                    p++;
                    FpuCompare(FpuStack[St(0)], FpuStack[St(i)], 0, setEflags: true, unordered: sub == 5);
                    return true;
                case 0xDF: // FNSTSW AX; FUCOMIP / FCOMIP ST, ST(i)
                    if (modrm == 0xE0)
                    {
                        p++;
                        *(ushort*)g = Registers.Fpu.StatusWord;
                        return true;
                    }
                    if (sub != 5 && sub != 6)
                        return false;
                    p++;
                    FpuCompare(FpuStack[St(0)], FpuStack[St(i)], 1, setEflags: true, unordered: sub == 5);
                    return true;
                default: // DA register forms (FCMOVcc, FUCOMPP)
                    return false;
            }
        }

        /// <summary>
        ///     Executes instructions from raw code bytes until one needs the decoded path, the CPU halts, or maxInstructions
        ///     have run. Returns the number executed; registers, EIP and InstructionCounter are written back on exit,
        ///     including when an exception (e.g. an unmapped memory access) escapes, with EIP on the faulting instruction.
        /// </summary>
        // No AggressiveOptimization (it opts out of tiering and Dynamic PGO, per MBBSEmu/CLAUDE.md); A/B benchmarks of
        // ExecuteFast with and without it measured no difference
        private long ExecuteFast(long maxInstructions)
        {
            var pages = _pages;
            var mem = _memory;

            uint* g = stackalloc uint[8];
            g[0] = Registers.EAX;
            g[1] = Registers.ECX;
            g[2] = Registers.EDX;
            g[3] = Registers.EBX;
            g[4] = Registers.ESP;
            g[5] = Registers.EBP;
            g[6] = Registers.ESI;
            g[7] = Registers.EDI;

            var eip = Registers.EIP;
            long n = 0;

            try
            {
                while (n < maxInstructions)
                {
                    var page = pages[eip >> 16];
                    var off = eip & 0xFFFF;
                    if (page == null || off > 0xFFF0)
                        break;

                    var c = page + off;
                    var p = 1;
                    var op = c[0];
                    byte modrm;
                    uint ea, v32;
                    byte v8;
                    int reg;

                    switch (op)
                    {
                        // ===== ALU: ADD OR ADC SBB AND SUB XOR CMP =====
                        case 0x00: case 0x08: case 0x10: case 0x18: case 0x20: case 0x28: case 0x30: case 0x38: // r/m8, r8
                        {
                            var alu = op >> 3;
                            modrm = c[p++];
                            v8 = *Reg8(g, (modrm >> 3) & 7);
                            if (modrm >= 0xC0)
                            {
                                var d = Reg8(g, modrm & 7);
                                var r = ExecAlu8(alu, *d, v8);
                                if (alu != 7) *d = r;
                            }
                            else
                            {
                                ea = Ea32(c, ref p, g, modrm);
                                var r = ExecAlu8(alu, mem.GetByte32(ea), v8);
                                if (alu != 7) mem.SetByte32(ea, r);
                            }
                            break;
                        }
                        case 0x01: case 0x09: case 0x11: case 0x19: case 0x21: case 0x29: case 0x31: case 0x39: // r/m32, r32
                        {
                            var alu = op >> 3;
                            modrm = c[p++];
                            v32 = g[(modrm >> 3) & 7];
                            if (modrm >= 0xC0)
                            {
                                var r = ExecAlu32(alu, g[modrm & 7], v32);
                                if (alu != 7) g[modrm & 7] = r;
                            }
                            else
                            {
                                ea = Ea32(c, ref p, g, modrm);
                                var r = ExecAlu32(alu, mem.GetDWord32(ea), v32);
                                if (alu != 7) mem.SetDWord32(ea, r);
                            }
                            break;
                        }
                        case 0x02: case 0x0A: case 0x12: case 0x1A: case 0x22: case 0x2A: case 0x32: case 0x3A: // r8, r/m8
                        {
                            var alu = op >> 3;
                            modrm = c[p++];
                            if (modrm >= 0xC0)
                                v8 = *Reg8(g, modrm & 7);
                            else
                                v8 = mem.GetByte32(Ea32(c, ref p, g, modrm));
                            var d = Reg8(g, (modrm >> 3) & 7);
                            var r = ExecAlu8(alu, *d, v8);
                            if (alu != 7) *d = r;
                            break;
                        }
                        case 0x03: case 0x0B: case 0x13: case 0x1B: case 0x23: case 0x2B: case 0x33: case 0x3B: // r32, r/m32
                        {
                            var alu = op >> 3;
                            modrm = c[p++];
                            if (modrm >= 0xC0)
                                v32 = g[modrm & 7];
                            else
                                v32 = mem.GetDWord32(Ea32(c, ref p, g, modrm));
                            reg = (modrm >> 3) & 7;
                            var r = ExecAlu32(alu, g[reg], v32);
                            if (alu != 7) g[reg] = r;
                            break;
                        }
                        case 0x04: case 0x0C: case 0x14: case 0x1C: case 0x24: case 0x2C: case 0x34: case 0x3C: // AL, imm8
                        {
                            var alu = op >> 3;
                            var r = ExecAlu8(alu, (byte)g[0], c[p++]);
                            if (alu != 7) *(byte*)g = r;
                            break;
                        }
                        case 0x05: case 0x0D: case 0x15: case 0x1D: case 0x25: case 0x2D: case 0x35: case 0x3D: // EAX, imm32
                        {
                            var alu = op >> 3;
                            var r = ExecAlu32(alu, g[0], Unsafe.ReadUnaligned<uint>(c + p));
                            p += 4;
                            if (alu != 7) g[0] = r;
                            break;
                        }

                        // ===== INC / DEC r32 (CF preserved) =====
                        case 0x40: case 0x41: case 0x42: case 0x43: case 0x44: case 0x45: case 0x46: case 0x47:
                        {
                            var cf = Registers.CarryFlag;
                            g[op & 7] = ExecAlu32(0, g[op & 7], 1);
                            Registers.CarryFlag = cf;
                            break;
                        }
                        case 0x48: case 0x49: case 0x4A: case 0x4B: case 0x4C: case 0x4D: case 0x4E: case 0x4F:
                        {
                            var cf = Registers.CarryFlag;
                            g[op & 7] = ExecAlu32(5, g[op & 7], 1);
                            Registers.CarryFlag = cf;
                            break;
                        }

                        // ===== PUSH / POP =====
                        case 0x50: case 0x51: case 0x52: case 0x53: case 0x54: case 0x55: case 0x56: case 0x57:
                            v32 = g[op & 7];
                            mem.SetDWord32(g[4] - 4, v32);
                            g[4] -= 4;
                            break;
                        case 0x58: case 0x59: case 0x5A: case 0x5B: case 0x5C: case 0x5D: case 0x5E: case 0x5F:
                            v32 = mem.GetDWord32(g[4]);
                            g[4] += 4;
                            g[op & 7] = v32;
                            break;
                        case 0x68: // PUSH imm32
                            mem.SetDWord32(g[4] - 4, Unsafe.ReadUnaligned<uint>(c + p));
                            g[4] -= 4;
                            p += 4;
                            break;
                        case 0x6A: // PUSH imm8 (sign-extended)
                            mem.SetDWord32(g[4] - 4, (uint)(sbyte)c[p++]);
                            g[4] -= 4;
                            break;

                        // ===== IMUL r32, r/m32, imm =====
                        case 0x69:
                        case 0x6B:
                            modrm = c[p++];
                            v32 = modrm >= 0xC0 ? g[modrm & 7] : mem.GetDWord32(Ea32(c, ref p, g, modrm));
                            int imm;
                            if (op == 0x69)
                            {
                                imm = Unsafe.ReadUnaligned<int>(c + p);
                                p += 4;
                            }
                            else
                            {
                                imm = (sbyte)c[p++];
                            }
                            g[(modrm >> 3) & 7] = ExecImul32((int)v32, imm);
                            break;

                        // ===== Jcc rel8 =====
                        case 0x70: case 0x71: case 0x72: case 0x73: case 0x74: case 0x75: case 0x76: case 0x77:
                        case 0x78: case 0x79: case 0x7A: case 0x7B: case 0x7C: case 0x7D: case 0x7E: case 0x7F:
                            eip += 2;
                            if (Condition(op & 0xF))
                                eip += (uint)(sbyte)c[1];
                            n++;
                            continue;

                        // ===== Group 1: ALU r/m, imm =====
                        case 0x80:
                            modrm = c[p++];
                            if (modrm >= 0xC0)
                            {
                                var d = Reg8(g, modrm & 7);
                                var alu = (modrm >> 3) & 7;
                                var r = ExecAlu8(alu, *d, c[p++]);
                                if (alu != 7) *d = r;
                            }
                            else
                            {
                                ea = Ea32(c, ref p, g, modrm);
                                var alu = (modrm >> 3) & 7;
                                var r = ExecAlu8(alu, mem.GetByte32(ea), c[p++]);
                                if (alu != 7) mem.SetByte32(ea, r);
                            }
                            break;
                        case 0x81:
                        case 0x83:
                        {
                            modrm = c[p++];
                            var alu = (modrm >> 3) & 7;
                            if (modrm >= 0xC0)
                            {
                                uint imm32;
                                if (op == 0x81) { imm32 = Unsafe.ReadUnaligned<uint>(c + p); p += 4; }
                                else imm32 = (uint)(sbyte)c[p++];
                                var r = ExecAlu32(alu, g[modrm & 7], imm32);
                                if (alu != 7) g[modrm & 7] = r;
                            }
                            else
                            {
                                ea = Ea32(c, ref p, g, modrm);
                                uint imm32;
                                if (op == 0x81) { imm32 = Unsafe.ReadUnaligned<uint>(c + p); p += 4; }
                                else imm32 = (uint)(sbyte)c[p++];
                                var r = ExecAlu32(alu, mem.GetDWord32(ea), imm32);
                                if (alu != 7) mem.SetDWord32(ea, r);
                            }
                            break;
                        }

                        // ===== TEST r/m, r =====
                        case 0x84:
                            modrm = c[p++];
                            v8 = modrm >= 0xC0 ? *Reg8(g, modrm & 7) : mem.GetByte32(Ea32(c, ref p, g, modrm));
                            ExecAlu8(4, v8, *Reg8(g, (modrm >> 3) & 7));
                            break;
                        case 0x85:
                            modrm = c[p++];
                            v32 = modrm >= 0xC0 ? g[modrm & 7] : mem.GetDWord32(Ea32(c, ref p, g, modrm));
                            ExecAlu32(4, v32, g[(modrm >> 3) & 7]);
                            break;

                        // ===== MOV =====
                        case 0x88: // MOV r/m8, r8
                            modrm = c[p++];
                            v8 = *Reg8(g, (modrm >> 3) & 7);
                            if (modrm >= 0xC0)
                                *Reg8(g, modrm & 7) = v8;
                            else
                                mem.SetByte32(Ea32(c, ref p, g, modrm), v8);
                            break;
                        case 0x89: // MOV r/m32, r32
                            modrm = c[p++];
                            v32 = g[(modrm >> 3) & 7];
                            if (modrm >= 0xC0)
                                g[modrm & 7] = v32;
                            else
                                mem.SetDWord32(Ea32(c, ref p, g, modrm), v32);
                            break;
                        case 0x8A: // MOV r8, r/m8
                            modrm = c[p++];
                            v8 = modrm >= 0xC0 ? *Reg8(g, modrm & 7) : mem.GetByte32(Ea32(c, ref p, g, modrm));
                            *Reg8(g, (modrm >> 3) & 7) = v8;
                            break;
                        case 0x8B: // MOV r32, r/m32
                            modrm = c[p++];
                            v32 = modrm >= 0xC0 ? g[modrm & 7] : mem.GetDWord32(Ea32(c, ref p, g, modrm));
                            g[(modrm >> 3) & 7] = v32;
                            break;
                        case 0x86: // XCHG r/m8, r8
                        {
                            modrm = c[p++];
                            var rp = Reg8(g, (modrm >> 3) & 7);
                            if (modrm >= 0xC0)
                            {
                                var d = Reg8(g, modrm & 7);
                                (*d, *rp) = (*rp, *d);
                            }
                            else
                            {
                                ea = Ea32(c, ref p, g, modrm);
                                v8 = mem.GetByte32(ea);
                                mem.SetByte32(ea, *rp);
                                *rp = v8;
                            }
                            break;
                        }
                        case 0x87: // XCHG r/m32, r32
                            modrm = c[p++];
                            reg = (modrm >> 3) & 7;
                            if (modrm >= 0xC0)
                            {
                                (g[modrm & 7], g[reg]) = (g[reg], g[modrm & 7]);
                            }
                            else
                            {
                                ea = Ea32(c, ref p, g, modrm);
                                v32 = mem.GetDWord32(ea);
                                mem.SetDWord32(ea, g[reg]);
                                g[reg] = v32;
                            }
                            break;
                        case 0x8F: // POP r/m32 (the address is computed after ESP is incremented)
                            modrm = c[p];
                            if (((modrm >> 3) & 7) != 0)
                                goto Done;
                            p++;
                            v32 = mem.GetDWord32(g[4]);
                            if (modrm >= 0xC0)
                            {
                                g[4] += 4;
                                g[modrm & 7] = v32;
                            }
                            else
                            {
                                // ESP is only committed once the store has succeeded
                                var esp = g[4];
                                g[4] = esp + 4;
                                ea = Ea32(c, ref p, g, modrm);
                                g[4] = esp;
                                mem.SetDWord32(ea, v32);
                                g[4] = esp + 4;
                            }
                            break;
                        case 0x8D: // LEA r32, m
                            modrm = c[p];
                            if (modrm >= 0xC0)
                                goto Done;
                            p++;
                            g[(modrm >> 3) & 7] = Ea32(c, ref p, g, modrm);
                            break;

                        case 0x90: // NOP
                            break;
                        case 0x98: // CWDE
                            g[0] = (uint)(short)g[0];
                            break;
                        case 0x99: // CDQ
                            g[2] = (g[0] & 0x80000000u) != 0 ? 0xFFFFFFFFu : 0u;
                            break;

                        case 0xA0: // MOV AL, [moffs32]
                            *(byte*)g = mem.GetByte32(Unsafe.ReadUnaligned<uint>(c + 1));
                            p = 5;
                            break;
                        case 0xA1: // MOV EAX, [moffs32]
                            g[0] = mem.GetDWord32(Unsafe.ReadUnaligned<uint>(c + 1));
                            p = 5;
                            break;
                        case 0xA2: // MOV [moffs32], AL
                            mem.SetByte32(Unsafe.ReadUnaligned<uint>(c + 1), (byte)g[0]);
                            p = 5;
                            break;
                        case 0xA3: // MOV [moffs32], EAX
                            mem.SetDWord32(Unsafe.ReadUnaligned<uint>(c + 1), g[0]);
                            p = 5;
                            break;

                        case 0xA8: // TEST AL, imm8
                            ExecAlu8(4, (byte)g[0], c[p++]);
                            break;
                        case 0xA9: // TEST EAX, imm32
                            ExecAlu32(4, g[0], Unsafe.ReadUnaligned<uint>(c + p));
                            p += 4;
                            break;

                        case 0xB0: case 0xB1: case 0xB2: case 0xB3: case 0xB4: case 0xB5: case 0xB6: case 0xB7: // MOV r8, imm8
                            *Reg8(g, op & 7) = c[p++];
                            break;
                        case 0xB8: case 0xB9: case 0xBA: case 0xBB: case 0xBC: case 0xBD: case 0xBE: case 0xBF: // MOV r32, imm32
                            g[op & 7] = Unsafe.ReadUnaligned<uint>(c + p);
                            p += 4;
                            break;

                        // ===== Group 2: shifts and rotates =====
                        case 0xC0: case 0xD0: case 0xD2: // r/m8
                        {
                            modrm = c[p];
                            var sub = (modrm >> 3) & 7;
                            if (sub == 6)
                                goto Done;
                            p++;
                            byte* d = null;
                            ea = 0;
                            if (modrm >= 0xC0)
                                d = Reg8(g, modrm & 7);
                            else
                                ea = Ea32(c, ref p, g, modrm);
                            var count = (op == 0xC0 ? c[p++] : op == 0xD0 ? 1 : (int)(byte)g[1]) & 0x1F;
                            if (count != 0)
                            {
                                if (d != null)
                                    *d = ExecShift8(sub, *d, count);
                                else
                                    mem.SetByte32(ea, ExecShift8(sub, mem.GetByte32(ea), count));
                            }
                            break;
                        }
                        case 0xC1: case 0xD1: case 0xD3: // r/m32
                        {
                            modrm = c[p];
                            var sub = (modrm >> 3) & 7;
                            if (sub == 6)
                                goto Done;
                            p++;
                            var isReg = modrm >= 0xC0;
                            ea = isReg ? 0 : Ea32(c, ref p, g, modrm);
                            var count = (op == 0xC1 ? c[p++] : op == 0xD1 ? 1 : (int)(byte)g[1]) & 0x1F;
                            if (count != 0)
                            {
                                if (isReg)
                                    g[modrm & 7] = ExecShift32(sub, g[modrm & 7], count);
                                else
                                    mem.SetDWord32(ea, ExecShift32(sub, mem.GetDWord32(ea), count));
                            }
                            break;
                        }

                        // ===== RET / LEAVE =====
                        case 0xC2:
                        case 0xC3:
                        {
                            var ret = mem.GetDWord32(g[4]);
                            g[4] += 4;
                            if (op == 0xC2)
                                g[4] += Unsafe.ReadUnaligned<ushort>(c + 1);
                            eip = ret;
                            n++;
                            if (ret == Flat32MemoryCore.HALT_SENTINEL)
                            {
                                Registers.Halt = true;
                                goto Done;
                            }
                            continue;
                        }
                        case 0xC9: // LEAVE
                            v32 = mem.GetDWord32(g[5]);
                            g[4] = g[5] + 4;
                            g[5] = v32;
                            break;

                        // ===== MOV r/m, imm =====
                        case 0xC6:
                            modrm = c[p];
                            if (((modrm >> 3) & 7) != 0)
                                goto Done;
                            p++;
                            if (modrm >= 0xC0)
                                *Reg8(g, modrm & 7) = c[p++];
                            else
                            {
                                ea = Ea32(c, ref p, g, modrm);
                                mem.SetByte32(ea, c[p++]);
                            }
                            break;
                        case 0xC7:
                            modrm = c[p];
                            if (((modrm >> 3) & 7) != 0)
                                goto Done;
                            p++;
                            if (modrm >= 0xC0)
                            {
                                g[modrm & 7] = Unsafe.ReadUnaligned<uint>(c + p);
                            }
                            else
                            {
                                ea = Ea32(c, ref p, g, modrm);
                                mem.SetDWord32(ea, Unsafe.ReadUnaligned<uint>(c + p));
                            }
                            p += 4;
                            break;

                        // ===== CALL / JMP =====
                        case 0xE8: // CALL rel32
                        {
                            var next = eip + 5;
                            mem.SetDWord32(g[4] - 4, next);
                            g[4] -= 4;
                            eip = next + Unsafe.ReadUnaligned<uint>(c + 1);
                            n++;
                            continue;
                        }
                        case 0xE9: // JMP rel32
                            eip = eip + 5 + Unsafe.ReadUnaligned<uint>(c + 1);
                            n++;
                            continue;
                        case 0xEB: // JMP rel8
                            eip = eip + 2 + (uint)(sbyte)c[1];
                            n++;
                            continue;

                        // ===== Group 3: TEST / NOT / NEG =====
                        case 0xF6:
                        {
                            modrm = c[p];
                            var sub = (modrm >> 3) & 7;
                            if (sub != 0 && sub != 2 && sub != 3)
                                goto Done;
                            p++;
                            byte* d = null;
                            ea = 0;
                            if (modrm >= 0xC0)
                                d = Reg8(g, modrm & 7);
                            else
                                ea = Ea32(c, ref p, g, modrm);
                            v8 = d != null ? *d : mem.GetByte32(ea);
                            if (sub == 0)
                            {
                                ExecAlu8(4, v8, c[p++]);
                                break;
                            }
                            var r = sub == 2 ? (byte)~v8 : ExecAlu8(5, 0, v8);
                            if (d != null) *d = r;
                            else mem.SetByte32(ea, r);
                            break;
                        }
                        case 0xF7:
                        {
                            modrm = c[p];
                            var sub = (modrm >> 3) & 7;
                            if (sub != 0 && sub != 2 && sub != 3)
                                goto Done;
                            p++;
                            var isReg = modrm >= 0xC0;
                            ea = isReg ? 0 : Ea32(c, ref p, g, modrm);
                            v32 = isReg ? g[modrm & 7] : mem.GetDWord32(ea);
                            if (sub == 0)
                            {
                                ExecAlu32(4, v32, Unsafe.ReadUnaligned<uint>(c + p));
                                p += 4;
                                break;
                            }
                            var r = sub == 2 ? ~v32 : ExecAlu32(5, 0, v32);
                            if (isReg) g[modrm & 7] = r;
                            else mem.SetDWord32(ea, r);
                            break;
                        }

                        // ===== Group 4/5: INC / DEC / CALL / JMP / PUSH r/m =====
                        case 0xFE:
                        {
                            modrm = c[p];
                            var sub = (modrm >> 3) & 7;
                            if (sub > 1)
                                goto Done;
                            p++;
                            var cf = Registers.CarryFlag;
                            if (modrm >= 0xC0)
                            {
                                var d = Reg8(g, modrm & 7);
                                *d = ExecAlu8(sub == 0 ? 0 : 5, *d, 1);
                            }
                            else
                            {
                                ea = Ea32(c, ref p, g, modrm);
                                mem.SetByte32(ea, ExecAlu8(sub == 0 ? 0 : 5, mem.GetByte32(ea), 1));
                            }
                            Registers.CarryFlag = cf;
                            break;
                        }
                        case 0xFF:
                        {
                            modrm = c[p];
                            var sub = (modrm >> 3) & 7;
                            if (sub == 3 || sub == 5 || sub == 7)
                                goto Done;
                            p++;
                            var isReg = modrm >= 0xC0;
                            ea = isReg ? 0 : Ea32(c, ref p, g, modrm);
                            v32 = isReg ? g[modrm & 7] : mem.GetDWord32(ea);
                            switch (sub)
                            {
                                case 0:
                                case 1:
                                {
                                    var cf = Registers.CarryFlag;
                                    var r = ExecAlu32(sub == 0 ? 0 : 5, v32, 1);
                                    Registers.CarryFlag = cf;
                                    if (isReg) g[modrm & 7] = r;
                                    else mem.SetDWord32(ea, r);
                                    break;
                                }
                                case 2: // CALL r/m32
                                    mem.SetDWord32(g[4] - 4, eip + (uint)p);
                                    g[4] -= 4;
                                    eip = v32;
                                    n++;
                                    continue;
                                case 4: // JMP r/m32
                                    eip = v32;
                                    n++;
                                    continue;
                                case 6: // PUSH r/m32
                                    mem.SetDWord32(g[4] - 4, v32);
                                    g[4] -= 4;
                                    break;
                            }
                            break;
                        }

                        // ===== x87 =====
                        case 0xD8: case 0xD9: case 0xDA: case 0xDB: case 0xDC: case 0xDD: case 0xDE: case 0xDF:
                            if (!ExecX87(c, ref p, g, op))
                                goto Done;
                            break;

                        // ===== Two-byte opcodes =====
                        case 0x0F:
                        {
                            var op2 = c[p++];
                            if (op2 >= 0x80 && op2 <= 0x8F) // Jcc rel32
                            {
                                eip += 6;
                                if (Condition(op2 & 0xF))
                                    eip += Unsafe.ReadUnaligned<uint>(c + 2);
                                n++;
                                continue;
                            }

                            if (op2 >= 0x90 && op2 <= 0x9F) // SETcc r/m8
                            {
                                modrm = c[p++];
                                v8 = Condition(op2 & 0xF) ? (byte)1 : (byte)0;
                                if (modrm >= 0xC0)
                                    *Reg8(g, modrm & 7) = v8;
                                else
                                    mem.SetByte32(Ea32(c, ref p, g, modrm), v8);
                                break;
                            }

                            if (op2 >= 0x40 && op2 <= 0x4F) // CMOVcc r32, r/m32 (source only read when taken, like Tick)
                            {
                                modrm = c[p++];
                                if (modrm >= 0xC0)
                                {
                                    if (Condition(op2 & 0xF))
                                        g[(modrm >> 3) & 7] = g[modrm & 7];
                                }
                                else
                                {
                                    ea = Ea32(c, ref p, g, modrm);
                                    if (Condition(op2 & 0xF))
                                        g[(modrm >> 3) & 7] = mem.GetDWord32(ea);
                                }
                                break;
                            }

                            switch (op2)
                            {
                                case 0x1F: // multi-byte NOP r/m (alignment padding); no memory access
                                    modrm = c[p++];
                                    if (modrm < 0xC0)
                                        Ea32(c, ref p, g, modrm);
                                    break;
                                case 0xAF: // IMUL r32, r/m32
                                    modrm = c[p++];
                                    v32 = modrm >= 0xC0 ? g[modrm & 7] : mem.GetDWord32(Ea32(c, ref p, g, modrm));
                                    reg = (modrm >> 3) & 7;
                                    g[reg] = ExecImul32((int)g[reg], (int)v32);
                                    break;
                                case 0xB6: // MOVZX r32, r/m8
                                    modrm = c[p++];
                                    g[(modrm >> 3) & 7] = modrm >= 0xC0 ? *Reg8(g, modrm & 7) : mem.GetByte32(Ea32(c, ref p, g, modrm));
                                    break;
                                case 0xB7: // MOVZX r32, r/m16
                                    modrm = c[p++];
                                    g[(modrm >> 3) & 7] = modrm >= 0xC0 ? (ushort)g[modrm & 7] : mem.GetWord32(Ea32(c, ref p, g, modrm));
                                    break;
                                case 0xBE: // MOVSX r32, r/m8
                                    modrm = c[p++];
                                    g[(modrm >> 3) & 7] = (uint)(sbyte)(modrm >= 0xC0 ? *Reg8(g, modrm & 7) : mem.GetByte32(Ea32(c, ref p, g, modrm)));
                                    break;
                                case 0xBF: // MOVSX r32, r/m16
                                    modrm = c[p++];
                                    g[(modrm >> 3) & 7] = (uint)(short)(modrm >= 0xC0 ? (ushort)g[modrm & 7] : mem.GetWord32(Ea32(c, ref p, g, modrm)));
                                    break;
                                default:
                                    goto Done;
                            }
                            break;
                        }

                        default:
                            goto Done;
                    }

                    eip += (uint)p;
                    n++;
                }

                Done: ;
            }
            finally
            {
                Registers.EAX = g[0];
                Registers.ECX = g[1];
                Registers.EDX = g[2];
                Registers.EBX = g[3];
                Registers.ESP = g[4];
                Registers.EBP = g[5];
                Registers.ESI = g[6];
                Registers.EDI = g[7];
                Registers.EIP = eip;
                InstructionCounter += n;
            }

            return n;
        }
    }
}
