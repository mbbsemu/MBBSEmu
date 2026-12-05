using Iced.Intel;
using MBBSEmu.DOS.Interrupts;
using MBBSEmu.Logging;
using MBBSEmu.Memory;
using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace MBBSEmu.CPU
{
    /// <summary>
    ///     Emulated 32-bit x86 (i386 + x87 + SSE2) protected-mode flat-memory CPU core
    ///     for running 32-bit Windows PE32 Worldgroup/MajorBBS modules.
    /// </summary>
    public partial class CpuCore32 : CpuRegisters, ICpuCore, IDisposable
    {
        public delegate int InvokeExternalFunction32Delegate(uint thunkAddress);

        private readonly IMessageLogger _logger;
        private Flat32MemoryCore _memory;
        private InvokeExternalFunction32Delegate _invokeExternal32;
        private readonly Dictionary<int, IInterruptHandler> _interruptHandlers = new();

        public readonly Float80[] FpuStack = new Float80[8];
        private readonly ulong[] _xmm = new ulong[16]; // 8 x 128-bit XMM0..XMM7 (lo, hi)
        private uint _mxcsr = 0x1F80;

        private Instruction _ins;
        public long InstructionCounter { get; set; }

        public CpuCore32(IMessageLogger logger)
        {
            _logger = logger;
        }

        public CpuCore32()
        {
            _logger = new MessageLogger();
        }

        public void Dispose()
        {
            foreach (var h in _interruptHandlers.Values)
            {
                if (h is IDisposable d)
                    d.Dispose();
            }
        }

        // In 32-bit flat mode, pointers and 32-bit longs are returned in EAX
        public override void SetPointer(FarPtr ptr) => Registers.EAX = ptr.ToUInt32();
        public override FarPtr GetPointer() => FarPtr.FromUInt32(Registers.EAX);
        public override int GetLong() => (int)Registers.EAX;

        public void SetExternal32Delegate(InvokeExternalFunction32Delegate callback) =>
            _invokeExternal32 = callback;

        public void Reset(IMemoryCore memoryCore,
            CpuCore.InvokeExternalFunctionDelegate invokeExternalFunctionDelegate,
            IEnumerable<IInterruptHandler> interruptHandlers,
            IDictionary<int, IIOPort> ioPortHandlers)
        {
            _memory = memoryCore as Flat32MemoryCore
                ?? throw new ArgumentException("CpuCore32 requires Flat32MemoryCore", nameof(memoryCore));
            InitializeFastPath();

            if (interruptHandlers != null)
            {
                _interruptHandlers.Clear();
                foreach (var h in interruptHandlers)
                    _interruptHandlers[h.Vector] = h;
            }

            Reset32(Flat32MemoryCore.STACK_TOP);
        }

        public void Reset() => Reset32(Flat32MemoryCore.STACK_TOP);

        public void Reset(ushort stackBase) => Reset32(Flat32MemoryCore.STACK_TOP);

        public void Reset32(uint stackTop)
        {
            Registers.Zero();
            Registers.SetEF32(0); // a pooled unit mustn't carry flags (DF in particular: the ABI requires DF=0 on entry) between runs
            Registers.InterruptFlag = true;
            Array.Clear(_xmm, 0, _xmm.Length);
            _mxcsr = 0x1F80;
            Registers.ESP = stackTop;
            Registers.EBP = stackTop;
            Registers.Halt = false;
            InstructionCounter = 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Push(ushort value)
        {
            var esp = Registers.ESP - 2;
            _memory.SetWord32(esp, value);
            Registers.ESP = esp;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void PushDWord(uint value)
        {
            var esp = Registers.ESP - 4;
            _memory.SetDWord32(esp, value);
            Registers.ESP = esp;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ushort PopWord()
        {
            var v = _memory.GetWord32(Registers.ESP);
            Registers.ESP += 2;
            return v;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public uint PopDWord()
        {
            var v = _memory.GetDWord32(Registers.ESP);
            Registers.ESP += 4;
            return v;
        }

        public void Interrupt(byte vectorNumber)
        {
            if (_interruptHandlers.TryGetValue(vectorNumber, out var handler))
                handler.Handle();
            else
                throw new Exception($"Unhandled 32-bit interrupt: INT 0x{vectorNumber:X2} at EIP=0x{Registers.EIP:X8}");
        }

        public void Run() => Run(long.MaxValue);

        public void Tick()
        {
            if (Registers.Halt)
                return;

            var eip = Registers.EIP;

            // Halt sentinel reached
            if (eip == Flat32MemoryCore.HALT_SENTINEL)
            {
                Registers.Halt = true;
                return;
            }

            // Virtual import thunk interception (handles CALL [IAT], CALL thunk -> JMP [IAT], tail JMP, indirect CALL reg)
            if (eip >= Flat32MemoryCore.THUNK_BASE && eip < Flat32MemoryCore.THUNK_END)
            {
                InstructionCounter++;
                if (_invokeExternal32 == null)
                    throw new Exception($"External 32-bit thunk 0x{eip:X8} called with no handler registered");

                var eipBefore = eip;
                var stdcallCleanup = _invokeExternal32(eip);

                // If external function didn't redirect EIP (e.g. longjmp) and didn't halt, perform near RET
                if (!Registers.Halt && Registers.EIP == eipBefore)
                {
                    var retAddr = PopDWord();
                    if (stdcallCleanup > 0)
                        Registers.ESP += (uint)stdcallCleanup;

                    Registers.EIP = retAddr;
                    if (retAddr == Flat32MemoryCore.HALT_SENTINEL)
                        Registers.Halt = true;
                }
                return;
            }

            _ins = _memory.GetInstruction32(eip);
            InstructionCounter++;
            var nextEip = eip + (uint)_ins.Length;

            switch (_ins.Mnemonic)
            {
                // --- Control Flow ---
                case Mnemonic.Call:
                    Op_Call(nextEip);
                    return;
                case Mnemonic.Ret:
                    Op_Ret();
                    return;
                case Mnemonic.Jmp:
                    Op_Jmp();
                    return;
                case Mnemonic.Je: if (Registers.ZeroFlag) { Registers.EIP = GetBranchTarget(); return; } break;
                case Mnemonic.Jne: if (!Registers.ZeroFlag) { Registers.EIP = GetBranchTarget(); return; } break;
                case Mnemonic.Jb: if (Registers.CarryFlag) { Registers.EIP = GetBranchTarget(); return; } break;
                case Mnemonic.Jae: if (!Registers.CarryFlag) { Registers.EIP = GetBranchTarget(); return; } break;
                case Mnemonic.Jbe: if (Registers.CarryFlag || Registers.ZeroFlag) { Registers.EIP = GetBranchTarget(); return; } break;
                case Mnemonic.Ja: if (!Registers.CarryFlag && !Registers.ZeroFlag) { Registers.EIP = GetBranchTarget(); return; } break;
                case Mnemonic.Js: if (Registers.SignFlag) { Registers.EIP = GetBranchTarget(); return; } break;
                case Mnemonic.Jns: if (!Registers.SignFlag) { Registers.EIP = GetBranchTarget(); return; } break;
                case Mnemonic.Jo: if (Registers.OverflowFlag) { Registers.EIP = GetBranchTarget(); return; } break;
                case Mnemonic.Jno: if (!Registers.OverflowFlag) { Registers.EIP = GetBranchTarget(); return; } break;
                case Mnemonic.Jp: if (Registers.ParityFlag) { Registers.EIP = GetBranchTarget(); return; } break;
                case Mnemonic.Jnp: if (!Registers.ParityFlag) { Registers.EIP = GetBranchTarget(); return; } break;
                case Mnemonic.Jl: if (Registers.SignFlag != Registers.OverflowFlag) { Registers.EIP = GetBranchTarget(); return; } break;
                case Mnemonic.Jge: if (Registers.SignFlag == Registers.OverflowFlag) { Registers.EIP = GetBranchTarget(); return; } break;
                case Mnemonic.Jle: if (Registers.ZeroFlag || Registers.SignFlag != Registers.OverflowFlag) { Registers.EIP = GetBranchTarget(); return; } break;
                case Mnemonic.Jg: if (!Registers.ZeroFlag && Registers.SignFlag == Registers.OverflowFlag) { Registers.EIP = GetBranchTarget(); return; } break;
                case Mnemonic.Jecxz: if (Registers.ECX == 0) { Registers.EIP = GetBranchTarget(); return; } break;
                case Mnemonic.Jcxz: if (Registers.CX == 0) { Registers.EIP = GetBranchTarget(); return; } break;
                case Mnemonic.Loop:
                    if (DecrementLoopCounter()) { Registers.EIP = GetBranchTarget(); return; }
                    break;
                case Mnemonic.Loope:
                    if (DecrementLoopCounter() && Registers.ZeroFlag) { Registers.EIP = GetBranchTarget(); return; }
                    break;
                case Mnemonic.Loopne:
                    if (DecrementLoopCounter() && !Registers.ZeroFlag) { Registers.EIP = GetBranchTarget(); return; }
                    break;

                // --- Data Movement ---
                case Mnemonic.Mov: Op_Mov(); break;
                case Mnemonic.Movzx: Op_Movzx(); break;
                case Mnemonic.Movsx: Op_Movsx(); break;
                case Mnemonic.Lea: Op_Lea(); break;
                case Mnemonic.Xchg: Op_Xchg(); break;
                case Mnemonic.Cmpxchg: Op_Cmpxchg(); break;
                case Mnemonic.Cmpxchg8b: Op_Cmpxchg8b(); break;
                case Mnemonic.Xadd: Op_Xadd(); break;
                case Mnemonic.Bswap: Op_Bswap(); break;
                case Mnemonic.Cbw: Registers.AX = (ushort)(sbyte)Registers.AL; break;
                case Mnemonic.Cwde: Registers.EAX = (uint)(short)Registers.AX; break;
                case Mnemonic.Cwd: Registers.DX = (Registers.AX & 0x8000) != 0 ? (ushort)0xFFFF : (ushort)0; break;
                case Mnemonic.Cdq: Registers.EDX = (Registers.EAX & 0x80000000u) != 0 ? 0xFFFFFFFFu : 0u; break;

                // --- Stack ---
                case Mnemonic.Push: Op_Push(); break;
                case Mnemonic.Pop: Op_Pop(); break;
                case Mnemonic.Pushad: Op_Pushad(); break;
                case Mnemonic.Popad: Op_Popad(); break;
                case Mnemonic.Pusha: Op_Pusha(); break;
                case Mnemonic.Popa: Op_Popa(); break;
                case Mnemonic.Pushfd: PushDWord(Registers.EF32() | 0x0002u); break;
                case Mnemonic.Popfd: Registers.SetEF32(PopDWord()); break;
                case Mnemonic.Pushf: Push((ushort)(Registers.F() | 0x0002)); break;
                case Mnemonic.Popf: Registers.SetF(PopWord()); break;
                case Mnemonic.Enter: Op_Enter(); break;
                case Mnemonic.Leave:
                {
                    var savedEbp = _memory.GetDWord32(Registers.EBP);
                    Registers.ESP = Registers.EBP + 4;
                    Registers.EBP = savedEbp;
                    break;
                }

                // --- ALU ---
                case Mnemonic.Add: Op_Alu(0); break;
                case Mnemonic.Or: Op_Alu(1); break;
                case Mnemonic.Adc: Op_Alu(2); break;
                case Mnemonic.Sbb: Op_Alu(3); break;
                case Mnemonic.And: Op_Alu(4); break;
                case Mnemonic.Sub: Op_Alu(5); break;
                case Mnemonic.Xor: Op_Alu(6); break;
                case Mnemonic.Cmp: Op_Alu(7); break;
                case Mnemonic.Test: Op_Test(); break;
                case Mnemonic.Inc: Op_IncDec(true); break;
                case Mnemonic.Dec: Op_IncDec(false); break;
                case Mnemonic.Neg: Op_Neg(); break;
                case Mnemonic.Not: Op_Not(); break;
                case Mnemonic.Mul: Op_Mul(); break;
                case Mnemonic.Imul: Op_Imul(); break;
                case Mnemonic.Div: Op_Div(); break;
                case Mnemonic.Idiv: Op_Idiv(); break;

                // --- Shifts & Rotates ---
                case Mnemonic.Shl: Op_Shift(4); break;
                case Mnemonic.Shr: Op_Shift(5); break;
                case Mnemonic.Sar: Op_Shift(7); break;
                case Mnemonic.Rol: Op_Shift(0); break;
                case Mnemonic.Ror: Op_Shift(1); break;
                case Mnemonic.Rcl: Op_Shift(2); break;
                case Mnemonic.Rcr: Op_Shift(3); break;
                case Mnemonic.Shld: Op_Shld(); break;
                case Mnemonic.Shrd: Op_Shrd(); break;

                // --- Bit Operations ---
                case Mnemonic.Bt: Op_BitTest(0); break;
                case Mnemonic.Bts: Op_BitTest(1); break;
                case Mnemonic.Btr: Op_BitTest(2); break;
                case Mnemonic.Btc: Op_BitTest(3); break;
                case Mnemonic.Bsf: Op_BitScan(forward: true); break;
                case Mnemonic.Bsr: Op_BitScan(forward: false); break;

                // --- Conditional Moves (CMOVcc) ---
                case Mnemonic.Cmovo: Op_Cmov(Registers.OverflowFlag); break;
                case Mnemonic.Cmovno: Op_Cmov(!Registers.OverflowFlag); break;
                case Mnemonic.Cmovb: Op_Cmov(Registers.CarryFlag); break;
                case Mnemonic.Cmovae: Op_Cmov(!Registers.CarryFlag); break;
                case Mnemonic.Cmove: Op_Cmov(Registers.ZeroFlag); break;
                case Mnemonic.Cmovne: Op_Cmov(!Registers.ZeroFlag); break;
                case Mnemonic.Cmovbe: Op_Cmov(Registers.CarryFlag || Registers.ZeroFlag); break;
                case Mnemonic.Cmova: Op_Cmov(!Registers.CarryFlag && !Registers.ZeroFlag); break;
                case Mnemonic.Cmovs: Op_Cmov(Registers.SignFlag); break;
                case Mnemonic.Cmovns: Op_Cmov(!Registers.SignFlag); break;
                case Mnemonic.Cmovp: Op_Cmov(Registers.ParityFlag); break;
                case Mnemonic.Cmovnp: Op_Cmov(!Registers.ParityFlag); break;
                case Mnemonic.Cmovl: Op_Cmov(Registers.SignFlag != Registers.OverflowFlag); break;
                case Mnemonic.Cmovge: Op_Cmov(Registers.SignFlag == Registers.OverflowFlag); break;
                case Mnemonic.Cmovle: Op_Cmov(Registers.ZeroFlag || Registers.SignFlag != Registers.OverflowFlag); break;
                case Mnemonic.Cmovg: Op_Cmov(!Registers.ZeroFlag && Registers.SignFlag == Registers.OverflowFlag); break;

                // --- Set Byte on Condition (SETcc) ---
                case Mnemonic.Seto: WriteOp8(0, Registers.OverflowFlag ? (byte)1 : (byte)0); break;
                case Mnemonic.Setno: WriteOp8(0, !Registers.OverflowFlag ? (byte)1 : (byte)0); break;
                case Mnemonic.Setb: WriteOp8(0, Registers.CarryFlag ? (byte)1 : (byte)0); break;
                case Mnemonic.Setae: WriteOp8(0, !Registers.CarryFlag ? (byte)1 : (byte)0); break;
                case Mnemonic.Sete: WriteOp8(0, Registers.ZeroFlag ? (byte)1 : (byte)0); break;
                case Mnemonic.Setne: WriteOp8(0, !Registers.ZeroFlag ? (byte)1 : (byte)0); break;
                case Mnemonic.Setbe: WriteOp8(0, (Registers.CarryFlag || Registers.ZeroFlag) ? (byte)1 : (byte)0); break;
                case Mnemonic.Seta: WriteOp8(0, (!Registers.CarryFlag && !Registers.ZeroFlag) ? (byte)1 : (byte)0); break;
                case Mnemonic.Sets: WriteOp8(0, Registers.SignFlag ? (byte)1 : (byte)0); break;
                case Mnemonic.Setns: WriteOp8(0, !Registers.SignFlag ? (byte)1 : (byte)0); break;
                case Mnemonic.Setp: WriteOp8(0, Registers.ParityFlag ? (byte)1 : (byte)0); break;
                case Mnemonic.Setnp: WriteOp8(0, !Registers.ParityFlag ? (byte)1 : (byte)0); break;
                case Mnemonic.Setl: WriteOp8(0, (Registers.SignFlag != Registers.OverflowFlag) ? (byte)1 : (byte)0); break;
                case Mnemonic.Setge: WriteOp8(0, (Registers.SignFlag == Registers.OverflowFlag) ? (byte)1 : (byte)0); break;
                case Mnemonic.Setle: WriteOp8(0, (Registers.ZeroFlag || Registers.SignFlag != Registers.OverflowFlag) ? (byte)1 : (byte)0); break;
                case Mnemonic.Setg: WriteOp8(0, (!Registers.ZeroFlag && Registers.SignFlag == Registers.OverflowFlag) ? (byte)1 : (byte)0); break;

                // --- Flags ---
                case Mnemonic.Clc: Registers.CarryFlag = false; break;
                case Mnemonic.Stc: Registers.CarryFlag = true; break;
                case Mnemonic.Cmc: Registers.CarryFlag = !Registers.CarryFlag; break;
                case Mnemonic.Cld: Registers.DirectionFlag = false; break;
                case Mnemonic.Std: Registers.DirectionFlag = true; break;
                case Mnemonic.Cli: Registers.InterruptFlag = false; break;
                case Mnemonic.Sti: Registers.InterruptFlag = true; break;
                case Mnemonic.Sahf:
                    Registers.CarryFlag = (Registers.AH & 0x01) != 0;
                    Registers.ParityFlag = (Registers.AH & 0x04) != 0;
                    Registers.AuxiliaryCarryFlag = (Registers.AH & 0x10) != 0;
                    Registers.ZeroFlag = (Registers.AH & 0x40) != 0;
                    Registers.SignFlag = (Registers.AH & 0x80) != 0;
                    break;
                case Mnemonic.Lahf:
                    Registers.AH = (byte)(0x02
                        | (Registers.CarryFlag ? 0x01 : 0)
                        | (Registers.ParityFlag ? 0x04 : 0)
                        | (Registers.AuxiliaryCarryFlag ? 0x10 : 0)
                        | (Registers.ZeroFlag ? 0x40 : 0)
                        | (Registers.SignFlag ? 0x80 : 0));
                    break;

                // --- String Instructions ---
                case Mnemonic.Movsb: Op_StringMov(1); break;
                case Mnemonic.Movsw: Op_StringMov(2); break;
                case Mnemonic.Movsd:
                    // Iced distinguishes SSE2 Movsd (2 operands) from string Movsd (0 or MemorySegSI/DI operands)
                    if (_ins.OpCount == 2 && (_ins.Op0Kind == OpKind.Register || _ins.Op1Kind == OpKind.Register))
                        Op_Sse_Movsd();
                    else
                        Op_StringMov(4);
                    break;
                case Mnemonic.Stosb: Op_StringStos(1); break;
                case Mnemonic.Stosw: Op_StringStos(2); break;
                case Mnemonic.Stosd: Op_StringStos(4); break;
                case Mnemonic.Lodsb: Op_StringLods(1); break;
                case Mnemonic.Lodsw: Op_StringLods(2); break;
                case Mnemonic.Lodsd: Op_StringLods(4); break;
                case Mnemonic.Scasb: Op_StringScas(1); break;
                case Mnemonic.Scasw: Op_StringScas(2); break;
                case Mnemonic.Scasd: Op_StringScas(4); break;
                case Mnemonic.Cmpsb: Op_StringCmps(1); break;
                case Mnemonic.Cmpsw: Op_StringCmps(2); break;
                case Mnemonic.Cmpsd:
                    // SSE2 CMPSD xmm, xmm/m64, imm8 shares the mnemonic with the string compare
                    if (_ins.OpCount >= 2 && _ins.Op0Kind == OpKind.Register)
                        Op_Sse_CompareScalar(isDouble: true);
                    else
                        Op_StringCmps(4);
                    break;
                case Mnemonic.Cmpss: Op_Sse_CompareScalar(isDouble: false); break;

                // --- SSE2 integer ---
                case Mnemonic.Pshufd: Op_Sse_Pshuf(0); break;
                case Mnemonic.Pshuflw: Op_Sse_Pshuf(1); break;
                case Mnemonic.Pshufhw: Op_Sse_Pshuf(2); break;
                case Mnemonic.Punpcklbw: Op_Sse_Unpack(1, high: false); break;
                case Mnemonic.Punpcklwd: Op_Sse_Unpack(2, high: false); break;
                case Mnemonic.Punpckldq: Op_Sse_Unpack(4, high: false); break;
                case Mnemonic.Punpcklqdq: Op_Sse_Unpack(8, high: false); break;
                case Mnemonic.Punpckhbw: Op_Sse_Unpack(1, high: true); break;
                case Mnemonic.Punpckhwd: Op_Sse_Unpack(2, high: true); break;
                case Mnemonic.Punpckhdq: Op_Sse_Unpack(4, high: true); break;
                case Mnemonic.Punpckhqdq: Op_Sse_Unpack(8, high: true); break;
                case Mnemonic.Paddb: Op_Sse_LaneArith(1, (a, b) => a + b); break;
                case Mnemonic.Paddw: Op_Sse_LaneArith(2, (a, b) => a + b); break;
                case Mnemonic.Paddd: Op_Sse_LaneArith(4, (a, b) => a + b); break;
                case Mnemonic.Paddq: Op_Sse_LaneArith(8, (a, b) => a + b); break;
                case Mnemonic.Psubb: Op_Sse_LaneArith(1, (a, b) => a - b); break;
                case Mnemonic.Psubw: Op_Sse_LaneArith(2, (a, b) => a - b); break;
                case Mnemonic.Psubd: Op_Sse_LaneArith(4, (a, b) => a - b); break;
                case Mnemonic.Psubq: Op_Sse_LaneArith(8, (a, b) => a - b); break;
                case Mnemonic.Pminub: Op_Sse_LaneArith(1, (a, b) => Math.Min(a, b)); break;
                case Mnemonic.Pmaxub: Op_Sse_LaneArith(1, (a, b) => Math.Max(a, b)); break;
                case Mnemonic.Psllw: Op_Sse_BitShift(2, 0); break;
                case Mnemonic.Pslld: Op_Sse_BitShift(4, 0); break;
                case Mnemonic.Psllq: Op_Sse_BitShift(8, 0); break;
                case Mnemonic.Psrlw: Op_Sse_BitShift(2, 1); break;
                case Mnemonic.Psrld: Op_Sse_BitShift(4, 1); break;
                case Mnemonic.Psrlq: Op_Sse_BitShift(8, 1); break;
                case Mnemonic.Psraw: Op_Sse_BitShift(2, 2); break;
                case Mnemonic.Psrad: Op_Sse_BitShift(4, 2); break;
                case Mnemonic.Pslldq: Op_Sse_ByteShift(left: true); break;
                case Mnemonic.Psrldq: Op_Sse_ByteShift(left: false); break;

                // --- System / Misc ---
                case Mnemonic.Nop:
                case Mnemonic.Wait:
                case Mnemonic.Pause:
                case Mnemonic.Sfence:
                case Mnemonic.Lfence:
                case Mnemonic.Mfence:
                case Mnemonic.Prefetcht0:
                case Mnemonic.Prefetcht1:
                case Mnemonic.Prefetcht2:
                case Mnemonic.Prefetchnta:
                case Mnemonic.Prefetchw:
                case Mnemonic.Fnop:
                case Mnemonic.Ffree:
                    break;
                case Mnemonic.Cpuid: Op_Cpuid(); break;
                case Mnemonic.Xgetbv:
                    Registers.EAX = 1; // x87 only
                    Registers.EDX = 0;
                    break;
                case Mnemonic.Rdtsc:
                    var ticks = (ulong)InstructionCounter * 100;
                    Registers.EAX = (uint)ticks;
                    Registers.EDX = (uint)(ticks >> 32);
                    break;
                case Mnemonic.Int:
                    var vec = (byte)_ins.Immediate8;
                    if (vec == 0x29)
                        throw new Exception($"Win32 __fastfail (INT 29h) triggered with code 0x{Registers.ECX:X} at EIP=0x{eip:X8}");
                    Interrupt(vec);
                    break;
                case Mnemonic.Int3:
                    throw new Exception($"Breakpoint INT3 hit at EIP=0x{eip:X8}");

                // --- SSE / SSE2 ---
                case Mnemonic.Xorps:
                case Mnemonic.Xorpd:
                case Mnemonic.Pxor:
                    Op_Sse_Bitwise(0); break;
                case Mnemonic.Andps:
                case Mnemonic.Andpd:
                case Mnemonic.Pand:
                    Op_Sse_Bitwise(1); break;
                case Mnemonic.Orps:
                case Mnemonic.Orpd:
                case Mnemonic.Por:
                    Op_Sse_Bitwise(2); break;
                case Mnemonic.Andnps:
                case Mnemonic.Andnpd:
                case Mnemonic.Pandn:
                    Op_Sse_Bitwise(3); break;
                case Mnemonic.Movups:
                case Mnemonic.Movaps:
                case Mnemonic.Movupd:
                case Mnemonic.Movapd:
                case Mnemonic.Movdqu:
                case Mnemonic.Movdqa:
                case Mnemonic.Movntps:
                case Mnemonic.Movntpd:
                case Mnemonic.Movntdq:
                    Op_Sse_Mov128(); break;
                case Mnemonic.Movnti: WriteOp32(0, ReadOp32(1)); break;
                case Mnemonic.Movss: Op_Sse_Movss(); break;
                case Mnemonic.Movq: Op_Sse_Movq(); break;
                case Mnemonic.Movd: Op_Sse_Movd(); break;
                case Mnemonic.Movlpd:
                case Mnemonic.Movlps:
                    Op_Sse_Movlp(); break;
                case Mnemonic.Movhpd:
                case Mnemonic.Movhps:
                    Op_Sse_Movhp(); break;
                case Mnemonic.Stmxcsr: _memory.SetDWord32(GetEffectiveAddress(), _mxcsr); break;
                case Mnemonic.Ldmxcsr: _mxcsr = _memory.GetDWord32(GetEffectiveAddress()); break;
                case Mnemonic.Addsd: Op_Sse_ScalarDouble((a, b) => a + b); break;
                case Mnemonic.Subsd: Op_Sse_ScalarDouble((a, b) => a - b); break;
                case Mnemonic.Mulsd: Op_Sse_ScalarDouble((a, b) => a * b); break;
                case Mnemonic.Divsd: Op_Sse_ScalarDouble((a, b) => a / b); break;
                case Mnemonic.Sqrtsd: Op_Sse_ScalarDouble((_, b) => Math.Sqrt(b)); break;
                case Mnemonic.Minsd: Op_Sse_ScalarDouble((a, b) => a < b ? a : b); break;
                case Mnemonic.Maxsd: Op_Sse_ScalarDouble((a, b) => a > b ? a : b); break;
                case Mnemonic.Addss: Op_Sse_ScalarFloat((a, b) => a + b); break;
                case Mnemonic.Subss: Op_Sse_ScalarFloat((a, b) => a - b); break;
                case Mnemonic.Mulss: Op_Sse_ScalarFloat((a, b) => a * b); break;
                case Mnemonic.Divss: Op_Sse_ScalarFloat((a, b) => a / b); break;
                case Mnemonic.Sqrtss: Op_Sse_ScalarFloat((_, b) => MathF.Sqrt(b)); break;
                case Mnemonic.Minss: Op_Sse_ScalarFloat((a, b) => a < b ? a : b); break;
                case Mnemonic.Maxss: Op_Sse_ScalarFloat((a, b) => a > b ? a : b); break;
                case Mnemonic.Comisd:
                case Mnemonic.Ucomisd:
                    Op_Sse_Comisd(); break;
                case Mnemonic.Comiss:
                case Mnemonic.Ucomiss:
                    Op_Sse_Comiss(); break;
                case Mnemonic.Cvtsi2sd: Op_Sse_Cvtsi2sd(); break;
                case Mnemonic.Cvtsi2ss: Op_Sse_Cvtsi2ss(); break;
                case Mnemonic.Cvtsd2ss: Op_Sse_Cvtsd2ss(); break;
                case Mnemonic.Cvtss2sd: Op_Sse_Cvtss2sd(); break;
                case Mnemonic.Cvttsd2si: WriteOp32(0, ConvertToInt32Indefinite(Math.Truncate(ReadXmmDouble(1)))); break;
                case Mnemonic.Cvtsd2si: WriteOp32(0, ConvertToInt32Indefinite(RoundMxcsr(ReadXmmDouble(1)))); break;
                case Mnemonic.Pcmpeqb: Op_Sse_Pcmpeqb(); break;
                case Mnemonic.Pcmpeqw: Op_Sse_Pcmpeqw(); break;
                case Mnemonic.Pcmpeqd: Op_Sse_Pcmpeqd(); break;
                case Mnemonic.Pmovmskb: Op_Sse_Pmovmskb(); break;
                case Mnemonic.Cvttss2si: WriteOp32(0, ConvertToInt32Indefinite(Math.Truncate((double)ReadXmmFloat(1)))); break;
                case Mnemonic.Cvtss2si: WriteOp32(0, ConvertToInt32Indefinite(RoundMxcsr(ReadXmmFloat(1)))); break;

                // --- x87 FPU ---
                case Mnemonic.Fld: Op_Fld(); break;
                case Mnemonic.Fild: Op_Fild(); break;
                case Mnemonic.Fld1: FpuPush(Float80.One); break;
                case Mnemonic.Fldz: FpuPush(Float80.Zero); break;
                case Mnemonic.Fldpi: FpuPush(Float80.Pi(Registers.Fpu.ControlWord)); break;
                case Mnemonic.Fldl2e: FpuPush(Float80.Log2E(Registers.Fpu.ControlWord)); break;
                case Mnemonic.Fldl2t: FpuPush(Float80.Log2Ten(Registers.Fpu.ControlWord)); break;
                case Mnemonic.Fldlg2: FpuPush(Float80.Log10Two(Registers.Fpu.ControlWord)); break;
                case Mnemonic.Fldln2: FpuPush(Float80.LnTwo(Registers.Fpu.ControlWord)); break;
                case Mnemonic.Fst: Op_Fst(pop: false); break;
                case Mnemonic.Fstp: Op_Fst(pop: true); break;
                case Mnemonic.Fist: Op_Fist(pop: false); break;
                case Mnemonic.Fistp: Op_Fist(pop: true); break;
                case Mnemonic.Fadd: Op_FpuArith(0, pop: false); break;
                case Mnemonic.Faddp: Op_FpuArith(0, pop: true); break;
                case Mnemonic.Fsub: Op_FpuArith(1, pop: false); break;
                case Mnemonic.Fsubp: Op_FpuArith(1, pop: true); break;
                case Mnemonic.Fsubr: Op_FpuArith(2, pop: false); break;
                case Mnemonic.Fsubrp: Op_FpuArith(2, pop: true); break;
                case Mnemonic.Fmul: Op_FpuArith(3, pop: false); break;
                case Mnemonic.Fmulp: Op_FpuArith(3, pop: true); break;
                case Mnemonic.Fdiv: Op_FpuArith(4, pop: false); break;
                case Mnemonic.Fdivp: Op_FpuArith(4, pop: true); break;
                case Mnemonic.Fdivr: Op_FpuArith(5, pop: false); break;
                case Mnemonic.Fdivrp: Op_FpuArith(5, pop: true); break;
                case Mnemonic.Fiadd: Op_FpuIntArith(0); break;
                case Mnemonic.Fisub: Op_FpuIntArith(1); break;
                case Mnemonic.Fisubr: Op_FpuIntArith(2); break;
                case Mnemonic.Fimul: Op_FpuIntArith(3); break;
                case Mnemonic.Fidiv: Op_FpuIntArith(4); break;
                case Mnemonic.Fidivr: Op_FpuIntArith(5); break;
                case Mnemonic.Ficom: FpuCompare(FpuStack[Registers.Fpu.GetStackPointer(Register.ST0)], ReadFpuIntOperand(), 0, setEflags: false); break;
                case Mnemonic.Ficomp: FpuCompare(FpuStack[Registers.Fpu.GetStackPointer(Register.ST0)], ReadFpuIntOperand(), 1, setEflags: false); break;
                case Mnemonic.Fchs:
                    var st0 = Registers.Fpu.GetStackPointer(Register.ST0);
                    FpuStack[st0] = FpuStack[st0].Negate();
                    break;
                case Mnemonic.Fabs:
                    var st0a = Registers.Fpu.GetStackPointer(Register.ST0);
                    FpuStack[st0a] = FpuStack[st0a].Abs();
                    break;
                case Mnemonic.Fsqrt:
                    var st0s = Registers.Fpu.GetStackPointer(Register.ST0);
                    FpuStack[st0s] = Float80.SquareRoot(FpuStack[st0s], Registers.Fpu.ControlWord, ref Registers.Fpu.StatusWord);
                    break;
                case Mnemonic.Fxch:
                    var i0 = Registers.Fpu.GetStackPointer(Register.ST0);
                    var i1 = Registers.Fpu.GetStackPointer(_ins.OpCount switch
                    {
                        0 => Register.ST1,
                        1 => _ins.Op0Register,
                        _ => _ins.Op1Register
                    });
                    (FpuStack[i0], FpuStack[i1]) = (FpuStack[i1], FpuStack[i0]);
                    break;
                case Mnemonic.Fcom: Op_Fcom(0, setEflags: false, unordered: false); break;
                case Mnemonic.Fucom: Op_Fcom(0, setEflags: false, unordered: true); break;
                case Mnemonic.Fcomp: Op_Fcom(1, setEflags: false, unordered: false); break;
                case Mnemonic.Fucomp: Op_Fcom(1, setEflags: false, unordered: true); break;
                case Mnemonic.Fcompp: Op_Fcom(2, setEflags: false, unordered: false); break;
                case Mnemonic.Fucompp: Op_Fcom(2, setEflags: false, unordered: true); break;
                case Mnemonic.Fcomi: Op_Fcom(0, setEflags: true, unordered: false); break;
                case Mnemonic.Fucomi: Op_Fcom(0, setEflags: true, unordered: true); break;
                case Mnemonic.Fcomip: Op_Fcom(1, setEflags: true, unordered: false); break;
                case Mnemonic.Fucomip: Op_Fcom(1, setEflags: true, unordered: true); break;
                case Mnemonic.Ftst:
                    FpuCompare(FpuStack[Registers.Fpu.GetStackPointer(Register.ST0)], Float80.Zero, 0, setEflags: false);
                    break;
                case Mnemonic.Fxam: Op_Fxam(); break;
                case Mnemonic.Frndint:
                {
                    var st0r = Registers.Fpu.GetStackPointer(Register.ST0);
                    FpuStack[st0r] = Float80.RoundToInteger(FpuStack[st0r], Registers.Fpu.ControlWord, ref Registers.Fpu.StatusWord);
                    break;
                }
                case Mnemonic.Fprem:
                {
                    var st0p = Registers.Fpu.GetStackPointer(Register.ST0);
                    var st1p = Registers.Fpu.GetStackPointer(Register.ST1);
                    FpuStack[st0p] = Float80.PartialRemainder(FpuStack[st0p], FpuStack[st1p], ref Registers.Fpu.StatusWord);
                    break;
                }
                case Mnemonic.Fscale:
                {
                    var st0sc = Registers.Fpu.GetStackPointer(Register.ST0);
                    var st1sc = Registers.Fpu.GetStackPointer(Register.ST1);
                    FpuStack[st0sc] = Float80.Scale(FpuStack[st0sc], FpuStack[st1sc], Registers.Fpu.ControlWord, ref Registers.Fpu.StatusWord);
                    break;
                }
                case Mnemonic.Fxtract:
                {
                    var st0x = Registers.Fpu.GetStackPointer(Register.ST0);
                    var sig = Float80.Extract(FpuStack[st0x], out var exp, ref Registers.Fpu.StatusWord);
                    FpuStack[st0x] = exp;
                    FpuPush(sig);
                    break;
                }
                case Mnemonic.Fcmovb: Op_Fcmov(Registers.CarryFlag); break;
                case Mnemonic.Fcmove: Op_Fcmov(Registers.ZeroFlag); break;
                case Mnemonic.Fcmovbe: Op_Fcmov(Registers.CarryFlag || Registers.ZeroFlag); break;
                case Mnemonic.Fcmovu: Op_Fcmov(Registers.ParityFlag); break;
                case Mnemonic.Fcmovnb: Op_Fcmov(!Registers.CarryFlag); break;
                case Mnemonic.Fcmovne: Op_Fcmov(!Registers.ZeroFlag); break;
                case Mnemonic.Fcmovnbe: Op_Fcmov(!Registers.CarryFlag && !Registers.ZeroFlag); break;
                case Mnemonic.Fcmovnu: Op_Fcmov(!Registers.ParityFlag); break;
                case Mnemonic.Fldcw:
                    Registers.Fpu.ControlWord = _memory.GetWord32(GetEffectiveAddress());
                    break;
                case Mnemonic.Fstcw:
                case Mnemonic.Fnstcw:
                    _memory.SetWord32(GetEffectiveAddress(), Registers.Fpu.ControlWord);
                    break;
                case Mnemonic.Fstsw:
                case Mnemonic.Fnstsw:
                    WriteOp16(0, Registers.Fpu.StatusWord);
                    break;
                case Mnemonic.Fclex:
                case Mnemonic.Fnclex:
                    Registers.Fpu.ClearExceptions();
                    break;
                case Mnemonic.Finit:
                case Mnemonic.Fninit:
                    Registers.Fpu.ControlWord = 0x37F;
                    Registers.Fpu.StatusWord = 0;
                    Registers.Fpu.SetStackTop(7);
                    break;
                // PushStackTop() is this emulator's "push" direction (see FpuPush), so FINCSTP (pop-like)
                // maps to PopStackTop() and FDECSTP (push-like) maps to PushStackTop(), matching CPUCore.
                case Mnemonic.Fincstp: Registers.Fpu.PopStackTop(); break;
                case Mnemonic.Fdecstp: Registers.Fpu.PushStackTop(); break;

                default:
                    // An INVALID decode whose bytes run into unmapped memory is an access violation, not a missing opcode
                    if (_ins.IsInvalid && _memory.LastDecodeHitUnmappedMemory)
                        throw new AccessViolationException($"Instruction at 0x{eip:X8} runs into unmapped 32-bit memory");
                    throw new NotImplementedException($"Unimplemented 32-bit x86 instruction at 0x{eip:X8}: {_ins} (Mnemonic={_ins.Mnemonic})");
            }

            Registers.EIP = nextEip;
        }

        // *** Effective Address & Operand Accessors ***

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private uint GetEffectiveOffset()
        {
            uint addr = _ins.MemoryDisplacement;
            var baseReg = _ins.MemoryBase;
            var is16 = baseReg is Register.BX or Register.BP or Register.SI or Register.DI;
            if (baseReg != Register.None)
                addr += is16 ? GetReg16(baseReg) : GetReg32(baseReg);

            var indexReg = _ins.MemoryIndex;
            if (indexReg != Register.None)
            {
                if (indexReg is Register.SI or Register.DI)
                {
                    is16 = true;
                    addr += GetReg16(indexReg);
                }
                else
                {
                    addr += GetReg32(indexReg) * (uint)_ins.MemoryIndexScale;
                }
            }

            return is16 ? (ushort)addr : addr;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private uint GetEffectiveAddress()
        {
            var addr = GetEffectiveOffset();
            if (_ins.MemorySegment == Register.FS)
                addr += Flat32MemoryCore.TEB_BASE;

            return addr;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        /// <summary>
        ///     LOOP/LOOPE/LOOPNE counter: CX with a 16-bit address size (67h prefix), ECX otherwise. Returns counter != 0.
        /// </summary>
        private bool DecrementLoopCounter()
        {
            if (_ins.Code is Code.Loop_rel8_16_CX or Code.Loop_rel8_32_CX or Code.Loope_rel8_16_CX or Code.Loope_rel8_32_CX
                or Code.Loopne_rel8_16_CX or Code.Loopne_rel8_32_CX)
                return --Registers.CX != 0;
            return --Registers.ECX != 0;
        }

        private uint GetBranchTarget()
        {
            var kind = _ins.Op0Kind;
            return kind switch
            {
                OpKind.NearBranch32 => _ins.NearBranch32,
                OpKind.NearBranch16 => _ins.NearBranch16,
                OpKind.Register => GetReg32(_ins.Op0Register),
                OpKind.Memory => _memory.GetDWord32(GetEffectiveAddress()),
                _ => throw new NotSupportedException($"Unsupported branch operand kind: {kind}")
            };
        }

        private int GetOpSize(int opIndex = 0)
        {
            var kind = _ins.GetOpKind(opIndex);
            if (kind == OpKind.Register)
                return _ins.GetOpRegister(opIndex).GetSize();

            if (kind == OpKind.Memory)
            {
                return _ins.MemorySize switch
                {
                    MemorySize.UInt8 or MemorySize.Int8 => 1,
                    MemorySize.UInt16 or MemorySize.Int16 => 2,
                    MemorySize.UInt32 or MemorySize.Int32 or MemorySize.Float32 => 4,
                    MemorySize.UInt64 or MemorySize.Int64 or MemorySize.Float64 => 8,
                    MemorySize.UInt128 or MemorySize.Packed128_Float32 or MemorySize.Packed128_Float64 => 16,
                    _ => 4
                };
            }

            return kind switch
            {
                OpKind.Immediate8 => 1,
                OpKind.Immediate16 or OpKind.Immediate8to16 => 2,
                OpKind.Immediate32 or OpKind.Immediate8to32 => 4,
                _ => 4
            };
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private byte GetReg8(Register reg) => reg switch
        {
            Register.AL => Registers.AL,
            Register.CL => Registers.CL,
            Register.DL => Registers.DL,
            Register.BL => Registers.BL,
            Register.AH => Registers.AH,
            Register.CH => Registers.CH,
            Register.DH => Registers.DH,
            Register.BH => Registers.BH,
            _ => throw new ArgumentOutOfRangeException(nameof(reg), reg, null)
        };

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void SetReg8(Register reg, byte val)
        {
            switch (reg)
            {
                case Register.AL: Registers.AL = val; break;
                case Register.CL: Registers.CL = val; break;
                case Register.DL: Registers.DL = val; break;
                case Register.BL: Registers.BL = val; break;
                case Register.AH: Registers.AH = val; break;
                case Register.CH: Registers.CH = val; break;
                case Register.DH: Registers.DH = val; break;
                case Register.BH: Registers.BH = val; break;
                default: throw new ArgumentOutOfRangeException(nameof(reg), reg, null);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private ushort GetReg16(Register reg) => reg switch
        {
            Register.AX => Registers.AX,
            Register.CX => Registers.CX,
            Register.DX => Registers.DX,
            Register.BX => Registers.BX,
            Register.SP => Registers.SP,
            Register.BP => Registers.BP,
            Register.SI => Registers.SI,
            Register.DI => Registers.DI,
            Register.ES => Registers.ES,
            Register.CS => Registers.CS,
            Register.SS => Registers.SS,
            Register.DS => Registers.DS,
            Register.FS => Registers.FS,
            Register.GS => Registers.GS,
            _ => throw new ArgumentOutOfRangeException(nameof(reg), reg, null)
        };

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void SetReg16(Register reg, ushort val)
        {
            switch (reg)
            {
                case Register.AX: Registers.AX = val; break;
                case Register.CX: Registers.CX = val; break;
                case Register.DX: Registers.DX = val; break;
                case Register.BX: Registers.BX = val; break;
                case Register.SP: Registers.SP = val; break;
                case Register.BP: Registers.BP = val; break;
                case Register.SI: Registers.SI = val; break;
                case Register.DI: Registers.DI = val; break;
                case Register.ES: Registers.ES = val; break;
                case Register.CS: Registers.CS = val; break;
                case Register.SS: Registers.SS = val; break;
                case Register.DS: Registers.DS = val; break;
                case Register.FS: Registers.FS = val; break;
                case Register.GS: Registers.GS = val; break;
                default: throw new ArgumentOutOfRangeException(nameof(reg), reg, null);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private uint GetReg32(Register reg) => reg switch
        {
            Register.EAX => Registers.EAX,
            Register.ECX => Registers.ECX,
            Register.EDX => Registers.EDX,
            Register.EBX => Registers.EBX,
            Register.ESP => Registers.ESP,
            Register.EBP => Registers.EBP,
            Register.ESI => Registers.ESI,
            Register.EDI => Registers.EDI,
            Register.EIP => Registers.EIP,
            _ => throw new ArgumentOutOfRangeException(nameof(reg), reg, null)
        };

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void SetReg32(Register reg, uint val)
        {
            switch (reg)
            {
                case Register.EAX: Registers.EAX = val; break;
                case Register.ECX: Registers.ECX = val; break;
                case Register.EDX: Registers.EDX = val; break;
                case Register.EBX: Registers.EBX = val; break;
                case Register.ESP: Registers.ESP = val; break;
                case Register.EBP: Registers.EBP = val; break;
                case Register.ESI: Registers.ESI = val; break;
                case Register.EDI: Registers.EDI = val; break;
                default: throw new ArgumentOutOfRangeException(nameof(reg), reg, null);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private byte ReadOp8(int opIndex)
        {
            var kind = _ins.GetOpKind(opIndex);
            return kind switch
            {
                OpKind.Register => GetReg8(_ins.GetOpRegister(opIndex)),
                OpKind.Memory => _memory.GetByte32(GetEffectiveAddress()),
                OpKind.Immediate8 => _ins.Immediate8,
                OpKind.Immediate8_2nd => _ins.Immediate8_2nd,
                _ => throw new NotSupportedException($"ReadOp8 unsupported kind {kind}")
            };
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private ushort ReadOp16(int opIndex)
        {
            var kind = _ins.GetOpKind(opIndex);
            return kind switch
            {
                OpKind.Register => GetReg16(_ins.GetOpRegister(opIndex)),
                OpKind.Memory => _memory.GetWord32(GetEffectiveAddress()),
                OpKind.Immediate16 => _ins.Immediate16,
                OpKind.Immediate8to16 => (ushort)_ins.Immediate8to16,
                OpKind.Immediate8 => _ins.Immediate8,
                _ => throw new NotSupportedException($"ReadOp16 unsupported kind {kind}")
            };
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private uint ReadOp32(int opIndex)
        {
            var kind = _ins.GetOpKind(opIndex);
            return kind switch
            {
                OpKind.Register => GetReg32(_ins.GetOpRegister(opIndex)),
                OpKind.Memory => _memory.GetDWord32(GetEffectiveAddress()),
                OpKind.Immediate32 => _ins.Immediate32,
                OpKind.Immediate8to32 => (uint)_ins.Immediate8to32,
                OpKind.Immediate16 => _ins.Immediate16,
                OpKind.Immediate8 => _ins.Immediate8,
                _ => throw new NotSupportedException($"ReadOp32 unsupported kind {kind}")
            };
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void WriteOp8(int opIndex, byte val)
        {
            if (_ins.GetOpKind(opIndex) == OpKind.Register)
                SetReg8(_ins.GetOpRegister(opIndex), val);
            else
                _memory.SetByte32(GetEffectiveAddress(), val);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void WriteOp16(int opIndex, ushort val)
        {
            if (_ins.GetOpKind(opIndex) == OpKind.Register)
                SetReg16(_ins.GetOpRegister(opIndex), val);
            else
                _memory.SetWord32(GetEffectiveAddress(), val);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void WriteOp32(int opIndex, uint val)
        {
            if (_ins.GetOpKind(opIndex) == OpKind.Register)
                SetReg32(_ins.GetOpRegister(opIndex), val);
            else
                _memory.SetDWord32(GetEffectiveAddress(), val);
        }

        // *** Flag Helpers ***

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool Parity(byte b) => (BitOperations.PopCount(b) & 1) == 0;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void EvalSzp8(byte r)
        {
            Registers.ZeroFlag = r == 0;
            Registers.SignFlag = (r & 0x80) != 0;
            Registers.ParityFlag = Parity(r);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void EvalSzp16(ushort r)
        {
            Registers.ZeroFlag = r == 0;
            Registers.SignFlag = (r & 0x8000) != 0;
            Registers.ParityFlag = Parity((byte)r);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void EvalSzp32(uint r)
        {
            Registers.ZeroFlag = r == 0;
            Registers.SignFlag = (r & 0x80000000u) != 0;
            Registers.ParityFlag = Parity((byte)r);
        }

        // *** Control Flow Handlers ***

        private void Op_Call(uint nextEip)
        {
            var target = GetBranchTarget();
            PushDWord(nextEip);
            Registers.EIP = target;
        }

        private void Op_Ret()
        {
            var retAddr = PopDWord();
            if (_ins.OpCount > 0)
                Registers.ESP += _ins.Immediate16;

            Registers.EIP = retAddr;
            if (retAddr == Flat32MemoryCore.HALT_SENTINEL)
                Registers.Halt = true;
        }

        private void Op_Jmp()
        {
            Registers.EIP = GetBranchTarget();
        }

        // *** Data Movement Handlers ***

        private void Op_Mov()
        {
            if (_ins.Op1Kind == OpKind.Register && _ins.Op1Register.IsSegmentRegister())
            {
                var seg = GetReg16(_ins.Op1Register);
                if (GetOpSize(0) == 4)
                    WriteOp32(0, seg);
                else
                    WriteOp16(0, seg);
                return;
            }

            if (_ins.Op0Kind == OpKind.Register && _ins.Op0Register.IsSegmentRegister())
            {
                var val = GetOpSize(1) == 4 ? (ushort)ReadOp32(1) : ReadOp16(1);
                SetReg16(_ins.Op0Register, val);
                return;
            }

            switch (GetOpSize(0))
            {
                case 1: WriteOp8(0, ReadOp8(1)); break;
                case 2: WriteOp16(0, ReadOp16(1)); break;
                case 4: WriteOp32(0, ReadOp32(1)); break;
                default: throw new NotSupportedException($"MOV size {GetOpSize(0)}");
            }
        }

        private void Op_Movzx()
        {
            uint val = GetOpSize(1) == 1 ? ReadOp8(1) : ReadOp16(1);
            if (GetOpSize(0) == 2)
                WriteOp16(0, (ushort)val);
            else
                WriteOp32(0, val);
        }

        private void Op_Movsx()
        {
            int val = GetOpSize(1) == 1 ? (sbyte)ReadOp8(1) : (short)ReadOp16(1);
            if (GetOpSize(0) == 2)
                WriteOp16(0, (ushort)val);
            else
                WriteOp32(0, (uint)val);
        }

        private void Op_Lea()
        {
            // LEA computes the effective offset without adding any segment base (e.g. FS:)
            var ea = GetEffectiveOffset();
            if (GetOpSize(0) == 2)
                WriteOp16(0, (ushort)ea);
            else
                WriteOp32(0, ea);
        }

        private void Op_Xchg()
        {
            var memOp = _ins.Op0Kind == OpKind.Memory ? 0 : (_ins.Op1Kind == OpKind.Memory ? 1 : -1);
            if (memOp >= 0)
            {
                var regOp = memOp ^ 1;
                var addr = GetEffectiveAddress();
                switch (GetOpSize(0))
                {
                    case 1:
                        var m1 = _memory.GetByte32(addr); var r1 = ReadOp8(regOp);
                        _memory.SetByte32(addr, r1); WriteOp8(regOp, m1);
                        break;
                    case 2:
                        var m2 = _memory.GetWord32(addr); var r2 = ReadOp16(regOp);
                        _memory.SetWord32(addr, r2); WriteOp16(regOp, m2);
                        break;
                    case 4:
                        var m4 = _memory.GetDWord32(addr); var r4 = ReadOp32(regOp);
                        _memory.SetDWord32(addr, r4); WriteOp32(regOp, m4);
                        break;
                }
                return;
            }

            switch (GetOpSize(0))
            {
                case 1:
                    var a1 = ReadOp8(0); var b1 = ReadOp8(1);
                    WriteOp8(0, b1); WriteOp8(1, a1);
                    break;
                case 2:
                    var a2 = ReadOp16(0); var b2 = ReadOp16(1);
                    WriteOp16(0, b2); WriteOp16(1, a2);
                    break;
                case 4:
                    var a4 = ReadOp32(0); var b4 = ReadOp32(1);
                    WriteOp32(0, b4); WriteOp32(1, a4);
                    break;
            }
        }

        private void Op_Cmpxchg()
        {
            switch (GetOpSize(0))
            {
                case 1:
                    var dst1 = ReadOp8(0);
                    ExecAlu8(7, Registers.AL, dst1);
                    if (Registers.ZeroFlag) WriteOp8(0, ReadOp8(1));
                    else Registers.AL = dst1;
                    break;
                case 2:
                    var dst2 = ReadOp16(0);
                    ExecAlu16(7, Registers.AX, dst2);
                    if (Registers.ZeroFlag) WriteOp16(0, ReadOp16(1));
                    else Registers.AX = dst2;
                    break;
                case 4:
                    var dst4 = ReadOp32(0);
                    ExecAlu32(7, Registers.EAX, dst4);
                    if (Registers.ZeroFlag) WriteOp32(0, ReadOp32(1));
                    else Registers.EAX = dst4;
                    break;
            }
        }

        private void Op_Cmpxchg8b()
        {
            var addr = GetEffectiveAddress();
            var memLo = _memory.GetDWord32(addr);
            var memHi = _memory.GetDWord32(addr + 4);
            if (memLo == Registers.EAX && memHi == Registers.EDX)
            {
                _memory.SetDWord32(addr, Registers.EBX);
                _memory.SetDWord32(addr + 4, Registers.ECX);
                Registers.ZeroFlag = true;
            }
            else
            {
                Registers.EAX = memLo;
                Registers.EDX = memHi;
                Registers.ZeroFlag = false;
            }
        }

        private void Op_Xadd()
        {
            if (_ins.Op0Kind == OpKind.Memory)
            {
                var addr = GetEffectiveAddress();
                switch (GetOpSize(0))
                {
                    case 1:
                        var d1 = _memory.GetByte32(addr); var s1 = ReadOp8(1);
                        var r1 = ExecAlu8(0, d1, s1); _memory.SetByte32(addr, r1); WriteOp8(1, d1);
                        break;
                    case 2:
                        var d2 = _memory.GetWord32(addr); var s2 = ReadOp16(1);
                        var r2 = ExecAlu16(0, d2, s2); _memory.SetWord32(addr, r2); WriteOp16(1, d2);
                        break;
                    case 4:
                        var d4 = _memory.GetDWord32(addr); var s4 = ReadOp32(1);
                        var r4 = ExecAlu32(0, d4, s4); _memory.SetDWord32(addr, r4); WriteOp32(1, d4);
                        break;
                }
                return;
            }

            switch (GetOpSize(0))
            {
                case 1:
                    var d1 = ReadOp8(0); var s1 = ReadOp8(1);
                    var r1 = ExecAlu8(0, d1, s1); WriteOp8(1, d1); WriteOp8(0, r1);
                    break;
                case 2:
                    var d2 = ReadOp16(0); var s2 = ReadOp16(1);
                    var r2 = ExecAlu16(0, d2, s2); WriteOp16(1, d2); WriteOp16(0, r2);
                    break;
                case 4:
                    var d4 = ReadOp32(0); var s4 = ReadOp32(1);
                    var r4 = ExecAlu32(0, d4, s4); WriteOp32(1, d4); WriteOp32(0, r4);
                    break;
            }
        }

        private void Op_Bswap()
        {
            var v = ReadOp32(0);
            WriteOp32(0, ((v & 0xFF) << 24) | ((v & 0xFF00) << 8) | ((v >> 8) & 0xFF00) | ((v >> 24) & 0xFF));
        }

        private void Op_Cmov(bool cond)
        {
            // The source is always read, as on hardware: a bad address faults even when the move isn't taken
            if (GetOpSize(0) == 2)
            {
                var value = ReadOp16(1);
                if (cond) WriteOp16(0, value);
            }
            else
            {
                var value = ReadOp32(1);
                if (cond) WriteOp32(0, value);
            }
        }

        // *** Stack Handlers ***

        private void Op_Push()
        {
            var kind = _ins.Op0Kind;
            if (kind == OpKind.Register && _ins.Op0Register.IsSegmentRegister())
            {
                // 4 bytes normally; 2 with a 66h operand-size prefix
                if (_ins.StackPointerIncrement == -2)
                    Push(GetReg16(_ins.Op0Register));
                else
                    PushDWord(GetReg16(_ins.Op0Register));
                return;
            }

            if (GetOpSize(0) == 2 && kind != OpKind.Immediate8to32)
                Push(ReadOp16(0));
            else
                PushDWord(ReadOp32(0));
        }

        private void Op_Pop()
        {
            var kind = _ins.Op0Kind;
            if (kind == OpKind.Register && _ins.Op0Register.IsSegmentRegister())
            {
                SetReg16(_ins.Op0Register, _ins.StackPointerIncrement == 2 ? PopWord() : (ushort)PopDWord());
                return;
            }

            // ESP is incremented before a memory destination's address is computed (it may be ESP-relative), but if the
            // store faults the instruction must not have happened, so ESP is restored
            var esp = Registers.ESP;
            try
            {
                if (GetOpSize(0) == 2)
                    WriteOp16(0, PopWord());
                else
                    WriteOp32(0, PopDWord());
            }
            catch
            {
                Registers.ESP = esp;
                throw;
            }
        }

        private void Op_Pushad()
        {
            var origEsp = Registers.ESP;
            try
            {
                PushDWord(Registers.EAX);
                PushDWord(Registers.ECX);
                PushDWord(Registers.EDX);
                PushDWord(Registers.EBX);
                PushDWord(origEsp);
                PushDWord(Registers.EBP);
                PushDWord(Registers.ESI);
                PushDWord(Registers.EDI);
            }
            catch
            {
                Registers.ESP = origEsp;
                throw;
            }
        }

        private void Op_Popad()
        {
            var esp = Registers.ESP;
            var edi = _memory.GetDWord32(esp);
            var esi = _memory.GetDWord32(esp + 4);
            var ebp = _memory.GetDWord32(esp + 8);
            var ebx = _memory.GetDWord32(esp + 16);
            var edx = _memory.GetDWord32(esp + 20);
            var ecx = _memory.GetDWord32(esp + 24);
            var eax = _memory.GetDWord32(esp + 28);
            Registers.EDI = edi;
            Registers.ESI = esi;
            Registers.EBP = ebp;
            Registers.EBX = ebx;
            Registers.EDX = edx;
            Registers.ECX = ecx;
            Registers.EAX = eax;
            Registers.ESP = esp + 32;
        }

        private void Op_Pusha()
        {
            var origEsp = Registers.ESP;
            var origSp = Registers.SP;
            try
            {
                Push(Registers.AX);
                Push(Registers.CX);
                Push(Registers.DX);
                Push(Registers.BX);
                Push(origSp);
                Push(Registers.BP);
                Push(Registers.SI);
                Push(Registers.DI);
            }
            catch
            {
                Registers.ESP = origEsp;
                throw;
            }
        }

        private void Op_Popa()
        {
            var esp = Registers.ESP;
            var di = _memory.GetWord32(esp);
            var si = _memory.GetWord32(esp + 2);
            var bp = _memory.GetWord32(esp + 4);
            var bx = _memory.GetWord32(esp + 8);
            var dx = _memory.GetWord32(esp + 10);
            var cx = _memory.GetWord32(esp + 12);
            var ax = _memory.GetWord32(esp + 14);
            Registers.DI = di;
            Registers.SI = si;
            Registers.BP = bp;
            Registers.BX = bx;
            Registers.DX = dx;
            Registers.CX = cx;
            Registers.AX = ax;
            Registers.ESP = esp + 16;
        }

        private void Op_Enter()
        {
            var allocSize = _ins.Immediate16;
            var nesting = _ins.Immediate8_2nd & 0x1F;
            var origEsp = Registers.ESP;
            var origEbp = Registers.EBP;
            try
            {
                PushDWord(origEbp);
                var frameTemp = Registers.ESP;
                if (nesting > 0)
                {
                    var ebp = origEbp;
                    for (var i = 1; i < nesting; i++)
                    {
                        ebp -= 4;
                        PushDWord(_memory.GetDWord32(ebp));
                    }
                    PushDWord(frameTemp);
                }
                Registers.EBP = frameTemp;
                Registers.ESP -= allocSize;
            }
            catch
            {
                Registers.ESP = origEsp;
                Registers.EBP = origEbp;
                throw;
            }
        }

        // *** ALU Handlers ***

        private byte ExecAlu8(int op, byte dst, byte src)
        {
            int c = (op == 2 || op == 3) && Registers.CarryFlag ? 1 : 0;
            byte res;
            switch (op)
            {
                case 0: // ADD
                case 2: // ADC
                    int sum = dst + src + c;
                    res = (byte)sum;
                    Registers.CarryFlag = sum > 0xFF;
                    Registers.OverflowFlag = (((dst ^ ~src) & (dst ^ res)) & 0x80) != 0;
                    Registers.AuxiliaryCarryFlag = ((dst ^ src ^ res) & 0x10) != 0;
                    EvalSzp8(res);
                    return res;
                case 5: // SUB
                case 3: // SBB
                case 7: // CMP
                    int diff = dst - src - c;
                    res = (byte)diff;
                    Registers.CarryFlag = diff < 0;
                    Registers.OverflowFlag = (((dst ^ src) & (dst ^ res)) & 0x80) != 0;
                    Registers.AuxiliaryCarryFlag = ((dst ^ src ^ res) & 0x10) != 0;
                    EvalSzp8(res);
                    return res;
                case 1: // OR
                    res = (byte)(dst | src);
                    Registers.CarryFlag = Registers.OverflowFlag = Registers.AuxiliaryCarryFlag = false;
                    EvalSzp8(res);
                    return res;
                case 4: // AND
                    res = (byte)(dst & src);
                    Registers.CarryFlag = Registers.OverflowFlag = Registers.AuxiliaryCarryFlag = false;
                    EvalSzp8(res);
                    return res;
                case 6: // XOR
                    res = (byte)(dst ^ src);
                    Registers.CarryFlag = Registers.OverflowFlag = Registers.AuxiliaryCarryFlag = false;
                    EvalSzp8(res);
                    return res;
                default:
                    throw new ArgumentOutOfRangeException(nameof(op));
            }
        }

        private ushort ExecAlu16(int op, ushort dst, ushort src)
        {
            int c = (op == 2 || op == 3) && Registers.CarryFlag ? 1 : 0;
            ushort res;
            switch (op)
            {
                case 0:
                case 2:
                    int sum = dst + src + c;
                    res = (ushort)sum;
                    Registers.CarryFlag = sum > 0xFFFF;
                    Registers.OverflowFlag = (((dst ^ ~src) & (dst ^ res)) & 0x8000) != 0;
                    Registers.AuxiliaryCarryFlag = ((dst ^ src ^ res) & 0x10) != 0;
                    EvalSzp16(res);
                    return res;
                case 5:
                case 3:
                case 7:
                    int diff = dst - src - c;
                    res = (ushort)diff;
                    Registers.CarryFlag = diff < 0;
                    Registers.OverflowFlag = (((dst ^ src) & (dst ^ res)) & 0x8000) != 0;
                    Registers.AuxiliaryCarryFlag = ((dst ^ src ^ res) & 0x10) != 0;
                    EvalSzp16(res);
                    return res;
                case 1:
                    res = (ushort)(dst | src);
                    Registers.CarryFlag = Registers.OverflowFlag = Registers.AuxiliaryCarryFlag = false;
                    EvalSzp16(res);
                    return res;
                case 4:
                    res = (ushort)(dst & src);
                    Registers.CarryFlag = Registers.OverflowFlag = Registers.AuxiliaryCarryFlag = false;
                    EvalSzp16(res);
                    return res;
                case 6:
                    res = (ushort)(dst ^ src);
                    Registers.CarryFlag = Registers.OverflowFlag = Registers.AuxiliaryCarryFlag = false;
                    EvalSzp16(res);
                    return res;
                default:
                    throw new ArgumentOutOfRangeException(nameof(op));
            }
        }

        private uint ExecAlu32(int op, uint dst, uint src)
        {
            ulong c = (op == 2 || op == 3) && Registers.CarryFlag ? 1UL : 0UL;
            uint res;
            switch (op)
            {
                case 0:
                case 2:
                    ulong sum = (ulong)dst + src + c;
                    res = (uint)sum;
                    Registers.CarryFlag = sum > 0xFFFFFFFFUL;
                    Registers.OverflowFlag = (((dst ^ ~src) & (dst ^ res)) & 0x80000000u) != 0;
                    Registers.AuxiliaryCarryFlag = ((dst ^ src ^ res) & 0x10u) != 0;
                    EvalSzp32(res);
                    return res;
                case 5:
                case 3:
                case 7:
                    long diff = (long)dst - src - (long)c;
                    res = (uint)diff;
                    Registers.CarryFlag = diff < 0;
                    Registers.OverflowFlag = (((dst ^ src) & (dst ^ res)) & 0x80000000u) != 0;
                    Registers.AuxiliaryCarryFlag = ((dst ^ src ^ res) & 0x10u) != 0;
                    EvalSzp32(res);
                    return res;
                case 1:
                    res = dst | src;
                    Registers.CarryFlag = Registers.OverflowFlag = Registers.AuxiliaryCarryFlag = false;
                    EvalSzp32(res);
                    return res;
                case 4:
                    res = dst & src;
                    Registers.CarryFlag = Registers.OverflowFlag = Registers.AuxiliaryCarryFlag = false;
                    EvalSzp32(res);
                    return res;
                case 6:
                    res = dst ^ src;
                    Registers.CarryFlag = Registers.OverflowFlag = Registers.AuxiliaryCarryFlag = false;
                    EvalSzp32(res);
                    return res;
                default:
                    throw new ArgumentOutOfRangeException(nameof(op));
            }
        }

        private void Op_Alu(int op)
        {
            switch (GetOpSize(0))
            {
                case 1:
                    var r1 = ExecAlu8(op, ReadOp8(0), ReadOp8(1));
                    if (op != 7) WriteOp8(0, r1);
                    break;
                case 2:
                    var r2 = ExecAlu16(op, ReadOp16(0), ReadOp16(1));
                    if (op != 7) WriteOp16(0, r2);
                    break;
                case 4:
                    var r4 = ExecAlu32(op, ReadOp32(0), ReadOp32(1));
                    if (op != 7) WriteOp32(0, r4);
                    break;
            }
        }

        private void Op_Test()
        {
            switch (GetOpSize(0))
            {
                case 1: ExecAlu8(4, ReadOp8(0), ReadOp8(1)); break;
                case 2: ExecAlu16(4, ReadOp16(0), ReadOp16(1)); break;
                case 4: ExecAlu32(4, ReadOp32(0), ReadOp32(1)); break;
            }
        }

        private void Op_IncDec(bool isInc)
        {
            var savedCf = Registers.CarryFlag;
            switch (GetOpSize(0))
            {
                case 1: WriteOp8(0, ExecAlu8(isInc ? 0 : 5, ReadOp8(0), 1)); break;
                case 2: WriteOp16(0, ExecAlu16(isInc ? 0 : 5, ReadOp16(0), 1)); break;
                case 4: WriteOp32(0, ExecAlu32(isInc ? 0 : 5, ReadOp32(0), 1)); break;
            }
            Registers.CarryFlag = savedCf;
        }

        private void Op_Neg()
        {
            switch (GetOpSize(0))
            {
                case 1: WriteOp8(0, ExecAlu8(5, 0, ReadOp8(0))); break;
                case 2: WriteOp16(0, ExecAlu16(5, 0, ReadOp16(0))); break;
                case 4: WriteOp32(0, ExecAlu32(5, 0, ReadOp32(0))); break;
            }
        }

        private void Op_Not()
        {
            switch (GetOpSize(0))
            {
                case 1: WriteOp8(0, (byte)~ReadOp8(0)); break;
                case 2: WriteOp16(0, (ushort)~ReadOp16(0)); break;
                case 4: WriteOp32(0, ~ReadOp32(0)); break;
            }
        }

        private void Op_Mul()
        {
            switch (GetOpSize(0))
            {
                case 1:
                    var r1 = (ushort)(Registers.AL * ReadOp8(0));
                    Registers.AX = r1;
                    Registers.CarryFlag = Registers.OverflowFlag = (r1 >> 8) != 0;
                    break;
                case 2:
                    var r2 = (uint)Registers.AX * ReadOp16(0);
                    Registers.AX = (ushort)r2;
                    Registers.DX = (ushort)(r2 >> 16);
                    Registers.CarryFlag = Registers.OverflowFlag = Registers.DX != 0;
                    break;
                case 4:
                    var r4 = (ulong)Registers.EAX * ReadOp32(0);
                    Registers.EAX = (uint)r4;
                    Registers.EDX = (uint)(r4 >> 32);
                    Registers.CarryFlag = Registers.OverflowFlag = Registers.EDX != 0;
                    break;
            }
        }

        private void Op_Imul()
        {
            if (_ins.OpCount == 1)
            {
                switch (GetOpSize(0))
                {
                    case 1:
                        var r1 = (short)((sbyte)Registers.AL * (sbyte)ReadOp8(0));
                        Registers.AX = (ushort)r1;
                        Registers.CarryFlag = Registers.OverflowFlag = r1 != (sbyte)r1;
                        break;
                    case 2:
                        var r2 = (int)(short)Registers.AX * (short)ReadOp16(0);
                        Registers.AX = (ushort)r2;
                        Registers.DX = (ushort)(r2 >> 16);
                        Registers.CarryFlag = Registers.OverflowFlag = r2 != (short)r2;
                        break;
                    case 4:
                        var r4 = (long)(int)Registers.EAX * (int)ReadOp32(0);
                        Registers.EAX = (uint)r4;
                        Registers.EDX = (uint)(r4 >> 32);
                        Registers.CarryFlag = Registers.OverflowFlag = r4 != (int)r4;
                        break;
                }
            }
            else if (_ins.OpCount == 2)
            {
                if (GetOpSize(0) == 2)
                {
                    var r2 = (int)(short)ReadOp16(0) * (short)ReadOp16(1);
                    WriteOp16(0, (ushort)r2);
                    Registers.CarryFlag = Registers.OverflowFlag = r2 != (short)r2;
                }
                else
                {
                    WriteOp32(0, ExecImul32((int)ReadOp32(0), (int)ReadOp32(1)));
                }
            }
            else // 3-operand IMUL r, r/m, imm
            {
                if (GetOpSize(0) == 2)
                {
                    var r2 = (int)(short)ReadOp16(1) * (short)ReadOp16(2);
                    WriteOp16(0, (ushort)r2);
                    Registers.CarryFlag = Registers.OverflowFlag = r2 != (short)r2;
                }
                else
                {
                    WriteOp32(0, ExecImul32((int)ReadOp32(1), (int)ReadOp32(2)));
                }
            }
        }

        /// <summary>
        ///     #DE: a zero divisor, or a quotient that doesn't fit the destination
        /// </summary>
        private static DivideByZeroException DivideError(string reason) =>
            new($"Divide error (#DE): {reason}");

        private void Op_Div()
        {
            switch (GetOpSize(0))
            {
                case 1:
                {
                    var d = ReadOp8(0);
                    if (d == 0) throw DivideError("divide by zero");
                    var q = (uint)Registers.AX / d;
                    if (q > byte.MaxValue) throw DivideError("quotient overflow");
                    var m = (uint)Registers.AX % d;
                    Registers.AL = (byte)q;
                    Registers.AH = (byte)m;
                    break;
                }
                case 2:
                {
                    var d = ReadOp16(0);
                    if (d == 0) throw DivideError("divide by zero");
                    var n = ((uint)Registers.DX << 16) | Registers.AX;
                    var q = n / d;
                    if (q > ushort.MaxValue) throw DivideError("quotient overflow");
                    Registers.AX = (ushort)q;
                    Registers.DX = (ushort)(n % d);
                    break;
                }
                case 4:
                {
                    var d = ReadOp32(0);
                    if (d == 0) throw DivideError("divide by zero");
                    var n = ((ulong)Registers.EDX << 32) | Registers.EAX;
                    var q = n / d;
                    if (q > uint.MaxValue) throw DivideError("quotient overflow");
                    Registers.EAX = (uint)q;
                    Registers.EDX = (uint)(n % d);
                    break;
                }
            }
        }

        private void Op_Idiv()
        {
            switch (GetOpSize(0))
            {
                case 1:
                {
                    int d = (sbyte)ReadOp8(0);
                    if (d == 0) throw DivideError("divide by zero");
                    int n = (short)Registers.AX;
                    var q = n / d;
                    if (q < sbyte.MinValue || q > sbyte.MaxValue) throw DivideError("quotient overflow");
                    Registers.AL = (byte)q;
                    Registers.AH = (byte)(n % d);
                    break;
                }
                case 2:
                {
                    long d = (short)ReadOp16(0);
                    if (d == 0) throw DivideError("divide by zero");
                    long n = (int)(((uint)Registers.DX << 16) | Registers.AX);
                    var q = n / d;
                    if (q < short.MinValue || q > short.MaxValue) throw DivideError("quotient overflow");
                    Registers.AX = (ushort)q;
                    Registers.DX = (ushort)(n % d);
                    break;
                }
                case 4:
                {
                    long d = (int)ReadOp32(0);
                    if (d == 0) throw DivideError("divide by zero");
                    var n = (long)(((ulong)Registers.EDX << 32) | Registers.EAX);
                    // long.MinValue / -1 overflows long itself (.NET throws OverflowException); it is also #DE on x86
                    if (n == long.MinValue && d == -1) throw DivideError("quotient overflow");
                    var q = n / d;
                    if (q < int.MinValue || q > int.MaxValue) throw DivideError("quotient overflow");
                    Registers.EAX = (uint)q;
                    Registers.EDX = (uint)(n % d);
                    break;
                }
            }
        }

        // *** Shifts & Rotates ***

        private void Op_Shift(int subOp)
        {
            var count = ReadOp8(1) & 0x1F;
            if (count == 0)
                return;

            var size = GetOpSize(0);
            if (size == 1)
            {
                WriteOp8(0, ExecShift8(subOp, ReadOp8(0), count));
            }
            else if (size == 2)
            {
                ushort v = ReadOp16(0), r = v;
                switch (subOp)
                {
                    case 0:
                        var rc = count & 15;
                        r = rc == 0 ? v : (ushort)((v << rc) | (v >> (16 - rc)));
                        Registers.CarryFlag = (r & 1) != 0;
                        if (count == 1) Registers.OverflowFlag = ((r >> 15) ^ (r & 1)) != 0;
                        break;
                    case 1:
                        var rrc = count & 15;
                        r = rrc == 0 ? v : (ushort)((v >> rrc) | (v << (16 - rrc)));
                        Registers.CarryFlag = (r & 0x8000) != 0;
                        if (count == 1) Registers.OverflowFlag = (((r >> 15) ^ (r >> 14)) & 1) != 0;
                        break;
                    case 2:
                        for (var i = 0; i < count % 17; i++)
                        {
                            var msb = (r & 0x8000) != 0;
                            r = (ushort)((r << 1) | (Registers.CarryFlag ? 1 : 0));
                            Registers.CarryFlag = msb;
                        }
                        if (count == 1) Registers.OverflowFlag = ((r & 0x8000) != 0) ^ Registers.CarryFlag;
                        break;
                    case 3:
                        for (var i = 0; i < count % 17; i++)
                        {
                            var lsb = (r & 1) != 0;
                            r = (ushort)((r >> 1) | (Registers.CarryFlag ? 0x8000 : 0));
                            Registers.CarryFlag = lsb;
                        }
                        if (count == 1) Registers.OverflowFlag = (((r >> 15) ^ (r >> 14)) & 1) != 0;
                        break;
                    case 4:
                        r = count < 16 ? (ushort)(v << count) : (ushort)0;
                        Registers.CarryFlag = count <= 16 && ((v >> (16 - count)) & 1) != 0;
                        if (count == 1) Registers.OverflowFlag = ((r & 0x8000) != 0) ^ Registers.CarryFlag;
                        EvalSzp16(r);
                        break;
                    case 5:
                        r = count < 16 ? (ushort)(v >> count) : (ushort)0;
                        Registers.CarryFlag = count <= 16 && ((v >> (count - 1)) & 1) != 0;
                        if (count == 1) Registers.OverflowFlag = (v & 0x8000) != 0;
                        EvalSzp16(r);
                        break;
                    case 7:
                        short sv = (short)v;
                        r = count < 16 ? (ushort)(sv >> count) : (sv < 0 ? (ushort)0xFFFF : (ushort)0);
                        Registers.CarryFlag = count < 16 ? ((sv >> (count - 1)) & 1) != 0 : sv < 0;
                        if (count == 1) Registers.OverflowFlag = false;
                        EvalSzp16(r);
                        break;
                }
                WriteOp16(0, r);
            }
            else
            {
                WriteOp32(0, ExecShift32(subOp, ReadOp32(0), count));
            }
        }

        /// <summary>
        ///     8-bit ROL/ROR/RCL/RCR/SHL/SHR/SAR (subOp 0-5, 7) with flags; count is already masked to 5 bits and non-zero.
        ///     Shared by the decoded (Tick) and raw-byte (ExecuteFast) paths so they cannot diverge.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private byte ExecShift8(int subOp, byte v, int count)
        {
            byte r = v;
            switch (subOp)
            {
                case 0: // ROL
                    var rc = count & 7;
                    r = rc == 0 ? v : (byte)((v << rc) | (v >> (8 - rc)));
                    Registers.CarryFlag = (r & 1) != 0;
                    if (count == 1) Registers.OverflowFlag = ((r >> 7) ^ (r & 1)) != 0;
                    break;
                case 1: // ROR
                    var rrc = count & 7;
                    r = rrc == 0 ? v : (byte)((v >> rrc) | (v << (8 - rrc)));
                    Registers.CarryFlag = (r & 0x80) != 0;
                    if (count == 1) Registers.OverflowFlag = (((r >> 7) ^ (r >> 6)) & 1) != 0;
                    break;
                case 2: // RCL
                    for (var i = 0; i < count % 9; i++)
                    {
                        var msb = (r & 0x80) != 0;
                        r = (byte)((r << 1) | (Registers.CarryFlag ? 1 : 0));
                        Registers.CarryFlag = msb;
                    }
                    if (count == 1) Registers.OverflowFlag = ((r & 0x80) != 0) ^ Registers.CarryFlag;
                    break;
                case 3: // RCR
                    for (var i = 0; i < count % 9; i++)
                    {
                        var lsb = (r & 1) != 0;
                        r = (byte)((r >> 1) | (Registers.CarryFlag ? 0x80 : 0));
                        Registers.CarryFlag = lsb;
                    }
                    if (count == 1) Registers.OverflowFlag = (((r >> 7) ^ (r >> 6)) & 1) != 0;
                    break;
                case 4: // SHL
                    r = count < 8 ? (byte)(v << count) : (byte)0;
                    Registers.CarryFlag = count <= 8 && ((v >> (8 - count)) & 1) != 0;
                    if (count == 1) Registers.OverflowFlag = ((r & 0x80) != 0) ^ Registers.CarryFlag;
                    EvalSzp8(r);
                    break;
                case 5: // SHR
                    r = count < 8 ? (byte)(v >> count) : (byte)0;
                    Registers.CarryFlag = count <= 8 && ((v >> (count - 1)) & 1) != 0;
                    if (count == 1) Registers.OverflowFlag = (v & 0x80) != 0;
                    EvalSzp8(r);
                    break;
                case 7: // SAR
                    sbyte sv = (sbyte)v;
                    r = count < 8 ? (byte)(sv >> count) : (sv < 0 ? (byte)0xFF : (byte)0);
                    Registers.CarryFlag = count < 8 ? ((sv >> (count - 1)) & 1) != 0 : sv < 0;
                    if (count == 1) Registers.OverflowFlag = false;
                    EvalSzp8(r);
                    break;
            }
            return r;
        }

        /// <summary>
        ///     32-bit ROL/ROR/RCL/RCR/SHL/SHR/SAR (subOp 0-5, 7) with flags; count is already masked to 5 bits and non-zero.
        ///     Shared by the decoded (Tick) and raw-byte (ExecuteFast) paths so they cannot diverge.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private uint ExecShift32(int subOp, uint v, int count)
        {
            uint r = v;
            switch (subOp)
            {
                case 0:
                    r = BitOperations.RotateLeft(v, count);
                    Registers.CarryFlag = (r & 1) != 0;
                    if (count == 1) Registers.OverflowFlag = ((r >> 31) ^ (r & 1)) != 0;
                    break;
                case 1:
                    r = BitOperations.RotateRight(v, count);
                    Registers.CarryFlag = (r & 0x80000000u) != 0;
                    if (count == 1) Registers.OverflowFlag = (((r >> 31) ^ (r >> 30)) & 1) != 0;
                    break;
                case 2:
                    for (var i = 0; i < count; i++)
                    {
                        var msb = (r & 0x80000000u) != 0;
                        r = (r << 1) | (Registers.CarryFlag ? 1u : 0u);
                        Registers.CarryFlag = msb;
                    }
                    if (count == 1) Registers.OverflowFlag = ((r & 0x80000000u) != 0) ^ Registers.CarryFlag;
                    break;
                case 3:
                    for (var i = 0; i < count; i++)
                    {
                        var lsb = (r & 1) != 0;
                        r = (r >> 1) | (Registers.CarryFlag ? 0x80000000u : 0u);
                        Registers.CarryFlag = lsb;
                    }
                    if (count == 1) Registers.OverflowFlag = (((r >> 31) ^ (r >> 30)) & 1) != 0;
                    break;
                case 4:
                    r = v << count;
                    Registers.CarryFlag = ((v >> (32 - count)) & 1) != 0;
                    if (count == 1) Registers.OverflowFlag = ((r & 0x80000000u) != 0) ^ Registers.CarryFlag;
                    EvalSzp32(r);
                    break;
                case 5:
                    r = v >> count;
                    Registers.CarryFlag = ((v >> (count - 1)) & 1) != 0;
                    if (count == 1) Registers.OverflowFlag = (v & 0x80000000u) != 0;
                    EvalSzp32(r);
                    break;
                case 7:
                    int sv = (int)v;
                    r = (uint)(sv >> count);
                    Registers.CarryFlag = ((sv >> (count - 1)) & 1) != 0;
                    if (count == 1) Registers.OverflowFlag = false;
                    EvalSzp32(r);
                    break;
            }
            return r;
        }

        /// <summary>
        ///     Two/three-operand 32-bit IMUL: returns the low 32 bits and sets CF = OF = (result doesn't fit in 32 bits)
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private uint ExecImul32(int a, int b)
        {
            var r = (long)a * b;
            Registers.CarryFlag = Registers.OverflowFlag = r != (int)r;
            return (uint)r;
        }

        private void Op_Shld()
        {
            var count = ReadOp8(2) & 0x1F;
            if (count == 0) return;
            if (GetOpSize(0) == 2)
            {
                var dst = ReadOp16(0);
                var src = ReadOp16(1);
                ushort res;
                if (count < 16)
                {
                    Registers.CarryFlag = ((dst >> (16 - count)) & 1) != 0;
                    res = (ushort)((dst << count) | (src >> (16 - count)));
                }
                else if (count == 16)
                {
                    Registers.CarryFlag = (dst & 1) != 0;
                    res = src;
                }
                else
                {
                    var c = count - 16;
                    Registers.CarryFlag = ((src >> (16 - c)) & 1) != 0;
                    res = (ushort)((src << c) | (dst >> (16 - c)));
                }
                WriteOp16(0, res);
                EvalSzp16(res);
                if (count == 1) Registers.OverflowFlag = ((res ^ dst) & 0x8000) != 0; // sign changed
            }
            else
            {
                var dst = ReadOp32(0);
                var src = ReadOp32(1);
                Registers.CarryFlag = ((dst >> (32 - count)) & 1) != 0;
                var res = (dst << count) | (src >> (32 - count));
                WriteOp32(0, res);
                EvalSzp32(res);
                if (count == 1) Registers.OverflowFlag = ((res ^ dst) & 0x80000000u) != 0; // sign changed
            }
        }

        private void Op_Shrd()
        {
            var count = ReadOp8(2) & 0x1F;
            if (count == 0) return;
            if (GetOpSize(0) == 2)
            {
                var dst = ReadOp16(0);
                var src = ReadOp16(1);
                ushort res;
                if (count < 16)
                {
                    Registers.CarryFlag = ((dst >> (count - 1)) & 1) != 0;
                    res = (ushort)((dst >> count) | (src << (16 - count)));
                }
                else if (count == 16)
                {
                    Registers.CarryFlag = ((dst >> 15) & 1) != 0;
                    res = src;
                }
                else
                {
                    var c = count - 16;
                    Registers.CarryFlag = ((src >> (c - 1)) & 1) != 0;
                    res = (ushort)((src >> c) | (dst << (16 - c)));
                }
                WriteOp16(0, res);
                EvalSzp16(res);
                if (count == 1) Registers.OverflowFlag = ((res ^ dst) & 0x8000) != 0; // sign changed
            }
            else
            {
                var dst = ReadOp32(0);
                var src = ReadOp32(1);
                Registers.CarryFlag = ((dst >> (count - 1)) & 1) != 0;
                var res = (dst >> count) | (src << (32 - count));
                WriteOp32(0, res);
                EvalSzp32(res);
                if (count == 1) Registers.OverflowFlag = ((res ^ dst) & 0x80000000u) != 0; // sign changed
            }
        }

        // *** Bit Operations ***

        /// <summary>
        ///     Converts an already-rounded double to a 32-bit integer the way SSE CVT*2SI does:
        ///     NaN and out-of-range values produce the integer indefinite value 0x80000000.
        /// </summary>
        private static uint ConvertToInt32Indefinite(double value)
        {
            if (double.IsNaN(value) || value < int.MinValue || value > int.MaxValue)
                return 0x80000000;
            return (uint)(int)value;
        }

        /// <summary>
        ///     Rounds a value using the rounding control in MXCSR bits 13-14
        /// </summary>
        private double RoundMxcsr(double value) => ((_mxcsr >> 13) & 3) switch
        {
            0 => Math.Round(value, MidpointRounding.ToEven),
            1 => Math.Floor(value),
            2 => Math.Ceiling(value),
            _ => Math.Truncate(value)
        };

        private void Op_BitTest(int mode) // 0=BT, 1=BTS, 2=BTR, 3=BTC
        {
            var size = GetOpSize(0);
            int bitIndex = size == 2 ? (short)ReadOp16(1) : (int)ReadOp32(1);

            // An immediate bit index is masked to the operand size; only a register index addresses a bit string
            if (_ins.Op1Kind != OpKind.Register)
                bitIndex &= size * 8 - 1;
            if (_ins.Op0Kind == OpKind.Register)
            {
                var bit = bitIndex & (size * 8 - 1);
                var mask = 1u << bit;
                var val = size == 2 ? ReadOp16(0) : ReadOp32(0);
                Registers.CarryFlag = (val & mask) != 0;
                if (mode == 1) val |= mask;
                else if (mode == 2) val &= ~mask;
                else if (mode == 3) val ^= mask;
                if (mode != 0)
                {
                    if (size == 2) WriteOp16(0, (ushort)val);
                    else WriteOp32(0, val);
                }
            }
            else
            {
                var byteOffset = bitIndex >> 3;
                var bit = bitIndex & 7;
                var addr = (uint)(GetEffectiveAddress() + byteOffset);
                var b = _memory.GetByte32(addr);
                var mask = (byte)(1 << bit);
                Registers.CarryFlag = (b & mask) != 0;
                if (mode == 1) _memory.SetByte32(addr, (byte)(b | mask));
                else if (mode == 2) _memory.SetByte32(addr, (byte)(b & ~mask));
                else if (mode == 3) _memory.SetByte32(addr, (byte)(b ^ mask));
            }
        }

        private void Op_BitScan(bool forward)
        {
            var size = GetOpSize(0);
            uint val = size == 2 ? ReadOp16(1) : ReadOp32(1);
            if (val == 0)
            {
                Registers.ZeroFlag = true;
                return;
            }
            Registers.ZeroFlag = false;
            var idx = forward ? BitOperations.TrailingZeroCount(val) : 31 - BitOperations.LeadingZeroCount(val);
            if (size == 2) WriteOp16(0, (ushort)idx);
            else WriteOp32(0, (uint)idx);
        }

        // *** String Instructions ***

        private void Op_StringMov(int width)
        {
            var step = (uint)(Registers.DirectionFlag ? -width : width);
            var rep = _ins.HasRepPrefix || _ins.HasRepePrefix || _ins.HasRepnePrefix;
            if (rep && Registers.ECX == 0) return;
            var srcSegBase = _ins.MemorySegment == Register.FS ? Flat32MemoryCore.TEB_BASE : 0u;

            // Bulk path: a forward REP MOVS is a memmove when the destination doesn't start inside the
            // source run (that overlap replicates a pattern byte-by-byte, so it takes the element loop)
            if (rep && !Registers.DirectionFlag && Registers.ECX <= int.MaxValue / width)
            {
                var total = (uint)(Registers.ECX * (uint)width);
                var srcLong = (ulong)srcSegBase + Registers.ESI;
                var src = (uint)srcLong;
                var dst = Registers.EDI;
                if (srcLong + total <= 0x1_0000_0000UL && (ulong)dst + total <= 0x1_0000_0000UL &&
                    (dst <= src || dst - src >= total) &&
                    _memory.IsRangeAccessible(src, total) && _memory.IsRangeAccessible(dst, total))
                {
                    _memory.CopyBytes32(dst, src, (int)total);
                    Registers.ESI += total;
                    Registers.EDI = dst + total;
                    Registers.ECX = 0;
                    return;
                }
            }

            do
            {
                var srcAddr = srcSegBase + Registers.ESI;
                if (width == 1) _memory.SetByte32(Registers.EDI, _memory.GetByte32(srcAddr));
                else if (width == 2) _memory.SetWord32(Registers.EDI, _memory.GetWord32(srcAddr));
                else _memory.SetDWord32(Registers.EDI, _memory.GetDWord32(srcAddr));
                Registers.ESI += step;
                Registers.EDI += step;
                if (rep) Registers.ECX--;
            } while (rep && Registers.ECX != 0);
        }

        private void Op_StringStos(int width)
        {
            var step = (uint)(Registers.DirectionFlag ? -width : width);
            var rep = _ins.HasRepPrefix || _ins.HasRepePrefix || _ins.HasRepnePrefix;
            if (rep && Registers.ECX == 0) return;

            // Bulk path: forward REP STOS is a pattern fill
            if (rep && !Registers.DirectionFlag && Registers.ECX <= int.MaxValue / width)
            {
                var total = (uint)(Registers.ECX * (uint)width);
                var dst = Registers.EDI;
                if ((ulong)dst + total <= 0x1_0000_0000UL && _memory.IsRangeAccessible(dst, total))
                {
                    _memory.FillPattern32(dst, (int)Registers.ECX, width, Registers.EAX);
                    Registers.EDI = dst + total;
                    Registers.ECX = 0;
                    return;
                }
            }

            do
            {
                if (width == 1) _memory.SetByte32(Registers.EDI, Registers.AL);
                else if (width == 2) _memory.SetWord32(Registers.EDI, Registers.AX);
                else _memory.SetDWord32(Registers.EDI, Registers.EAX);
                Registers.EDI += step;
                if (rep) Registers.ECX--;
            } while (rep && Registers.ECX != 0);
        }

        private void Op_StringLods(int width)
        {
            var step = (uint)(Registers.DirectionFlag ? -width : width);
            var rep = _ins.HasRepPrefix || _ins.HasRepePrefix || _ins.HasRepnePrefix;
            if (rep && Registers.ECX == 0) return;
            var srcSegBase = _ins.MemorySegment == Register.FS ? Flat32MemoryCore.TEB_BASE : 0u;

            do
            {
                var srcAddr = srcSegBase + Registers.ESI;
                if (width == 1) Registers.AL = _memory.GetByte32(srcAddr);
                else if (width == 2) Registers.AX = _memory.GetWord32(srcAddr);
                else Registers.EAX = _memory.GetDWord32(srcAddr);
                Registers.ESI += step;
                if (rep) Registers.ECX--;
            } while (rep && Registers.ECX != 0);
        }

        private void Op_StringScas(int width)
        {
            var step = (uint)(Registers.DirectionFlag ? -width : width);
            var repE = _ins.HasRepePrefix || _ins.HasRepPrefix;
            var repNe = _ins.HasRepnePrefix;
            if ((repE || repNe) && Registers.ECX == 0) return;

            do
            {
                if (width == 1) ExecAlu8(7, Registers.AL, _memory.GetByte32(Registers.EDI));
                else if (width == 2) ExecAlu16(7, Registers.AX, _memory.GetWord32(Registers.EDI));
                else ExecAlu32(7, Registers.EAX, _memory.GetDWord32(Registers.EDI));
                Registers.EDI += step;
                if (repE || repNe)
                {
                    Registers.ECX--;
                    if (Registers.ECX == 0) break;
                    if (repE && !Registers.ZeroFlag) break;
                    if (repNe && Registers.ZeroFlag) break;
                }
            } while (repE || repNe);
        }

        private void Op_StringCmps(int width)
        {
            var step = (uint)(Registers.DirectionFlag ? -width : width);
            var repE = _ins.HasRepePrefix || _ins.HasRepPrefix;
            var repNe = _ins.HasRepnePrefix;
            if ((repE || repNe) && Registers.ECX == 0) return;
            var srcSegBase = _ins.MemorySegment == Register.FS ? Flat32MemoryCore.TEB_BASE : 0u;

            do
            {
                var srcAddr = srcSegBase + Registers.ESI;
                if (width == 1) ExecAlu8(7, _memory.GetByte32(srcAddr), _memory.GetByte32(Registers.EDI));
                else if (width == 2) ExecAlu16(7, _memory.GetWord32(srcAddr), _memory.GetWord32(Registers.EDI));
                else ExecAlu32(7, _memory.GetDWord32(srcAddr), _memory.GetDWord32(Registers.EDI));
                Registers.ESI += step;
                Registers.EDI += step;
                if (repE || repNe)
                {
                    Registers.ECX--;
                    if (Registers.ECX == 0) break;
                    if (repE && !Registers.ZeroFlag) break;
                    if (repNe && Registers.ZeroFlag) break;
                }
            } while (repE || repNe);
        }

        // *** CPUID ***

        private void Op_Cpuid()
        {
            switch (Registers.EAX)
            {
                case 0:
                    Registers.EAX = 1;           // Max standard leaf
                    Registers.EBX = 0x756E6547u; // "Genu"
                    Registers.EDX = 0x49656E69u; // "ineI"
                    Registers.ECX = 0x6C65746Eu; // "ntel"
                    break;
                case 1:
                    Registers.EAX = 0x00000F27u; // Pentium 4 family/model
                    Registers.EBX = 0;
                    Registers.ECX = 0;           // No SSE4.2 / OSXSAVE / AVX
                    Registers.EDX = 0x06008111u; // FPU + TSC + CX8 + CMOV + SSE + SSE2 (no MMX; no FXSR: FXSAVE/FXRSTOR aren't implemented)
                    break;
                default:
                    Registers.EAX = 0;
                    Registers.EBX = 0;
                    Registers.ECX = 0;
                    Registers.EDX = 0;
                    break;
            }
        }

        // *** SSE / SSE2 Handlers ***

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int XmmIndex(Register reg)
        {
            if (reg < Register.XMM0 || reg > Register.XMM7)
                throw new NotImplementedException($"Unsupported SIMD register {reg} in 32-bit x86 instruction");
            return (int)(reg - Register.XMM0);
        }

        private (ulong lo, ulong hi) ReadXmm128(int opIndex)
        {
            if (_ins.GetOpKind(opIndex) == OpKind.Register)
            {
                var idx = XmmIndex(_ins.GetOpRegister(opIndex)) * 2;
                return (_xmm[idx], _xmm[idx + 1]);
            }

            var addr = GetEffectiveAddress();
            return (_memory.GetQWord32(addr), _memory.GetQWord32(addr + 8));
        }

        private void WriteXmm128(int opIndex, ulong lo, ulong hi)
        {
            if (_ins.GetOpKind(opIndex) == OpKind.Register)
            {
                var idx = XmmIndex(_ins.GetOpRegister(opIndex)) * 2;
                _xmm[idx] = lo;
                _xmm[idx + 1] = hi;
            }
            else
            {
                var addr = GetEffectiveAddress();
                _memory.SetQWord32(addr, lo);
                _memory.SetQWord32(addr + 8, hi);
            }
        }

        private double ReadXmmDouble(int opIndex)
        {
            ulong bits = _ins.GetOpKind(opIndex) == OpKind.Register
                ? _xmm[XmmIndex(_ins.GetOpRegister(opIndex)) * 2]
                : _memory.GetQWord32(GetEffectiveAddress());
            return BitConverter.Int64BitsToDouble((long)bits);
        }

        private float ReadXmmFloat(int opIndex)
        {
            uint bits = _ins.GetOpKind(opIndex) == OpKind.Register
                ? (uint)_xmm[XmmIndex(_ins.GetOpRegister(opIndex)) * 2]
                : _memory.GetDWord32(GetEffectiveAddress());
            return BitConverter.Int32BitsToSingle((int)bits);
        }

        private void Op_Sse_Bitwise(int op) // 0=XOR, 1=AND, 2=OR, 3=ANDN
        {
            var (alo, ahi) = ReadXmm128(0);
            var (blo, bhi) = ReadXmm128(1);
            var (rlo, rhi) = op switch
            {
                0 => (alo ^ blo, ahi ^ bhi),
                1 => (alo & blo, ahi & bhi),
                2 => (alo | blo, ahi | bhi),
                3 => (~alo & blo, ~ahi & bhi),
                _ => throw new ArgumentOutOfRangeException(nameof(op))
            };
            WriteXmm128(0, rlo, rhi);
        }

        private void Op_Sse_Mov128()
        {
            var (lo, hi) = ReadXmm128(1);
            WriteXmm128(0, lo, hi);
        }

        // *** SSE2 integer lane helpers (XMM as 16 little-endian bytes) ***

        private static void XmmToBytes((ulong lo, ulong hi) v, Span<byte> bytes)
        {
            System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(bytes, v.lo);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(bytes[8..], v.hi);
        }

        private static (ulong lo, ulong hi) XmmFromBytes(ReadOnlySpan<byte> bytes) =>
            (System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(bytes),
             System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(bytes[8..]));

        private static ulong GetLane(ReadOnlySpan<byte> bytes, int size, int index) => size switch
        {
            1 => bytes[index],
            2 => System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(bytes[(index * 2)..]),
            4 => System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(bytes[(index * 4)..]),
            _ => System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(bytes[(index * 8)..])
        };

        private static void SetLane(Span<byte> bytes, int size, int index, ulong value)
        {
            switch (size)
            {
                case 1: bytes[index] = (byte)value; break;
                case 2: System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(bytes[(index * 2)..], (ushort)value); break;
                case 4: System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(bytes[(index * 4)..], (uint)value); break;
                default: System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(bytes[(index * 8)..], value); break;
            }
        }

        /// <summary>
        ///     PSHUFD (0), PSHUFLW (1), PSHUFHW (2): dst = shuffle of src by the imm8 selector
        /// </summary>
        private void Op_Sse_Pshuf(int kind)
        {
            Span<byte> src = stackalloc byte[16];
            Span<byte> dst = stackalloc byte[16];
            XmmToBytes(ReadXmm128(1), src);
            src.CopyTo(dst);
            var imm = _ins.Immediate8;
            for (var i = 0; i < 4; i++)
            {
                var sel = (imm >> (i * 2)) & 3;
                switch (kind)
                {
                    case 0: SetLane(dst, 4, i, GetLane(src, 4, sel)); break;
                    case 1: SetLane(dst, 2, i, GetLane(src, 2, sel)); break;
                    default: SetLane(dst, 2, 4 + i, GetLane(src, 2, 4 + sel)); break;
                }
            }
            var (lo, hi) = XmmFromBytes(dst);
            WriteXmm128(0, lo, hi);
        }

        /// <summary>
        ///     PUNPCKL*/PUNPCKH*: interleave the low (or high) halves of dst and src, element size in bytes
        /// </summary>
        private void Op_Sse_Unpack(int size, bool high)
        {
            Span<byte> a = stackalloc byte[16];
            Span<byte> b = stackalloc byte[16];
            Span<byte> r = stackalloc byte[16];
            XmmToBytes(ReadXmm128(0), a);
            XmmToBytes(ReadXmm128(1), b);
            var half = 8 / size;
            var start = high ? half : 0;
            for (var i = 0; i < half; i++)
            {
                SetLane(r, size, i * 2, GetLane(a, size, start + i));
                SetLane(r, size, i * 2 + 1, GetLane(b, size, start + i));
            }
            var (lo, hi) = XmmFromBytes(r);
            WriteXmm128(0, lo, hi);
        }

        /// <summary>
        ///     Lane-wise dst = op(dst, src) with wraparound to the element size (PADD*, PSUB*, PMINUB, PMAXUB)
        /// </summary>
        private void Op_Sse_LaneArith(int size, Func<ulong, ulong, ulong> op)
        {
            Span<byte> a = stackalloc byte[16];
            Span<byte> b = stackalloc byte[16];
            XmmToBytes(ReadXmm128(0), a);
            XmmToBytes(ReadXmm128(1), b);
            for (var i = 0; i < 16 / size; i++)
                SetLane(a, size, i, op(GetLane(a, size, i), GetLane(b, size, i)));
            var (lo, hi) = XmmFromBytes(a);
            WriteXmm128(0, lo, hi);
        }

        /// <summary>
        ///     PSLL* (0), PSRL* (1), PSRA* (2) by an imm8 or by the low 64 bits of xmm/m128; a count of at least the
        ///     element width clears the lane (or fills it with the sign bit for PSRA)
        /// </summary>
        private void Op_Sse_BitShift(int size, int kind)
        {
            ulong count = _ins.Op1Kind == OpKind.Immediate8 ? _ins.Immediate8 : ReadXmm128(1).lo;
            Span<byte> a = stackalloc byte[16];
            XmmToBytes(ReadXmm128(0), a);
            var bits = size * 8;
            var mask = bits == 64 ? ulong.MaxValue : (1UL << bits) - 1;
            for (var i = 0; i < 16 / size; i++)
            {
                var v = GetLane(a, size, i);
                ulong r;
                if (kind == 2)
                {
                    var signed = (long)(v << (64 - bits)) >> (64 - bits); // sign-extend the lane
                    r = (ulong)(signed >> (int)Math.Min(count, (ulong)bits - 1)) & mask;
                }
                else if (count >= (ulong)bits)
                {
                    r = 0;
                }
                else
                {
                    r = (kind == 0 ? v << (int)count : v >> (int)count) & mask;
                }
                SetLane(a, size, i, r);
            }
            var (lo, hi) = XmmFromBytes(a);
            WriteXmm128(0, lo, hi);
        }

        /// <summary>
        ///     PSLLDQ / PSRLDQ: shift the whole register by imm8 bytes (16 or more clears it)
        /// </summary>
        private void Op_Sse_ByteShift(bool left)
        {
            Span<byte> a = stackalloc byte[16];
            Span<byte> r = stackalloc byte[16];
            XmmToBytes(ReadXmm128(0), a);
            var n = Math.Min((int)_ins.Immediate8, 16);
            for (var i = 0; i < 16; i++)
            {
                var from = left ? i - n : i + n;
                r[i] = from >= 0 && from < 16 ? a[from] : (byte)0;
            }
            var (lo, hi) = XmmFromBytes(r);
            WriteXmm128(0, lo, hi);
        }

        /// <summary>
        ///     CMPSS / CMPSD xmm, xmm/m, imm8: the low lane becomes all ones when the predicate holds (0 EQ, 1 LT, 2 LE,
        ///     3 UNORD, 4 NEQ, 5 NLT, 6 NLE, 7 ORD), all zeros otherwise; the rest of dst is unchanged
        /// </summary>
        private void Op_Sse_CompareScalar(bool isDouble)
        {
            double a, b;
            if (isDouble)
            {
                a = ReadXmmDouble(0);
                b = ReadXmmDouble(1);
            }
            else
            {
                a = ReadXmmFloat(0);
                b = ReadXmmFloat(1);
            }

            var unordered = double.IsNaN(a) || double.IsNaN(b);
            var result = (_ins.Immediate8 & 7) switch
            {
                0 => !unordered && a == b,
                1 => !unordered && a < b,
                2 => !unordered && a <= b,
                3 => unordered,
                4 => unordered || a != b,
                5 => unordered || !(a < b),
                6 => unordered || !(a <= b),
                _ => !unordered
            };

            var dst = XmmIndex(_ins.Op0Register) * 2;
            if (isDouble)
                _xmm[dst] = result ? ulong.MaxValue : 0;
            else
                _xmm[dst] = (_xmm[dst] & 0xFFFFFFFF00000000UL) | (result ? 0xFFFFFFFFUL : 0);
        }

        private void Op_Sse_Pcmpeqb()
        {
            var (alo, ahi) = ReadXmm128(0);
            var (blo, bhi) = ReadXmm128(1);
            ulong rlo = 0, rhi = 0;
            for (var i = 0; i < 8; i++)
            {
                var shift = i * 8;
                if (((alo >> shift) & 0xFF) == ((blo >> shift) & 0xFF)) rlo |= 0xFFUL << shift;
                if (((ahi >> shift) & 0xFF) == ((bhi >> shift) & 0xFF)) rhi |= 0xFFUL << shift;
            }
            WriteXmm128(0, rlo, rhi);
        }

        private void Op_Sse_Pcmpeqw()
        {
            var (alo, ahi) = ReadXmm128(0);
            var (blo, bhi) = ReadXmm128(1);
            ulong rlo = 0, rhi = 0;
            for (var i = 0; i < 4; i++)
            {
                var shift = i * 16;
                if (((alo >> shift) & 0xFFFF) == ((blo >> shift) & 0xFFFF)) rlo |= 0xFFFFUL << shift;
                if (((ahi >> shift) & 0xFFFF) == ((bhi >> shift) & 0xFFFF)) rhi |= 0xFFFFUL << shift;
            }
            WriteXmm128(0, rlo, rhi);
        }

        private void Op_Sse_Pcmpeqd()
        {
            var (alo, ahi) = ReadXmm128(0);
            var (blo, bhi) = ReadXmm128(1);
            ulong rlo = 0, rhi = 0;
            if ((alo & 0xFFFFFFFFUL) == (blo & 0xFFFFFFFFUL)) rlo |= 0xFFFFFFFFUL;
            if ((alo >> 32) == (blo >> 32)) rlo |= 0xFFFFFFFF00000000UL;
            if ((ahi & 0xFFFFFFFFUL) == (bhi & 0xFFFFFFFFUL)) rhi |= 0xFFFFFFFFUL;
            if ((ahi >> 32) == (bhi >> 32)) rhi |= 0xFFFFFFFF00000000UL;
            WriteXmm128(0, rlo, rhi);
        }

        private void Op_Sse_Pmovmskb()
        {
            var (lo, hi) = ReadXmm128(1);
            uint mask = 0;
            for (var i = 0; i < 8; i++)
            {
                if (((lo >> (i * 8 + 7)) & 1) != 0) mask |= 1u << i;
                if (((hi >> (i * 8 + 7)) & 1) != 0) mask |= 1u << (i + 8);
            }
            WriteOp32(0, mask);
        }

        private void Op_Sse_Movsd()
        {
            if (_ins.Op0Kind == OpKind.Register && _ins.Op1Kind == OpKind.Register)
            {
                var dst = XmmIndex(_ins.Op0Register) * 2;
                var src = XmmIndex(_ins.Op1Register) * 2;
                _xmm[dst] = _xmm[src];
            }
            else if (_ins.Op0Kind == OpKind.Register)
            {
                var dst = XmmIndex(_ins.Op0Register) * 2;
                _xmm[dst] = _memory.GetQWord32(GetEffectiveAddress());
                _xmm[dst + 1] = 0; // loading from memory zeroes upper 64 bits
            }
            else
            {
                var src = XmmIndex(_ins.Op1Register) * 2;
                _memory.SetQWord32(GetEffectiveAddress(), _xmm[src]);
            }
        }

        private void Op_Sse_Movss()
        {
            if (_ins.Op0Kind == OpKind.Register && _ins.Op1Kind == OpKind.Register)
            {
                var dst = XmmIndex(_ins.Op0Register) * 2;
                var src = XmmIndex(_ins.Op1Register) * 2;
                _xmm[dst] = (_xmm[dst] & 0xFFFFFFFF00000000UL) | (_xmm[src] & 0xFFFFFFFFUL);
            }
            else if (_ins.Op0Kind == OpKind.Register)
            {
                var dst = XmmIndex(_ins.Op0Register) * 2;
                _xmm[dst] = _memory.GetDWord32(GetEffectiveAddress());
                _xmm[dst + 1] = 0;
            }
            else
            {
                var src = XmmIndex(_ins.Op1Register) * 2;
                _memory.SetDWord32(GetEffectiveAddress(), (uint)_xmm[src]);
            }
        }

        private void Op_Sse_Movq()
        {
            if (_ins.Op0Kind == OpKind.Register)
            {
                var dst = XmmIndex(_ins.Op0Register) * 2;
                var val = _ins.Op1Kind == OpKind.Register
                    ? _xmm[XmmIndex(_ins.Op1Register) * 2]
                    : _memory.GetQWord32(GetEffectiveAddress());
                _xmm[dst] = val;
                _xmm[dst + 1] = 0;
            }
            else
            {
                var src = XmmIndex(_ins.Op1Register) * 2;
                _memory.SetQWord32(GetEffectiveAddress(), _xmm[src]);
            }
        }

        private void Op_Sse_Movd()
        {
            if (_ins.Op0Kind == OpKind.Register && _ins.Op0Register >= Register.XMM0 && _ins.Op0Register <= Register.XMM7)
            {
                var dst = XmmIndex(_ins.Op0Register) * 2;
                _xmm[dst] = ReadOp32(1);
                _xmm[dst + 1] = 0;
            }
            else
            {
                var src = XmmIndex(_ins.Op1Register) * 2;
                WriteOp32(0, (uint)_xmm[src]);
            }
        }

        private void Op_Sse_Movlp()
        {
            if (_ins.Op0Kind == OpKind.Register)
            {
                var dst = XmmIndex(_ins.Op0Register) * 2;
                _xmm[dst] = _memory.GetQWord32(GetEffectiveAddress());
            }
            else
            {
                var src = XmmIndex(_ins.Op1Register) * 2;
                _memory.SetQWord32(GetEffectiveAddress(), _xmm[src]);
            }
        }

        private void Op_Sse_Movhp()
        {
            if (_ins.Op0Kind == OpKind.Register)
            {
                var dst = XmmIndex(_ins.Op0Register) * 2;
                _xmm[dst + 1] = _memory.GetQWord32(GetEffectiveAddress());
            }
            else
            {
                var src = XmmIndex(_ins.Op1Register) * 2;
                _memory.SetQWord32(GetEffectiveAddress(), _xmm[src + 1]);
            }
        }

        private void Op_Sse_ScalarDouble(Func<double, double, double> op)
        {
            var dst = XmmIndex(_ins.Op0Register) * 2;
            var a = BitConverter.Int64BitsToDouble((long)_xmm[dst]);
            var b = ReadXmmDouble(1);
            _xmm[dst] = (ulong)BitConverter.DoubleToInt64Bits(op(a, b));
        }

        private void Op_Sse_ScalarFloat(Func<float, float, float> op)
        {
            var dst = XmmIndex(_ins.Op0Register) * 2;
            var a = BitConverter.Int32BitsToSingle((int)(uint)_xmm[dst]);
            var b = ReadXmmFloat(1);
            var bits = (uint)BitConverter.SingleToInt32Bits(op(a, b));
            _xmm[dst] = (_xmm[dst] & 0xFFFFFFFF00000000UL) | bits;
        }

        private void Op_Sse_Comisd()
        {
            var a = ReadXmmDouble(0);
            var b = ReadXmmDouble(1);
            Registers.OverflowFlag = Registers.AuxiliaryCarryFlag = Registers.SignFlag = false;
            if (double.IsNaN(a) || double.IsNaN(b))
            {
                Registers.ZeroFlag = Registers.ParityFlag = Registers.CarryFlag = true;
            }
            else if (a > b)
            {
                Registers.ZeroFlag = Registers.ParityFlag = Registers.CarryFlag = false;
            }
            else if (a < b)
            {
                Registers.ZeroFlag = Registers.ParityFlag = false;
                Registers.CarryFlag = true;
            }
            else
            {
                Registers.ZeroFlag = true;
                Registers.ParityFlag = Registers.CarryFlag = false;
            }
        }

        private void Op_Sse_Comiss()
        {
            var a = ReadXmmFloat(0);
            var b = ReadXmmFloat(1);
            Registers.OverflowFlag = Registers.AuxiliaryCarryFlag = Registers.SignFlag = false;
            if (float.IsNaN(a) || float.IsNaN(b))
            {
                Registers.ZeroFlag = Registers.ParityFlag = Registers.CarryFlag = true;
            }
            else if (a > b)
            {
                Registers.ZeroFlag = Registers.ParityFlag = Registers.CarryFlag = false;
            }
            else if (a < b)
            {
                Registers.ZeroFlag = Registers.ParityFlag = false;
                Registers.CarryFlag = true;
            }
            else
            {
                Registers.ZeroFlag = true;
                Registers.ParityFlag = Registers.CarryFlag = false;
            }
        }

        private void Op_Sse_Cvtsi2sd()
        {
            var dst = XmmIndex(_ins.Op0Register) * 2;
            var v = (double)(int)ReadOp32(1);
            _xmm[dst] = (ulong)BitConverter.DoubleToInt64Bits(v);
        }

        /// <summary>
        ///     Narrows a double to float using the MXCSR rounding control (bits 13-14): the nearest float is computed, then
        ///     stepped one ulp toward the directed rounding's side when it landed on the wrong side of the exact value
        /// </summary>
        private float RoundToSingleMxcsr(double value)
        {
            var nearest = (float)value;
            if (double.IsNaN(value) || double.IsInfinity(value) || (double)nearest == value)
                return nearest;

            return ((_mxcsr >> 13) & 3) switch
            {
                1 => nearest > value ? MathF.BitDecrement(nearest) : nearest,                        // toward -inf
                2 => nearest < value ? MathF.BitIncrement(nearest) : nearest,                        // toward +inf
                3 => Math.Abs((double)nearest) > Math.Abs(value)                                     // toward zero
                    ? (nearest > 0 ? MathF.BitDecrement(nearest) : MathF.BitIncrement(nearest))
                    : nearest,
                _ => nearest                                                                         // nearest-even
            };
        }

        private void Op_Sse_Cvtsi2ss()
        {
            var dst = XmmIndex(_ins.Op0Register) * 2;
            var v = RoundToSingleMxcsr((int)ReadOp32(1));
            var bits = (uint)BitConverter.SingleToInt32Bits(v);
            _xmm[dst] = (_xmm[dst] & 0xFFFFFFFF00000000UL) | bits;
        }

        private void Op_Sse_Cvtsd2ss()
        {
            var dst = XmmIndex(_ins.Op0Register) * 2;
            var v = RoundToSingleMxcsr(ReadXmmDouble(1));
            var bits = (uint)BitConverter.SingleToInt32Bits(v);
            _xmm[dst] = (_xmm[dst] & 0xFFFFFFFF00000000UL) | bits;
        }

        private void Op_Sse_Cvtss2sd()
        {
            var dst = XmmIndex(_ins.Op0Register) * 2;
            var v = (double)ReadXmmFloat(1);
            _xmm[dst] = (ulong)BitConverter.DoubleToInt64Bits(v);
        }

        // *** x87 FPU Handlers ***

        private void FpuPush(Float80 v)
        {
            Registers.Fpu.PushStackTop();
            FpuStack[Registers.Fpu.GetStackPointer(Register.ST0)] = v;
        }

        private Float80 ReadFpuOperand(int opIndex, out bool memoryOperandDenormal)
        {
            memoryOperandDenormal = false;
            if (_ins.GetOpKind(opIndex) == OpKind.Register)
                return FpuStack[Registers.Fpu.GetStackPointer(_ins.GetOpRegister(opIndex))];

            var addr = GetEffectiveAddress();
            return _ins.MemorySize switch
            {
                MemorySize.Float32 => Float80.FromSingle(_memory.GetDWord32(addr), out memoryOperandDenormal),
                MemorySize.Float64 => Float80.FromDouble(_memory.GetQWord32(addr), out memoryOperandDenormal),
                MemorySize.Float80 => Float80.FromBytes(_memory.GetBytes32(addr, 10)),
                _ => throw new NotSupportedException($"Unsupported FPU memory size: {_ins.MemorySize}")
            };
        }

        private void Op_Fld()
        {
            Float80 val;
            if (_ins.Op0Kind == OpKind.Memory && _ins.MemorySize == MemorySize.Float32)
            {
                var bits = _memory.GetDWord32(GetEffectiveAddress());
                val = Float80.FromSingle(bits, ref Registers.Fpu.StatusWord);
            }
            else if (_ins.Op0Kind == OpKind.Memory && _ins.MemorySize == MemorySize.Float64)
            {
                var bits = _memory.GetQWord32(GetEffectiveAddress());
                val = Float80.FromDouble(bits, ref Registers.Fpu.StatusWord);
            }
            else
            {
                val = ReadFpuOperand(0, out _);
            }

            FpuPush(val);
        }

        private void Op_Fild()
        {
            var addr = GetEffectiveAddress();
            var val = _ins.MemorySize switch
            {
                MemorySize.Int16 => Float80.FromInt64((short)_memory.GetWord32(addr)),
                MemorySize.Int32 => Float80.FromInt64((int)_memory.GetDWord32(addr)),
                MemorySize.Int64 => Float80.FromInt64((long)_memory.GetQWord32(addr)),
                _ => throw new NotSupportedException($"FILD size {_ins.MemorySize}")
            };
            FpuPush(val);
        }

        private void Op_Fst(bool pop)
        {
            var st0 = FpuStack[Registers.Fpu.GetStackPointer(Register.ST0)];
            if (_ins.Op0Kind == OpKind.Register)
            {
                FpuStack[Registers.Fpu.GetStackPointer(_ins.Op0Register)] = st0;
            }
            else
            {
                var addr = GetEffectiveAddress();
                switch (_ins.MemorySize)
                {
                    case MemorySize.Float32:
                        FpuStoreSingle(addr, st0);
                        break;
                    case MemorySize.Float64:
                        FpuStoreDouble(addr, st0);
                        break;
                    case MemorySize.Float80:
                        Span<byte> buf = stackalloc byte[10];
                        st0.ToBytes(buf);
                        _memory.SetBytes32(addr, buf);
                        break;
                }
            }
            if (pop) Registers.Fpu.PopStackTop();
        }

        private void Op_Fist(bool pop)
        {
            var st0 = FpuStack[Registers.Fpu.GetStackPointer(Register.ST0)];
            var addr = GetEffectiveAddress();
            switch (_ins.MemorySize)
            {
                case MemorySize.Int16:
                    FpuStoreInt16(addr, st0);
                    break;
                case MemorySize.Int32:
                    FpuStoreInt32(addr, st0);
                    break;
                case MemorySize.Int64:
                    FpuStoreInt64(addr, st0);
                    break;
            }
            if (pop) Registers.Fpu.PopStackTop();
        }

        private void Op_FpuArith(int kind, bool pop) // 0=add, 1=sub, 2=subr, 3=mul, 4=div, 5=divr
        {
            int dstIdx;
            Float80 a, b;
            bool memDenormal = false;
            if (_ins.OpCount == 1)
            {
                dstIdx = Registers.Fpu.GetStackPointer(Register.ST0);
                a = FpuStack[dstIdx];
                b = ReadFpuOperand(0, out memDenormal);
            }
            else if (_ins.OpCount == 2)
            {
                dstIdx = Registers.Fpu.GetStackPointer(_ins.Op0Register);
                a = FpuStack[dstIdx];
                b = FpuStack[Registers.Fpu.GetStackPointer(_ins.Op1Register)];
            }
            else
            {
                dstIdx = Registers.Fpu.GetStackPointer(Register.ST1);
                a = FpuStack[dstIdx];
                b = FpuStack[Registers.Fpu.GetStackPointer(Register.ST0)];
            }

            FpuArith(kind, dstIdx, a, b, memDenormal);
            if (pop) Registers.Fpu.PopStackTop();
        }

        private void Op_Fcmov(bool cond)
        {
            if (!cond) return;
            var dst = Registers.Fpu.GetStackPointer(Register.ST0);
            var src = Registers.Fpu.GetStackPointer(_ins.Op1Register);
            FpuStack[dst] = FpuStack[src];
        }

        private void Op_Fxam()
        {
            var v = FpuStack[Registers.Fpu.GetStackPointer(Register.ST0)];
            ushort cc = v.IsNegative ? (ushort)EnumFpuStatusFlags.Code1 : (ushort)0;
            if (v.IsUnsupported)
            {
                // C3=0, C2=0, C0=0
            }
            else if (v.IsNaN)
            {
                cc |= (ushort)EnumFpuStatusFlags.Code0;
            }
            else if (v.IsInfinity)
            {
                cc |= (ushort)EnumFpuStatusFlags.Code2 | (ushort)EnumFpuStatusFlags.Code0;
            }
            else if (v.IsZero)
            {
                cc |= (ushort)EnumFpuStatusFlags.Code3;
            }
            else if (v.IsDenormal)
            {
                cc |= (ushort)EnumFpuStatusFlags.Code3 | (ushort)EnumFpuStatusFlags.Code2;
            }
            else
            {
                cc |= (ushort)EnumFpuStatusFlags.Code2;
            }

            Registers.Fpu.StatusWord = (ushort)((Registers.Fpu.StatusWord & ~0x4700) | cc);
        }

        /// <summary>
        ///     Reads the 16- or 32-bit integer memory operand of FIADD/FISUB/FIMUL/FIDIV/FICOM etc. (exact)
        /// </summary>
        private Float80 ReadFpuIntOperand()
        {
            var addr = GetEffectiveAddress();
            return _ins.MemorySize == MemorySize.Int16
                ? Float80.FromInt64((short)_memory.GetWord32(addr))
                : Float80.FromInt64((int)_memory.GetDWord32(addr));
        }

        /// <summary>
        ///     FIADD/FISUB/FISUBR/FIMUL/FIDIV/FIDIVR m16/m32: ST(0) = ST(0) op integer
        /// </summary>
        private void Op_FpuIntArith(int kind)
        {
            var st0 = Registers.Fpu.GetStackPointer(Register.ST0);
            FpuArith(kind, st0, FpuStack[st0], ReadFpuIntOperand());
        }

        // *** x87 helpers shared by Tick and ExecuteFast (operands already resolved) ***

        /// <summary>
        ///     FpuStack[dstIdx] = a op b, where kind is 0=add, 1=sub (a-b), 2=subr (b-a), 3=mul, 4=div (a/b), 5=divr (b/a)
        /// </summary>
        private void FpuArith(int kind, int dstIdx, Float80 a, Float80 b, bool memoryOperandDenormal = false)
        {
            FpuStack[dstIdx] = kind switch
            {
                0 => Float80.Add(a, b, Registers.Fpu.ControlWord, ref Registers.Fpu.StatusWord, memoryOperandDenormal),
                1 => Float80.Subtract(a, b, Registers.Fpu.ControlWord, ref Registers.Fpu.StatusWord, memoryOperandDenormal),
                2 => Float80.Subtract(b, a, Registers.Fpu.ControlWord, ref Registers.Fpu.StatusWord, memoryOperandDenormal),
                3 => Float80.Multiply(a, b, Registers.Fpu.ControlWord, ref Registers.Fpu.StatusWord, memoryOperandDenormal),
                4 => Float80.Divide(a, b, Registers.Fpu.ControlWord, ref Registers.Fpu.StatusWord, memoryOperandDenormal),
                5 => Float80.Divide(b, a, Registers.Fpu.ControlWord, ref Registers.Fpu.StatusWord, memoryOperandDenormal),
                _ => throw new ArgumentOutOfRangeException(nameof(kind))
            };
        }

        /// <summary>
        ///     Compares ST0 (a) with b, setting C0/C2/C3 (or ZF/PF/CF for FCOMI/FUCOMI, leaving C0/C2/C3 untouched), then pops popCount times
        /// </summary>
        private void FpuCompare(Float80 a, Float80 b, int popCount, bool setEflags, bool unordered = false, bool memoryOperandDenormal = false)
        {
            if (setEflags)
            {
                ushort sw = 0;
                Float80.Compare(a, b, ref sw, memoryOperandDenormal, unordered);
                Registers.ZeroFlag = (sw & (ushort)EnumFpuStatusFlags.Code3) != 0;
                Registers.ParityFlag = (sw & (ushort)EnumFpuStatusFlags.Code2) != 0;
                Registers.CarryFlag = (sw & (ushort)EnumFpuStatusFlags.Code0) != 0;
                Registers.OverflowFlag = Registers.SignFlag = Registers.AuxiliaryCarryFlag = false;
                Registers.Fpu.StatusWord = (ushort)((Registers.Fpu.StatusWord & ~(ushort)EnumFpuStatusFlags.Code1) | (sw & 0x003F));
            }
            else
            {
                Float80.Compare(a, b, ref Registers.Fpu.StatusWord, memoryOperandDenormal, unordered);
            }
            for (var i = 0; i < popCount; i++)
                Registers.Fpu.PopStackTop();
        }

        private void FpuStoreSingle(uint addr, Float80 v)
        {
            var sw = Registers.Fpu.StatusWord;
            var bits = v.ToSingle(Registers.Fpu.ControlWord, ref sw);
            _memory.SetDWord32(addr, bits);
            Registers.Fpu.StatusWord = sw;
        }

        private void FpuStoreDouble(uint addr, Float80 v)
        {
            var sw = Registers.Fpu.StatusWord;
            var bits = v.ToDouble(Registers.Fpu.ControlWord, ref sw);
            _memory.SetQWord32(addr, bits);
            Registers.Fpu.StatusWord = sw;
        }

        private void FpuStoreInt16(uint addr, Float80 v)
        {
            var sw = Registers.Fpu.StatusWord;
            var val = (ushort)v.ToInt16(Registers.Fpu.ControlWord, ref sw);
            _memory.SetWord32(addr, val);
            Registers.Fpu.StatusWord = sw;
        }

        private void FpuStoreInt32(uint addr, Float80 v)
        {
            var sw = Registers.Fpu.StatusWord;
            var val = (uint)v.ToInt32(Registers.Fpu.ControlWord, ref sw);
            _memory.SetDWord32(addr, val);
            Registers.Fpu.StatusWord = sw;
        }

        private void FpuStoreInt64(uint addr, Float80 v)
        {
            var sw = Registers.Fpu.StatusWord;
            var val = (ulong)v.ToInt64(Registers.Fpu.ControlWord, ref sw);
            _memory.SetQWord32(addr, val);
            Registers.Fpu.StatusWord = sw;
        }

        private void Op_Fcom(int popCount, bool setEflags, bool unordered)
        {
            var a = FpuStack[Registers.Fpu.GetStackPointer(Register.ST0)];
            bool memDenormal = false;
            var b = _ins.OpCount > 0 ? ReadFpuOperand(_ins.OpCount == 2 ? 1 : 0, out memDenormal)
                                     : FpuStack[Registers.Fpu.GetStackPointer(Register.ST1)];
            FpuCompare(a, b, popCount, setEflags, unordered, memDenormal);
        }
    }
}
