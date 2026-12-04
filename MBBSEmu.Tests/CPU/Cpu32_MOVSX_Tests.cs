using FluentAssertions;
using Iced.Intel;
using Xunit;
using static Iced.Intel.AssemblerRegisters;

namespace MBBSEmu.Tests.CPU
{
    public class Cpu32_MOVSX_Tests : Cpu32TestBase
    {
        [Fact]
        public void SibAddressing_And_SignExtension()
        {
            var asm = new Assembler(32);
            asm.mov(eax, DataBase);
            asm.mov(ecx, 3);
            asm.mov(__dword_ptr[eax + ecx * 4 + 8], 0x12345678);
            asm.mov(edx, __dword_ptr[eax + ecx * 4 + 8]);
            asm.mov(ebx, 0xFFFFFF80);
            asm.movsx(esi, bl); // -128 -> 0xFFFFFF80
            asm.movzx(edi, bl); // 0x80
            asm.imul(eax, ecx, -5); // -15
            asm.ret();

            AssembleAndRun(asm);

            mbbsEmuCpuCore32.Registers.EDX.Should().Be(0x12345678u);
            mbbsEmuCpuCore32.Registers.ESI.Should().Be(0xFFFFFF80u);
            mbbsEmuCpuCore32.Registers.EDI.Should().Be(0x00000080u);
            mbbsEmuCpuCore32.Registers.EAX.Should().Be(unchecked((uint)-15));
        }
    }
}
