using FluentAssertions;
using Iced.Intel;
using Xunit;
using static Iced.Intel.AssemblerRegisters;

namespace MBBSEmu.Tests.CPU
{
    public class Cpu32_PCMPEQB_Tests : Cpu32TestBase
    {
        [Fact]
        public void Movdqu_Pxor_Pcmpeqb_Pmovmskb_FindsNulBytes()
        {
            var asm = new Assembler(32);
            asm.mov(eax, DataBase);
            asm.movdqu(xmm0, __[eax]);
            asm.pxor(xmm1, xmm1);
            asm.pcmpeqb(xmm0, xmm1);
            asm.pmovmskb(edx, xmm0);
            asm.ret();

            // Put NUL bytes at positions 3 and 12
            var buf = new byte[16];
            for (var i = 0; i < 16; i++) buf[i] = (byte)('A' + i);
            buf[3] = 0;
            buf[12] = 0;
            mbbsEmuFlatMemoryCore.SetBytes32(DataBase, buf);

            AssembleAndRun(asm);

            mbbsEmuCpuCore32.Registers.EDX.Should().Be((1u << 3) | (1u << 12));
        }
    }
}
