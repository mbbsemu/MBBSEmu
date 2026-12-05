using FluentAssertions;
using Iced.Intel;
using Xunit;
using static Iced.Intel.AssemblerRegisters;

namespace MBBSEmu.Tests.CPU
{
    public class Cpu32_FXCH_Tests : Cpu32TestBase
    {
        [Fact]
        public void FXCH_ST1_SwapsST0AndST1()
        {
            mbbsEmuFlatMemoryCore.SetDWord32(DataBase, 10);
            mbbsEmuFlatMemoryCore.SetDWord32(DataBase + 4, 3);

            var asm = new Assembler(32);
            asm.mov(eax, DataBase);
            asm.fild(__dword_ptr[eax]);     // ST0 = 10
            asm.fild(__dword_ptr[eax + 4]); // ST0 = 3, ST1 = 10
            asm.fxch(st0, st1);                  // ST0 = 10, ST1 = 3
            asm.fistp(__dword_ptr[eax + 8]);
            asm.fistp(__dword_ptr[eax + 12]);
            asm.ret();

            AssembleAndRun(asm);

            mbbsEmuFlatMemoryCore.GetDWord32(DataBase + 8).Should().Be(10u);
            mbbsEmuFlatMemoryCore.GetDWord32(DataBase + 12).Should().Be(3u);
        }

        [Fact]
        public void FXCH_ST2_SwapsST0AndST2()
        {
            mbbsEmuFlatMemoryCore.SetDWord32(DataBase, 1);
            mbbsEmuFlatMemoryCore.SetDWord32(DataBase + 4, 2);
            mbbsEmuFlatMemoryCore.SetDWord32(DataBase + 8, 3);

            var asm = new Assembler(32);
            asm.mov(eax, DataBase);
            asm.fild(__dword_ptr[eax]);     // 1
            asm.fild(__dword_ptr[eax + 4]); // 2
            asm.fild(__dword_ptr[eax + 8]); // ST0 = 3, ST1 = 2, ST2 = 1
            asm.fxch(st0, st2);                  // ST0 = 1, ST1 = 2, ST2 = 3
            asm.fistp(__dword_ptr[eax + 12]);
            asm.fistp(__dword_ptr[eax + 16]);
            asm.fistp(__dword_ptr[eax + 20]);
            asm.ret();

            AssembleAndRun(asm);

            mbbsEmuFlatMemoryCore.GetDWord32(DataBase + 12).Should().Be(1u);
            mbbsEmuFlatMemoryCore.GetDWord32(DataBase + 16).Should().Be(2u);
            mbbsEmuFlatMemoryCore.GetDWord32(DataBase + 20).Should().Be(3u);
        }
    }
}
