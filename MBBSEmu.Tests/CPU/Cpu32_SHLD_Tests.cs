using FluentAssertions;
using Iced.Intel;
using MBBSEmu.Memory;
using Xunit;
using static Iced.Intel.AssemblerRegisters;

namespace MBBSEmu.Tests.CPU
{
    public class Cpu32_SHLD_Tests : Cpu32TestBase
    {
        private void Execute(Assembler asm)
        {
            asm.ret();
            Load(asm);
            mbbsEmuCpuCore32.Reset(mbbsEmuFlatMemoryCore, null, null, null);
            mbbsEmuCpuCore32.PushDWord(Flat32MemoryCore.HALT_SENTINEL);
            mbbsEmuCpuCore32.Registers.EIP = CodeBase;
            mbbsEmuCpuCore32.Run();
        }

        [Theory]
        [InlineData(0x40000000u, true)]  // sign bit becomes 1
        [InlineData(0x10000000u, false)] // sign bit stays 0
        public void Shld_ByOne_SetsOverflowOnSignChange(uint value, bool overflow)
        {
            var asm = new Assembler(32);
            // Start with OF the opposite of the expected result, so a stale flag can't pass
            asm.mov(ebx, overflow ? 0u : 0x7FFFFFFFu);
            asm.add(ebx, 1);
            asm.mov(eax, value);
            asm.mov(edx, 0);
            asm.shld(eax, edx, 1);
            Execute(asm);

            mbbsEmuCpuCore32.Registers.OverflowFlag.Should().Be(overflow);
        }

        [Fact]
        public void Shrd_ByOne_SetsOverflowOnSignChange()
        {
            var asm = new Assembler(32);
            asm.mov(eax, 0x00000002);
            asm.mov(edx, 1);  // shifts a 1 into the sign bit
            asm.shrd(eax, edx, 1);
            Execute(asm);

            mbbsEmuCpuCore32.Registers.EAX.Should().Be(0x80000001u);
            mbbsEmuCpuCore32.Registers.OverflowFlag.Should().BeTrue();
        }

        [Fact]
        public void Reset32_ClearsFlags()
        {
            mbbsEmuCpuCore32.Reset(mbbsEmuFlatMemoryCore, null, null, null);
            mbbsEmuCpuCore32.Registers.DirectionFlag = true;
            mbbsEmuCpuCore32.Registers.CarryFlag = true;
            mbbsEmuCpuCore32.Registers.ZeroFlag = true;

            mbbsEmuCpuCore32.Reset32(Flat32MemoryCore.STACK_TOP);

            mbbsEmuCpuCore32.Registers.DirectionFlag.Should().BeFalse();
            mbbsEmuCpuCore32.Registers.CarryFlag.Should().BeFalse();
            mbbsEmuCpuCore32.Registers.ZeroFlag.Should().BeFalse();
        }
    }
}
