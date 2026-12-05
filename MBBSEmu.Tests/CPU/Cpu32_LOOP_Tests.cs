using FluentAssertions;
using Iced.Intel;
using MBBSEmu.Memory;
using System;
using Xunit;
using static Iced.Intel.AssemblerRegisters;

namespace MBBSEmu.Tests.CPU
{
    public class Cpu32_LOOP_Tests : Cpu32TestBase
    {
        private void Run(Assembler asm)
        {
            asm.ret();
            Load(asm);
            mbbsEmuCpuCore32.Reset(mbbsEmuFlatMemoryCore, null, null, null);
            mbbsEmuCpuCore32.PushDWord(Flat32MemoryCore.HALT_SENTINEL);
            mbbsEmuCpuCore32.Registers.EIP = CodeBase;
            mbbsEmuCpuCore32.Run();
        }

        [Fact]
        public void Loop_WithAddressSizePrefix_CountsInCx()
        {
            var asm = new Assembler(32);
            var top = asm.CreateLabel();
            asm.mov(ecx, 0x00010003);
            asm.xor(eax, eax);
            asm.Label(ref top);
            asm.inc(eax);
            asm.db(0x67, 0xE2, 0xFC); // loop top, using CX: back 4 bytes = over itself (3) and the 1-byte inc
            Run(asm);

            mbbsEmuCpuCore32.Registers.EAX.Should().Be(3u, "CX counts 3 iterations");
            mbbsEmuCpuCore32.Registers.ECX.Should().Be(0x00010000u, "the upper word of ECX is untouched");
        }

        [Fact]
        public void Loop_WithoutPrefix_CountsInEcx()
        {
            var asm = new Assembler(32);
            var top = asm.CreateLabel();
            asm.mov(ecx, 3);
            asm.xor(eax, eax);
            asm.Label(ref top);
            asm.inc(eax);
            asm.loop(top);
            Run(asm);

            mbbsEmuCpuCore32.Registers.EAX.Should().Be(3u);
            mbbsEmuCpuCore32.Registers.ECX.Should().Be(0u);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void IncOnUnmappedMemory_FaultsBeforeChangingFlags(bool useTick)
        {
            var asm = new Assembler(32);
            asm.stc();
            asm.mov(eax, 0x50000000); // unmapped
            asm.inc(__dword_ptr[eax]);
            asm.ret();
            Load(asm);
            mbbsEmuCpuCore32.Reset(mbbsEmuFlatMemoryCore, null, null, null);
            mbbsEmuCpuCore32.PushDWord(Flat32MemoryCore.HALT_SENTINEL);
            mbbsEmuCpuCore32.Registers.EIP = CodeBase;

            Action run = () =>
            {
                if (useTick)
                    while (!mbbsEmuCpuCore32.Registers.Halt) mbbsEmuCpuCore32.Tick();
                else
                    mbbsEmuCpuCore32.Run();
            };

            run.Should().Throw<AccessViolationException>();
            mbbsEmuCpuCore32.Registers.CarryFlag.Should().BeTrue("the read faults before INC computes any flags");
        }
    }
}
