using FluentAssertions;
using Iced.Intel;
using System.Linq;
using Xunit;
using static Iced.Intel.AssemblerRegisters;

namespace MBBSEmu.Tests.CPU
{
    public class Cpu32_MOVSB_Tests : Cpu32TestBase
    {
        private void RunRepMovs(uint src, uint dst, uint count, int width = 1, bool backwards = false)
        {
            var asm = new Assembler(32);
            if (backwards) asm.std(); else asm.cld();
            asm.mov(esi, src);
            asm.mov(edi, dst);
            asm.mov(ecx, count);
            switch (width)
            {
                case 1: asm.rep.movsb(); break;
                case 2: asm.rep.movsw(); break;
                default: asm.rep.movsd(); break;
            }
            asm.cld();
            asm.ret();
            AssembleAndRun(asm);
        }

        [Theory]
        [InlineData(1, 512)]
        [InlineData(2, 256)]
        [InlineData(4, 128)]
        public void RepMovs_Forward_CopiesAndAdvances(int width, uint count)
        {
            var data = Enumerable.Range(0, 512).Select(i => (byte)(i * 7)).ToArray();
            mbbsEmuFlatMemoryCore.SetBytes32(DataBase, data);

            RunRepMovs(DataBase, DataBase + 0x1000, count, width);

            mbbsEmuFlatMemoryCore.GetBytes32(DataBase + 0x1000, 512).ToArray().Should().Equal(data);
            mbbsEmuCpuCore32.Registers.ECX.Should().Be(0u);
            mbbsEmuCpuCore32.Registers.ESI.Should().Be(DataBase + 512);
            mbbsEmuCpuCore32.Registers.EDI.Should().Be(DataBase + 0x1000 + 512);
        }

        [Fact]
        public void RepMovsb_DestinationInsideSource_ReplicatesPattern()
        {
            // Classic byte-forward overlap: dst = src + 1 smears the first byte across the run
            mbbsEmuFlatMemoryCore.SetBytes32(DataBase, new byte[] { 0xAA, 1, 2, 3, 4, 5, 6, 7, 8 });

            RunRepMovs(DataBase, DataBase + 1, 8);

            mbbsEmuFlatMemoryCore.GetBytes32(DataBase, 9).ToArray().Should().OnlyContain(b => b == 0xAA);
        }

        [Fact]
        public void RepMovsb_DestinationBelowSource_Overlapping_MovesCorrectly()
        {
            mbbsEmuFlatMemoryCore.SetBytes32(DataBase + 4, new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 });

            RunRepMovs(DataBase + 4, DataBase, 8);

            mbbsEmuFlatMemoryCore.GetBytes32(DataBase, 8).ToArray().Should().Equal(1, 2, 3, 4, 5, 6, 7, 8);
        }

        [Fact]
        public void RepMovsb_CrossesPageBoundaries()
        {
            const uint src = 0x2000FF00; // source run crosses into page 0x2001
            const uint dst = 0x2002FF80; // destination run crosses into page 0x2003
            mbbsEmuFlatMemoryCore.EnsureRange(0x20000000, 0x40000);
            var data = Enumerable.Range(0, 0x300).Select(i => (byte)(i ^ 0x5A)).ToArray();
            mbbsEmuFlatMemoryCore.SetBytes32(src, data);

            RunRepMovs(src, dst, (uint)data.Length);

            mbbsEmuFlatMemoryCore.GetBytes32(dst, data.Length).ToArray().Should().Equal(data);
        }

        [Fact]
        public void RepMovsb_Backwards_UsesElementLoop()
        {
            mbbsEmuFlatMemoryCore.SetBytes32(DataBase, new byte[] { 1, 2, 3, 4 });

            RunRepMovs(DataBase + 3, DataBase + 0x103, 4, backwards: true);

            mbbsEmuFlatMemoryCore.GetBytes32(DataBase + 0x100, 4).ToArray().Should().Equal(1, 2, 3, 4);
            mbbsEmuCpuCore32.Registers.ESI.Should().Be(DataBase - 1);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void RepMovsd_IntoUnmappedPage_FaultsWithRegistersMatchingProgress(bool useTick)
        {
            // Destination runs off the end of the mapped data page into unmapped memory
            const uint dst = 0x2000FFF0;
            mbbsEmuFlatMemoryCore.EnsureRange(0x20000000, 0x10000);
            var asm = new Assembler(32);
            asm.cld();
            asm.mov(esi, DataBase);
            asm.mov(edi, dst);
            asm.mov(ecx, 0x100);
            asm.rep.movsd();
            asm.ret();
            Load(asm);
            mbbsEmuCpuCore32.Reset(mbbsEmuFlatMemoryCore, null, null, null);
            mbbsEmuCpuCore32.PushDWord(MBBSEmu.Memory.Flat32MemoryCore.HALT_SENTINEL);
            mbbsEmuCpuCore32.Registers.EIP = CodeBase;

            System.Action run = () =>
            {
                if (useTick)
                    while (!mbbsEmuCpuCore32.Registers.Halt) mbbsEmuCpuCore32.Tick();
                else
                    mbbsEmuCpuCore32.Run();
            };

            run.Should().Throw<System.AccessViolationException>();
            mbbsEmuCpuCore32.Registers.EDI.Should().Be(0x20010000u, "four dwords fit before the unmapped page");
            mbbsEmuCpuCore32.Registers.ECX.Should().Be(0x100u - 4);
        }
}
}
