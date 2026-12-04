using FluentAssertions;
using Iced.Intel;
using Xunit;
using static Iced.Intel.AssemblerRegisters;

namespace MBBSEmu.Tests.CPU
{
    public class Cpu32_FDECSTP_Tests : Cpu32TestBase
    {
        [Fact]
        public void FDECSTP_DemotesOldST0ToST1()
        {
            mbbsEmuFlatMemoryCore.SetDWord32(DataBase, 10);

            var asm = new Assembler(32);
            asm.mov(eax, DataBase);
            asm.fild(__dword_ptr[eax]); // ST0 = 10
            asm.fdecstp();              // ST1 = 10
            asm.fld(st1);               // push copy of ST1
            asm.fistp(__dword_ptr[eax + 4]);
            asm.ret();

            AssembleAndRun(asm);

            mbbsEmuFlatMemoryCore.GetDWord32(DataBase + 4).Should().Be(10u);
        }
    }
}
