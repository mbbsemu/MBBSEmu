using Iced.Intel;
using MBBSEmu.CPU;
using MBBSEmu.Memory;
using System;
using Xunit;
using static Iced.Intel.AssemblerRegisters;

namespace MBBSEmu.Tests.CPU
{
    public class LES_Tests : CpuTestBase
    {
        [Fact]
        public void RealMode_Les_AtSegmentBoundary_ReadsLinearBytes_And_ShortSegmentFaultsBeforeModifyingRegister()
        {
            var realModeMemory = new RealModeMemoryCore(logger: null);
            using var cpu = new CpuCore(logger: null);
            cpu.Reset(realModeMemory, null, null, null);
            cpu.CS = 0x1000;
            cpu.DS = 0x2000;
            cpu.IP = 0;

            // Populate 2000:0000..0001 with 0x9999 so a wrapped read would load ES=0x9999
            realModeMemory.SetWord(0x2000, 0x0000, 0x9999);
            // Populate 2000:FFFE..FFFF with offset 0x1122 and following linear bytes (3000:0000..0001) with segment 0x3344
            realModeMemory.SetWord(0x2000, 0xFFFE, 0x1122);
            realModeMemory.SetWord(0x3000, 0x0000, 0x3344);

            // LES BX, [0xFFFE] (C4 1E FE FF), HLT (F4)
            realModeMemory.SetArray(0x1000, 0, new byte[] { 0xC4, 0x1E, 0xFE, 0xFF, 0xF4 });

            cpu.Run();

            Assert.Equal(0x1122, cpu.BX);
            Assert.Equal(0x3344, cpu.ES);

            // In protected mode on a short segment, LES past the end faults without modifying BX
            Reset();
            mbbsEmuProtectedModeMemoryCore.AddSegment(2, size: 16);
            mbbsEmuCpuRegisters.DS = 2;
            mbbsEmuCpuRegisters.BX = 0x7777;
            mbbsEmuMemoryCore.SetWord(2, 14, 0x1122);

            var lesInstructions = new Assembler(16);
            lesInstructions.les(bx, __dword_ptr[14]);
            lesInstructions.hlt();
            CreateCodeSegment(lesInstructions);

            Assert.ThrowsAny<Exception>(() => mbbsEmuCpuCore.Run());
            Assert.Equal(0x7777, mbbsEmuCpuRegisters.BX);
        }
    }
}
