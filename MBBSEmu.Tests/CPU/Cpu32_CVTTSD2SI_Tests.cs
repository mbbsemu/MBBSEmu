using FluentAssertions;
using Iced.Intel;
using System;
using Xunit;
using static Iced.Intel.AssemblerRegisters;

namespace MBBSEmu.Tests.CPU
{
    public class Cpu32_CVTTSD2SI_Tests : Cpu32TestBase
    {
        [Theory]
        [InlineData(1.9, 1u)]
        [InlineData(-1.9, 0xFFFFFFFFu)]
        [InlineData(1e10, 0x80000000u)]
        [InlineData(-1e10, 0x80000000u)]
        [InlineData(double.NaN, 0x80000000u)]
        public void CVTTSD2SI_TruncatesOrReturnsIntegerIndefinite(double value, uint expected)
        {
            mbbsEmuFlatMemoryCore.SetQWord32(DataBase, BitConverter.DoubleToUInt64Bits(value));

            var asm = new Assembler(32);
            asm.mov(eax, DataBase);
            asm.movsd(xmm0, __qword_ptr[eax]);
            asm.cvttsd2si(edx, xmm0);
            asm.ret();

            AssembleAndRun(asm);

            mbbsEmuCpuCore32.Registers.EDX.Should().Be(expected);
        }
    }
}
