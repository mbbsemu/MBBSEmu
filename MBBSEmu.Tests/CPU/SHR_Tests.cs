using Iced.Intel;
using Xunit;
using static Iced.Intel.AssemblerRegisters;

namespace MBBSEmu.Tests.CPU
{
    public class SHR_Tests : CpuTestBase
    {
        [Theory]
        [InlineData(0xFFFF, 0x7FFF, true)]
        [InlineData(0x7FFF, 0x3FFF, false)]
        [InlineData(0x3FFF, 0x1FFF, false)]
        public void SHR_AX_CarryFlag_SignFlag(ushort axValue, ushort axExpectedValue, bool overflow)
        {
            Reset();

            mbbsEmuCpuRegisters.AX = axValue;

            var instructions = new Assembler(16);
            instructions.shr(ax, 1);
            CreateCodeSegment(instructions);

            //Process Instruction
            mbbsEmuCpuCore.Tick();

            //Verify Results
            Assert.Equal(axExpectedValue, mbbsEmuCpuRegisters.AX);

            //Verify Flags
            Assert.True(mbbsEmuCpuRegisters.CarryFlag);
            Assert.False(mbbsEmuCpuRegisters.ZeroFlag);
            Assert.Equal(overflow, mbbsEmuCpuRegisters.OverflowFlag);
            Assert.False(mbbsEmuCpuRegisters.SignFlag);
        }

        [Theory]
        [InlineData(0x7FFF, 0x3FFF)]
        public void SHR_AX_OverflowFlag_SignFlag(ushort axValue, ushort axExpectedValue)
        {
            Reset();

            mbbsEmuCpuRegisters.AX = axValue;

            var instructions = new Assembler(16);
            instructions.shr(ax, 1);
            CreateCodeSegment(instructions);

            //Process Instruction
            mbbsEmuCpuCore.Tick();

            //Verify Results
            Assert.Equal(axExpectedValue, mbbsEmuCpuRegisters.AX);

            //Verify Flags
            Assert.True(mbbsEmuCpuRegisters.CarryFlag);
            Assert.False(mbbsEmuCpuRegisters.ZeroFlag);
            Assert.False(mbbsEmuCpuRegisters.OverflowFlag);
            Assert.False(mbbsEmuCpuRegisters.SignFlag);
        }

        [Fact]
        public void SHR_AX_Big_Shift()
        {
            Reset();

            mbbsEmuCpuRegisters.AX = 0xFFFF;

            var instructions = new Assembler(16);
            instructions.shr(ax, 35); // will clamp to 3
            CreateCodeSegment(instructions);

            //Process Instruction
            mbbsEmuCpuCore.Tick();

            //Verify Results
            Assert.Equal(0x1FFF, mbbsEmuCpuRegisters.AX);

            //Verify Flags
            Assert.True(mbbsEmuCpuRegisters.CarryFlag);
            Assert.False(mbbsEmuCpuRegisters.ZeroFlag);
            Assert.False(mbbsEmuCpuRegisters.OverflowFlag);
            Assert.False(mbbsEmuCpuRegisters.SignFlag);
        }

        [Fact]
        public void SHR_AH_Big_Shift()
        {
            Reset();

            mbbsEmuCpuRegisters.AH = 0xFF;

            var instructions = new Assembler(16);
            instructions.shr(ah, 35); // will clamp to 3
            CreateCodeSegment(instructions);

            //Process Instruction
            mbbsEmuCpuCore.Tick();

            //Verify Results
            Assert.Equal(0x1F, mbbsEmuCpuRegisters.AH);

            //Verify Flags
            Assert.True(mbbsEmuCpuRegisters.CarryFlag);
            Assert.False(mbbsEmuCpuRegisters.ZeroFlag);
            Assert.False(mbbsEmuCpuRegisters.OverflowFlag);
            Assert.False(mbbsEmuCpuRegisters.SignFlag);
        }

        [Theory]
        [InlineData((ushort)0x0000)]
        [InlineData((ushort)0xFFF1)]
        public void SHR_MaskedZeroCount_PreservesFlags_And_DoesNotAccessMemory_InFastAndFallbackPaths(ushort startIp)
        {
            Reset();
            mbbsEmuProtectedModeMemoryCore.AddSegment(1);
            mbbsEmuCpuRegisters.CS = 1;
            mbbsEmuCpuRegisters.DS = 99; // unmapped segment — must not be accessed when (count & 0x1F) == 0
            mbbsEmuCpuRegisters.AX = 0x0000;
            mbbsEmuCpuRegisters.CarryFlag = true;
            mbbsEmuCpuRegisters.OverflowFlag = true;
            mbbsEmuCpuRegisters.SignFlag = true;
            mbbsEmuCpuRegisters.ZeroFlag = false;
            mbbsEmuCpuRegisters.IP = startIp;

            // C1 E8 20 (SHR AX, 20h), C1 2E 00 00 20 (SHR word ptr [0], 20h), F4 (HLT)
            mbbsEmuMemoryCore.SetArray(1, startIp, new byte[]
            {
                0xC1, 0xE8, 0x20,
                0xC1, 0x2E, 0x00, 0x00, 0x20,
                0xF4
            });

            mbbsEmuCpuCore.Run();

            Assert.Equal(0x0000, mbbsEmuCpuRegisters.AX);
            Assert.True(mbbsEmuCpuRegisters.CarryFlag);
            Assert.True(mbbsEmuCpuRegisters.OverflowFlag);
            Assert.True(mbbsEmuCpuRegisters.SignFlag);
            Assert.False(mbbsEmuCpuRegisters.ZeroFlag);
        }
    }
}
