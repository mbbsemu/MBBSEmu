using Iced.Intel;
using MBBSEmu.CPU;
using MBBSEmu.Memory;
using System;
using System.Collections.Generic;
using Xunit;
using static Iced.Intel.AssemblerRegisters;

namespace MBBSEmu.Tests.CPU
{
    public class CpuCore_Tests : CpuTestBase
    {
        [Fact]
        public void InstructionList_Only_Segment_Executes_Via_Fallback()
        {
            Reset();
            var instructions = new Assembler(16);
            instructions.mov(ax, 0x1234);
            instructions.hlt();

            var stream = new System.IO.MemoryStream();
            instructions.Assemble(new StreamCodeWriter(stream), 0);
            var byteCode = stream.ToArray();

            var instructionList = new InstructionList();
            var decoder = Decoder.Create(16, new ByteArrayCodeReader(byteCode));
            while (decoder.IP < (ulong)byteCode.Length)
                decoder.Decode(out instructionList.AllocUninitializedElement());

            CreateCodeSegment(instructionList, 1);

            mbbsEmuCpuCore.Run();
            Assert.Equal(0x1234, mbbsEmuCpuRegisters.AX);
        }

        [Fact]
        public void LazyRecompile_LongInstruction_Succeeds()
        {
            Reset();
            mbbsEmuProtectedModeMemoryCore.AddSegment(1);
            mbbsEmuProtectedModeMemoryCore.AddSegment(2);
            mbbsEmuCpuRegisters.DS = 2;

            // 9-byte instruction: mov dword ptr [0], 0x12345678 (66 C7 06 00 00 78 56 34 12) + HLT (F4)
            byte[] code = [0x66, 0xC7, 0x06, 0x00, 0x00, 0x78, 0x56, 0x34, 0x12, 0xF4];
            mbbsEmuMemoryCore.SetArray(1, 0, code);

            mbbsEmuCpuCore.Run();
            Assert.Equal(0x12345678u, mbbsEmuMemoryCore.GetDWord(2, 0));
        }

        [Fact]
        public void Mov_UnsupportedSegmentRegister_Routes_To_Fallback_And_Throws()
        {
            Reset();
            mbbsEmuProtectedModeMemoryCore.AddSegment(1);
            // MOV AX, FS (8C E0)
            mbbsEmuMemoryCore.SetArray(1, 0, [0x8C, 0xE0]);
            Assert.Throws<ArgumentOutOfRangeException>(() => mbbsEmuCpuCore.Tick());

            mbbsEmuCpuRegisters.IP = 0;
            // MOV GS, AX (8E E8)
            mbbsEmuMemoryCore.SetArray(1, 0, [0x8E, 0xE8]);
            Assert.Throws<ArgumentOutOfRangeException>(() => mbbsEmuCpuCore.Tick());
        }

        [Fact]
        public void FastPath_Exception_During_Run_Synchronizes_Registers_And_Faulting_IP()
        {
            Reset();
            var instructions = new Assembler(16);
            // 3 bytes: MOV AX, 0x1234 (B8 34 12)
            instructions.mov(ax, 0x1234);
            // Faulting instruction at IP = 3: MOV BX, ES:[0] (26 8B 1E 00 00) where ES = 0xFFFF (unmapped)
            instructions.mov(bx, __word_ptr.es[0]);
            instructions.hlt();
            CreateCodeSegment(instructions);

            Assert.Throws<NullReferenceException>(() => mbbsEmuCpuCore.Run());
            Assert.Equal(0x1234, mbbsEmuCpuRegisters.AX);
            Assert.Equal(3, mbbsEmuCpuRegisters.IP);
        }

        [Fact]
        public void InstructionCounter_BalancedOnFastPathFault_And_NonHaltingFallback()
        {
            // 1. Non-halting fallback (NOP -> CWD -> HLT) should report 3 instructions
            Reset();
            var instructions = new Assembler(16);
            instructions.nop();
            instructions.cwd();
            instructions.hlt();
            CreateCodeSegment(instructions);

            mbbsEmuCpuCore.InstructionCounter = 0;
            mbbsEmuCpuCore.Run();
            Assert.Equal(3L, mbbsEmuCpuCore.InstructionCounter);

            // 2. Fast-path memory fault after 1st MOV should leave InstructionCounter at 2 (attempted instructions)
            mbbsEmuProtectedModeMemoryCore.AddSegment(0);
            Reset();
            mbbsEmuCpuRegisters.DS = 99; // unmapped segment
            var faultInstructions = new Assembler(16);
            faultInstructions.mov(ax, 0x1234);
            faultInstructions.mov(bx, __word_ptr[0x0000]);
            faultInstructions.hlt();
            CreateCodeSegment(faultInstructions);

            mbbsEmuCpuCore.InstructionCounter = 0;
            Assert.ThrowsAny<Exception>(() => mbbsEmuCpuCore.Run());
            Assert.Equal(0x1234, mbbsEmuCpuRegisters.AX);
            Assert.Equal(2L, mbbsEmuCpuCore.InstructionCounter);
        }

        [Fact]
        public void ExcessivePrefixes_Exceeding15Bytes_RoutesToFallbackAndFaults()
        {
            Reset();
            mbbsEmuProtectedModeMemoryCore.AddSegment(1);
            // 14 ES override prefixes (0x26) + MOV AX, 0x1234 (B8 34 12) = 17 bytes (> 15-byte x86 max)
            var bytes = new byte[18];
            for (var i = 0; i < 14; i++)
                bytes[i] = 0x26;
            bytes[14] = 0xB8;
            bytes[15] = 0x34;
            bytes[16] = 0x12;
            bytes[17] = 0xF4;
            mbbsEmuMemoryCore.SetArray(1, 0, bytes);

            mbbsEmuCpuRegisters.CS = 1;
            mbbsEmuCpuRegisters.IP = 0;
            mbbsEmuCpuRegisters.AX = 0x5555;

            Assert.ThrowsAny<Exception>(() => mbbsEmuCpuCore.Run());
            Assert.Equal(0x5555, mbbsEmuCpuRegisters.AX);
        }

        [Fact]
        public void ProtectedMode_InstructionStraddling0xFFFF_FaultsInsteadOfReadingGuardBytes()
        {
            Reset();
            mbbsEmuProtectedModeMemoryCore.AddSegment(1);
            // 1-byte HLT at 0xFFFF is valid in a 64 KiB segment
            mbbsEmuMemoryCore.SetByte(1, 0xFFFF, 0xF4);
            mbbsEmuCpuRegisters.CS = 1;
            mbbsEmuCpuRegisters.IP = 0xFFFF;
            mbbsEmuCpuCore.Run();
            Assert.True(mbbsEmuCpuRegisters.Halt);

            // Multi-byte MOV AX, imm16 starting at 0xFFFF straddles segment end and must fault
            mbbsEmuProtectedModeMemoryCore.AddSegment(2);
            mbbsEmuMemoryCore.SetByte(2, 0xFFFF, 0xB8);
            mbbsEmuCpuRegisters.Halt = false;
            mbbsEmuCpuRegisters.AX = 0x5555;
            mbbsEmuCpuRegisters.CS = 2;
            mbbsEmuCpuRegisters.IP = 0xFFFF;
            Assert.Throws<ArgumentOutOfRangeException>(() => mbbsEmuCpuCore.Run());
            Assert.Equal(0x5555, mbbsEmuCpuRegisters.AX);
        }

        [Fact]
        public void InvalidModRmEncodings_MovImm_And_LeaRegister_Fault()
        {
            Reset();
            mbbsEmuProtectedModeMemoryCore.AddSegment(1);
            mbbsEmuCpuRegisters.CS = 1;

            // 0xC6 /1 (C6 C8 12) is invalid (only /0 is MOV r/m8, imm8)
            mbbsEmuCpuRegisters.IP = 0;
            mbbsEmuMemoryCore.SetArray(1, 0, new byte[] { 0xC6, 0xC8, 0x12, 0xF4 });
            Assert.Throws<ArgumentOutOfRangeException>(() => mbbsEmuCpuCore.Run());

            // 0xC7 /1 (C7 C8 34 12) is invalid (only /0 is MOV r/m16, imm16)
            mbbsEmuCpuRegisters.IP = 0;
            mbbsEmuMemoryCore.SetArray(1, 0, new byte[] { 0xC7, 0xC8, 0x34, 0x12, 0xF4 });
            Assert.Throws<ArgumentOutOfRangeException>(() => mbbsEmuCpuCore.Run());

            // 0x8D with mod=11 register operand (8D C0) is invalid for LEA
            mbbsEmuCpuRegisters.IP = 0;
            mbbsEmuCpuRegisters.AX = 0x1111;
            mbbsEmuMemoryCore.SetArray(1, 0, new byte[] { 0x8D, 0xC0, 0xF4 });
            Assert.Throws<ArgumentOutOfRangeException>(() => mbbsEmuCpuCore.Run());
            Assert.Equal(0x1111, mbbsEmuCpuRegisters.AX);
        }

        [Fact]
        public void InvalidGroup2SubOp6_And_MovCsRm16_FaultInFastPath()
        {
            Reset();
            mbbsEmuProtectedModeMemoryCore.AddSegment(1);
            mbbsEmuCpuRegisters.CS = 1;

            // C1 F0 00: Group 2 /6 with imm8 == 0 must fault instead of acting as a no-op
            mbbsEmuCpuRegisters.IP = 0;
            mbbsEmuMemoryCore.SetArray(1, 0, new byte[] { 0xC1, 0xF0, 0x00, 0xF4 });
            Assert.Throws<ArgumentOutOfRangeException>(() => mbbsEmuCpuCore.Run());

            // 8E C8: MOV CS, AX (/1) is invalid on 286+ and must fault in fast path
            mbbsEmuCpuRegisters.Halt = false;
            mbbsEmuCpuRegisters.IP = 0x10;
            mbbsEmuMemoryCore.SetArray(1, 0x10, new byte[] { 0x8E, 0xC8, 0xF4 });
            Assert.Throws<ArgumentOutOfRangeException>(() => mbbsEmuCpuCore.Run());
        }

        [Fact]
        public void SelfModifyingCode_InFallbackPath_DecodesLiveBytes()
        {
            Reset();
            mbbsEmuProtectedModeMemoryCore.AddSegment(1);
            mbbsEmuCpuRegisters.CS = 1;

            // 1. Place 40 (INC AX) + F4 (HLT) at 0xFFF2 (which executes via TickFallback)
            mbbsEmuMemoryCore.SetArray(1, 0xFFF2, new byte[] { 0x40, 0xF4 });
            mbbsEmuCpuRegisters.AX = 0x0080;
            mbbsEmuCpuRegisters.IP = 0xFFF2;
            mbbsEmuCpuCore.Run();
            Assert.Equal(0x0081, mbbsEmuCpuRegisters.AX);

            // 2. Patch 0xFFF2 from 40 (INC AX) to 98 (CBW) and run again — must execute CBW, not stale INC AX
            mbbsEmuMemoryCore.SetByte(1, 0xFFF2, 0x98);
            mbbsEmuCpuRegisters.Halt = false;
            mbbsEmuCpuRegisters.AX = 0x0080;
            mbbsEmuCpuRegisters.IP = 0xFFF2;
            mbbsEmuCpuCore.Run();
            Assert.Equal(0xFF80, mbbsEmuCpuRegisters.AX);
        }

        [Fact]
        public void Run_WithMaxInstructions_ExecutesExactBudget_AcrossFastAndFallbackPaths()
        {
            Reset();
            mbbsEmuProtectedModeMemoryCore.AddSegment(1);
            mbbsEmuCpuRegisters.CS = 1;
            mbbsEmuCpuRegisters.AX = 0;

            // 40 (INC AX) x 4, 99 (CWD - fallback), 40 (INC AX) x 3, F4 (HLT)
            mbbsEmuMemoryCore.SetArray(1, 0, new byte[] { 0x40, 0x40, 0x40, 0x40, 0x99, 0x40, 0x40, 0x40, 0xF4 });
            mbbsEmuCpuCore.InstructionCounter = 0;

            mbbsEmuCpuCore.Run(3);
            Assert.Equal(3, mbbsEmuCpuRegisters.AX);
            Assert.Equal(3L, mbbsEmuCpuCore.InstructionCounter);
            Assert.False(mbbsEmuCpuRegisters.Halt);

            mbbsEmuCpuCore.Run(3);
            Assert.Equal(5, mbbsEmuCpuRegisters.AX);
            Assert.Equal(6L, mbbsEmuCpuCore.InstructionCounter);
            Assert.False(mbbsEmuCpuRegisters.Halt);

            mbbsEmuCpuCore.Run(10);
            Assert.Equal(7, mbbsEmuCpuRegisters.AX);
            Assert.Equal(9L, mbbsEmuCpuCore.InstructionCounter);
            Assert.True(mbbsEmuCpuRegisters.Halt);
        }

        [Fact]
        public void Differential_FastPath_Matches_TickFallback_OnRandomInstructionsAndSequences()
        {
            var rng = new Random(0xC0FFEE);
            var gpr16 = new[] { ax, cx, dx, bx, bp, si, di };
            var gpr8 = new[] { al, cl, dl, bl, ah, ch, dh, bh };

            var memFast = new ProtectedModeMemoryCore(logger: null);
            if (!memFast.HasSegment(0))
                memFast.AddSegment(0);
            memFast.AddSegment(1);
            memFast.AddSegment(2);

            var memFallback = new ProtectedModeMemoryCore(logger: null);
            if (!memFallback.HasSegment(0))
                memFallback.AddSegment(0);
            memFallback.AddSegment(1);
            memFallback.AddSegment(2);

            using var cpuFast = new CpuCore(logger: null);
            using var cpuFallback = new CpuCore(logger: null);

            for (int trial = 0; trial < 300; trial++)
            {
                cpuFast.Reset(memFast, null, null, null);
                cpuFallback.Reset(memFallback, null, null, null);

                // Clear scratch area in data segment 2 (0x0000..0x0200) and stack area in segment 0 (0x0F00..0x1100)
                var initData = new byte[512];
                rng.NextBytes(initData);
                memFast.SetArray(2, 0, initData);
                memFallback.SetArray(2, 0, initData);

                var initStack = new byte[512];
                rng.NextBytes(initStack);
                memFast.SetArray(0, 0x0F00, initStack);
                memFallback.SetArray(0, 0x0F00, initStack);

                ushort initAx = (ushort)rng.Next(0x10000);
                ushort initBx = (ushort)(rng.Next(0, 64) * 2);
                ushort initCx = (ushort)rng.Next(0x10000);
                ushort initDx = (ushort)rng.Next(0x10000);
                ushort initSi = (ushort)(rng.Next(0, 64) * 2);
                ushort initDi = (ushort)(rng.Next(0, 64) * 2);
                ushort initBp = (ushort)(0x0100 + rng.Next(0, 64) * 2);
                ushort initFlags = (ushort)rng.Next(0x10000);

                foreach (var cpu in new[] { cpuFast, cpuFallback })
                {
                    cpu.CS = 1;
                    cpu.DS = 2;
                    cpu.ES = 2;
                    cpu.SS = 0;
                    cpu.SP = 0x1000;
                    cpu.IP = 0x0100;
                    cpu.AX = initAx;
                    cpu.BX = initBx;
                    cpu.CX = initCx;
                    cpu.DX = initDx;
                    cpu.SI = initSi;
                    cpu.DI = initDi;
                    cpu.BP = initBp;
                    cpu.F = initFlags;
                    cpu.InstructionCounter = 0;
                }

                var asm = new Assembler(16);
                int steps = (trial < 150) ? 1 : rng.Next(2, 8);
                for (int s = 0; s < steps; s++)
                {
                    EmitRandomInstruction(asm, rng, gpr16, gpr8);
                }
                asm.hlt();

                var stream = new System.IO.MemoryStream();
                asm.Assemble(new StreamCodeWriter(stream), 0x0100);
                var codeBytes = stream.ToArray();

                memFast.SetArray(1, 0x0100, codeBytes);
                memFallback.SetArray(1, 0x0100, codeBytes);

                cpuFast.Run();
                while (!cpuFallback.Halt)
                    cpuFallback.TickFallback();

                Assert.Equal(cpuFallback.AX, cpuFast.AX);
                Assert.Equal(cpuFallback.BX, cpuFast.BX);
                Assert.Equal(cpuFallback.CX, cpuFast.CX);
                Assert.Equal(cpuFallback.DX, cpuFast.DX);
                Assert.Equal(cpuFallback.SI, cpuFast.SI);
                Assert.Equal(cpuFallback.DI, cpuFast.DI);
                Assert.Equal(cpuFallback.BP, cpuFast.BP);
                Assert.Equal(cpuFallback.SP, cpuFast.SP);
                Assert.Equal(cpuFallback.CS, cpuFast.CS);
                Assert.Equal(cpuFallback.DS, cpuFast.DS);
                Assert.Equal(cpuFallback.ES, cpuFast.ES);
                Assert.Equal(cpuFallback.SS, cpuFast.SS);
                Assert.Equal(cpuFallback.IP, cpuFast.IP);
                Assert.Equal(cpuFallback.CarryFlag, cpuFast.CarryFlag);
                Assert.Equal(cpuFallback.ZeroFlag, cpuFast.ZeroFlag);
                Assert.Equal(cpuFallback.SignFlag, cpuFast.SignFlag);
                Assert.Equal(cpuFallback.OverflowFlag, cpuFast.OverflowFlag);
                Assert.Equal(cpuFallback.DirectionFlag, cpuFast.DirectionFlag);
                Assert.Equal(cpuFallback.AuxiliaryCarryFlag, cpuFast.AuxiliaryCarryFlag);
                Assert.Equal(cpuFallback.InstructionCounter, cpuFast.InstructionCounter);

                Assert.True(
                    memFallback.GetArray(2, 0, 512).SequenceEqual(memFast.GetArray(2, 0, 512)),
                    $"Data segment mismatch on trial {trial}");
                Assert.True(
                    memFallback.GetArray(0, 0x0F00, 512).SequenceEqual(memFast.GetArray(0, 0x0F00, 512)),
                    $"Stack segment mismatch on trial {trial}");
            }
        }

        private static void EmitRandomInstruction(
            Assembler asm,
            Random rng,
            AssemblerRegister16[] gpr16,
            AssemblerRegister8[] gpr8)
        {
            var r16a = gpr16[rng.Next(gpr16.Length)];
            var r16b = gpr16[rng.Next(gpr16.Length)];
            var r8a = gpr8[rng.Next(gpr8.Length)];
            var r8b = gpr8[rng.Next(gpr8.Length)];
            ushort memDisp = (ushort)(rng.Next(0, 120) * 2);
            ushort imm16 = (ushort)rng.Next(0x10000);
            byte imm8 = (byte)rng.Next(256);
            sbyte simm8 = (sbyte)rng.Next(-128, 128);

            switch (rng.Next(43))
            {
                case 0: asm.add(r16a, r16b); break;
                case 1: asm.add(r8a, r8b); break;
                case 2: asm.add(r16a, imm16); break;
                case 3: asm.add(r16a, simm8); break;
                case 4: asm.add(__word_ptr[memDisp], r16a); break;
                case 5: asm.adc(r16a, r16b); break;
                case 6: asm.adc(r8a, imm8); break;
                case 7: asm.sub(r16a, r16b); break;
                case 8: asm.sub(r8a, r8b); break;
                case 9: asm.sbb(r16a, r16b); break;
                case 10: asm.sbb(r8a, r8b); break;
                case 11: asm.and(r16a, r16b); break;
                case 12: asm.and(r8a, imm8); break;
                case 13: asm.or(r16a, r16b); break;
                case 14: asm.xor(r16a, r16b); break;
                case 15: asm.cmp(r16a, r16b); break;
                case 16: asm.cmp(r8a, imm8); break;
                case 17: asm.cmp(r16a, __word_ptr[memDisp]); break;
                case 18: asm.test(r16a, r16b); break;
                case 19: asm.test(r8a, imm8); break;
                case 20: asm.inc(r16a); break;
                case 21: asm.inc(r8a); break;
                case 22: asm.dec(r16a); break;
                case 23: asm.dec(r8a); break;
                case 24: asm.neg(r16a); break;
                case 25: asm.neg(r8a); break;
                case 26: asm.not(r16a); break;
                case 27: asm.shl(r16a, (byte)rng.Next(0, 40)); break;
                case 28: asm.shr(r16a, (byte)rng.Next(0, 40)); break;
                case 29: asm.sar(r16a, (byte)rng.Next(0, 40)); break;
                case 30: asm.shl(r8a, cl); break;
                case 31: asm.shr(r8a, cl); break;
                case 32: asm.sar(r8a, 1); break;
                case 33: asm.mov(r16a, __word_ptr[memDisp]); break;
                case 34: asm.mov(__word_ptr[memDisp], r16a); break;
                case 35: asm.xchg(r16a, r16b); break;
                case 36: asm.imul(r16a, r16b); break;
                case 37: asm.imul(r16a, r16b, simm8); break;
                case 38: asm.cbw(); break;
                case 39: asm.cwd(); break;
                case 40: asm.sahf(); break;
                case 41:
                {
                    var jcxzSkip = asm.CreateLabel();
                    asm.jcxz(jcxzSkip);
                    asm.inc(r16a);
                    asm.Label(ref jcxzSkip);
                    break;
                }
                case 42:
                {
                    var skipLabel = asm.CreateLabel();
                    switch (rng.Next(6))
                    {
                        case 0: asm.jo(skipLabel); break;
                        case 1: asm.jno(skipLabel); break;
                        case 2: asm.je(skipLabel); break;
                        case 3: asm.jne(skipLabel); break;
                        case 4: asm.jl(skipLabel); break;
                        default: asm.jg(skipLabel); break;
                    }
                    asm.xor(r16a, 0x5A5A);
                    asm.Label(ref skipLabel);
                    break;
                }
            }
        }
    }
}
