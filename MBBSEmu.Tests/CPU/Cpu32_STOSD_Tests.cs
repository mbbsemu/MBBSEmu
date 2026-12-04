using FluentAssertions;
using Iced.Intel;
using Xunit;
using static Iced.Intel.AssemblerRegisters;

namespace MBBSEmu.Tests.CPU
{
    public class Cpu32_STOSD_Tests : Cpu32TestBase
    {
        private void RunRepStos(uint dst, uint count, uint value, int width)
        {
            var asm = new Assembler(32);
            asm.cld();
            asm.mov(edi, dst);
            asm.mov(ecx, count);
            asm.mov(eax, value);
            switch (width)
            {
                case 1: asm.rep.stosb(); break;
                case 2: asm.rep.stosw(); break;
                default: asm.rep.stosd(); break;
            }
            asm.ret();
            AssembleAndRun(asm);
        }

        [Theory]
        [InlineData(1, 0x12345678u)]
        [InlineData(2, 0x12345678u)]
        [InlineData(4, 0x12345678u)]
        [InlineData(4, 0x41414141u)]
        public void RepStos_FillsPattern(int width, uint value)
        {
            RunRepStos(DataBase + 1, 100, value, width); // unaligned on purpose

            for (uint i = 0; i < 100; i++)
            {
                var addr = DataBase + 1 + i * (uint)width;
                switch (width)
                {
                    case 1: mbbsEmuFlatMemoryCore.GetByte32(addr).Should().Be((byte)value); break;
                    case 2: mbbsEmuFlatMemoryCore.GetWord32(addr).Should().Be((ushort)value); break;
                    default: mbbsEmuFlatMemoryCore.GetDWord32(addr).Should().Be(value); break;
                }
            }

            mbbsEmuFlatMemoryCore.GetByte32(DataBase).Should().Be(0);
            mbbsEmuFlatMemoryCore.GetByte32(DataBase + 1 + 100u * (uint)width).Should().Be(0);
            mbbsEmuCpuCore32.Registers.EDI.Should().Be(DataBase + 1 + 100u * (uint)width);
            mbbsEmuCpuCore32.Registers.ECX.Should().Be(0u);
        }

        [Fact]
        public void RepStosd_ElementStraddlesPageBoundary()
        {
            const uint dst = 0x2001FFFE; // second dword straddles 0x20020000
            mbbsEmuFlatMemoryCore.EnsureRange(0x20010000, 0x20000);

            RunRepStos(dst, 4, 0xDEADBEEF, 4);

            for (uint i = 0; i < 4; i++)
                mbbsEmuFlatMemoryCore.GetDWord32(dst + i * 4).Should().Be(0xDEADBEEFu);
        }
    }
}
