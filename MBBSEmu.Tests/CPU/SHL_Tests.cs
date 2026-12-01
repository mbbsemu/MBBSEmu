using Iced.Intel;
using Xunit;
using static Iced.Intel.AssemblerRegisters;

namespace MBBSEmu.Tests.CPU
{
    public class SHL_Tests : CpuTestBase
    {
        [Theory]
        [InlineData(0xFFFF, 0xFFFE)]
        public void SHL_AX_CarryFlag_SignFlag(ushort axValue, ushort axExpectedValue)
        {
            Reset();

            mbbsEmuCpuRegisters.AX = axValue;

            var instructions = new Assembler(16);
            instructions.shl(ax, 1);
            CreateCodeSegment(instructions);

            //Process Instruction
            mbbsEmuCpuCore.Tick();

            //Verify Results
            Assert.Equal(axExpectedValue, mbbsEmuCpuRegisters.AX);

            //Verify Flags
            Assert.True(mbbsEmuCpuRegisters.CarryFlag);
            Assert.False(mbbsEmuCpuRegisters.ZeroFlag);
            Assert.False(mbbsEmuCpuRegisters.OverflowFlag);
            Assert.True(mbbsEmuCpuRegisters.SignFlag);
        }

        [Theory]
        [InlineData(0x7FFF, 0xFFFE)]
        public void SHL_AX_OverflowFlag_SignFlag(ushort axValue, ushort axExpectedValue)
        {
            Reset();

            mbbsEmuCpuRegisters.AX = axValue;

            var instructions = new Assembler(16);
            instructions.shl(ax, 1);
            CreateCodeSegment(instructions);

            //Process Instruction
            mbbsEmuCpuCore.Tick();

            //Verify Results
            Assert.Equal(axExpectedValue, mbbsEmuCpuRegisters.AX);

            //Verify Flags
            Assert.False(mbbsEmuCpuRegisters.CarryFlag);
            Assert.False(mbbsEmuCpuRegisters.ZeroFlag);
            Assert.True(mbbsEmuCpuRegisters.OverflowFlag);
            Assert.True(mbbsEmuCpuRegisters.SignFlag);
        }

        [Theory]
        [InlineData(0xFFFFFFFF, 0xFFFFFFFE)]
        public void SHL_EAX_CarryFlag_SignFlag(uint eaxValue, uint axExpectedValue)
        {
            Reset();

            mbbsEmuCpuRegisters.EAX = eaxValue;

            var instructions = new Assembler(16);
            instructions.shl(eax, 1);
            CreateCodeSegment(instructions);

            //Process Instruction
            mbbsEmuCpuCore.Tick();

            //Verify Results
            Assert.Equal(axExpectedValue, mbbsEmuCpuRegisters.EAX);

            //Verify Flags
            Assert.True(mbbsEmuCpuRegisters.CarryFlag);
            Assert.False(mbbsEmuCpuRegisters.ZeroFlag);
            Assert.False(mbbsEmuCpuRegisters.OverflowFlag);
            Assert.True(mbbsEmuCpuRegisters.SignFlag);
        }

        [Theory]
        [InlineData(0x7FFFFFFF, 0xFFFFFFFE)]
        public void SHL_EAX_OverflowFlag_SignFlag(uint eaxValue, uint axExpectedValue)
        {
            Reset();

            mbbsEmuCpuRegisters.EAX = eaxValue;

            var instructions = new Assembler(16);
            instructions.shl(eax, 1);
            CreateCodeSegment(instructions);

            //Process Instruction
            mbbsEmuCpuCore.Tick();

            //Verify Results
            Assert.Equal(axExpectedValue, mbbsEmuCpuRegisters.EAX);

            //Verify Flags
            Assert.False(mbbsEmuCpuRegisters.CarryFlag);
            Assert.False(mbbsEmuCpuRegisters.ZeroFlag);
            Assert.True(mbbsEmuCpuRegisters.OverflowFlag);
            Assert.True(mbbsEmuCpuRegisters.SignFlag);
        }

        [Fact]
        public void SHL_AH_Big_Shift()
        {
            Reset();

            mbbsEmuCpuRegisters.AH = 0xFF;

            var instructions = new Assembler(16);
            instructions.shl(ah, 35); // will clamp to 3
            CreateCodeSegment(instructions);

            //Process Instruction
            mbbsEmuCpuCore.Tick();

            //Verify Results
            Assert.Equal(0xF8, mbbsEmuCpuRegisters.AH);

            //Verify Flags
            Assert.True(mbbsEmuCpuRegisters.CarryFlag);
            Assert.False(mbbsEmuCpuRegisters.ZeroFlag);
            Assert.False(mbbsEmuCpuRegisters.OverflowFlag);
            Assert.True(mbbsEmuCpuRegisters.SignFlag);
        }

        [Fact]
        public void SHL_AX_Big_Shift()
        {
            Reset();

            mbbsEmuCpuRegisters.AX = 0xFFFF;

            var instructions = new Assembler(16);
            instructions.shl(ax, 35); // will clamp to 3
            CreateCodeSegment(instructions);

            //Process Instruction
            mbbsEmuCpuCore.Tick();

            //Verify Results
            Assert.Equal(0xFFF8, mbbsEmuCpuRegisters.AX);

            //Verify Flags
            Assert.True(mbbsEmuCpuRegisters.CarryFlag);
            Assert.False(mbbsEmuCpuRegisters.ZeroFlag);
            Assert.False(mbbsEmuCpuRegisters.OverflowFlag);
            Assert.True(mbbsEmuCpuRegisters.SignFlag);
        }

        [Fact]
        public void SHL_EAX_Big_Shift()
        {
            Reset();

            mbbsEmuCpuRegisters.EAX = 0xFFFFFFFF;

            var instructions = new Assembler(16);
            instructions.shl(eax, 35); // will clamp to 3
            CreateCodeSegment(instructions);

            //Process Instruction
            mbbsEmuCpuCore.Tick();

            //Verify Results
            Assert.Equal(0xFFFFFFF8, mbbsEmuCpuRegisters.EAX);

            //Verify Flags
            Assert.True(mbbsEmuCpuRegisters.CarryFlag);
            Assert.False(mbbsEmuCpuRegisters.ZeroFlag);
            Assert.False(mbbsEmuCpuRegisters.OverflowFlag);
            Assert.True(mbbsEmuCpuRegisters.SignFlag);
        }

        [Theory]
        [InlineData((ushort)0x0000)]
        [InlineData((ushort)0xFFF1)]
        public void SHL_MaskedZeroCount_PreservesFlags_And_DoesNotAccessMemory_InFastAndFallbackPaths(ushort startIp)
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

            // C1 E0 20 (SHL AX, 20h), C1 26 00 00 20 (SHL word ptr [0], 20h), F4 (HLT)
            mbbsEmuMemoryCore.SetArray(1, startIp, new byte[]
            {
                0xC1, 0xE0, 0x20,
                0xC1, 0x26, 0x00, 0x00, 0x20,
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
