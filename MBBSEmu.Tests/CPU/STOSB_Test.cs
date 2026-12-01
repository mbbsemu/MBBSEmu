using Iced.Intel;
using Xunit;

namespace MBBSEmu.Tests.CPU
{
    public class STOSB_Tests : CpuTestBase
    {
        [Fact]
        public void SWOSB_Test()
        {
            Reset();
            mbbsEmuProtectedModeMemoryCore.AddSegment(2);
            mbbsEmuCpuRegisters.AL = 0xFF;
            mbbsEmuCpuRegisters.DS = 2;
            mbbsEmuCpuRegisters.ES = 2;
            mbbsEmuCpuRegisters.DI = 0;

            var instructions = new Assembler(16);

            instructions.stosb();
            CreateCodeSegment(instructions);

            mbbsEmuCpuCore.Tick();

            Assert.Equal(0xFF, mbbsEmuMemoryCore.GetByte(2, 0));
        }

        [Fact]
        public void SWOSB_Rep_Test()
        {
            Reset();
            mbbsEmuProtectedModeMemoryCore.AddSegment(2);
            mbbsEmuCpuRegisters.AL = 0xFF;
            mbbsEmuCpuRegisters.DS = 2;
            mbbsEmuCpuRegisters.ES = 2;
            mbbsEmuCpuRegisters.DI = 0;
            mbbsEmuCpuRegisters.CX = 1;

            var instructions = new Assembler(16);

            instructions.rep.stosb();
            CreateCodeSegment(instructions);

            mbbsEmuCpuCore.Tick();

            Assert.Equal(0xFF, mbbsEmuMemoryCore.GetByte(2, 0));
            Assert.Equal(0, mbbsEmuMemoryCore.GetByte(2, 1));
            Assert.Equal(1, mbbsEmuCpuRegisters.DI);
            Assert.Equal(0, mbbsEmuCpuRegisters.CX);
        }

        [Fact]
        public void SWOSB_Rep_DF_Test()
        {
            Reset();
            mbbsEmuProtectedModeMemoryCore.AddSegment(2);
            mbbsEmuCpuRegisters.AX = 0xFF;
            mbbsEmuCpuRegisters.DS = 2;
            mbbsEmuCpuRegisters.ES = 2;
            mbbsEmuCpuRegisters.DI = 2;
            mbbsEmuCpuRegisters.CX = 1;
            mbbsEmuCpuRegisters.DirectionFlag = true;
            var instructions = new Assembler(16);

            instructions.rep.stosb();
            CreateCodeSegment(instructions);

            mbbsEmuCpuCore.Tick();

            Assert.Equal(0, mbbsEmuMemoryCore.GetByte(2, 1));
            Assert.Equal(0xFF, mbbsEmuMemoryCore.GetByte(2, 2));
            Assert.Equal(1, mbbsEmuCpuRegisters.DI);
            Assert.Equal(0, mbbsEmuCpuRegisters.CX);
        }

        [Theory]
        [InlineData((ushort)0x0000)]
        [InlineData((ushort)0xFFF2)]
        public void RepneStosb_IgnoresZeroFlagTermination_InFastAndFallbackPaths(ushort startIp)
        {
            Reset();
            mbbsEmuProtectedModeMemoryCore.AddSegment(1);
            mbbsEmuProtectedModeMemoryCore.AddSegment(2);
            mbbsEmuCpuRegisters.CS = 1;
            mbbsEmuCpuRegisters.ES = 2;
            mbbsEmuCpuRegisters.AL = 0x7F;
            mbbsEmuCpuRegisters.DI = 0;
            mbbsEmuCpuRegisters.CX = 4;
            mbbsEmuCpuRegisters.ZeroFlag = true;
            mbbsEmuCpuRegisters.DirectionFlag = false;
            mbbsEmuCpuRegisters.IP = startIp;

            // F2 AA (REPNE STOSB), F4 (HLT) — on x86, F2 on STOSB repeats CX times without checking ZF
            mbbsEmuMemoryCore.SetArray(1, startIp, new byte[] { 0xF2, 0xAA, 0xF4 });
            mbbsEmuCpuCore.Run();

            Assert.Equal(0, mbbsEmuCpuRegisters.CX);
            Assert.Equal(4, mbbsEmuCpuRegisters.DI);
            for (ushort i = 0; i < 4; i++)
                Assert.Equal(0x7F, mbbsEmuMemoryCore.GetByte(2, i));
            Assert.Equal(0x00, mbbsEmuMemoryCore.GetByte(2, 4));
        }
    }
}
