using FluentAssertions;
using Iced.Intel;
using Xunit;
using static Iced.Intel.AssemblerRegisters;

namespace MBBSEmu.Tests.CPU
{
    public class Cpu32_BTS_Tests : Cpu32TestBase
    {
        [Fact]
        public void BTS_Memory_Immediate_MasksBitIndexToOperandSize()
        {
            var asm = new Assembler(32);
            asm.mov(eax, DataBase);
            asm.bts(__dword_ptr[eax], 35); // 35 & 31 = bit 3 of [eax]
            asm.ret();

            AssembleAndRun(asm);

            mbbsEmuFlatMemoryCore.GetDWord32(DataBase).Should().Be(1u << 3);
            mbbsEmuFlatMemoryCore.GetDWord32(DataBase + 4).Should().Be(0u);
            mbbsEmuCpuCore32.Registers.CarryFlag.Should().BeFalse();
        }

        [Fact]
        public void BTS_Memory_Register_AddressesBitString()
        {
            var asm = new Assembler(32);
            asm.mov(eax, DataBase);
            asm.mov(ecx, 35);
            asm.bts(__dword_ptr[eax], ecx); // register index: bit 3 of [eax+4]
            asm.ret();

            AssembleAndRun(asm);

            mbbsEmuFlatMemoryCore.GetDWord32(DataBase).Should().Be(0u);
            mbbsEmuFlatMemoryCore.GetDWord32(DataBase + 4).Should().Be(1u << 3);
        }
    }
}
