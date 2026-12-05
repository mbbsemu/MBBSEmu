using FluentAssertions;
using Iced.Intel;
using MBBSEmu.Memory;
using System;
using Xunit;
using static Iced.Intel.AssemblerRegisters;

namespace MBBSEmu.Tests.CPU
{
    public class Cpu32_CMOV_Tests : Cpu32TestBase
    {
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Cmov_NotTaken_StillReadsItsSourceAndFaultsOnABadAddress(bool useTick)
        {
            var asm = new Assembler(32);
            asm.xor(ecx, ecx);         // ZF = 1, ECX = NULL
            asm.mov(eax, 7);
            asm.cmovne(eax, __dword_ptr[ecx]); // not taken, but [NULL] is still read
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
            mbbsEmuCpuCore32.Registers.EAX.Should().Be(7u);
        }
    }
}
