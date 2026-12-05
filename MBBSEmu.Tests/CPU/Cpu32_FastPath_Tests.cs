using FluentAssertions;
using Iced.Intel;
using MBBSEmu.CPU;
using MBBSEmu.Logging;
using MBBSEmu.Memory;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Xunit;
using static Iced.Intel.AssemblerRegisters;

namespace MBBSEmu.Tests.CPU
{
    /// <summary>
    ///     Differential tests for CpuCore32's raw-byte fast path (Run) against the Iced-decoded path (Tick): random
    ///     programs built from the fast path's opcodes, plus instructions that must fall back, are executed in
    ///     lockstep and the full architectural state is compared after every instruction.
    /// </summary>
    public class Cpu32_FastPath_Tests : TestBase
    {
        private const uint CodeBase = 0x10001000;
        private const uint DataBase = 0x20001000;
        private const int DataSize = 0x400;
        private const uint FuncAddr = CodeBase + 0x8000;
        private const uint JmpMemStubAddr = CodeBase + 0x8100;
        private const uint JmpRegStubAddr = CodeBase + 0x8200;

        // ESI (data base) and EDI (small index for [esi + edi*scale]) are only ever read
        private static readonly AssemblerRegister32[] Writable32 = { eax, ecx, edx, ebx };
        private static readonly AssemblerRegister32[] Readable32 = { eax, ecx, edx, ebx, edi, esi };
        private static readonly AssemblerRegister8[] Regs8 = { al, cl, dl, bl, ah, ch, dh, bh };

        private sealed class Machine
        {
            public readonly Flat32MemoryCore Memory = new(new MessageLogger());
            public readonly CpuCore32 Cpu = new(new MessageLogger());
        }

        private static Machine CreateMachine(byte[] code, byte[] data, uint flags)
        {
            var m = new Machine();
            m.Memory.EnsureRange(CodeBase, 0x9000);
            m.Memory.SetBytes32(CodeBase, code);
            m.Memory.SetBytes32(FuncAddr, Assemble(a =>
            {
                a.push(ebp);
                a.mov(ebp, esp);
                a.add(eax, ecx);
                a.xor(edx, eax);
                a.leave();
                a.ret();
            }, FuncAddr));
            m.Memory.SetBytes32(JmpMemStubAddr, Assemble(a => a.jmp(__dword_ptr[esp]), JmpMemStubAddr));
            m.Memory.SetBytes32(JmpRegStubAddr, Assemble(a => { a.pop(ecx); a.jmp(ecx); }, JmpRegStubAddr));
            m.Memory.EnsureRange(DataBase, DataSize);
            m.Memory.SetBytes32(DataBase, data);
            m.Cpu.Reset(m.Memory, null, null, null);
            m.Cpu.PushDWord(Flat32MemoryCore.HALT_SENTINEL);
            m.Cpu.Registers.EIP = CodeBase;
            m.Cpu.Registers.SetEF(flags);
            m.Cpu.Registers.ESI = DataBase;
            return m;
        }

        private static string State(Machine m)
        {
            var r = m.Cpu.Registers;
            Span<byte> buf = stackalloc byte[10];
            var fpu = new System.Text.StringBuilder();
            for (var i = 0; i < 8; i++)
            {
                m.Cpu.FpuStack[i].ToBytes(buf);
                fpu.Append(Convert.ToHexString(buf)).Append(' ');
            }
            return $"EAX={r.EAX:X8} ECX={r.ECX:X8} EDX={r.EDX:X8} EBX={r.EBX:X8} ESP={r.ESP:X8} EBP={r.EBP:X8} " +
                   $"ESI={r.ESI:X8} EDI={r.EDI:X8} EIP={r.EIP:X8} EF={r.EF() & 0x8D5:X4} Halt={r.Halt} N={m.Cpu.InstructionCounter}\n" +
                   $"   FSW={r.Fpu.StatusWord:X4} FCW={r.Fpu.ControlWord:X4} ST[]={fpu}";
        }

        private static AssemblerMemoryOperand Mem(Random rnd, Func<AssemblerMemoryOperandFactory> size)
        {
            var disp = rnd.Next(0, DataSize / 2) & ~3;
            return rnd.Next(3) switch
            {
                0 => size()[esi + disp],
                1 => size()[esi + edi * (1 << rnd.Next(3)) + (disp & 0xFF)], // EDI < 64
                _ => size()[DataBase + (uint)disp]
            };
        }

        private static AssemblerMemoryOperand M32(Random rnd) => Mem(rnd, () => __dword_ptr);
        private static AssemblerMemoryOperand M16(Random rnd) => Mem(rnd, () => __word_ptr);
        private static AssemblerMemoryOperand M8(Random rnd) => Mem(rnd, () => __byte_ptr);

        private static T Pick<T>(Random rnd, IReadOnlyList<T> items) => items[rnd.Next(items.Count)];

        private static readonly AssemblerRegisterST[] St = { st0, st1, st2, st3, st4, st5, st6, st7 };

        /// <summary>
        ///     Emits one random x87 instruction (fast-path forms, plus a few that must fall back)
        /// </summary>
        private static void EmitX87(Assembler a, Random rnd)
        {
            var sti = St[rnd.Next(8)];
            var kind = rnd.Next(6); // add sub subr mul div divr
            switch (rnd.Next(24))
            {
                case 0: case 1: a.fld(M32(rnd)); break;
                case 2: case 3: a.fld(Mem(rnd, () => __qword_ptr)); break;
                case 4: a.fld(sti); break;
                case 5:
                    switch (rnd.Next(3))
                    {
                        case 0: a.fild(M16(rnd)); break;
                        case 1: a.fild(M32(rnd)); break;
                        default: a.fild(Mem(rnd, () => __qword_ptr)); break;
                    }
                    break;
                case 6: if (rnd.Next(2) == 0) a.fld1(); else a.fldz(); break;
                case 7:
                    switch (rnd.Next(4))
                    {
                        case 0: a.fst(M32(rnd)); break;
                        case 1: a.fstp(M32(rnd)); break;
                        case 2: a.fst(Mem(rnd, () => __qword_ptr)); break;
                        default: a.fstp(Mem(rnd, () => __qword_ptr)); break;
                    }
                    break;
                case 8: if (rnd.Next(2) == 0) a.fst(sti); else a.fstp(sti); break;
                case 9:
                    switch (rnd.Next(4))
                    {
                        case 0: a.fist(M32(rnd)); break;
                        case 1: a.fistp(M32(rnd)); break;
                        case 2: a.fistp(M16(rnd)); break;
                        default: a.fistp(Mem(rnd, () => __qword_ptr)); break;
                    }
                    break;
                case 10: case 11:
                {
                    var m = rnd.Next(2) == 0 ? M32(rnd) : Mem(rnd, () => __qword_ptr);
                    switch (kind) { case 0: a.fadd(m); break; case 1: a.fsub(m); break; case 2: a.fsubr(m); break; case 3: a.fmul(m); break; case 4: a.fdiv(m); break; default: a.fdivr(m); break; }
                    break;
                }
                case 12: // ST(0) = ST(0) op ST(i)
                    switch (kind) { case 0: a.fadd(st0, sti); break; case 1: a.fsub(st0, sti); break; case 2: a.fsubr(st0, sti); break; case 3: a.fmul(st0, sti); break; case 4: a.fdiv(st0, sti); break; default: a.fdivr(st0, sti); break; }
                    break;
                case 13: // ST(i) = ST(i) op ST(0)
                    switch (kind) { case 0: a.fadd(sti, st0); break; case 1: a.fsub(sti, st0); break; case 2: a.fsubr(sti, st0); break; case 3: a.fmul(sti, st0); break; case 4: a.fdiv(sti, st0); break; default: a.fdivr(sti, st0); break; }
                    break;
                case 14: // ...and pop
                    switch (kind) { case 0: a.faddp(sti, st0); break; case 1: a.fsubp(sti, st0); break; case 2: a.fsubrp(sti, st0); break; case 3: a.fmulp(sti, st0); break; case 4: a.fdivp(sti, st0); break; default: a.fdivrp(sti, st0); break; }
                    break;
                case 15:
                    switch (rnd.Next(5))
                    {
                        case 0: a.fcom(M32(rnd)); break;
                        case 1: a.fcomp(Mem(rnd, () => __qword_ptr)); break;
                        case 2: a.fcom(st0, sti); break;
                        case 3: a.fcomp(st0, sti); break;
                        default: a.fcompp(); break;
                    }
                    break;
                case 16:
                    switch (rnd.Next(4))
                    {
                        case 0: a.fcomi(st0, sti); break;
                        case 1: a.fucomi(st0, sti); break;
                        case 2: a.fcomip(st0, sti); break;
                        default: a.fucomip(st0, sti); break;
                    }
                    break;
                case 17: a.fxch(st0, sti); break;
                case 18: if (rnd.Next(2) == 0) a.fchs(); else a.fabs(); break;
                case 19: if (rnd.Next(2) == 0) a.fnstsw(ax); else a.fnstsw(M16(rnd)); break;
                case 20:
                {
                    // Random rounding/precision control through FLDCW (exceptions stay masked), and FNSTCW
                    var cw = (ushort)(0x003F | (rnd.Next(4) << 8) | (rnd.Next(4) << 10));
                    var disp = 0x3E0 + rnd.Next(4) * 2;
                    a.mov(eax, (uint)cw);
                    a.mov(__dword_ptr[esi + disp], eax);
                    a.fldcw(__word_ptr[esi + disp]);
                    if (rnd.Next(2) == 0) a.fnstcw(M16(rnd));
                    break;
                }
                case 21:
                {
                    var m = rnd.Next(2) == 0 ? M16(rnd) : M32(rnd);
                    switch (rnd.Next(8))
                    {
                        case 0: a.fiadd(m); break; case 1: a.fisub(m); break; case 2: a.fisubr(m); break; case 3: a.fimul(m); break;
                        case 4: a.fidiv(m); break; case 5: a.fidivr(m); break; case 6: a.ficom(m); break; default: a.ficomp(m); break;
                    }
                    break;
                }
                // ----- x87 the fast path hands to Tick -----
                case 22: a.fsqrt(); break;
                default: a.fld(Mem(rnd, () => __tword_ptr)); break;
            }
        }

        private static uint RandomImm(Random rnd) => rnd.Next(4) switch
        {
            0 => (uint)rnd.Next(-128, 128),
            1 => 0x80000000u,
            2 => 0xFFFFFFFFu,
            _ => (uint)rnd.Next() ^ ((uint)rnd.Next() << 1)
        };

        /// <summary>
        ///     Emits one random instruction (or a small structured group such as a forward branch or a call)
        /// </summary>
        private static void EmitRandom(Assembler a, Random rnd, int depth)
        {
            var d32 = Pick(rnd, Writable32);
            var s32 = Pick(rnd, Readable32);
            var d8 = Pick(rnd, Regs8);
            var s8 = Pick(rnd, Regs8);
            var aluOps = new Action<AssemblerRegister32, AssemblerRegister32>[] { a.add, a.or, a.adc, a.sbb, a.and, a.sub, a.xor, a.cmp };
            var alu = rnd.Next(8);

            if (rnd.Next(4) == 0)
            {
                EmitX87(a, rnd);
                return;
            }

            switch (rnd.Next(46))
            {
                case 0: aluOps[alu](d32, s32); break;
                case 1:
                    switch (alu)
                    {
                        case 0: a.add(d32, M32(rnd)); break; case 1: a.or(d32, M32(rnd)); break;
                        case 2: a.adc(d32, M32(rnd)); break; case 3: a.sbb(d32, M32(rnd)); break;
                        case 4: a.and(d32, M32(rnd)); break; case 5: a.sub(d32, M32(rnd)); break;
                        case 6: a.xor(d32, M32(rnd)); break; default: a.cmp(d32, M32(rnd)); break;
                    }
                    break;
                case 2:
                    switch (alu)
                    {
                        case 0: a.add(M32(rnd), s32); break; case 1: a.or(M32(rnd), s32); break;
                        case 2: a.adc(M32(rnd), s32); break; case 3: a.sbb(M32(rnd), s32); break;
                        case 4: a.and(M32(rnd), s32); break; case 5: a.sub(M32(rnd), s32); break;
                        case 6: a.xor(M32(rnd), s32); break; default: a.cmp(M32(rnd), s32); break;
                    }
                    break;
                case 3:
                {
                    var imm = (int)RandomImm(rnd);
                    switch (alu)
                    {
                        case 0: a.add(d32, imm); break; case 1: a.or(d32, imm); break;
                        case 2: a.adc(d32, imm); break; case 3: a.sbb(d32, imm); break;
                        case 4: a.and(d32, imm); break; case 5: a.sub(d32, imm); break;
                        case 6: a.xor(d32, imm); break; default: a.cmp(d32, imm); break;
                    }
                    break;
                }
                case 4:
                {
                    var imm = (int)RandomImm(rnd);
                    var m = M32(rnd);
                    switch (alu)
                    {
                        case 0: a.add(m, imm); break; case 1: a.or(m, imm); break;
                        case 2: a.adc(m, imm); break; case 3: a.sbb(m, imm); break;
                        case 4: a.and(m, imm); break; case 5: a.sub(m, imm); break;
                        case 6: a.xor(m, imm); break; default: a.cmp(m, imm); break;
                    }
                    break;
                }
                case 5:
                    switch (alu)
                    {
                        case 0: a.add(d8, s8); break; case 1: a.or(d8, s8); break;
                        case 2: a.adc(d8, s8); break; case 3: a.sbb(d8, s8); break;
                        case 4: a.and(d8, s8); break; case 5: a.sub(d8, s8); break;
                        case 6: a.xor(d8, s8); break; default: a.cmp(d8, s8); break;
                    }
                    break;
                case 6:
                {
                    var m = M8(rnd);
                    if (rnd.Next(2) == 0)
                    {
                        switch (alu)
                        {
                            case 0: a.add(m, d8); break; case 1: a.or(m, d8); break;
                            case 2: a.adc(m, d8); break; case 3: a.sbb(m, d8); break;
                            case 4: a.and(m, d8); break; case 5: a.sub(m, d8); break;
                            case 6: a.xor(m, d8); break; default: a.cmp(m, d8); break;
                        }
                    }
                    else
                    {
                        switch (alu)
                        {
                            case 0: a.add(d8, m); break; case 1: a.or(d8, m); break;
                            case 2: a.adc(d8, m); break; case 3: a.sbb(d8, m); break;
                            case 4: a.and(d8, m); break; case 5: a.sub(d8, m); break;
                            case 6: a.xor(d8, m); break; default: a.cmp(d8, m); break;
                        }
                    }
                    break;
                }
                case 7:
                {
                    var imm = rnd.Next(256);
                    var imm8 = (byte)imm;
                    if (rnd.Next(2) == 0)
                    {
                        switch (alu)
                        {
                            case 0: a.add(d8, imm8); break; case 1: a.or(d8, imm8); break;
                            case 2: a.adc(d8, imm8); break; case 3: a.sbb(d8, imm8); break;
                            case 4: a.and(d8, imm8); break; case 5: a.sub(d8, imm8); break;
                            case 6: a.xor(d8, imm8); break; default: a.cmp(d8, imm8); break;
                        }
                    }
                    else
                    {
                        var m = M8(rnd);
                        switch (alu)
                        {
                            case 0: a.add(m, imm); break; case 1: a.or(m, imm); break;
                            case 2: a.adc(m, imm); break; case 3: a.sbb(m, imm); break;
                            case 4: a.and(m, imm); break; case 5: a.sub(m, imm); break;
                            case 6: a.xor(m, imm); break; default: a.cmp(m, imm); break;
                        }
                    }
                    break;
                }
                case 8:
                    switch (rnd.Next(6))
                    {
                        case 0: a.inc(d32); break;
                        case 1: a.dec(d32); break;
                        case 2: a.inc(M32(rnd)); break;
                        case 3: a.dec(M32(rnd)); break;
                        case 4: a.inc(d8); break;
                        default: a.dec(M8(rnd)); break;
                    }
                    break;
                case 9:
                    switch (rnd.Next(4))
                    {
                        case 0: a.push(s32); break;
                        case 1: a.push((int)RandomImm(rnd)); break;
                        case 2: a.push(rnd.Next(-128, 128)); break;
                        default: a.push(M32(rnd)); break;
                    }
                    a.pop(d32);
                    break;
                case 10:
                    if (rnd.Next(2) == 0) a.imul(d32, s32);
                    else a.imul(d32, M32(rnd));
                    break;
                case 11:
                    if (rnd.Next(2) == 0) a.imul(d32, s32, (int)RandomImm(rnd));
                    else a.imul(d32, M32(rnd), rnd.Next(-128, 128));
                    break;
                case 12:
                    switch (rnd.Next(6))
                    {
                        case 0: a.test(d32, s32); break;
                        case 1: a.test(M32(rnd), s32); break;
                        case 2: a.test(d32, (int)RandomImm(rnd)); break;
                        case 3: a.test(eax, (int)RandomImm(rnd)); break;
                        case 4: a.test(d8, s8); break;
                        default: a.test(M8(rnd), rnd.Next(256)); break;
                    }
                    break;
                case 13:
                    switch (rnd.Next(8))
                    {
                        case 0: a.mov(d32, s32); break;
                        case 1: a.mov(d32, M32(rnd)); break;
                        case 2: a.mov(M32(rnd), s32); break;
                        case 3: a.mov(d32, RandomImm(rnd)); break;
                        case 4: a.mov(M32(rnd), (int)RandomImm(rnd)); break;
                        case 5: a.mov(d8, s8); break;
                        case 6: a.mov(M8(rnd), s8); break;
                        default: a.mov(d8, M8(rnd)); break;
                    }
                    break;
                case 14:
                    switch (rnd.Next(3))
                    {
                        case 0: a.mov(d8, (byte)rnd.Next(256)); break;
                        case 1: a.mov(M8(rnd), (byte)rnd.Next(256)); break;
                        default: a.mov(d32, M32(rnd)); break;
                    }
                    break;
                case 15:
                    switch (rnd.Next(4))
                    {
                        case 0: a.lea(d32, __[s32 + rnd.Next(-1000, 1000)]); break;
                        case 1: a.lea(d32, __[s32 + Pick(rnd, Readable32) * (1 << rnd.Next(4)) + rnd.Next(-100, 100)]); break;
                        case 2: a.lea(d32, __[Pick(rnd, Readable32) * 8 + 12345]); break;
                        default: a.lea(d32, __[DataBase + (uint)rnd.Next(1000)]); break;
                    }
                    break;
                case 16:
                    switch (rnd.Next(3))
                    {
                        case 0: a.cwde(); break;
                        case 1: a.cdq(); break;
                        default: a.nop(); break;
                    }
                    break;
                case 17:
                case 18:
                {
                    var kind = rnd.Next(7);
                    var count = rnd.Next(4) switch { 0 => 1, 1 => 0, 2 => 31, _ => rnd.Next(1, 40) };
                    var useCl = rnd.Next(3) == 0;
                    if (useCl) a.mov(cl, (byte)count);
                    void Shift32(AssemblerRegister32 r)
                    {
                        if (useCl)
                        {
                            switch (kind) { case 0: a.rol(r, cl); break; case 1: a.ror(r, cl); break; case 2: a.rcl(r, cl); break; case 3: a.rcr(r, cl); break; case 4: a.shl(r, cl); break; case 5: a.shr(r, cl); break; default: a.sar(r, cl); break; }
                        }
                        else
                        {
                            switch (kind) { case 0: a.rol(r, (byte)count); break; case 1: a.ror(r, (byte)count); break; case 2: a.rcl(r, (byte)count); break; case 3: a.rcr(r, (byte)count); break; case 4: a.shl(r, (byte)count); break; case 5: a.shr(r, (byte)count); break; default: a.sar(r, (byte)count); break; }
                        }
                    }
                    void Shift8(AssemblerRegister8 r)
                    {
                        if (useCl)
                        {
                            switch (kind) { case 0: a.rol(r, cl); break; case 1: a.ror(r, cl); break; case 2: a.rcl(r, cl); break; case 3: a.rcr(r, cl); break; case 4: a.shl(r, cl); break; case 5: a.shr(r, cl); break; default: a.sar(r, cl); break; }
                        }
                        else
                        {
                            switch (kind) { case 0: a.rol(r, (byte)count); break; case 1: a.ror(r, (byte)count); break; case 2: a.rcl(r, (byte)count); break; case 3: a.rcr(r, (byte)count); break; case 4: a.shl(r, (byte)count); break; case 5: a.shr(r, (byte)count); break; default: a.sar(r, (byte)count); break; }
                        }
                    }
                    void ShiftM(AssemblerMemoryOperand m)
                    {
                        if (useCl)
                        {
                            switch (kind) { case 0: a.rol(m, cl); break; case 1: a.ror(m, cl); break; case 2: a.rcl(m, cl); break; case 3: a.rcr(m, cl); break; case 4: a.shl(m, cl); break; case 5: a.shr(m, cl); break; default: a.sar(m, cl); break; }
                        }
                        else
                        {
                            switch (kind) { case 0: a.rol(m, (byte)count); break; case 1: a.ror(m, (byte)count); break; case 2: a.rcl(m, (byte)count); break; case 3: a.rcr(m, (byte)count); break; case 4: a.shl(m, (byte)count); break; case 5: a.shr(m, (byte)count); break; default: a.sar(m, (byte)count); break; }
                        }
                    }
                    switch (rnd.Next(4))
                    {
                        case 0: Shift32(useCl && d32 == ecx ? eax : d32); break;
                        case 1: Shift8(useCl && (d8 == cl || d8 == ch) ? al : d8); break;
                        case 2: ShiftM(M32(rnd)); break;
                        default: ShiftM(M8(rnd)); break;
                    }
                    break;
                }
                case 19:
                    switch (rnd.Next(6))
                    {
                        case 0: a.not(d32); break;
                        case 1: a.neg(d32); break;
                        case 2: a.not(M32(rnd)); break;
                        case 3: a.neg(M32(rnd)); break;
                        case 4: a.neg(d8); break;
                        default: a.not(M8(rnd)); break;
                    }
                    break;
                case 20:
                {
                    var cc = rnd.Next(16);
                    var setcc = new Action<AssemblerRegister8>[] { a.seto, a.setno, a.setb, a.setae, a.sete, a.setne, a.setbe, a.seta, a.sets, a.setns, a.setp, a.setnp, a.setl, a.setge, a.setle, a.setg };
                    var setccM = new Action<AssemblerMemoryOperand>[] { a.seto, a.setno, a.setb, a.setae, a.sete, a.setne, a.setbe, a.seta, a.sets, a.setns, a.setp, a.setnp, a.setl, a.setge, a.setle, a.setg };
                    if (rnd.Next(2) == 0) setcc[cc](d8);
                    else setccM[cc](M8(rnd));
                    break;
                }
                case 21:
                {
                    var cc = rnd.Next(16);
                    var cmov = new Action<AssemblerRegister32, AssemblerRegister32>[] { a.cmovo, a.cmovno, a.cmovb, a.cmovae, a.cmove, a.cmovne, a.cmovbe, a.cmova, a.cmovs, a.cmovns, a.cmovp, a.cmovnp, a.cmovl, a.cmovge, a.cmovle, a.cmovg };
                    var cmovM = new Action<AssemblerRegister32, AssemblerMemoryOperand>[] { a.cmovo, a.cmovno, a.cmovb, a.cmovae, a.cmove, a.cmovne, a.cmovbe, a.cmova, a.cmovs, a.cmovns, a.cmovp, a.cmovnp, a.cmovl, a.cmovge, a.cmovle, a.cmovg };
                    if (rnd.Next(2) == 0) cmov[cc](d32, s32);
                    else cmovM[cc](d32, M32(rnd));
                    break;
                }
                case 22:
                    switch (rnd.Next(8))
                    {
                        case 0: a.movzx(d32, s8); break;
                        case 1: a.movzx(d32, M8(rnd)); break;
                        case 2: a.movzx(d32, (AssemblerRegister16)Pick(rnd, new[] { ax, cx, dx, bx, si, di })); break;
                        case 3: a.movzx(d32, M16(rnd)); break;
                        case 4: a.movsx(d32, s8); break;
                        case 5: a.movsx(d32, M8(rnd)); break;
                        case 6: a.movsx(d32, (AssemblerRegister16)Pick(rnd, new[] { ax, cx, dx, bx, si, di })); break;
                        default: a.movsx(d32, M16(rnd)); break;
                    }
                    break;

                // ----- Instructions the fast path hands to Tick -----
                case 23: a.mul(Pick(rnd, new[] { ecx, ebx })); break;
                case 24: a.xchg(eax, Pick(rnd, new[] { ecx, edx, ebx })); break;
                case 25: a.add(Pick(rnd, new[] { ax, cx, dx, bx }), Pick(rnd, new[] { ax, cx, dx, bx })); break; // 0x66 prefix
                case 26: a.bswap(d32); break;
                case 27: a.bt(d32, (byte)rnd.Next(32)); break;
                case 28: a.mov(__word_ptr[esi + (rnd.Next(64) * 2)], Pick(rnd, new[] { ax, bx })); break;
                case 29: a.shld(d32, Pick(rnd, new[] { eax, ebx }), (byte)rnd.Next(1, 31)); break;
                case 30: a.stc(); break;
                case 31: a.cmc(); break;

                // ----- Control flow -----
                case 32: case 33: case 34: case 35:
                {
                    if (depth > 2) { a.nop(); break; }
                    var skip = a.CreateLabel();
                    var cc = rnd.Next(16);
                    var jcc = new Action<Label>[] { a.jo, a.jno, a.jb, a.jae, a.je, a.jne, a.jbe, a.ja, a.js, a.jns, a.jp, a.jnp, a.jl, a.jge, a.jle, a.jg };
                    jcc[cc](skip);
                    for (var i = rnd.Next(1, 4); i > 0; i--) EmitRandom(a, rnd, depth + 1);
                    a.Label(ref skip);
                    a.nop(); // keep labels on distinct instructions
                    break;
                }
                case 36:
                {
                    if (depth > 2) { a.nop(); break; }
                    var skip = a.CreateLabel();
                    a.jmp(skip);
                    for (var i = rnd.Next(1, 3); i > 0; i--) EmitRandom(a, rnd, depth + 1);
                    a.Label(ref skip);
                    a.nop(); // keep labels on distinct instructions
                    break;
                }
                case 37: case 38:
                {
                    if (depth > 1) { a.nop(); break; }
                    // CALL rel32 to a local function with a frame, returning with RET or RET imm16
                    var func = a.CreateLabel();
                    var after = a.CreateLabel();
                    a.call(func);
                    a.jmp(after);
                    a.Label(ref func);
                    a.push(ebp);
                    a.mov(ebp, esp);
                    for (var i = rnd.Next(1, 4); i > 0; i--) EmitRandom(a, rnd, depth + 1);
                    a.leave();
                    if (rnd.Next(2) == 0) a.ret(); else a.ret(0);
                    a.Label(ref after);
                    a.nop(); // keep labels on distinct instructions
                    break;
                }
                case 39:
                    // Indirect CALL/JMP through a register and through memory, to the fixed helper stubs
                    switch (rnd.Next(4))
                    {
                        case 0:
                            a.mov(edx, FuncAddr);
                            a.call(edx);
                            break;
                        case 1:
                            a.mov(__dword_ptr[DataBase + 0x3F0], FuncAddr);
                            a.call(__dword_ptr[DataBase + 0x3F0]);
                            break;
                        case 2:
                            a.mov(edx, JmpMemStubAddr); // jmp [esp]: returns without popping
                            a.call(edx);
                            a.add(esp, 4);
                            break;
                        default:
                            a.mov(edx, JmpRegStubAddr); // pop ecx; jmp ecx
                            a.call(edx);
                            break;
                    }
                    break;
                case 40:
                {
                    // moffs32 forms (A0-A3): emitted as raw bytes since the assembler may prefer ModR/M encodings
                    var addr = DataBase + (uint)(rnd.Next(DataSize / 4 - 1) * 4);
                    var opcode = (byte)(0xA0 + rnd.Next(4));
                    a.db(opcode, (byte)addr, (byte)(addr >> 8), (byte)(addr >> 16), (byte)(addr >> 24));
                    break;
                }
                case 41:
                    switch (rnd.Next(5))
                    {
                        case 0: a.xchg(d32, Pick(rnd, Writable32)); break;
                        case 1: a.xchg(M32(rnd), d32); break;
                        case 2: a.xchg(d8, s8); break;
                        case 3: a.xchg(M8(rnd), d8); break;
                        default: a.push(s32); a.pop(M32(rnd)); break;
                    }
                    break;
                case 42:
                    // multi-byte NOPs (0F 1F /0) as compilers emit for alignment
                    if (rnd.Next(2) == 0) a.db(0x0F, 0x1F, 0x44, 0x00, 0x00);
                    else a.db(0x0F, 0x1F, 0x80, 0x00, 0x00, 0x00, 0x00);
                    break;
                case 43: case 44:
                    a.cmp(d32, (int)RandomImm(rnd));
                    break;
                default:
                    a.sub(d8, s8);
                    break;
            }
        }

        private static byte[] Assemble(Assembler a, uint address = CodeBase)
        {
            var ms = new MemoryStream();
            a.Assemble(new StreamCodeWriter(ms), address);
            return ms.ToArray();
        }

        private static byte[] Assemble(Action<Assembler> build, uint address)
        {
            var a = new Assembler(32);
            build(a);
            return Assemble(a, address);
        }

        private static void RunLockstep(byte[] code, byte[] data, uint flags, string context, int maxSteps = 20000)
        {
            var fast = CreateMachine(code, data, flags);
            var slow = CreateMachine(code, data, flags);

            for (var step = 0; step < maxSteps; step++)
            {
                if (fast.Cpu.Registers.Halt && slow.Cpu.Registers.Halt)
                    break;

                var eipBefore = slow.Cpu.Registers.EIP;
                var ins = slow.Memory.GetInstruction32(eipBefore);
                fast.Cpu.Run(1);
                slow.Cpu.Tick();

                var fastState = State(fast);
                var slowState = State(slow);
                if (fastState != slowState)
                    throw new Xunit.Sdk.XunitException(
                        $"{context}: state diverged after step {step} executing '{ins}' at {eipBefore:X8}\n fast: {fastState}\n slow: {slowState}");
            }

            fast.Cpu.Registers.Halt.Should().BeTrue($"{context} should run to completion");
            fast.Memory.GetBytes32(DataBase, DataSize).ToArray().Should().Equal(slow.Memory.GetBytes32(DataBase, DataSize).ToArray(), context);
            fast.Memory.GetBytes32(Flat32MemoryCore.STACK_TOP - 0x400, 0x400).ToArray()
                .Should().Equal(slow.Memory.GetBytes32(Flat32MemoryCore.STACK_TOP - 0x400, 0x400).ToArray(), context);
        }

        [Theory]
        [MemberData(nameof(Seeds))]
        public void RandomPrograms_FastPathMatchesDecodedPath(int seed)
        {
            for (var program = 0; program < 25; program++)
            {
                var rnd = new Random(seed * 1000 + program);
                var a = new Assembler(32) { PreferBranchShort = rnd.Next(2) == 0 };

                // Random initial registers (ESI = data base, EDI = small index, ESP/EBP from Reset)
                foreach (var r in new[] { eax, ecx, edx, ebx })
                    a.mov(r, RandomImm(rnd));
                a.mov(edi, (uint)rnd.Next(64));

                for (var i = 0; i < 60; i++)
                    EmitRandom(a, rnd, 0);
                a.ret();

                var data = new byte[DataSize];
                rnd.NextBytes(data);
                var flags = (uint)rnd.Next() & 0x8D5u; // CF PF AF ZF SF OF

                RunLockstep(Assemble(a), data, flags, $"seed {seed} program {program}");
            }
        }

        public static IEnumerable<object[]> Seeds() => Enumerable.Range(1, 16).Select(s => new object[] { s });

        [Fact]
        public void Run_StopsOnHaltSentinel_WithCountMatchingTick()
        {
            var a = new Assembler(32);
            a.mov(eax, 5);
            a.add(eax, 7);
            a.ret();
            var code = Assemble(a);

            var fast = CreateMachine(code, new byte[DataSize], 0);
            fast.Cpu.Run();
            var slow = CreateMachine(code, new byte[DataSize], 0);
            while (!slow.Cpu.Registers.Halt) slow.Cpu.Tick();

            State(fast).Should().Be(State(slow));
            fast.Cpu.Registers.EAX.Should().Be(12u);
            fast.Cpu.InstructionCounter.Should().Be(3);
        }

        [Fact]
        public void Run_UnmappedAccess_SyncsRegistersAndEipToFaultingInstruction()
        {
            var a = new Assembler(32);
            a.mov(eax, 0x12345678);
            a.mov(ecx, 0x50000000);       // unmapped heap address
            a.mov(edx, __dword_ptr[ecx]); // faults
            a.ret();
            var code = Assemble(a);

            var m = CreateMachine(code, new byte[DataSize], 0);
            Action run = () => m.Cpu.Run();

            run.Should().Throw<AccessViolationException>();
            m.Cpu.Registers.EAX.Should().Be(0x12345678u);
            m.Cpu.Registers.ECX.Should().Be(0x50000000u);
            m.Cpu.Registers.EIP.Should().Be(CodeBase + 10); // two 5-byte MOVs
            m.Cpu.InstructionCounter.Should().Be(2);
        }

        [Fact]
        public void Run_CallThroughImportThunk_FallsBackToTickForExternalCall()
        {
            var m = CreateMachine(new byte[] { 0xC3 }, new byte[DataSize], 0);
            var thunk = m.Memory.AllocateThunk();

            var a = new Assembler(32);
            a.mov(__dword_ptr[DataBase], thunk); // IAT slot
            a.push(6);
            a.push(7);
            a.call(__dword_ptr[DataBase]);       // FF /2 into the thunk: stdcall, callee pops 8
            a.add(eax, 1);
            a.ret();
            var code = Assemble(a);
            m.Memory.SetBytes32(CodeBase, code);

            m.Cpu.SetExternal32Delegate(t =>
            {
                t.Should().Be(thunk);
                var x = m.Memory.GetDWord32(m.Cpu.Registers.ESP + 4);
                var y = m.Memory.GetDWord32(m.Cpu.Registers.ESP + 8);
                m.Cpu.Registers.EAX = x * y;
                return 8;
            });

            var espBefore = m.Cpu.Registers.ESP;
            m.Cpu.Run();

            m.Cpu.Registers.EAX.Should().Be(43u);
            m.Cpu.Registers.ESP.Should().Be(espBefore + 4); // halt sentinel popped
        }

        [Fact]
        public void Run_RespectsInstructionBudget()
        {
            var a = new Assembler(32);
            var loop = a.CreateLabel();
            a.Label(ref loop);
            a.inc(eax);
            a.jmp(loop);
            var m = CreateMachine(Assemble(a), new byte[DataSize], 0);

            m.Cpu.Run(1001);

            m.Cpu.InstructionCounter.Should().Be(1001);
            m.Cpu.Registers.EAX.Should().Be(501u);
        }
    }
}
