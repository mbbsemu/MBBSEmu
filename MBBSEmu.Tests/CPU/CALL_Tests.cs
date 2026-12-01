using Iced.Intel;
using MBBSEmu.CPU;
using MBBSEmu.Memory;
using System;
using Xunit;
using static Iced.Intel.AssemblerRegisters;

namespace MBBSEmu.Tests.CPU
{
    public class CALL_Tests : CpuTestBase
    {
        [Fact]
        public void CallFar_Updates_Registers_CS_For_Mov_Ax_Cs()
        {
            Reset();
            mbbsEmuProtectedModeMemoryCore.AddSegment(0);

            var caller = new Assembler(16);
            caller.call(2, 0);
            caller.hlt();
            CreateCodeSegment(caller, 1);

            var callee = new Assembler(16);
            callee.mov(ax, cs);
            callee.retf();
            CreateCodeSegment(callee, 2);

            mbbsEmuCpuCore.Run();
            Assert.Equal(2, mbbsEmuCpuRegisters.AX);
        }

        [Fact]
        public void CallAndJmp_IndirectRegister_WorkInFallbackPath()
        {
            Reset();
            mbbsEmuProtectedModeMemoryCore.AddSegment(0);
            mbbsEmuProtectedModeMemoryCore.AddSegment(1);
            mbbsEmuCpuRegisters.CS = 1;
            mbbsEmuCpuRegisters.SS = 0;
            mbbsEmuCpuRegisters.SP = 0x1000;
            mbbsEmuCpuRegisters.AX = 0x0020;
            mbbsEmuCpuRegisters.BX = 0x0030;

            // Place at 0xFFF2 so it executes via TickFallback()
            // FF D0 (CALL AX) -> 0x0020: FF E3 (JMP BX) -> 0x0030: F4 (HLT)
            mbbsEmuMemoryCore.SetArray(1, 0xFFF2, new byte[] { 0xFF, 0xD0 });
            mbbsEmuMemoryCore.SetArray(1, 0x0020, new byte[] { 0x26, 0xFF, 0xE3 }); // ES: JMP BX (forces fallback at low IP too)
            mbbsEmuMemoryCore.SetArray(1, 0x0030, new byte[] { 0xF4 });

            mbbsEmuCpuRegisters.IP = 0xFFF2;
            mbbsEmuCpuCore.Run();

            Assert.Equal(0x0031, mbbsEmuCpuRegisters.IP);
            Assert.Equal(0x0FFE, mbbsEmuCpuRegisters.SP);
            Assert.Equal(0xFFF4, mbbsEmuMemoryCore.GetWord(0, 0x0FFE));
        }

        [Theory]
        [InlineData((ushort)0x0010)]
        [InlineData((ushort)0xFFF2)]
        public void Call_Sp_UsesOriginalSpAsTarget_InFastAndFallbackPaths(ushort startIp)
        {
            Reset();
            mbbsEmuProtectedModeMemoryCore.AddSegment(0);
            mbbsEmuProtectedModeMemoryCore.AddSegment(1);
            mbbsEmuCpuRegisters.CS = 1;
            mbbsEmuCpuRegisters.SS = 0;
            mbbsEmuCpuRegisters.SP = 0x0200;
            mbbsEmuCpuRegisters.IP = startIp;

            // FF D4 (CALL SP) must jump to the pre-push SP (0x0200), not SP - 2 (0x01FE)
            mbbsEmuMemoryCore.SetArray(1, startIp, new byte[] { 0xFF, 0xD4 });
            mbbsEmuMemoryCore.SetByte(1, 0x01FE, 0x90); // NOP if it jumped to SP - 2
            mbbsEmuMemoryCore.SetByte(1, 0x0200, 0xF4); // HLT at original SP

            mbbsEmuCpuCore.Run();

            Assert.Equal(0x0201, mbbsEmuCpuRegisters.IP);
            Assert.Equal(0x01FE, mbbsEmuCpuRegisters.SP);
            Assert.Equal((ushort)(startIp + 2), mbbsEmuMemoryCore.GetWord(0, 0x01FE));
        }

        [Fact]
        public void CallFar_ExternalFunction_ControlTransferToNewCsSameIp_PreservesTargetCsIp()
        {
            var mem = new ProtectedModeMemoryCore(logger: null);
            mem.AddSegment(1);
            mem.AddSegment(2);
            using var cpu = new CpuCore(logger: null);
            cpu.Reset(mem, (ordinal, fn) =>
            {
                // Transfer control to segment 2 at the exact same offset (0x0010)
                cpu.Registers.CS = 2;
                cpu.Registers.IP = 0x0010;
                return ReadOnlySpan<byte>.Empty;
            }, null, null);

            cpu.Registers.CS = 1;
            cpu.Registers.IP = 0x0010;
            // 9A 01 00 FE FF (CALL FAR 0xFFFE:0x0001) at 1:0x0010, and F4 (HLT) at 2:0x0010
            mem.SetArray(1, 0x0010, new byte[] { 0x9A, 0x01, 0x00, 0xFE, 0xFF });
            mem.SetArray(2, 0x0010, new byte[] { 0xF4 });

            cpu.Run();

            Assert.Equal(2, cpu.Registers.CS);
            Assert.Equal(0x0011, cpu.Registers.IP);
        }

        [Fact]
        public void CallFar_ReentrantRun_DoesNotCorruptOuterGprInStringOps()
        {
            var mem = new ProtectedModeMemoryCore(logger: null);
            mem.AddSegment(1);
            mem.AddSegment(2);
            mem.AddSegment(3);
            using var cpu = new CpuCore(logger: null);
            cpu.Reset(mem, (ordinal, fn) =>
            {
                // Save caller state, run a nested subroutine on the same CpuCore, then restore state
                ushort savedCs = cpu.CS, savedIp = cpu.IP, savedSp = cpu.SP, savedBp = cpu.BP;
                ushort savedAx = cpu.AX, savedCx = cpu.CX, savedDi = cpu.DI, savedEs = cpu.ES;

                cpu.Reset(0x8000);
                cpu.CS = 2;
                cpu.IP = 0;
                cpu.Run();

                cpu.Halt = false;
                cpu.CS = savedCs;
                cpu.IP = savedIp;
                cpu.SP = savedSp;
                cpu.BP = savedBp;
                cpu.AX = savedAx;
                cpu.CX = savedCx;
                cpu.DI = savedDi;
                cpu.ES = savedEs;
                return ReadOnlySpan<byte>.Empty;
            }, null, null);

            // Inner routine at 2:0000: MOV AX, 0x9999; RETF
            mem.SetArray(2, 0, new byte[] { 0xB8, 0x99, 0x99, 0xCB });

            // Outer routine at 1:0000: CALL FAR 0xFFFE:0x0001, then REP STOSB (F3 AA), then HLT (F4)
            mem.SetArray(1, 0, new byte[] { 0x9A, 0x01, 0x00, 0xFE, 0xFF, 0xF3, 0xAA, 0xF4 });

            cpu.CS = 1;
            cpu.ES = 3;
            cpu.IP = 0;
            cpu.AL = 0x5A;
            cpu.DI = 0x0010;
            cpu.CX = 8;

            cpu.Run();

            Assert.Equal(0, cpu.CX);
            Assert.Equal(0x0018, cpu.DI);
            for (ushort i = 0; i < 8; i++)
                Assert.Equal(0x5A, mem.GetByte(3, (ushort)(0x0010 + i)));
        }

        [Fact]
        public void Retf_FaultOnSecondPop_PreservesOriginalSp()
        {
            Reset();
            mbbsEmuProtectedModeMemoryCore.AddSegment(1);
            mbbsEmuCpuRegisters.CS = 1;
            mbbsEmuCpuRegisters.SP = 0xFFFD; // First pop (IP at 0xFFFD..0xFFFE) succeeds; second pop (CS at 0xFFFF) faults
            mbbsEmuCpuRegisters.IP = 0;
            mbbsEmuMemoryCore.SetByte(1, 0, 0xCB); // RETF

            Assert.Throws<ArgumentOutOfRangeException>(() => mbbsEmuCpuCore.Run());
            Assert.Equal(0xFFFD, mbbsEmuCpuRegisters.SP);
        }
    }
}
