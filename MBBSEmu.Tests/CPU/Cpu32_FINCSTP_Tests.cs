using FluentAssertions;
using Iced.Intel;
using Xunit;
using static Iced.Intel.AssemblerRegisters;

namespace MBBSEmu.Tests.CPU
{
    public class Cpu32_FINCSTP_Tests : Cpu32TestBase
    {
        [Fact]
        public void FINCSTP_MakesOldST1TheNewST0()
        {
            mbbsEmuFlatMemoryCore.SetDWord32(DataBase, 10);
            mbbsEmuFlatMemoryCore.SetDWord32(DataBase + 4, 3);

            var asm = new Assembler(32);
            asm.mov(eax, DataBase);
            asm.fild(__dword_ptr[eax]);     // ST0 = 10
            asm.fild(__dword_ptr[eax + 4]); // ST0 = 3, ST1 = 10
            asm.fincstp();                  // ST0 = 10 (3 is now ST7)
            asm.fistp(__dword_ptr[eax + 8]);
            asm.ret();

            AssembleAndRun(asm);

            mbbsEmuFlatMemoryCore.GetDWord32(DataBase + 8).Should().Be(10u);
        }
    }
}
